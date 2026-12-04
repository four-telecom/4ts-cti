using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Vodia.Cti.Core;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Providers;
using Vodia.Cti.Core.Security;

namespace Vodia.Cti.Agent.Ipc;

/// <summary>One line served by the agent: its engine and the Windows users allowed to use it.</summary>
public sealed record AgentLine(string LineId, CtiEngine Engine, string Extension, string LineName, IReadOnlySet<string> UserSids);

public enum LineAccess
{
    /// <summary>Every connected client sees all lines (TSP pipe; single-line mode where the pipe ACL decides).</summary>
    All,
    /// <summary>Terminal-server mode: a client sees only lines mapped to its Windows user (SID).</summary>
    PerUser,
}

/// <summary>
/// Serves the VCTI/1 protocol on one listener for one or more lines. Clients receive LINE and CALL
/// events of their visible lines after HELLO. Call ids are qualified with the line ("2.c000005").
/// </summary>
public sealed class VctiServer : IAsyncDisposable
{
    private const int MaxClients = 64;
    /// <summary>One Windows user may hold at most this many sessions, so nobody can exhaust MaxClients for others.</summary>
    private const int MaxClientsPerUser = 16;
    /// <summary>Concurrently executing commands per session; further requests wait (backpressure on the reader).</summary>
    private const int MaxInFlightPerSession = 8;
    private const int MaxDialsPerMinute = 10;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    /// <summary>A client that does not read its replies is disconnected after this time.</summary>
    internal static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    private readonly IIpcListener _listener;
    private readonly IReadOnlyList<AgentLine> _lines;
    private readonly LineAccess _access;
    private readonly ILogger _log;
    private readonly DialHandlerRegistry? _handlers;
    private readonly ServerRole _role;
    private readonly ConcurrentDictionary<Session, byte> _sessions = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<(CtiEngine Engine, Action<CallSnapshot> Call, Action<ConnectionStatus> Status)> _subscriptions = [];
    private Task? _acceptLoop;

    /// <summary>
    /// Terminal server: the TSP endpoint serves every user's line to every user's TAPI program. Dial and drop already
    /// work across users there, but "answer" would make another user's desk phone go off-hook (often hands-free)
    /// without anyone touching it – so it is only offered where the client sees nothing but its own line(s): the
    /// per-user control pipe (tray) or a single-line workstation.
    /// </summary>
    private bool AnswerAllowed => _access != LineAccess.All || _lines.Count <= 1;

    private PbxCapabilities Caps(PbxCapabilities caps) => AnswerAllowed ? caps : caps & ~PbxCapabilities.Answer;

    public VctiServer(IIpcListener listener, IReadOnlyList<AgentLine> lines, LineAccess access, ILogger log,
        DialHandlerRegistry? handlers = null, ServerRole role = ServerRole.None)
    {
        _listener = listener;
        _lines = lines;
        _access = access;
        _log = log;
        _handlers = handlers;
        _role = handlers is null ? ServerRole.None : role;
        foreach (var line in lines)
        {
            Action<CallSnapshot> onCall = c => Broadcast(line.LineId, VctiProtocol.CallEvent(line.LineId, Qualify(line, c)));
            Action<ConnectionStatus> onStatus = s => Broadcast(line.LineId, VctiProtocol.LineEvent(line.LineId, s, Caps(line.Engine.Capabilities)));
            line.Engine.CallChanged += onCall;
            line.Engine.StatusChanged += onStatus;
            _subscriptions.Add((line.Engine, onCall, onStatus));
        }
    }

    public void Start() => _acceptLoop = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        _log.LogInformation("IPC endpoint listening on {Endpoint} ({Lines} line(s), access {Access})", _listener.Description, _lines.Count, _access);
        while (!_cts.IsCancellationRequested)
        {
            Stream stream;
            try
            {
                stream = await _listener.AcceptAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogError(ex, "IPC endpoint {Endpoint} failed (another process may own the name)", _listener.Description);
                await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token).ConfigureAwait(false);
                continue;
            }

