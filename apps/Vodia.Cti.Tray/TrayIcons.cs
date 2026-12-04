using System.Drawing;

namespace Vodia.Cti.Tray;

/// <summary>
/// Status icons: handset on a coloured disc, from assets/branding/tray-*.ico (made by scripts/make-branding.ps1).
/// The red one is also the program and Start menu icon, so the app looks the same everywhere.
/// </summary>
internal static class TrayIcons
{
    /// <summary>Logged in to the PBX, CTI/TAPI active.</summary>
    public static readonly Icon Active = Load("Branding.TrayActive.ico");
    /// <summary>Not logged in / inactive (not set up, connecting, login failed, service not running).</summary>
    public static readonly Icon Inactive = Load("Branding.TrayInactive.ico");

    /// <summary>The size the notification area uses at the current display scaling.</summary>
    private static Icon Load(string resource)
    {
        using var s = typeof(TrayIcons).Assembly.GetManifestResourceStream(resource);
        return s is null ? SystemIcons.Application : new Icon(s, SystemInformation.SmallIconSize);
    }
}
