using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Core.Providers;

/// <summary>
/// Contract between the PBX-independent engine and a concrete PBX adapter (Vodia today,
/// other PBX systems later). Implementations must be thread-safe.
///
/// Commands take the PBX's own call id. Mapping to local call ids is done by the engine.
/// </summary>
public interface IPbxProvider : IAsyncDisposable
{
    ConnectionStatus Status { get; }
    string? LastError { get; }

    /// <summary>Capabilities that are verified for this PBX/version. Only these are advertised to TAPI.</summary>
    PbxCapabilities Capabilities { get; }

    event Action<ConnectionStatus>? StatusChanged;

    /// <summary>Full list of the extension's current calls (authoritative snapshot).</summary>
    event Action<IReadOnlyCollection<PbxCallInfo>>? CallsSnapshot;

    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();

    Task<CommandResult> DialAsync(string normalizedNumber, CancellationToken cancellationToken);
    Task<CommandResult> HangupAsync(string pbxCallId, CancellationToken cancellationToken);
    Task<CommandResult> AnswerAsync(string pbxCallId, CancellationToken cancellationToken);
    Task<CommandResult> HoldAsync(string pbxCallId, CancellationToken cancellationToken);
    Task<CommandResult> ResumeAsync(string pbxCallId, CancellationToken cancellationToken);
    Task<CommandResult> BlindTransferAsync(string pbxCallId, string normalizedDestination, CancellationToken cancellationToken);

    /// <summary>Forces a resynchronisation (REST call list) – e.g. after a client reconnects.</summary>
    Task ResyncAsync(CancellationToken cancellationToken);
}