            var sid = _listener.GetClientSid(stream);
            if (_sessions.Count >= MaxClients || (sid is not null && _sessions.Keys.Count(s => s.Sid == sid) >= MaxClientsPerUser))
            {
                _log.LogWarning("IPC client {Sid} rejected: too many clients", sid ?? "(unknown)");
                await stream.DisposeAsync().ConfigureAwait(false);
                continue;
            }
            var visible = VisibleLines(sid);
            var session = new Session(stream, visible, sid);
            _sessions[session] = 0;
            _ = Task.Run(() => RunSessionAsync(session));
        }
    }

    private HashSet<string> VisibleLines(string? sid)
    {
        if (_access == LineAccess.All) return _lines.Select(l => l.LineId).ToHashSet();
        var visible = sid is null ? [] : _lines.Where(l => l.UserSids.Contains(sid)).Select(l => l.LineId).ToHashSet();
        _log.LogDebug("IPC client {Sid} may use line(s) {Lines}", sid ?? "(unknown)", string.Join(",", visible));
        return visible;
    }

    private async Task RunSessionAsync(Session session)
    {
        try
        {
            var reader = new BoundedLineReader(session.Stream, VctiProtocol.MaxLineBytes);
            while (!_cts.IsCancellationRequested)
            {
                string? line;
                // Until HELLO, a client must speak within HelloTimeout (idle connections must not hold a slot).
                using (var readCt = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    if (!session.Hello) readCt.CancelAfter(HelloTimeout);
                    try
                    {
                        line = await reader.ReadLineAsync(readCt.Token).ConfigureAwait(false);
                    }
                    catch (InvalidDataException)
                    {
                        _log.LogWarning("IPC client {Client} sent an oversized line; disconnecting", session.Name);
                        break;
                    }
                    catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                    {
                        _log.LogDebug("IPC client {Sid} sent no HELLO in time; disconnecting", session.Sid ?? "(unknown)");
                        break;
                    }
                }
                if (line is null) break;
                var f = VctiProtocol.Decode(line);
                if (f.Length < 3 || f[0] != "REQ")
                {
                    await session.SendAsync(VctiProtocol.Encode("RES", f.Length > 1 ? f[1] : "0", "BADREQUEST", "expected REQ <id> <COMMAND>"), _cts.Token).ConfigureAwait(false);
                    continue;
                }
                var id = f[1];
                var command = f[2];
                var args = f[3..];
                if (!session.Hello && command != VctiProtocol.Commands.Hello)
                {
                    await session.SendAsync(VctiProtocol.Encode("RES", id, "BADREQUEST", "HELLO required"), _cts.Token).ConfigureAwait(false);
                    break;
                }
                if (command is VctiProtocol.Commands.Hello or VctiProtocol.Commands.Sync)
                    await HandleAsync(session, id, command, args).ConfigureAwait(false);
                else
                {
                    // e.g. HANGUP must not wait for a slow DIAL – but at most MaxInFlightPerSession at a time.
                    await session.InFlight.WaitAsync(_cts.Token).ConfigureAwait(false);
                    _ = HandleGuardedAsync(session, id, command, args);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or TimeoutException)
        {
            // client went away (or stopped reading its replies)
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "IPC session {Client} failed", session.Name);
        }
        finally
        {
            _sessions.TryRemove(session, out _);
            _handlers?.RemoveSession(session);
            await session.DisposeAsync().ConfigureAwait(false);
            if (session.Hello) _log.LogInformation("IPC client {Client} disconnected", session.Name);
        }
    }

    private async Task HandleGuardedAsync(Session session, string id, string command, string[] args)
    {
        try
        {
            await HandleAsync(session, id, command, args).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogDebug("IPC client {Client} does not read its replies; disconnected", session.Name);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log.LogDebug("IPC client {Client} went away before the reply to {Command}", session.Name, command);
        }
        catch (OperationCanceledException)
        {
            await TrySendAsync(session, VctiProtocol.Encode("RES", id, "TIMEOUT", "command timed out")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "IPC command {Command} from {Client} failed", command, session.Name);
            await TrySendAsync(session, VctiProtocol.Encode("RES", id, "FAILED", "internal error")).ConfigureAwait(false);
        }
        finally
        {
            try { session.InFlight.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task TrySendAsync(Session session, string line)
    {
        try
        {
            await session.SendAsync(line, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or TimeoutException)
        {
            _log.LogDebug("Could not deliver reply to {Client}", session.Name);
        }
    }

    private async Task HandleAsync(Session session, string id, string command, string[] args)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(CommandTimeout);
        var ct = timeout.Token;
        string Reply(CommandResult r, params string[] values)
        {
            var fields = new List<string?> { "RES", id, VctiProtocol.StatusCode(r.Status) };
            fields.AddRange(r.IsSuccess ? values : [r.Message ?? ""]);
            return VctiProtocol.Encode(fields);
        }
        var visible = _lines.Where(l => session.Visible.Contains(l.LineId)).ToList();
        CommandResult noLine = CommandResult.Fail(CommandStatus.NotFound, "no line assigned to this Windows user");

        string response;
        switch (command)
        {
            case VctiProtocol.Commands.Hello:
                if (args.Length < 1 || args[0] != VctiProtocol.Version.ToString(CultureInfo.InvariantCulture))
                {
                    response = VctiProtocol.Encode("RES", id, "BADREQUEST", $"protocol version {VctiProtocol.Version} required");
                    break;
                }
                session.Name = args.Length > 1 ? Sanitize(args[1]) : "client";
                session.Hello = true;
                _log.LogInformation("IPC client {Client} connected via {Endpoint} (lines: {Lines})", session.Name, _listener.Description,
                    visible.Count == 0 ? "none" : string.Join(",", visible.Select(l => l.Extension)));
                var caps = _lines.Count > 0 ? (int)Caps(_lines[0].Engine.Capabilities) : 0;
                response = Reply(CommandResult.Ok(), VctiProtocol.Version.ToString(CultureInfo.InvariantCulture),
                    caps.ToString(CultureInfo.InvariantCulture), typeof(VctiServer).Assembly.GetName().Version?.ToString() ?? "0");
                break;

            case VctiProtocol.Commands.Sync:
                // Events first, then the reply: the reply marks the end of the snapshot, so a client
                // can drop calls it knows but that were not part of it (e.g. after an agent restart).
                foreach (var l in visible)
                {
                    await session.SendAsync(VctiProtocol.LineEvent(l.LineId, l.Engine.GetExtensionStatus().Connection, Caps(l.Engine.Capabilities)), ct).ConfigureAwait(false);
                    foreach (var c in l.Engine.GetCalls())
                        await session.SendAsync(VctiProtocol.CallEvent(l.LineId, Qualify(l, c)), ct).ConfigureAwait(false);
                }
                response = Reply(CommandResult.Ok());
                break;

            case VctiProtocol.Commands.Lines:
                var lineValues = new List<string> { visible.Count.ToString(CultureInfo.InvariantCulture) };
                foreach (var l in visible)
                    lineValues.AddRange([l.LineId, l.Extension, l.LineName, VctiProtocol.Name(l.Engine.GetExtensionStatus().Connection)]);
                response = Reply(CommandResult.Ok(), [.. lineValues]);
                break;

            case VctiProtocol.Commands.Status:
                var statusLine = args.Length >= 1 ? visible.FirstOrDefault(l => l.LineId == args[0]) : visible.FirstOrDefault();
                if (statusLine is null) { response = Reply(noLine); break; }
                var st = statusLine.Engine.GetExtensionStatus();
                response = Reply(CommandResult.Ok(), VctiProtocol.Name(st.Connection), ((int)Caps(st.Capabilities)).ToString(CultureInfo.InvariantCulture),
                    st.ActiveCalls.ToString(CultureInfo.InvariantCulture), Redactor.Redact(st.LastError), statusLine.LineId, statusLine.Extension,
                    statusLine.Engine.PbxVersion ?? "");
                break;

            case VctiProtocol.Commands.Calls:
                var all = visible.SelectMany(l => l.Engine.GetCalls().Select(c => Qualify(l, c))).ToList();
                var values = new List<string> { all.Count.ToString(CultureInfo.InvariantCulture) };
                foreach (var c in all)
                    values.AddRange([c.CallId, VctiProtocol.Name(c.Direction), VctiProtocol.Name(c.State), c.RemoteNumber ?? "", c.RemoteName ?? ""]);
                response = Reply(CommandResult.Ok(), [.. values]);
                break;

            case VctiProtocol.Commands.Dial when args.Length >= 2:
                var dialLine = visible.FirstOrDefault(l => l.LineId == args[0]);
                if (dialLine is null) { response = Reply(CommandResult.Fail(CommandStatus.NotFound, "unknown line or line not assigned to this user")); break; }
                if (!session.AllowDial(dialLine.LineId))
                {
                    _log.LogWarning("IPC client {Client} exceeded the dial rate limit", session.Name);
                    response = Reply(CommandResult.Fail(CommandStatus.Rejected, "dial rate limit exceeded"));
                    break;
                }
                var dialKey = args.Length > 2 && args[2].Length > 0 ? $"{session.Name}:{args[2]}" : null;
                var dial = _role.HasFlag(ServerRole.RoutesDialsToHandlers)
                    ? await dialLine.Engine.DialAsync(args[1], dialKey, ct, (callId, number, hct) => HandOffAsync(dialLine, callId, number, hct)).ConfigureAwait(false)
                    : await dialLine.Engine.DialAsync(args[1], dialKey, ct).ConfigureAwait(false);
                _log.LogInformation("DIAL from {Client} on {Extension} to {Number}: {Status}", session.Name, dialLine.Extension, Redactor.MaskNumber(args[1]), dial.Status);
                response = Reply(dial, dial.CallId is null ? "" : $"{dialLine.LineId}.{dial.CallId}");
                break;

            case VctiProtocol.Commands.DialVia when args.Length >= 2:
                if (!_role.HasFlag(ServerRole.AcceptsDialHandlers)) { response = Reply(CommandResult.Fail(CommandStatus.NotSupported, "not available on this endpoint")); break; }
                var viaLine = visible.FirstOrDefault(l => l.LineId == args[0]);
                if (viaLine is null) { response = Reply(CommandResult.Fail(CommandStatus.NotFound, "unknown line or line not assigned to this user")); break; }
                if (!VctiProtocol.DialViaDevices.Contains(args[1])) { response = Reply(CommandResult.Fail(CommandStatus.InvalidArgument, "expected desk|browser|app")); break; }
                _handlers!.Register(viaLine.LineId, session, args[1]);
                _log.LogInformation("DIALVIA from {Client} on {Extension}: TAPI calls via {Device}", session.Name, viaLine.Extension, args[1]);
                response = Reply(CommandResult.Ok());
                break;

            case VctiProtocol.Commands.DialAck when args.Length >= 2:
                if (!_role.HasFlag(ServerRole.AcceptsDialHandlers)) { response = Reply(CommandResult.Fail(CommandStatus.NotSupported, "not available on this endpoint")); break; }
                if (args[1] is not ("OK" or "FAILED" or "DESK")) { response = Reply(CommandResult.Fail(CommandStatus.InvalidArgument, "expected OK|FAILED|DESK")); break; }
                response = _handlers!.Complete(args[0], session, args[1], args.Length > 2 ? args[2] : "")
                    ? Reply(CommandResult.Ok())
                    : Reply(CommandResult.Fail(CommandStatus.NotFound, "unknown dial request"));
                break;

            case VctiProtocol.Commands.AppPref when args.Length >= 1:
                var prefLine = visible.FirstOrDefault(l => l.LineId == args[0]);
                if (prefLine is null) { response = Reply(CommandResult.Fail(CommandStatus.NotFound, "unknown line or line not assigned to this user")); break; }
                if (prefLine.Engine.CallHandling is not { } pref) { response = Reply(CommandResult.Fail(CommandStatus.NotSupported, "not supported by this PBX")); break; }
                try
                {
                    if (args.Length >= 2)
                    {
                        CallHandling? wanted = args[1] switch { "app" => CallHandling.InApp, "desk" => CallHandling.DeskPhone, "default" => CallHandling.Default, _ => null };
                        if (wanted is null) { response = Reply(CommandResult.Fail(CommandStatus.InvalidArgument, "expected default|app|desk")); break; }
                        var set = await pref.SetCallHandlingAsync(wanted.Value, ct).ConfigureAwait(false);
                        _log.LogInformation("APPPREF from {Client} on {Extension}: {Value} ({Status})", session.Name, prefLine.Extension, args[1], set.Status);
                        if (!set.IsSuccess) { response = Reply(set); break; }
                    }
                    var current = await pref.GetCallHandlingAsync(ct).ConfigureAwait(false);
                    if (current is null) { response = Reply(CommandResult.Fail(CommandStatus.NotSupported, "this PBX version has no app call-handling setting")); break; }
                    response = Reply(CommandResult.Ok(), current switch { CallHandling.InApp => "app", CallHandling.DeskPhone => "desk", _ => "default" });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    response = Reply(CommandResult.Fail(CommandStatus.Failed, Redactor.Redact(ex.Message)));
                }
                break;

            case VctiProtocol.Commands.Hangup or VctiProtocol.Commands.Answer or VctiProtocol.Commands.Hold or VctiProtocol.Commands.Resume when args.Length >= 1:
            case VctiProtocol.Commands.Transfer when args.Length >= 2:
                var (owner, localId) = Resolve(visible, args[0]);
                if (owner is null) { response = Reply(CommandResult.Fail(CommandStatus.NotFound, "unknown call")); break; }
                if (command == VctiProtocol.Commands.Answer && !AnswerAllowed)
                {
                    response = Reply(CommandResult.Fail(CommandStatus.NotSupported, "answering is not available on this endpoint in terminal-server mode"));
                    break;
                }
                var result = command switch
                {
                    VctiProtocol.Commands.Hangup => await owner.Engine.HangupAsync(localId, ct).ConfigureAwait(false),
                    VctiProtocol.Commands.Answer => await owner.Engine.AnswerAsync(localId, ct).ConfigureAwait(false),
                    VctiProtocol.Commands.Hold => await owner.Engine.HoldAsync(localId, ct).ConfigureAwait(false),
                    VctiProtocol.Commands.Resume => await owner.Engine.ResumeAsync(localId, ct).ConfigureAwait(false),
                    _ => await owner.Engine.TransferAsync(localId, args[1], ct).ConfigureAwait(false),
                };
                response = Reply(result);
                break;

            default:
                response = VctiProtocol.Encode("RES", id, "BADREQUEST", $"unknown command or missing arguments: {Sanitize(command)}");
                break;
        }
        await session.SendAsync(response, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// TAPI dial while the line's user chose web phone or app: send EVT DIALREQ to their tray app. Returns null
    /// (→ click-to-dial on the desk phone) if no tray app handles the line or it cannot be reached. The DIAL reply
    /// does not wait for the tray: its answer (or none) is handled in the background, a failure ends the call.
    /// </summary>
    private async Task<CommandResult?> HandOffAsync(AgentLine line, string callId, string number, CancellationToken ct)
    {
        if (_handlers is null || !_handlers.TryGet(line.LineId, out var handler, out var device)) return null;
        if (_handlers.Begin(handler) is not { } begun) return CommandResult.Fail(CommandStatus.Rejected, "too many open dial requests");
        var (token, done) = begun;
        try
        {
            await handler.SendAsync(VctiProtocol.Encode("EVT", VctiProtocol.Events.DialRequest, line.LineId, token, number,
                $"{line.LineId}.{callId}", _handlers.ConfirmRequests ? "1" : "0"), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException or OperationCanceledException)
        {
            _handlers.Abandon(token);
            return null;
        }
        if (!handler.IsOpen)
        {
            _handlers.Abandon(token);
            return null;
        }
        _log.LogInformation("DIAL on {Extension}: placed by {Handler} ({Device})", line.Extension, handler.Name, device);
        _ = Task.Run(() => FollowUpHandOffAsync(line, callId, token, done));
        return CommandResult.Ok(callId);
    }

    private async Task FollowUpHandOffAsync(AgentLine line, string callId, string token, Task<(string Status, string Message)> done)
    {
        (string Status, string Message) outcome;
        try
        {
            outcome = await done.WaitAsync(_handlers!.AckTimeout, _cts.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            outcome = ("FAILED", "no answer from the tray app");
        }
        catch (OperationCanceledException)
        {
            return; // shutdown
        }
        finally
        {
            _handlers!.Abandon(token);
        }
        try
        {
            switch (outcome.Status)
            {
                case "OK":
                    return;
                case "DESK":
                    var r = await line.Engine.ContinueOnDeskPhoneAsync(callId, _cts.Token).ConfigureAwait(false);
                    _log.LogInformation("DIAL on {Extension}: tray app passed it to the desk phone ({Status})", line.Extension, r.Status);
                    return;
                default:
                    line.Engine.FailDial(callId, DisconnectReason.Failed);
                    _log.LogWarning("DIAL on {Extension}: the tray app could not place the call: {Message}", line.Extension, Redactor.Redact(LogText(outcome.Message)));
                    return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Follow-up of a dial hand-off on {Extension} failed", line.Extension);
            line.Engine.FailDial(callId, DisconnectReason.Failed);
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    /// <summary>Client text in a log line: no control characters (no forged log lines), bounded length.</summary>
    private static string LogText(string s) => new(s.Where(c => !char.IsControl(c)).Take(200).ToArray());

    /// <summary>Qualified call id "lineId.localId" → owning line (only among the visible lines).</summary>
    private static (AgentLine? Line, string LocalId) Resolve(IReadOnlyList<AgentLine> visible, string qualified)
    {
        var dot = qualified.IndexOf('.');
        if (dot <= 0) return (visible.Count == 1 ? visible[0] : null, qualified); // unqualified id: only unambiguous with one line
        var line = visible.FirstOrDefault(l => l.LineId == qualified[..dot]);
        return (line, qualified[(dot + 1)..]);
    }

    private static CallSnapshot Qualify(AgentLine line, CallSnapshot c) => c with { CallId = $"{line.LineId}.{c.CallId}" };

    private void Broadcast(string lineId, string message)
    {
        foreach (var s in _sessions.Keys)
        {
            if (!s.Hello || !s.Visible.Contains(lineId)) continue;
            _ = s.SendAsync(message, _cts.Token).ContinueWith(t =>
            {
                if (t.Exception is not null) _log.LogDebug("Event delivery to {Client} failed: {Error}", s.Name, t.Exception.GetBaseException().Message);
            }, TaskScheduler.Default);
        }
    }

    private static string Sanitize(string s)
    {
        var clean = new string(s.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(32).ToArray());
        return clean.Length == 0 ? "client" : clean;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (engine, onCall, onStatus) in _subscriptions)
        {
            engine.CallChanged -= onCall;
            engine.StatusChanged -= onStatus;
        }
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutdown
            }
        }
        foreach (var s in _sessions.Keys) await s.DisposeAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class Session(Stream stream, HashSet<string> visible, string? sid) : IAsyncDisposable, IDialHandlerSession
    {
        public bool IsOpen => Volatile.Read(ref _disposed) == 0;
        private readonly SemaphoreSlim _write = new(1, 1);
        public SemaphoreSlim InFlight { get; } = new(MaxInFlightPerSession, MaxInFlightPerSession);
        public string? Sid { get; } = sid;
        private readonly Dictionary<string, Queue<DateTimeOffset>> _dials = new(); // per line: one TSP session serves all users
        private int _disposed;
        public Stream Stream { get; } = stream;
        public HashSet<string> Visible { get; } = visible;
        public string Name { get; set; } = "client";
        public bool Hello { get; set; }

        public bool AllowDial(string lineId)
        {
            lock (_dials)
            {
                if (!_dials.TryGetValue(lineId, out var q)) _dials[lineId] = q = new Queue<DateTimeOffset>();
                var now = DateTimeOffset.UtcNow;
                while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
                if (q.Count >= MaxDialsPerMinute) return false;
                q.Enqueue(now);
                return true;
            }
        }

        public async Task SendAsync(string line, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(SendTimeout);
            try
            {
                await _write.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    await Stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), deadline.Token).ConfigureAwait(false);
                    await Stream.FlushAsync(deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    _write.Release();
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The client does not read: drop it instead of queueing replies and events without limit.
                await DisposeAsync().ConfigureAwait(false);
                throw new TimeoutException("IPC client does not read its replies");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
