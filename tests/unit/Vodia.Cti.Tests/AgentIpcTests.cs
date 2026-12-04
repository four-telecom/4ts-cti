using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Agent;
using Vodia.Cti.Agent.Ipc;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;
using Vodia.Cti.MockPbx;

namespace Vodia.Cti.Tests;

/// <summary>
/// SIMULATION: agent runtime + real Windows named pipe (VCTI/1) + mock PBX. This is the same path
/// the TSP uses, minus the TSP itself (the native DLL is tested separately on a Windows build host).
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class AgentIpcTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Tsp_style_client_dials_receives_events_and_hangs_up()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var env = await TestEnvironment.CreateAsync();
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        var me = WindowsIdentity.GetCurrent().User!;
        await using var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(pipe, [me])], CancellationToken.None);

        await using var client = await VctiClient.ConnectAsync(pipe, "unit-test", Timeout);
        var events = new ConcurrentQueue<string[]>();
        client.EventReceived += events.Enqueue;

        Assert.True((await client.RequestAsync(VctiProtocol.Commands.Sync, [], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => events.Any(e => e[0] == "LINE" && e[2] == "CONNECTED"), "line connected");

        var lines = await client.RequestAsync(VctiProtocol.Commands.Lines, [], Timeout);
        Assert.Equal(["1", "0", "101", "Vodia Extension 101", "CONNECTED"], lines.Values);

        var dial = await client.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+43 1 2345678", "req-1"], Timeout);
        Assert.True(dial.IsSuccess, string.Join(" ", dial.Values));
        var callId = dial.Values[0];
        await TestEnvironment.WaitUntil(() => events.Any(e => e[0] == "CALL" && e[2] == callId && e[4] == "RINGBACK"), "ringback event");

        // Same idempotency key → same call, no second PBX request.
        var again = await client.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345678", "req-1"], Timeout);
        Assert.Equal(callId, again.Values[0]);
        Assert.Equal(1, env.DialRequests);

        var answer = await client.RequestAsync(VctiProtocol.Commands.Answer, [callId], Timeout);
        Assert.Equal(CommandStatus.InvalidArgument, answer.Status); // outgoing call: nothing to answer

        var hangup = await client.RequestAsync(VctiProtocol.Commands.Hangup, [callId], Timeout);
        Assert.True(hangup.IsSuccess);
        await TestEnvironment.WaitUntil(() => events.Any(e => e[0] == "CALL" && e[2] == callId && e[4] == "DISCONNECTED"), "disconnected event");

        // Incoming call with caller id reaches the client.
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, TestEnvironment.Extension, "+4319999999", "Test Caller");
        await TestEnvironment.WaitUntil(() => events.Any(e => e[0] == "CALL" && e[3] == "IN" && e[4] == "OFFERING" && e[6] == "+4319999999" && e[7] == "Test Caller"), "incoming event");
    }

    [Fact]
    public async Task Requests_before_hello_and_bad_input_are_rejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var env = await TestEnvironment.CreateAsync();
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(pipe, [WindowsIdentity.GetCurrent().User!])], CancellationToken.None);

        await using var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await raw.ConnectAsync(5000);
        using var reader = new StreamReader(raw, Encoding.UTF8, false, 1024, leaveOpen: true);
        await raw.WriteAsync(Encoding.UTF8.GetBytes("REQ\t1\tDIAL\t0\t123\n"));
        var line = await reader.ReadLineAsync().WaitAsync(Timeout);
        Assert.StartsWith("RES\t1\tBADREQUEST", line);

        await using var client = await VctiClient.ConnectAsync(pipe, "unit-test", Timeout);
        var invalid = await client.RequestAsync(VctiProtocol.Commands.Dial, ["0", "rm -rf /"], Timeout);
        Assert.True(invalid.Status is CommandStatus.InvalidArgument or CommandStatus.NotConnected);
        var unknownLine = await client.RequestAsync(VctiProtocol.Commands.Dial, ["7", "123"], Timeout);
        Assert.Equal(CommandStatus.NotFound, unknownLine.Status);
    }

    /// <summary>
    /// Terminal-server mode: two extensions, the test user is mapped only to 101. Through the
    /// per-user control pipe only 101 is visible/usable; the TSP-style endpoint sees both lines.
    /// </summary>
    [Fact]
    public async Task Terminal_server_mode_enforces_line_per_windows_user()
    {
        if (!OperatingSystem.IsWindows()) return;
        var adminPassword = MockPbxState.RandomSecret();
        var me = WindowsIdentity.GetCurrent().User!;
        await using var env = await TestEnvironment.CreateAsync(c =>
        {
            c.Pbx.Auth = Vodia.Cti.Core.Configuration.AuthMethod.AdminDelegatedSession;
            c.Pbx.Username = "admin";
            c.Lines =
            [
                new() { Extension = "101", UserSids = [me.Value] },
                new() { Extension = "102", LineName = "Kollege", UserSids = ["S-1-5-21-1111111111-2222222222-3333333333-4444"] },
            ];
        }, s => { s.SetAdmin("admin", adminPassword); s.AddAccount(TestEnvironment.Domain, "102"); });
        env.Credentials.Save(env.Config.CredentialKey, adminPassword);

        var userPipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        var tspPipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var userRuntime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(userPipe, [me])], CancellationToken.None, LineAccess.PerUser);
        await TestEnvironment.WaitUntil(() => userRuntime.Lines.All(l => l.Engine.GetExtensionStatus().Connection == ConnectionStatus.Connected), "both lines connected");

        await using var user = await VctiClient.ConnectAsync(userPipe, "tray", Timeout);
        var lines = await user.RequestAsync(VctiProtocol.Commands.Lines, [], Timeout);
        Assert.Equal(["1", "0", "101", "Vodia Extension 101", "CONNECTED"], lines.Values);

        var foreign = await user.RequestAsync(VctiProtocol.Commands.Dial, ["1", "+4312345678"], Timeout);
        Assert.Equal(CommandStatus.NotFound, foreign.Status);

        var own = await user.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345678"], Timeout);
        Assert.True(own.IsSuccess, string.Join(" ", own.Values));
        Assert.StartsWith("0.", own.Values[0]);
        Assert.Equal(CommandStatus.NotFound, (await user.RequestAsync(VctiProtocol.Commands.Hangup, ["1." + own.Values[0][2..]], Timeout)).Status);
        Assert.True((await user.RequestAsync(VctiProtocol.Commands.Hangup, [own.Values[0]], Timeout)).IsSuccess);

        // Calls of the colleague's extension are not delivered to this user.
        var events = new System.Collections.Concurrent.ConcurrentQueue<string[]>();
        user.EventReceived += events.Enqueue;
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, "102", "+4319999999");
        env.Pbx.State.AddIncoming(TestEnvironment.Domain, "101", "+4318888888");
        await TestEnvironment.WaitUntil(() => events.Any(e => e[0] == "CALL" && e[6] == "+4318888888"), "own incoming call");
        await Task.Delay(500);
        Assert.DoesNotContain(events, e => e[0] == "CALL" && e[1] == "1");

        // The TSP endpoint (all lines) sees both extensions.
        await using var tspRuntime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(tspPipe, [me])], CancellationToken.None, LineAccess.All);
        await using var tsp = await VctiClient.ConnectAsync(tspPipe, "tapi-tsp", Timeout);
        var all = await tsp.RequestAsync(VctiProtocol.Commands.Lines, [], Timeout);
        Assert.Equal("2", all.Values[0]);
        Assert.Contains("Kollege", all.Values);

        // Answering: the user may answer the own ringing call (tray, per-user pipe) ...
        var ownStatus = await user.RequestAsync(VctiProtocol.Commands.Status, ["0"], Timeout);
        Assert.NotEqual(0, int.Parse(ownStatus.Values[1]) & (int)PbxCapabilities.Answer);
        // ... but the shared TSP endpoint neither offers nor accepts it: it would make a colleague's phone go off-hook.
        var tspStatus = await tsp.RequestAsync(VctiProtocol.Commands.Status, ["1"], Timeout);
        Assert.Equal(0, int.Parse(tspStatus.Values[1]) & (int)PbxCapabilities.Answer);
        var tspEvents = new System.Collections.Concurrent.ConcurrentQueue<string[]>();
        tsp.EventReceived += tspEvents.Enqueue;
        await TestEnvironment.WaitUntil(() => tspRuntime.Lines.All(l => l.Engine.GetCalls().Count > 0), "tsp sees the ringing calls");
        await tsp.RequestAsync(VctiProtocol.Commands.Sync, [], Timeout);
        var colleagueCall = tspEvents.First(e => e[0] == "CALL" && e[1] == "1" && e[4] == "OFFERING")[2];
        Assert.Equal(CommandStatus.NotSupported, (await tsp.RequestAsync(VctiProtocol.Commands.Answer, [colleagueCall], Timeout)).Status);
        var ownCall = events.First(e => e[0] == "CALL" && e[6] == "+4318888888")[2];
        Assert.True((await user.RequestAsync(VctiProtocol.Commands.Answer, [ownCall], Timeout)).IsSuccess);
    }

    /// <summary>"Gespräche führen" of the Vodia apps (user setting appremotedial) via APPPREF.</summary>
    [Fact]
    public async Task App_call_handling_preference_is_read_and_written_via_the_pbx_user_settings()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var env = await TestEnvironment.CreateAsync();
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(pipe, [WindowsIdentity.GetCurrent().User!])], CancellationToken.None);
        await TestEnvironment.WaitUntil(() => runtime.Engine.GetExtensionStatus().Connection == ConnectionStatus.Connected, "connected");
        await using var client = await VctiClient.ConnectAsync(pipe, "tray", Timeout);

        var initial = await client.RequestAsync(VctiProtocol.Commands.AppPref, ["0"], Timeout);
        Assert.Equal(["default"], initial.Values);

        var app = await client.RequestAsync(VctiProtocol.Commands.AppPref, ["0", "app"], Timeout);
        Assert.Equal(["app"], app.Values);
        Assert.Contains(("appremotedial", "false"), env.Pbx.State.UserSettings(TestEnvironment.Domain, TestEnvironment.Extension));

        var desk = await client.RequestAsync(VctiProtocol.Commands.AppPref, ["0", "desk"], Timeout);
        Assert.Equal(["desk"], desk.Values);
        Assert.Contains(("appremotedial", "true"), env.Pbx.State.UserSettings(TestEnvironment.Domain, TestEnvironment.Extension));

        Assert.Equal(CommandStatus.InvalidArgument, (await client.RequestAsync(VctiProtocol.Commands.AppPref, ["0", "fax"], Timeout)).Status);
        Assert.Equal(CommandStatus.NotFound, (await client.RequestAsync(VctiProtocol.Commands.AppPref, ["7", "app"], Timeout)).Status);
    }

    [Fact]
    public async Task Second_agent_cannot_take_over_the_pipe_name()
    {
        if (!OperatingSystem.IsWindows()) return;
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        var me = WindowsIdentity.GetCurrent().User!;
        var first = new WindowsPipeListener(pipe, [me]);
        using var cts = new CancellationTokenSource();
        var pending = first.AcceptAsync(cts.Token);
        await Task.Delay(200);
        var second = new WindowsPipeListener(pipe, [me]);
        await Assert.ThrowsAnyAsync<Exception>(() => second.AcceptAsync(CancellationToken.None).WaitAsync(Timeout));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}
