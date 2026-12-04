using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Core.Calls;

public enum TransitionResult
{
    Applied,
    /// <summary>Same state reported again (duplicate event). No notification.</summary>
    Duplicate,
    /// <summary>A late/out-of-order event that would move the call backwards. Ignored.</summary>
    Stale,
    /// <summary>The call is already disconnected. Disconnected is terminal.</summary>
    Terminal,
    /// <summary>The transition makes no sense for this direction (e.g. Offering on an outgoing call).</summary>
    Invalid,
}

/// <summary>
/// Per-call state machine. Not thread-safe on its own; <see cref="CallManager"/> serialises access.
///
/// Outgoing: Idle → Dialing → Ringback → Connected ⇄ OnHold → (Transferring) → Disconnected
/// Incoming: Idle → Offering → Connected ⇄ OnHold → (Transferring) → Disconnected
/// Any state may go to Disconnected. Steps may be skipped (e.g. Dialing → Connected),
/// but a call never moves backwards in the setup phase (Connected → Ringback is stale).
/// </summary>
public sealed class CallStateMachine
{
    public CallStateMachine(CallDirection direction, CallState initial)
    {
        Direction = direction;
        State = initial;
    }

    public CallDirection Direction { get; private set; }
    public CallState State { get; private set; }

    /// <summary>Setup-phase rank; used to reject regressions caused by late events.</summary>
    private static int Rank(CallState s) => s switch
    {
        CallState.Idle => 0,
        CallState.Dialing => 1,
        CallState.Offering => 1,
        CallState.Ringback => 2,
        CallState.Connected => 3,
        CallState.OnHold => 3,
        CallState.Transferring => 3,
        CallState.Disconnected => 9,
        _ => 0,
    };

    public TransitionResult TryTransition(CallState next)
    {
        if (State == CallState.Disconnected) return TransitionResult.Terminal;
        if (next == State) return TransitionResult.Duplicate;
        if (next == CallState.Disconnected)
        {
            State = next;
            return TransitionResult.Applied;
        }

        if (Direction == CallDirection.Outgoing && next == CallState.Offering) return TransitionResult.Invalid;
        if (Direction == CallDirection.Incoming && (next == CallState.Dialing || next == CallState.Ringback)) return TransitionResult.Invalid;
        if (next == CallState.Idle) return TransitionResult.Invalid;

        // Mid-call states (Connected/OnHold/Transferring) may change freely among each other.
        if (Rank(next) < Rank(State)) return TransitionResult.Stale;
        if ((next == CallState.OnHold || next == CallState.Transferring) && Rank(State) < Rank(CallState.Connected))
            return TransitionResult.Invalid;

        State = next;
        return TransitionResult.Applied;
    }

    /// <summary>
    /// The PBX may reveal the direction only after the call was created locally as Unknown.
    /// Direction can be fixed exactly once.
    /// </summary>
    public bool TrySetDirection(CallDirection direction)
    {
        if (Direction != CallDirection.Unknown || direction == CallDirection.Unknown) return false;
        Direction = direction;
        return true;
    }

    /// <summary>Maps a direction-agnostic PBX phase to the normalised state.</summary>
    public static CallState FromPhase(CallDirection direction, PbxCallPhase phase) => phase switch
    {
        PbxCallPhase.Setup => direction == CallDirection.Incoming ? CallState.Offering : CallState.Dialing,
        PbxCallPhase.Alerting => direction == CallDirection.Incoming ? CallState.Offering : CallState.Ringback,
        PbxCallPhase.Connected => CallState.Connected,
        PbxCallPhase.Held => CallState.OnHold,
        _ => CallState.Dialing,
    };
}
