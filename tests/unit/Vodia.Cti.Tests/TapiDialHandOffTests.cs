using System.Collections.Concurrent;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Agent;
using Vodia.Cti.Agent.Ipc;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;
using Vodia.Cti.MockPbx;

namespace Vodia.Cti.Tests;

/// <summary>
/// SIMULATION (agent + named pipes + mock PBX, no TSP and no real tray): TAPI dials (TSP pipe) are handed to the
/// tray app that registered "browser"/"app" for the line (control pipe) instead of click-to-dial on the desk phone.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public class TapiDialHandOffTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private sealed class Agent : IAsyncDisposable
    {
        public required TestEnvironment Env { get; init; }
        public required AgentRuntime Runtime { get; init; }
        public required string TspPipe { get; init; }
        public required string ControlPipe { get; init; }

        public static async Task<Agent> StartAsync(Action<Vodia.Cti.Core.Configuration.CtiConfiguration>? configure = null,
            Action<MockPbxState>? state = null, DialHandlerRegistry? registry = null, LineAccess access = LineAccess.All, string? adminPassword = null)
        {
            var env = await TestEnvironment.CreateAsync(configure, state);
            if (adminPassword is not null) env.Credentials.Save(env.Config.CredentialKey, adminPassword);
            var me = WindowsIdentity.GetCurrent().User!;
            var tsp = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
            var control = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
            var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
                [new WindowsPipeListener(tsp, [me]), new WindowsPipeListener(control, [me])], CancellationToken.None, access,
                [ServerRole.RoutesDialsToHandlers, ServerRole.AcceptsDialHandlers], registry);
            await TestEnvironment.WaitUntil(() => runtime.Lines.All(l => l.Engine.GetExtensionStatus().Connection == ConnectionStatus.Connected), "connected");
            return new Agent { Env = env, Runtime = runtime, TspPipe = tsp, ControlPipe = control };
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await Env.DisposeAsync();
        }
    }

    private static async Task<(VctiClient Client, ConcurrentQueue<string[]> Events)> ConnectAsync(string pipe, string name)
    {
        var client = await VctiClient.ConnectAsync(pipe, name, Timeout);
        var events = new ConcurrentQueue<string[]>();
        client.EventReceived += events.Enqueue;
        return (client, events);
    }

    [Fact]
    public async Task Tapi_dial_goes_to_the_registered_tray_and_is_matched_with_the_pbx_call()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var agent = await Agent.StartAsync();
        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using var _t = tray;
        var (tsp, tspEvents) = await ConnectAsync(agent.TspPipe, "tapi-tsp");
        await using var _s = tsp;
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).IsSuccess);

        var dial = await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+43 1 2345678", "k1"], Timeout);
        Assert.True(dial.IsSuccess, string.Join(" ", dial.Values));
        var callId = dial.Values[0];

        await TestEnvironment.WaitUntil(() => trayEvents.Any(e => e[0] == "DIALREQ"), "dial request at the tray");
        var req = trayEvents.First(e => e[0] == "DIALREQ");
        Assert.Equal(["DIALREQ", "0"], req[..2]);
        Assert.Equal("+4312345678", req[3]);
        Assert.Equal(callId, req[4]);
        Assert.Equal("0", req[5]); // single workstation: no confirmation
        Assert.Equal(0, agent.Env.DialRequests); // no click-to-dial on the desk phone

        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialAck, [req[2], "OK", ""], Timeout)).IsSuccess);
        // The web phone places the call; the PBX reports it and the TAPI call follows it.
        var pbxId = agent.Env.Pbx.State.Dial(TestEnvironment.Domain, TestEnvironment.Extension, "+4312345678");
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == callId && e[4] == "RINGBACK"), "TAPI call follows the PBX call");
        agent.Env.Pbx.State.SetState(pbxId, "connected");
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == callId && e[4] == "CONNECTED"), "connected");

        // Hang-up from the TAPI program ends the web phone call at the PBX.
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Hangup, [callId], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == callId && e[4] == "DISCONNECTED"), "disconnected");
        Assert.Equal(0, agent.Env.DialRequests);
    }

    /// <summary>The TSP passes the address with its separators ("+43 (0) 1 …"); the agent normalises it for both paths.</summary>
    [Fact]
    public async Task Tapi_numbers_in_any_spelling_are_normalized_for_desk_phone_and_hand_off()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var agent = await Agent.StartAsync();
        var (tsp, tspEvents) = await ConnectAsync(agent.TspPipe, "tapi-tsp");
        await using var _s = tsp;

        // Desk phone (no tray): click-to-dial gets the normalised number.
        var desk = await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "0043 (0) 1 234 56-78"], Timeout);
        Assert.True(desk.IsSuccess, string.Join(" ", desk.Values));
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == desk.Values[0]), "call event");
        Assert.Equal("+4312345678", tspEvents.First(e => e[0] == "CALL" && e[2] == desk.Values[0])[6]);
        Assert.Contains(agent.Env.Pbx.State.Requests, r => r.Body is not null && r.Body.Contains("remote-dial") && r.Body.Contains("4312345678") && !r.Body.Contains("43012345678"));

        // Web phone / app (tray registered): the tray gets the same normalised number.
        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using var _t = tray;
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).IsSuccess);
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+49 (0)30 1234567"], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => trayEvents.Any(e => e[0] == "DIALREQ"), "dial request");
        Assert.Equal("+49301234567", trayEvents.First(e => e[0] == "DIALREQ")[3]);
    }

    [Fact]
    public async Task Without_a_tray_or_with_desk_the_desk_phone_dials_as_before()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var agent = await Agent.StartAsync();
        var (tsp, _) = await ConnectAsync(agent.TspPipe, "tapi-tsp");
        await using var _s = tsp;
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345671"], Timeout)).IsSuccess);
        Assert.Equal(1, agent.Env.DialRequests);

        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using (tray)
        {
            Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "app"], Timeout)).IsSuccess);
            Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "desk"], Timeout)).IsSuccess);
            Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345672"], Timeout)).IsSuccess);
            Assert.Equal(2, agent.Env.DialRequests);
            Assert.DoesNotContain(trayEvents, e => e[0] == "DIALREQ");

            Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).IsSuccess);
        }
        // Tray closed: the agent notices it (session ends) and the desk phone dials again.
        await Task.Delay(500);
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345673"], Timeout)).IsSuccess);
        Assert.Equal(3, agent.Env.DialRequests);
    }

    [Fact]
    public async Task Tray_answers_desk_failed_or_nothing()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var agent = await Agent.StartAsync(registry: new DialHandlerRegistry(false) { AckTimeout = TimeSpan.FromSeconds(1) });
        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using var _t = tray;
        var (tsp, tspEvents) = await ConnectAsync(agent.TspPipe, "tapi-tsp");
        await using var _s = tsp;
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "app"], Timeout)).IsSuccess);

        async Task<(string CallId, string Token)> DialAsync(string number)
        {
            var before = trayEvents.Count(e => e[0] == "DIALREQ");
            var r = await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", number], Timeout);
            Assert.True(r.IsSuccess, string.Join(" ", r.Values));
            await TestEnvironment.WaitUntil(() => trayEvents.Count(e => e[0] == "DIALREQ") > before, "dial request");
            return (r.Values[0], trayEvents.Last(e => e[0] == "DIALREQ")[2]);
        }

        // DESK: the user switched back meanwhile → click-to-dial after all.
        var (_, deskToken) = await DialAsync("+4312345681");
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialAck, [deskToken, "DESK", ""], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => agent.Env.DialRequests == 1, "click-to-dial after DESK");

        // FAILED: the TAPI call ends.
        var (failedCall, failedToken) = await DialAsync("+4312345682");
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialAck, [failedToken, "FAILED", "app\nnot installed"], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == failedCall && e[4] == "DISCONNECTED" && e[5] == "FAILED"), "failed call ends");

        // No answer: ends after the timeout; a late answer is refused.
        var (silentCall, silentToken) = await DialAsync("+4312345683");
        await TestEnvironment.WaitUntil(() => tspEvents.Any(e => e[0] == "CALL" && e[2] == silentCall && e[4] == "DISCONNECTED"), "unanswered request ends");
        Assert.Equal(CommandStatus.NotFound, (await tray.RequestAsync(VctiProtocol.Commands.DialAck, [silentToken, "OK", ""], Timeout)).Status);
        Assert.Equal(1, agent.Env.DialRequests);
        Assert.Equal(0, agent.Runtime.DialHandlers.PendingCount);
    }

    [Fact]
    public async Task Only_the_control_pipe_registers_and_only_the_addressed_tray_may_answer()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var agent = await Agent.StartAsync();
        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using var _t = tray;
        var (other, _) = await ConnectAsync(agent.ControlPipe, "cli");
        await using var _o = other;
        var (tsp, _) = await ConnectAsync(agent.TspPipe, "tapi-tsp");
        await using var _s = tsp;

        // TapiSrv's pipe cannot take over dial requests; bad values are refused.
        Assert.Equal(CommandStatus.NotSupported, (await tsp.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).Status);
        Assert.Equal(CommandStatus.NotSupported, (await tsp.RequestAsync(VctiProtocol.Commands.DialAck, ["x", "OK"], Timeout)).Status);
        Assert.Equal(CommandStatus.InvalidArgument, (await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "fax"], Timeout)).Status);
        Assert.Equal(CommandStatus.NotFound, (await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["7", "browser"], Timeout)).Status);
        Assert.Equal(CommandStatus.InvalidArgument, (await tray.RequestAsync(VctiProtocol.Commands.DialAck, ["x", "MAYBE"], Timeout)).Status);

        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).IsSuccess);
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345690"], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => trayEvents.Any(e => e[0] == "DIALREQ"), "dial request");
        var token = trayEvents.First(e => e[0] == "DIALREQ")[2];
        // Another client knows the token: it still cannot answer (or redirect) the request.
        Assert.Equal(CommandStatus.NotFound, (await other.RequestAsync(VctiProtocol.Commands.DialAck, [token, "DESK", ""], Timeout)).Status);
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialAck, [token, "OK", ""], Timeout)).IsSuccess);
        // Dials of the tray / CLI themselves (control pipe) are never redirected.
        Assert.True((await other.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345691"], Timeout)).IsSuccess);
        Assert.Equal(1, agent.Env.DialRequests);
    }

    /// <summary>Terminal server: a user registers only for the own line, and the tray is asked to confirm.</summary>
    [Fact]
    public async Task Terminal_server_tray_registers_only_its_own_line_and_confirms()
    {
        if (!OperatingSystem.IsWindows()) return;
        var adminPassword = MockPbxState.RandomSecret();
        var me = WindowsIdentity.GetCurrent().User!;
        await using var agent = await Agent.StartAsync(c =>
        {
            c.Pbx.Auth = Vodia.Cti.Core.Configuration.AuthMethod.AdminDelegatedSession;
            c.Pbx.Username = "admin";
            c.Lines =
            [
                new() { Extension = "101", UserSids = [me.Value] },
                new() { Extension = "102", UserSids = ["S-1-5-21-1111111111-2222222222-3333333333-4444"] },
            ];
        }, s => { s.SetAdmin("admin", adminPassword); s.AddAccount(TestEnvironment.Domain, "102"); },
            access: LineAccess.PerUser, adminPassword: adminPassword);
        var (tray, trayEvents) = await ConnectAsync(agent.ControlPipe, "tray");
        await using var _t = tray;
        // As in production: the TSP pipe sees all lines (Windows cannot filter TAPI lines per user).
        var allLinesPipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var tspServer = new VctiServer(new WindowsPipeListener(allLinesPipe, [me]), agent.Runtime.Lines, LineAccess.All,
            NullLogger.Instance, agent.Runtime.DialHandlers, ServerRole.RoutesDialsToHandlers);
        tspServer.Start();
        var (tsp, _) = await ConnectAsync(allLinesPipe, "tapi-tsp");
        await using var _s = tsp;

        Assert.Equal(CommandStatus.NotFound, (await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["1", "browser"], Timeout)).Status);
        Assert.True((await tray.RequestAsync(VctiProtocol.Commands.DialVia, ["0", "browser"], Timeout)).IsSuccess);

        // A TAPI dial on the colleague's line does not reach this user's tray.
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["1", "+4312345601"], Timeout)).IsSuccess);
        Assert.True((await tsp.RequestAsync(VctiProtocol.Commands.Dial, ["0", "+4312345602"], Timeout)).IsSuccess);
        await TestEnvironment.WaitUntil(() => trayEvents.Any(e => e[0] == "DIALREQ"), "dial request");
        var req = Assert.Single(trayEvents, e => e[0] == "DIALREQ");
        Assert.Equal("0", req[1]);
        Assert.Equal("1", req[5]); // confirmation required on a terminal server
        Assert.Equal(1, agent.Env.DialRequests); // the colleague's line: desk phone as before
    }
}
