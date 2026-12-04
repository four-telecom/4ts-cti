using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Vodia.Cti.Core.Telephony;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>
/// Runs the Vodia web phone (newer PBX: portal via dial.htm; older PBX: makecall.htm) in a hidden window of the user's default
/// browser (Edge/Chrome/Brave – same profile, so the saved login and the microphone permission apply).
/// The call is shown and hung up in the 4TS CTI window; the hidden window is closed when the PBX
/// reports the end of the call. If no call reaches the PBX in time (login or microphone permission
/// needed), the window is shown. Other default browsers: the page opens normally.
/// </summary>
internal sealed class HiddenWebPhone : IDisposable
{
    private static readonly TimeSpan RevealAfter = TimeSpan.FromSeconds(15);
    private readonly AgentConnection _agent;
    private readonly Action<string, string> _notify;
    private IntPtr _window;
    private string? _number;
    private bool _sawCall;
    private System.Windows.Forms.Timer? _reveal;

    public HiddenWebPhone(AgentConnection agent, Action<string, string> notify)
    {
        _agent = agent;
        _notify = notify;
        _agent.CallChanged += OnCallChanged;
    }

    /// <summary>True while a hidden web phone window exists (the dial window offers "show").</summary>
    public bool HasWindow => _window != IntPtr.Zero && IsWindow(_window);

    public async Task<(bool Ok, string Message)> StartAsync(Uri url, string number)
    {
        CloseWindow(); // an old web phone window disturbs the next call (verified 2026-11-19)
        var browser = DefaultBrowser();
        if (browser is null)
        {
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            return (true, "");
        }
        var before = BrowserWindows(browser.Value);
        try
        {
            // Chromium: app window, off-screen until hidden so it does not flash up.
            // Firefox: a new window of the user's profile (saved login and microphone permission).
            var args = browser.Value.Firefox
                ? $"-new-window \"{url.AbsoluteUri}\""
                : $"--app=\"{url.AbsoluteUri}\" --window-position=-32000,-32000 --window-size=420,320";
            Process.Start(new ProcessStartInfo(browser.Value.Path, args) { UseShellExecute = false });
        }
        catch (Win32Exception ex)
        {
            return (false, ex.Message);
        }
        _number = number;
        _sawCall = false;
        // The window we started: preferably recognised by its title (old makecall page, new dial page / portal,
        // PBX host); after 3 s any new window of this browser (portal titles differ between PBX versions).
        for (var i = 0; i < 100 && _window == IntPtr.Zero; i++)
        {
            await Task.Delay(100);
            var fresh = BrowserWindows(browser.Value).Except(before).ToList();
            _window = fresh.FirstOrDefault(h => IsWebPhoneWindow(h, url.Host));
            if (_window == IntPtr.Zero && i >= 30 && fresh.Count == 1) _window = fresh[0];
        }
        if (_window != IntPtr.Zero) ShowWindow(_window, SwHide);
        _reveal?.Dispose();
        _reveal = new System.Windows.Forms.Timer { Interval = (int)RevealAfter.TotalMilliseconds };
        _reveal.Tick += (_, _) =>
        {
            _reveal?.Stop();
            if (_sawCall || !HasWindow) return;
            Show();
            _notify(T("Webtelefon braucht Ihre Bestätigung", "Web phone needs your confirmation"),
                T("Bitte im Vodia-Webportal anmelden (Anmeldung im Browser speichern) bzw. das Mikrofon erlauben. Danach erneut wählen.",
                  "Please log in to the Vodia web portal (keep the login in the browser) or allow the microphone, then dial again."));
        };
        _reveal.Start();
        return (true, "");
    }

    /// <summary>Brings the hidden web phone window back (e.g. for DTMF on its keypad).</summary>
    public void Show()
    {
        if (!HasWindow) return;
        ShowWindow(_window, SwRestore);
        // Move it from off-screen to the centre of the primary screen.
        // Centre on the screen the user works on, scaled with its display scaling and never larger than it.
        var screen = Screen.FromPoint(Cursor.Position);
        var scale = GetDpiForWindow(_window) is var dpi and > 0 ? dpi / 96.0 : 1.0;
        var bounds = Responsive.Fit(new System.Drawing.Size((int)(420 * scale), (int)(380 * scale)), System.Drawing.Size.Empty, screen.WorkingArea);
        SetWindowPos(_window, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, SwpNoZOrder);
        SetForegroundWindow(_window);
    }

