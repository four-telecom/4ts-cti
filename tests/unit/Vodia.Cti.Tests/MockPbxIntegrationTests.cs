using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Core;
using Vodia.Cti.Core.Calls;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Security;
using Vodia.Cti.MockPbx;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Tests;

/// <summary>
/// SIMULATION tests: real HTTP + WebSocket against the in-process mock PBX on loopback.
/// They are NOT tests against a real Vodia PBX (see TESTING.md).
/// </summary>
public sealed class TestEnvironment : IAsyncDisposable
{
    public const string Domain = "example.com";
    public const string Extension = "101";

    public required MockPbxServer Pbx { get; init; }
    public required CtiConfiguration Config { get; init; }
    public required InMemoryCredentialStore Credentials { get; init; }
    public required MockPbxState.Account Account { get; init; }
    public CtiEngine? Engine { get; private set; }
    public ConcurrentQueue<CallSnapshot> Events { get; } = new();

    public static async Task<TestEnvironment> CreateAsync(Action<CtiConfiguration>? configure = null, Action<MockPbxState>? state = null)
    {
        var s = new MockPbxState();
        var account = s.AddAccount(Domain, Extension);
        state?.Invoke(s);
        var pbx = await MockPbxServer.StartAsync(0, s);
        var config = new CtiConfiguration
        {
            Pbx = new PbxSection { Server = pbx.BaseAddress.GetLeftPart(UriPartial.Authority), Domain = Domain, Extension = Extension },
            Connection = new ConnectionSection { ReconnectInitialSeconds = 1, ReconnectMaxSeconds = 2, HeartbeatSeconds = 5, PollIntervalSeconds = 1, RequestTimeoutSeconds = 5 },
        };
        configure?.Invoke(config);
        var creds = new InMemoryCredentialStore();
        creds.Save(config.CredentialKey, account.Password);
        return new TestEnvironment { Pbx = pbx, Config = config, Credentials = creds, Account = account };
    }

    public async Task<CtiEngine> StartEngineAsync()
    {
        Assert.Empty(ConfigurationValidator.Validate(Config));
        var provider = new VodiaPbxProvider(Config, () => Credentials.TryGet(Config.CredentialKey), NullLogger<VodiaPbxProvider>.Instance);
        Engine = new CtiEngine(provider, new CallManager(), Extension, Domain, TimeSpan.FromMilliseconds(200));
        Engine.CallChanged += Events.Enqueue;
        await Engine.StartAsync(CancellationToken.None);
        return Engine;
    }

    public static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("timed out waiting for: " + what);
            await Task.Delay(50);
        }
    }

    public Task WaitConnected(bool polling = false) =>
        WaitUntil(() => Engine!.GetExtensionStatus().Connection == (polling ? ConnectionStatus.ConnectedPolling : ConnectionStatus.Connected), "connected");

    public CallSnapshot? Latest(string callId) => Events.Where(e => e.CallId == callId).OrderBy(e => e.Sequence).LastOrDefault();

    public int DialRequests => Pbx.State.Requests.Count(r => r.Method == "POST" && r.Body is not null && r.Body.Contains("remote-dial"));

    public async ValueTask DisposeAsync()
    {
        if (Engine is not null) await Engine.DisposeAsync();
        await Pbx.DisposeAsync();
    }
}

