using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Core.Providers;

/// <summary>Where the user's own PBX app/portal places calls ("Gespräche führen" in the Vodia user settings).</summary>
public enum CallHandling
{
    /// <summary>Not set for the user – the domain/system default applies.</summary>
    Default,

    /// <summary>The app/portal places calls itself (WebRTC) – "In dieser App".</summary>
    InApp,

    /// <summary>The app/portal starts calls on the desk phone (remote dial).</summary>
    DeskPhone,
}

/// <summary>
/// Optional provider capability: read/write the extension's call-handling preference.
/// A running app applies a changed value only after it reloads (restart).
/// </summary>
public interface ICallHandlingPreference
{
    /// <summary>Null if this PBX version has no such setting.</summary>
    Task<CallHandling?> GetCallHandlingAsync(CancellationToken cancellationToken);

    Task<CommandResult> SetCallHandlingAsync(CallHandling value, CancellationToken cancellationToken);
}

/// <summary>Optional provider information: software version of the PBX (diagnostics).</summary>
public interface IPbxVersionInfo
{
    string? PbxVersion { get; }
}

/// <summary>
/// Optional: declines a ringing incoming call (the caller gets the PBX's busy/voicemail handling) instead of
/// hanging it up. The engine uses it when a still-offering incoming call is "hung up" (TAPI lineDrop, tray "Ablehnen").
/// </summary>
public interface ICallRejection
{
    Task<CommandResult> RejectAsync(string pbxCallId, CancellationToken cancellationToken);
}
