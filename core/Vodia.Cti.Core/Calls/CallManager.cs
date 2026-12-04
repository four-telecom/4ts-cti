using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Core.Calls;

public sealed class CallManagerOptions
{
    /// <summary>A second dial to the same number within this window returns the existing call.</summary>
    public TimeSpan DialDedupWindow { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>A dial request that never shows up at the PBX is failed after this time.</summary>
    public TimeSpan DialCorrelationTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Ended calls are kept this long so that late/duplicate events are recognised.</summary>
    public TimeSpan EndedRetention { get; init; } = TimeSpan.FromMinutes(2);
    public int MaxActiveCalls { get; init; } = 16;
}

public sealed record DialRequestResult(CommandStatus Status, CallSnapshot? Call, bool IsNew, string? Error);

/// <summary>
/// Owns all calls of one extension. Reconciles authoritative PBX snapshots (Vodia pushes the
/// full list of the user's calls in every "call-state" message) with local requests.
/// Thread-safe. Notifications are raised outside the state lock, strictly in order.
/// </summary>
public sealed class CallManager
{
    private sealed class CallRecord
    {
        public required string CallId { get; init; }
        public required CallStateMachine Machine { get; init; }
        public string? PbxCallId { get; set; }
        public string? RemoteNumber { get; set; }
        public string? RemoteName { get; set; }
        public string? IdempotencyKey { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? ConnectedAt { get; set; }
        public DateTimeOffset? EndedAt { get; set; }
        public DisconnectReason Reason { get; set; }
        public bool CancelRequested { get; set; }
        public bool LocallyRequested { get; init; }
        public long Sequence { get; set; }
        public bool IsActive => Machine.State != CallState.Disconnected;
    }

    private readonly object _gate = new();
    private readonly object _notifyGate = new();
    private readonly Dictionary<string, CallRecord> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CallRecord> _byPbxId = new(StringComparer.Ordinal);
    private readonly CallManagerOptions _options;
    private readonly TimeProvider _time;
    private long _sequence;
    private long _nextId;

    public CallManager(CallManagerOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new CallManagerOptions();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised for every applied state change. Handlers run on the caller's thread, in order.</summary>
    public event Action<CallSnapshot>? CallChanged;

    public DialRequestResult RequestDial(string number, string? idempotencyKey = null)
    {
        if (!PhoneNumber.TryNormalize(number, out var normalized, out var error))
            return new DialRequestResult(CommandStatus.InvalidArgument, null, false, error);

        var notifications = new List<CallSnapshot>();
        DialRequestResult result;
        lock (_notifyGate)
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                var existing = _calls.Values.FirstOrDefault(c =>
                    c.IsActive && c.LocallyRequested &&
                    ((idempotencyKey is not null && c.IdempotencyKey == idempotencyKey) ||
                     (c.RemoteNumber == normalized && now - c.CreatedAt < _options.DialDedupWindow)));
                if (existing is not null)
                    return new DialRequestResult(CommandStatus.Ok, Snapshot(existing), false, null);

                if (_calls.Values.Count(c => c.IsActive) >= _options.MaxActiveCalls)
                    return new DialRequestResult(CommandStatus.Rejected, null, false, "too many active calls");

                var record = new CallRecord
                {
                    CallId = NewCallId(),
                    Machine = new CallStateMachine(CallDirection.Outgoing, CallState.Dialing),
                    RemoteNumber = normalized,
                    IdempotencyKey = idempotencyKey,
                    CreatedAt = now,
                    LocallyRequested = true,
                };
                _calls.Add(record.CallId, record);
                notifications.Add(Touch(record));
                result = new DialRequestResult(CommandStatus.Ok, Snapshot(record), true, null);
            }
            Raise(notifications);
        }
        return result;
    }

    /// <summary>The PBX rejected the dial request (HTTP error, timeout, ...).</summary>
    public void DialFailed(string callId, DisconnectReason reason)
    {
        Mutate(list =>
        {
            if (_calls.TryGetValue(callId, out var r) && r.PbxCallId is null) End(r, reason, list);
        });
    }