public class MockPbxIntegrationTests
{
    [Fact]
    public async Task Connects_with_user_session_and_websocket()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.StartEngineAsync();
        await env.WaitConnected();
        await TestEnvironment.WaitUntil(() => env.Pbx.State.SocketCount == 1, "websocket subscribed");
        Assert.Contains(env.Pbx.State.Requests, r => r.Path == "/rest/system/login" && r.Body == "login-password");
    }

    [Fact]
    public async Task Outgoing_call_dial_ringback_connect_hangup()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();

        var dial = await engine.DialAsync("+43 1 2345678", null, CancellationToken.None);
        Assert.True(dial.IsSuccess, dial.Message);
        var callId = dial.CallId!;
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Ringback, "ringback");
        Assert.Equal("+4312345678", env.Pbx.State.Calls.Single().ToNumber);

        env.Pbx.State.SetState(env.Pbx.State.Calls.Single().Id, "connected");
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Connected, "connected");

        var hangup = await engine.HangupAsync(callId, CancellationToken.None);
        Assert.True(hangup.IsSuccess, hangup.Message);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected");
        Assert.Empty(env.Pbx.State.Calls);
        Assert.Equal(1, env.DialRequests);
    }

    // Reproduces the behaviour verified on a real Vodia 70.x PBX: no call-state pushes, only
    // user-change; click-to-dial call goes caller/alerting → extcall/ringback → connected.
    [Fact]
    public async Task Vodia70_click_to_dial_states_arrive_quickly_without_call_state_pushes()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.Vodia70Mode = true);
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();

        var dial = await engine.DialAsync("06641234567", null, CancellationToken.None);
        Assert.True(dial.IsSuccess, dial.Message);
        var callId = dial.CallId!;
        await TestEnvironment.WaitUntil(() => env.Pbx.State.Calls.Count == 1, "pbx call");
        var pbxId = env.Pbx.State.Calls.Single().Id;
        // Correlation alone emits no event (state unchanged), so query the engine directly.
        await TestEnvironment.WaitUntil(() => engine.GetCallState(callId)?.PbxCallId is not null, "correlated", 4_000);
        Assert.Equal(CallState.Dialing, engine.GetCallState(callId)!.State); // own device rings: still dialing

        env.Pbx.State.SetState(pbxId, "ringback");
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Ringback, "ringback within ~1 s", 4_000);
        env.Pbx.State.SetState(pbxId, "connected");
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Connected, "connected within ~1 s", 4_000);
        Assert.Equal(CallDirection.Outgoing, env.Latest(callId)!.Direction);

        var hangup = await engine.HangupAsync(callId, CancellationToken.None); // string id "NNx@pbx"
        Assert.True(hangup.IsSuccess, hangup.Message);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected");
        Assert.Empty(env.Pbx.State.Calls);
    }

    /// <summary>
    /// One end-to-end run per known Vodia PBX generation (login, dial, ringback/connected, hang-up, incoming
    /// call with caller id, version detection, app call-handling setting):
    ///   legacy – no challenge login (md5 "auth" via PUT), call-state pushes, no user settings, no version
    ///   v69    – challenge "2x", call-state pushes
    ///   v70    – challenge "1x", only user-change pushes (70.x before 70.9, verified on the test PBX, 2026-11-18)
    ///   v70_9  – challenge without algorithm, only user-change pushes (70.9 on the test PBX after the update of 2026-11-20)
    /// </summary>
    [Theory]
    [InlineData("legacy")]
    [InlineData("v69")]
    [InlineData("v70")]
    [InlineData("v70_9")]
    public async Task Works_with_every_known_pbx_generation(string generation)
    {
        await using var env = await TestEnvironment.CreateAsync(state: s =>
        {
            switch (generation)
            {
                case "legacy": s.ChallengeLoginEnabled = false; s.UserSettingsEnabled = false; s.PbxVersion = null; break;
                case "v69": s.LoginAlgorithm = "2x"; s.UserSettingsEnabled = false; s.PbxVersion = "69.5.2"; break;
                case "v70": s.LoginAlgorithm = "1x"; s.Vodia70Mode = true; s.PbxVersion = "70.6"; break;
                case "v70_9": s.LoginAlgorithm = null; s.Vodia70Mode = true; s.PbxVersion = "70.9"; break;
            }
        });
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();

        // Version detection (diagnostics) – only where the PBX reports it.
        Assert.Equal(env.Pbx.State.PbxVersion, engine.PbxVersion);

        // Outgoing click-to-dial with state progression and hang-up from the PC.
        var dial = await engine.DialAsync("06641234567", null, CancellationToken.None);
        Assert.True(dial.IsSuccess, dial.Message);
        var callId = dial.CallId!;
        await TestEnvironment.WaitUntil(() => env.Pbx.State.Calls.Count == 1, "pbx call");
        var pbxId = env.Pbx.State.Calls.Single().Id;
        env.Pbx.State.SetState(pbxId, "ringback");
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Ringback, "ringback", 5_000);
        env.Pbx.State.SetState(pbxId, "connected");
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Connected, "connected", 5_000);
        Assert.True((await engine.HangupAsync(callId, CancellationToken.None)).IsSuccess);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected", 5_000);

        // Incoming call with caller id.
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4319999999", "Test Caller");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering && e.RemoteNumber == "+4319999999"), "incoming", 5_000);
        Assert.Equal(CallDirection.Incoming, env.Events.First(e => e.State == CallState.Offering).Direction);

        // "Gespräche führen" of the Vodia apps: supported where the PBX has per-user app settings.
        var pref = engine.CallHandling!;
        if (env.Pbx.State.UserSettingsEnabled)
        {
            Assert.True((await pref.SetCallHandlingAsync(Vodia.Cti.Core.Providers.CallHandling.InApp, CancellationToken.None)).IsSuccess);
            Assert.Equal(Vodia.Cti.Core.Providers.CallHandling.InApp, await pref.GetCallHandlingAsync(CancellationToken.None));
        }
        else
        {
            Assert.Null(await pref.GetCallHandlingAsync(CancellationToken.None));
            Assert.Equal(CommandStatus.NotSupported, (await pref.SetCallHandlingAsync(Vodia.Cti.Core.Providers.CallHandling.InApp, CancellationToken.None)).Status);
        }
    }

    [Fact]
    public async Task Vodia70_incoming_call_is_detected_via_user_change()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.Vodia70Mode = true);
        await env.StartEngineAsync();
        await env.WaitConnected();
        await Task.Delay(1500); // idle: no fast polling running
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4319999999", "Test Caller");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering via user-change", 4_000);
        var offering = env.Events.First(e => e.State == CallState.Offering);
        Assert.Equal(CallDirection.Incoming, offering.Direction);
        Assert.Equal("+4319999999", offering.RemoteNumber);
        Assert.Equal("Test Caller", offering.RemoteName);
    }

    [Fact]
    public async Task Repeated_dial_command_triggers_only_one_pbx_call()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => engine.DialAsync("+4312345678", null, CancellationToken.None)));
        Assert.All(results, r => Assert.True(r.IsSuccess));
        Assert.Single(results.Select(r => r.CallId).Distinct());
        await TestEnvironment.WaitUntil(() => env.Pbx.State.Calls.Count == 1, "pbx call");
        await Task.Delay(300);
        Assert.Equal(1, env.DialRequests);
    }

    [Fact]
    public async Task Incoming_call_with_caller_id_answered_at_desk_phone_then_remote_hangup()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.StartEngineAsync();
        await env.WaitConnected();

        var pbxId = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4319999999", "Test Caller");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var offering = env.Events.Single(e => e.State == CallState.Offering);
        Assert.Equal(CallDirection.Incoming, offering.Direction);
        Assert.Equal("+4319999999", offering.RemoteNumber);
        Assert.Equal("Test Caller", offering.RemoteName);

        env.Pbx.State.SetState(pbxId, "connected");
        await TestEnvironment.WaitUntil(() => env.Latest(offering.CallId)?.State == CallState.Connected, "connected");
        env.Pbx.State.Hangup(pbxId);
        await TestEnvironment.WaitUntil(() => env.Latest(offering.CallId)?.State == CallState.Disconnected, "disconnected");
    }

    [Fact]
    public async Task Incoming_call_via_main_number_is_answered_remotely()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.Vodia70Mode = true);
        await env.StartEngineAsync();
        await env.WaitConnected();
        Assert.True(env.Engine!.Capabilities.HasFlag(PbxCapabilities.Answer));

        // 70.x shape of a call to the main number: inbound=false, "to" is not the extension's DID.
        var pbxId = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "06641234567", "Max", calledNumber: "4312340");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var offering = env.Events.Single(e => e.State == CallState.Offering);
        Assert.Equal(CallDirection.Incoming, offering.Direction);

        var answer = await env.Engine!.AnswerAsync(offering.CallId, CancellationToken.None);
        Assert.True(answer.IsSuccess, answer.Message);
        Assert.Contains(env.Pbx.State.Requests, r => r.Method == "POST" && r.Body == $$"""{"remote-answer":"{{pbxId}}x@pbx"}""");
        await TestEnvironment.WaitUntil(() => env.Latest(offering.CallId)?.State == CallState.Connected, "connected");
        // Connected, the PBX reports inbound=false and "to" = main number: the caller's number must stay.
        await env.Engine!.ResyncAsync(CancellationToken.None);
        Assert.Equal("06641234567", env.Engine.GetCallState(offering.CallId)!.RemoteNumber);
        Assert.Equal("Max", env.Engine.GetCallState(offering.CallId)!.RemoteName);
        Assert.Equal(CallDirection.Incoming, env.Engine.GetCallState(offering.CallId)!.Direction);
    }

    [Fact]
    public async Task Declined_call_that_stays_listed_is_never_hung_up()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => { s.Vodia70Mode = true; s.RejectKeepsCall = true; });
        await env.StartEngineAsync();
        await env.WaitConnected();
        var pbxId = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "06641234567");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var callId = env.Events.Single(e => e.State == CallState.Offering).CallId;

        Assert.True((await env.Engine!.HangupAsync(callId, CancellationToken.None)).IsSuccess);
        for (var i = 0; i < 3; i++)
        {
            await env.Engine.ResyncAsync(CancellationToken.None);
            await Task.Delay(400);
        }
        // Still listed (e.g. on its way to voicemail): no "hangup" that would cut it off, the call is not ended locally.
        Assert.DoesNotContain(env.Pbx.State.Requests, r => r.Body?.Contains("\"hangup\"") == true);
        Assert.Equal(CallState.Offering, env.Engine.GetCallState(callId)!.State);
        env.Pbx.State.Hangup(pbxId);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected");
    }

    [Fact]
    public async Task Declining_falls_back_to_hangup_on_a_pbx_without_reject()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => { s.Vodia70Mode = true; s.RejectUnsupported = true; });
        await env.StartEngineAsync();
        await env.WaitConnected();
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "06641234567");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var callId = env.Events.Single(e => e.State == CallState.Offering).CallId;
        Assert.True((await env.Engine!.HangupAsync(callId, CancellationToken.None)).IsSuccess);
        Assert.Contains(env.Pbx.State.Requests, r => r.Body?.Contains("\"hangup\"") == true);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected");
    }

    [Fact]
    public async Task Ringing_incoming_call_is_declined_with_reject_and_failed_answer_is_reported()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => { s.Vodia70Mode = true; s.RemoteAnswerFails = true; });
        await env.StartEngineAsync();
        await env.WaitConnected();

        var pbxId = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "06641234567");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var callId = env.Events.Single(e => e.State == CallState.Offering).CallId;

        var answer = await env.Engine!.AnswerAsync(callId, CancellationToken.None);
        Assert.False(answer.IsSuccess);
        Assert.Equal(CommandStatus.Rejected, answer.Status);
        Assert.Equal(CallState.Offering, env.Engine!.GetCallState(callId)!.State);

        var decline = await env.Engine!.HangupAsync(callId, CancellationToken.None);
        Assert.True(decline.IsSuccess, decline.Message);
        Assert.Contains(env.Pbx.State.Requests, r => r.Method == "POST" && r.Body == $$"""{"reject":"{{pbxId}}x@pbx"}""");
        Assert.DoesNotContain(env.Pbx.State.Requests, r => r.Body?.Contains("\"hangup\"") == true);
        await TestEnvironment.WaitUntil(() => env.Latest(callId)?.State == CallState.Disconnected, "disconnected");
    }

    [Fact]
    public async Task Reconnect_after_connection_loss_resynchronises_calls()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.StartEngineAsync();
        await env.WaitConnected();
        var first = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4311111111");
        env.Pbx.State.SetState(first, "connected");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Connected), "first connected");
        var firstCallId = env.Events.First(e => e.State == CallState.Connected).CallId;

        // Outage: socket dropped and the PBX is not reachable via WebSocket for a moment.
        env.Pbx.State.WebSocketEnabled = false;
        env.Pbx.State.DropWebSockets();
        await TestEnvironment.WaitUntil(() => env.Engine!.GetExtensionStatus().Connection != ConnectionStatus.Connected, "connection lost");
        env.Pbx.State.Hangup(first);
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4322222222");
        env.Pbx.State.WebSocketEnabled = true;

        await TestEnvironment.WaitUntil(() => env.Latest(firstCallId)?.State == CallState.Disconnected, "old call ended after resync", 15_000);
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.RemoteNumber == "+4322222222" && e.State == CallState.Offering), "new call seen after resync", 15_000);
    }

    [Fact]
    public async Task Expired_session_is_renewed_without_restart()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.StartEngineAsync();
        await env.WaitConnected();
        var loginsBefore = env.Pbx.State.Requests.Count(r => r.Body == "login-password");
        env.Pbx.State.ExpireAllSessions();
        await TestEnvironment.WaitUntil(() => env.Pbx.State.Requests.Count(r => r.Body == "login-password") > loginsBefore, "re-login", 15_000);
        await env.WaitConnected();
        var dial = await env.Engine!.DialAsync("+4312345678", null, CancellationToken.None);
        Assert.True(dial.IsSuccess, dial.Message);
    }

    [Fact]
    public async Task Pbx_restart_ends_calls_and_agent_reconnects()
    {
        await using var env = await TestEnvironment.CreateAsync();
        await env.StartEngineAsync();
        await env.WaitConnected();
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4311111111");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        env.Pbx.State.Restart();
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Disconnected), "call ended", 15_000);
        await env.WaitConnected();
    }

    [Fact]
    public async Task Falls_back_to_polling_when_websocket_is_unavailable()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.WebSocketEnabled = false);
        await env.StartEngineAsync();
        await env.WaitConnected(polling: true);
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4333333333");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering && e.RemoteNumber == "+4333333333"), "offering via polling");
    }

    [Fact]
    public async Task Admin_delegated_third_party_login()
    {
        var adminPassword = MockPbxState.RandomSecret();
        await using var env = await TestEnvironment.CreateAsync(
            c => { c.Pbx.Auth = AuthMethod.AdminDelegatedSession; c.Pbx.Username = "admin"; },
            s => s.SetAdmin("admin", adminPassword));
        env.Credentials.Save(env.Config.CredentialKey, adminPassword);
        await env.StartEngineAsync();
        await env.WaitConnected();
        Assert.Contains(env.Pbx.State.Requests, r => r.Method == "POST" && r.Body == "3rd");
        Assert.Contains(env.Pbx.State.Requests, r => r.Method == "POST" && r.Body == "session");
    }

    [Fact]
    public async Task Legacy_md5_login_with_session_in_body_is_used_when_challenge_login_is_unavailable()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => { s.SessionInBodyOnly = true; s.ChallengeLoginEnabled = false; });
        await env.StartEngineAsync();
        await env.WaitConnected();
    }

    [Fact]
    public async Task Legacy_login_rejection_with_empty_session_string_is_an_authentication_failure()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.ChallengeLoginEnabled = false);
        env.Credentials.Save(env.Config.CredentialKey, "wrong-" + MockPbxState.RandomSecret());
        await env.StartEngineAsync();
        await TestEnvironment.WaitUntil(() => env.Engine!.GetExtensionStatus().Connection == ConnectionStatus.AuthenticationFailed, "auth failed");
        Assert.Contains("rejected", env.Engine!.GetExtensionStatus().LastError);
    }

    // Real PBX behaviour (verified): 70.x sends algorithm "1x" (plain password); the version installed on
    // the test PBX on 2026-11-20 sends no algorithm and expects the md5 of the password.
    [Theory]
    [InlineData("1x")]
    [InlineData("2x")]
    [InlineData(null)]
    public async Task Challenge_login_supports_all_known_password_algorithms(string? algorithm)
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.LoginAlgorithm = algorithm);
        await env.StartEngineAsync();
        await env.WaitConnected();
    }

    [Fact]
    public async Task Challenge_login_works_with_bare_extension_as_username()
    {
        await using var env = await TestEnvironment.CreateAsync(c => c.Pbx.Username = TestEnvironment.Extension);
        env.Credentials.Save(env.Config.CredentialKey, env.Account.Password);
        await env.StartEngineAsync();
        await env.WaitConnected();
    }

    [Fact]
    public async Task Wrong_password_reports_authentication_failure()
    {
        await using var env = await TestEnvironment.CreateAsync();
        env.Credentials.Save(env.Config.CredentialKey, "wrong-" + MockPbxState.RandomSecret());
        await env.StartEngineAsync();
        await TestEnvironment.WaitUntil(() => env.Engine!.GetExtensionStatus().Connection == ConnectionStatus.AuthenticationFailed, "auth failed");
        var dial = await env.Engine!.DialAsync("+4312345678", null, CancellationToken.None);
        Assert.Equal(CommandStatus.NotConnected, dial.Status);
    }

    [Fact]
    public async Task Missing_password_reports_authentication_failure()
    {
        await using var env = await TestEnvironment.CreateAsync();
        env.Credentials.Delete(env.Config.CredentialKey);
        await env.StartEngineAsync();
        await TestEnvironment.WaitUntil(() => env.Engine!.GetExtensionStatus().Connection == ConnectionStatus.AuthenticationFailed, "auth failed");
        Assert.Contains("credentials set", env.Engine!.GetExtensionStatus().LastError);
    }

    [Fact]
    public async Task Dial_rejected_by_pbx_marks_call_failed()
    {
        await using var env = await TestEnvironment.CreateAsync(state: s => s.FailNextDialStatus = 500);
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();
        var dial = await engine.DialAsync("+4312345678", null, CancellationToken.None);
        Assert.Equal(CommandStatus.Failed, dial.Status);
        var call = engine.GetCallState(dial.CallId!)!;
        Assert.Equal(CallState.Disconnected, call.State);
        Assert.Equal(DisconnectReason.Failed, call.Reason);
    }

    [Fact]
    public async Task Unsupported_operations_return_not_supported()
    {
        await using var env = await TestEnvironment.CreateAsync();
        var engine = await env.StartEngineAsync();
        await env.WaitConnected();
        var id = env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4311111111");
        await TestEnvironment.WaitUntil(() => env.Events.Any(e => e.State == CallState.Offering), "offering");
        var callId = env.Events.First().CallId;
        Assert.Equal(CommandStatus.NotSupported, (await engine.HoldAsync(callId, CancellationToken.None)).Status);
        Assert.Equal(CommandStatus.NotSupported, (await engine.TransferAsync(callId, "102", CancellationToken.None)).Status);
        Assert.Equal(CommandStatus.InvalidArgument, (await engine.TransferAsync(callId, "abc", CancellationToken.None)).Status);
        env.Pbx.State.Hangup(id);
    }
}
