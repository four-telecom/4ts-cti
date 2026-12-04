namespace Vodia.Cti.Agent.Ipc;

/// <summary>What an endpoint may do with dial hand-offs (DIALVIA / DIALREQ / DIALACK).</summary>
[Flags]
public enum ServerRole
{
    None = 0,
    /// <summary>Control pipe: the tray app of a line's user may register as the line's dial handler.</summary>
    AcceptsDialHandlers = 1,
    /// <summary>TSP pipe: DIAL requests of TAPI programs go to the registered dial handler of the line, if any.</summary>
    RoutesDialsToHandlers = 2,
}

/// <summary>A session that can receive EVT DIALREQ.</summary>
internal interface IDialHandlerSession
{
    string Name { get; }
    bool IsOpen { get; }
    Task SendAsync(string line, CancellationToken ct);
}

/// <summary>
/// Shared by the endpoints of one agent runtime: which session places TAPI calls of a line on the user's web phone
/// or softphone app (instead of click-to-dial on the desk phone), and the hand-offs waiting for their DIALACK.
/// A hand-off can only be answered by the session it was sent to.
/// </summary>
public sealed class DialHandlerRegistry(bool confirmRequests)
{
    private const int MaxPending = 32;
    private readonly object _gate = new();
    private readonly Dictionary<string, (IDialHandlerSession Session, string Device)> _handlers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (IDialHandlerSession Session, TaskCompletionSource<(string Status, string Message)> Done)> _pending = new(StringComparer.Ordinal);

    /// <summary>
    /// The tray app asks the user before placing the call. Terminal-server mode: Windows shows every TAPI line to
    /// every user, so a TAPI request for a line may come from another user's session.
    /// </summary>
    public bool ConfirmRequests { get; } = confirmRequests;

    /// <summary>
    /// A hand-off without DIALACK in this time fails (the TAPI call ends). Covers the tray's confirmation (at most
    /// 15 s) plus starting the web phone (up to 10 s).
    /// </summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal void Register(string lineId, IDialHandlerSession session, string device)
    {
        lock (_gate)
        {
            if (device == "desk")
            {
                if (_handlers.TryGetValue(lineId, out var current) && current.Session == session) _handlers.Remove(lineId);
            }
            else _handlers[lineId] = (session, device); // the most recent tray of the line wins
        }
    }

    internal bool TryGet(string lineId, out IDialHandlerSession session, out string device)
    {
        lock (_gate)
        {
            if (_handlers.TryGetValue(lineId, out var h) && h.Session.IsOpen)
            {
                (session, device) = h;
                return true;
            }
        }
        session = null!;
        device = "";
        return false;
    }

    /// <summary>Session closed: it no longer handles lines; its open hand-offs fail.</summary>
    internal void RemoveSession(IDialHandlerSession session)
    {
        List<TaskCompletionSource<(string, string)>> failed;
        lock (_gate)
        {
            foreach (var line in _handlers.Where(h => h.Value.Session == session).Select(h => h.Key).ToList()) _handlers.Remove(line);
            var tokens = _pending.Where(p => p.Value.Session == session).Select(p => p.Key).ToList();
            failed = tokens.Select(t => _pending[t].Done).ToList();
            foreach (var t in tokens) _pending.Remove(t);
        }
        foreach (var done in failed) done.TrySetResult(("FAILED", "tray app disconnected"));
    }

    /// <returns>Token and the task completed by DIALACK; null if too many hand-offs are open.</returns>
    internal (string Token, Task<(string Status, string Message)> Done)? Begin(IDialHandlerSession session)
    {
        lock (_gate)
        {
            if (_pending.Count >= MaxPending) return null;
            var token = Guid.NewGuid().ToString("N");
            var done = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[token] = (session, done);
            return (token, done.Task);
        }
    }

    /// <summary>DIALACK: only the session the request was sent to may answer it.</summary>
    internal bool Complete(string token, IDialHandlerSession from, string status, string message)
    {
        TaskCompletionSource<(string, string)> done;
        lock (_gate)
        {
            if (!_pending.TryGetValue(token, out var p) || p.Session != from) return false;
            _pending.Remove(token);
            done = p.Done;
        }
        return done.TrySetResult((status, message));
    }

    internal void Abandon(string token)
    {
        lock (_gate) _pending.Remove(token);
    }

    /// <summary>Open hand-offs (diagnostics, tests).</summary>
    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }
}
