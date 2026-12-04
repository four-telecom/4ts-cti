using System.Text.Json;

namespace Vodia.Cti.Tray;

internal sealed record RecentCall(DateTime Time, string Direction, string Number, string? Name, bool Answered, TimeSpan? Duration);

/// <summary>Per-user tray settings and call history in %APPDATA%\VodiaCti (never contains secrets).</summary>
internal sealed class UserSettings
{
    public bool NotifyIncoming { get; set; } = true;
    /// <summary>Opened when an incoming-call notification is clicked; {number} and {name} are replaced.</summary>
    public string? IncomingCallUrl { get; set; }
    /// <summary>Start with Windows (the installer's Run entry passes --autostart; off = the tray exits right away).</summary>
    public bool AutoStart { get; set; } = true;
    /// <summary>Hotkey that dials the number selected in any application (click-to-dial).</summary>
    public bool HotkeyEnabled { get; set; } = true;
    public string Hotkey { get; set; } = "F8";
    /// <summary>
    /// Ask before dialing a number taken with the hotkey. Off by default (product decision: dial right away).
    /// When on, a web page that alters what the hotkey copies cannot place a call without the user seeing it.
    /// </summary>
    public bool ConfirmHotkeyDial { get; set; }
    /// <summary>
    /// Calls from Outlook and other TAPI programs also use "Telefonieren über" (browser / app). Off: TAPI calls always
    /// go via the desk phone (click-to-dial), as before 0.4.24.
    /// </summary>
    public bool TapiViaDialDevice { get; set; } = true;
    /// <summary>Keep "Gespräche führen" of the Vodia apps in line with "Telefonieren über" (app ↔ desk phone).</summary>
    public bool SyncAppPreference { get; set; } = true;
    /// <summary>
    /// Open the 4TS CTI dial window by itself (F8 without a selection, browser calls). Off by default:
    /// left click only switches the dial device; the window stays reachable via right click → "Anrufen …".
    /// </summary>
    public bool ShowDialWindow { get; set; }
    /// <summary>
    /// Own window for every ringing incoming call (caller, "Abheben", "Ablehnen", note). On by default: unlike the
    /// Windows notification it is not hidden by "Nicht stören"/full-screen apps and stays until the call is answered
    /// or ends. Clicking the window answers the call.
    /// </summary>
    public bool ShowIncomingWindow { get; set; } = true;
    public List<RecentCall> Recent { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VodiaCti");
    private static string FilePath => Path.Combine(Directory, "tray.json");

    public static UserSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath), Json) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            if (Recent.Count > 100) Recent = Recent.TakeLast(100).ToList();
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are a convenience; failing to persist must not break telephony.
            System.Diagnostics.Debug.WriteLine("tray settings not saved: " + ex.Message);
        }
    }

    /// <summary>Builds the CRM URL for a call; only http(s) URLs are allowed.</summary>
    public Uri? BuildIncomingUrl(string number, string? name)
    {
        if (string.IsNullOrWhiteSpace(IncomingCallUrl)) return null;
        var url = IncomingCallUrl.Replace("{number}", Uri.EscapeDataString(number), StringComparison.OrdinalIgnoreCase)
                                 .Replace("{name}", Uri.EscapeDataString(name ?? ""), StringComparison.OrdinalIgnoreCase);
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u : null;
    }
}
