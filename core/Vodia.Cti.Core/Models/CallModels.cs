namespace Vodia.Cti.Core.Models;

/// <summary>Direction of a call from the point of view of the controlled extension.</summary>
public enum CallDirection
{
    Unknown = 0,
    Outgoing = 1,
    Incoming = 2,
}

/// <summary>
/// Normalised, PBX-independent call state. Platform adapters (TAPI, D-Bus, ...) map these
/// to their own state models. See docs/tapi-implementation.md for the TAPI mapping.
/// </summary>
public enum CallState
{
    Idle = 0,
    /// <summary>Outgoing call requested; the PBX is setting it up (Vodia click-to-dial rings the own device first).</summary>
    Dialing = 1,
    /// <summary>Outgoing call; the remote party is alerting.</summary>
    Ringback = 2,
    /// <summary>Incoming call alerting at the extension.</summary>
    Offering = 3,
    Connected = 4,
    OnHold = 5,
    Transferring = 6,
    /// <summary>Terminal state. A call never leaves this state.</summary>
    Disconnected = 7,
}

public enum DisconnectReason
{
    None = 0,
    Normal,
    Busy,
    NoAnswer,
    Rejected,
    Unreachable,
    Failed,
    Cancelled,
    Unknown,
}

/// <summary>Phase of a call as reported by a PBX adapter, before direction-specific normalisation.</summary>
public enum PbxCallPhase
{
    Setup = 0,
    Alerting = 1,
    Connected = 2,
    Held = 3,
}

/// <summary>One call as currently known by the PBX. Produced by provider-specific mappers.</summary>
public sealed record PbxCallInfo(
    string PbxCallId,
    CallDirection Direction,
    PbxCallPhase Phase,
    string? RemoteNumber,
    string? RemoteName,
    string RawState);

/// <summary>Immutable snapshot of a call handed to adapters and clients.</summary>
public sealed record CallSnapshot(
    string CallId,
    string? PbxCallId,
    CallDirection Direction,
    CallState State,
    string? RemoteNumber,
    string? RemoteName,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? EndedAt,
    DisconnectReason Reason,
    long Sequence)
{
    public TimeSpan? Duration(DateTimeOffset now) =>
        ConnectedAt is null ? null : (EndedAt ?? now) - ConnectedAt.Value;
}

public enum ConnectionStatus
{
    Stopped = 0,
    Connecting,
    Connected,
    /// <summary>REST works but no event stream; state is kept current by polling.</summary>
    ConnectedPolling,
    Reconnecting,
    AuthenticationFailed,
    ConfigurationError,
}

[Flags]
public enum PbxCapabilities
{
    None = 0,
    Dial = 1 << 0,
    Hangup = 1 << 1,
    Answer = 1 << 2,
    Hold = 1 << 3,
    Resume = 1 << 4,
    BlindTransfer = 1 << 5,
    AttendedTransfer = 1 << 6,
    CallEvents = 1 << 7,
    DoNotDisturb = 1 << 8,
}

public enum CommandStatus
{
    Ok = 0,
    NotSupported,
    InvalidArgument,
    NotConnected,
    NotFound,
    AuthenticationFailed,
    Rejected,
    Timeout,
    Failed,
}

public sealed record CommandResult(CommandStatus Status, string? Message = null, string? CallId = null)
{
    public bool IsSuccess => Status == CommandStatus.Ok;
    public static CommandResult Ok(string? callId = null) => new(CommandStatus.Ok, null, callId);
    public static CommandResult Fail(CommandStatus status, string message) => new(status, message);
}

public sealed record ExtensionStatus(
    string Extension,
    string Domain,
    ConnectionStatus Connection,
    PbxCapabilities Capabilities,
    int ActiveCalls,
    string? LastError);