    /// <summary>
    /// Requests hang-up. Returns the PBX call id to clear, or null if the PBX has not reported the
    /// call yet – in that case the call is hung up as soon as it appears (cancel during setup).
    /// </summary>
    public (CommandStatus Status, string? PbxCallId) RequestHangup(string callId)
    {
        (CommandStatus, string?) result = (CommandStatus.NotFound, null);
        Mutate(list =>
        {
            if (!_calls.TryGetValue(callId, out var r)) return;
            if (!r.IsActive)
            {
                result = (CommandStatus.Ok, null);
                return;
            }
            r.CancelRequested = true;
            result = (CommandStatus.Ok, r.PbxCallId);
        });
        return result;
    }

    /// <summary>Confirms a successful hang-up command (does not wait for the PBX event).</summary>
    public void HangupConfirmed(string callId) =>
        Mutate(list =>
        {
            if (_calls.TryGetValue(callId, out var r) && r.IsActive) End(r, DisconnectReason.Normal, list);
        });

    /// <summary>
    /// Applies an authoritative list of all current calls of the extension. Calls that are missing
    /// are considered ended. Returns PBX call ids that must be hung up because the user cancelled
    /// them while they were still being set up.
    /// </summary>
    public IReadOnlyList<string> ApplySnapshot(IReadOnlyCollection<PbxCallInfo> pbxCalls)
    {
        var toHangup = new List<string>();
        Mutate(list =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var info in pbxCalls)
            {
                if (string.IsNullOrEmpty(info.PbxCallId) || !seen.Add(info.PbxCallId)) continue;
                var record = Resolve(info, list);
                if (record is null) continue;
                Apply(record, info, list);
                if (record.CancelRequested && record.IsActive && record.PbxCallId is not null)
                    toHangup.Add(record.PbxCallId);
            }

            foreach (var r in _calls.Values.Where(r => r.IsActive && r.PbxCallId is not null && !seen.Contains(r.PbxCallId)).ToList())
                End(r, DisconnectReason.Normal, list);
        });
        return toHangup;
    }

    /// <summary>
    /// Periodic housekeeping: fails dial requests that never appeared at the PBX and forgets
    /// ended calls after the retention time.
    /// </summary>
    public void Tick() =>
        Mutate(list =>
        {
            var now = _time.GetUtcNow();
            foreach (var r in _calls.Values.Where(r => r.IsActive && r.PbxCallId is null && now - r.CreatedAt > _options.DialCorrelationTimeout).ToList())
                End(r, r.CancelRequested ? DisconnectReason.Cancelled : DisconnectReason.Failed, list);

            foreach (var r in _calls.Values.Where(r => !r.IsActive && r.EndedAt is { } e && now - e > _options.EndedRetention).ToList())
            {
                _calls.Remove(r.CallId);
                if (r.PbxCallId is not null) _byPbxId.Remove(r.PbxCallId);
            }
        });

    public CallSnapshot? Get(string callId)
    {
        lock (_gate) return _calls.TryGetValue(callId, out var r) ? Snapshot(r) : null;
    }

    public IReadOnlyList<CallSnapshot> GetAll(bool activeOnly = true)
    {
        lock (_gate)
            return _calls.Values.Where(r => !activeOnly || r.IsActive).OrderBy(r => r.CreatedAt).Select(Snapshot).ToList();
    }

    public string? PbxCallIdOf(string callId)
    {
        lock (_gate) return _calls.TryGetValue(callId, out var r) ? r.PbxCallId : null;
    }

    /// <summary>PBX id of a ringing incoming call (checked under the lock), otherwise null.</summary>
    public string? RingingPbxCallIdOf(string callId)
    {
        lock (_gate)
            return _calls.TryGetValue(callId, out var r) && r.IsActive && r.Machine.Direction == CallDirection.Incoming
                   && r.Machine.State == CallState.Offering ? r.PbxCallId : null;
    }

    // ---------------------------------------------------------------------------------------

    private CallRecord? Resolve(PbxCallInfo info, List<CallSnapshot> list)
    {
        if (_byPbxId.TryGetValue(info.PbxCallId, out var known)) return known.IsActive ? known : null; // late event for ended call

        // Correlate with a pending dial request (click-to-dial): oldest matching request wins.
        var pending = _calls.Values
            .Where(r => r.IsActive && r.LocallyRequested && r.PbxCallId is null)
            .OrderBy(r => r.CreatedAt)
            .ToList();
        var match = pending.FirstOrDefault(r => PhoneNumber.SameNumber(r.RemoteNumber, info.RemoteNumber))
                    ?? (pending.Count == 1 && info.RemoteNumber is null && info.Direction != CallDirection.Incoming ? pending[0] : null);
        if (match is not null)
        {
            match.PbxCallId = info.PbxCallId;
            _byPbxId[info.PbxCallId] = match;
            return match;
        }

        var direction = info.Direction == CallDirection.Unknown ? CallDirection.Incoming : info.Direction;
        var record = new CallRecord
        {
            CallId = NewCallId(),
            Machine = new CallStateMachine(direction, CallState.Idle),
            PbxCallId = info.PbxCallId,
            RemoteNumber = info.RemoteNumber,
            RemoteName = info.RemoteName,
            CreatedAt = _time.GetUtcNow(),
        };
        _calls.Add(record.CallId, record);
        _byPbxId[info.PbxCallId] = record;
        return record;
    }

    private void Apply(CallRecord r, PbxCallInfo info, List<CallSnapshot> list)
    {
        var changed = false;
        // A later event may judge the direction differently (Vodia hunt-group call: incoming while "alerting", the
        // "inbound" flag says outgoing once connected) – its remote party would then be our own side (main number,
        // group name). The direction of a call never changes, so such an event's number and name are not taken.
        var sameSide = info.Direction == CallDirection.Unknown || info.Direction == r.Machine.Direction;
        // Never let the PBX overwrite the number the user dialed with the other leg's number.
        if (!r.LocallyRequested && sameSide && info.RemoteNumber is not null && r.RemoteNumber != info.RemoteNumber)
        {
            r.RemoteNumber = info.RemoteNumber;
            changed = true;
        }
        if (sameSide && info.RemoteName is not null && r.RemoteName != info.RemoteName)
        {
            r.RemoteName = info.RemoteName;
            changed = true;
        }

        var target = CallStateMachine.FromPhase(r.Machine.Direction, info.Phase);
        var result = r.Machine.TryTransition(target);
        if (result == TransitionResult.Applied)
        {
            if (target == CallState.Connected && r.ConnectedAt is null) r.ConnectedAt = _time.GetUtcNow();
            changed = true;
        }
        if (changed) list.Add(Touch(r));
    }

    private void End(CallRecord r, DisconnectReason reason, List<CallSnapshot> list)
    {
        if (r.Machine.TryTransition(CallState.Disconnected) != TransitionResult.Applied) return;
        r.EndedAt = _time.GetUtcNow();
        r.Reason = r.CancelRequested && r.ConnectedAt is null && reason == DisconnectReason.Normal ? DisconnectReason.Cancelled : reason;
        list.Add(Touch(r));
    }

    private void Mutate(Action<List<CallSnapshot>> action)
    {
        var notifications = new List<CallSnapshot>();
        lock (_notifyGate)
        {
            lock (_gate) action(notifications);
            Raise(notifications);
        }
    }

    private void Raise(List<CallSnapshot> notifications)
    {
        var handler = CallChanged;
        if (handler is null) return;
        foreach (var n in notifications) handler(n);
    }

    private CallSnapshot Touch(CallRecord r)
    {
        r.Sequence = ++_sequence;
        return Snapshot(r);
    }

    private string NewCallId() => $"c{Interlocked.Increment(ref _nextId):D6}";

    private static CallSnapshot Snapshot(CallRecord r) => new(
        r.CallId, r.PbxCallId, r.Machine.Direction, r.Machine.State, r.RemoteNumber, r.RemoteName,
        r.CreatedAt, r.ConnectedAt, r.EndedAt, r.Reason, r.Sequence);
}