    private void OnCallChanged(TrayCall call)
    {
        if (_number is null || call.Direction != "OUT" || !PhoneNumber.SameNumber(call.Number, _number)) return;
        _sawCall = true;
        if (call.State != "DISCONNECTED") return;
        _number = null;
        var window = _window;
        _ = Task.Delay(1500).ContinueWith(_ => { if (window != IntPtr.Zero && IsWindow(window)) PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero); }, TaskScheduler.Default);
        _window = IntPtr.Zero;
    }

    private void CloseWindow()
    {
        if (HasWindow) PostMessage(_window, WmClose, IntPtr.Zero, IntPtr.Zero);
        _window = IntPtr.Zero;
        _number = null;
    }

    public void Dispose()
    {
        _agent.CallChanged -= OnCallChanged;
        _reveal?.Dispose();
        CloseWindow();
    }

    // ---- browser detection -------------------------------------------------------------------

    private readonly record struct Browser(string Path, string ProcessName, bool Firefox)
    {
        public string WindowClass => Firefox ? "MozillaWindowClass" : "Chrome_WidgetWin_1";
    }

    /// <summary>The user's default https browser if 4TS CTI can hide its window (Chromium or Firefox), else null.</summary>
    private static Browser? DefaultBrowser()
    {
        try
        {
            using var choice = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = choice?.GetValue("ProgId") as string;
            if (string.IsNullOrEmpty(progId)) return EdgeFallback();
            using var cmd = Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command");
            var command = cmd?.GetValue(null) as string ?? "";
            var exe = command.StartsWith('"') ? command[1..command.IndexOf('"', 1)] : command.Split(' ')[0];
            var name = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
            if (!File.Exists(exe)) return null;
            return name switch
            {
                "msedge" or "chrome" or "brave" or "vivaldi" => new Browser(exe, name, false),
                "firefox" => new Browser(exe, name, true),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static Browser? EdgeFallback()
    {
        var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe");
        return File.Exists(edge) ? new Browser(edge, "msedge", false) : null;
    }

    private static bool IsWebPhoneWindow(IntPtr hwnd, string host)
    {
        var title = WindowTitle(hwnd);
        // makecall.htm: "Call Button"; dial.htm (newer PBX): "IP-PBX Login" before the portal takes over;
        // before a page has loaded, the window shows the URL/host.
        return title.Contains("Call Button", StringComparison.OrdinalIgnoreCase) || title.Contains("makecall", StringComparison.OrdinalIgnoreCase)
            || title.Contains("dial.htm", StringComparison.OrdinalIgnoreCase) || title.Contains("IP-PBX", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Vodia", StringComparison.OrdinalIgnoreCase) || title.Contains(host, StringComparison.OrdinalIgnoreCase);
    }

    private static List<IntPtr> BrowserWindows(Browser browser)
    {
        var pids = Process.GetProcessesByName(browser.ProcessName).Select(p => { using (p) return (uint)p.Id; }).ToHashSet();
        var result = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pids.Contains(pid) && ClassName(h) == browser.WindowClass && WindowTitle(h).Length > 0) result.Add(h);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static string WindowTitle(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ClassName(IntPtr h)
    {
        var sb = new StringBuilder(64);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    private const int SwHide = 0;
    private const int SwRestore = 9;
    private const uint WmClose = 0x0010;
    private const uint SwpNoZOrder = 0x0004;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}

/// <summary>
/// The Vodia Phone softphone (Microsoft Store). Its package manifest registers tel:, callto: and sip:;
/// 4TS CTI hands the number to exactly this app (Windows Launcher with target package), so it does
/// not matter which app is the system default for tel:.
/// </summary>
internal static class VodiaPhoneApp
{
    public const string PackageFamilyName = "Vodia.62512B2464B56_kfe6kkc5k4f2y";

    public static bool IsInstalled
    {
        get
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return false;
            try
            {
                return new Windows.Management.Deployment.PackageManager().FindPackagesForUser(string.Empty, PackageFamilyName).Any();
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
            {
                return Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", PackageFamilyName));
            }
        }
    }

    public static async Task<(bool Ok, string Message)> DialAsync(string number)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            return (false, T("Die Vodia Phone App wird erst ab Windows 10 1809 unterstützt.", "The Vodia Phone app requires Windows 10 1809 or later."));
        // Same hand-over as in 0.4.11, where F8 → app was confirmed working (no foreground lock).
        try
        {
            var options = new Windows.System.LauncherOptions { TargetApplicationPackageFamilyName = PackageFamilyName };
            var ok = await Windows.System.Launcher.LaunchUriAsync(new Uri("tel:" + number), options);
            return ok ? (true, "") : (false, T("Die Vodia Phone App ist nicht installiert oder hat den Anruf abgelehnt.", "The Vodia Phone app is not installed or refused the call."));
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException)
        {
            return (false, ex.Message);
        }
    }
}
