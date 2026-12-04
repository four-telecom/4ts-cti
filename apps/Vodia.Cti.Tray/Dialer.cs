using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vodia.Cti.Core.Telephony;
using Vodia.Cti.Providers.Vodia;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>Places a call on the configured device: desk phone (via the agent) or Vodia web phone (browser).</summary>
internal sealed class Dialer(AgentConnection agent, HiddenWebPhone webPhone)
{
    public DialDevice Device => DialPreference.Effective;

    public HiddenWebPhone WebPhone => webPhone;

    /// <summary>Desk phone needs the agent; browser and Vodia Phone app dial on their own.</summary>
    public bool CanDial => Device != DialDevice.DeskPhone || agent.Status is "CONNECTED" or "CONNECTEDPOLLING";

    public string DialingHint => Device switch
    {
        DialDevice.Browser => T("Das Vodia-Webtelefon wählt im Hintergrund …", "The Vodia web phone dials in the background …"),
        DialDevice.VodiaApp => T("Die Vodia Phone App wählt …", "The Vodia Phone app is dialing …"),
        _ => T("Wähle … Bitte am Telefon abheben, sobald es klingelt.", "Dialing … Please pick up your phone when it rings."),
    };

    public string StartedHint => Device switch
    {
        DialDevice.Browser => T("Das Gespräch läuft im Vodia-Webtelefon (Headset). Auflegen: Rechtsklick auf das Vodia-CTI-Symbol → „Gespräch beenden“.", "The call runs in the Vodia web phone (headset). Hang up: right-click the 4TS CTI icon → “End call”."),
        DialDevice.VodiaApp => T("Das Gespräch läuft in der Vodia Phone App.", "The call runs in the Vodia Phone app."),
        _ => T("Bitte abheben, sobald Ihr Telefon klingelt.", "Please pick up when your phone rings."),
    };

    public async Task<(bool Ok, string Message)> DialAsync(string number)
    {
        if (!PhoneNumber.TryNormalize(number, out var n, out var error)) return (false, error);
        switch (Device)
        {
            case DialDevice.VodiaApp:
                return await VodiaPhoneApp.DialAsync(n);
            case DialDevice.Browser:
                var config = SetupService.LoadExisting();
                if (config is null || !Uri.TryCreate(config.Pbx.Server, UriKind.Absolute, out var server))
                    return (false, T("4TS CTI ist noch nicht eingerichtet.", "4TS CTI is not set up yet."));
                return await webPhone.StartAsync(await BrowserDialUrlAsync(server, n), n);
            default:
                return await agent.DialAsync(n);
        }
    }

    private static readonly HttpClient Probe = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static (string Server, bool HasDialPage, DateTime Checked)? _probe;

    /// <summary>
    /// Browser dial address for the PBX version at hand: newer versions offer the portal's "dial.htm?dest="
    /// (makecall.htm was removed), older ones only "makecall.htm". Checked with an anonymous GET (TLS
    /// validated), remembered for 10 minutes.
    /// </summary>
    public static async Task<Uri> BrowserDialUrlAsync(Uri server, string number)
    {
        var key = server.GetLeftPart(UriPartial.Authority);
        if (_probe is not { } p || p.Server != key || DateTime.UtcNow - p.Checked > TimeSpan.FromMinutes(10))
        {
            bool hasDialPage;
            try
            {
                using var response = await Probe.GetAsync(VodiaApi.DialPageProbeUrl(server), HttpCompletionOption.ResponseHeadersRead);
                hasDialPage = response.IsSuccessStatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                hasDialPage = true; // unknown: prefer the current PBX generation
            }
            _probe = (key, hasDialPage, DateTime.UtcNow);
        }
        return _probe!.Value.HasDialPage ? VodiaApi.DialPageUrl(server, number) : VodiaApi.MakeCallUrl(server, number);
    }
}

/// <summary>System-wide hotkey (RegisterHotKey) delivered to a hidden message window.</summary>
internal sealed class GlobalHotkey : NativeWindow, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int Id = 0x5643; // "VC"
    private bool _registered;

    public event Action? Pressed;

    public GlobalHotkey() => CreateHandle(new CreateParams());

    /// <summary>Registers e.g. "F8" or "Ctrl+Shift+F9"; false if the combination is taken or invalid.</summary>
    public bool Register(string? combination)
    {
        Unregister();
        if (!TryParse(combination, out var modifiers, out var key)) return false;
        _registered = RegisterHotKey(Handle, Id, modifiers | 0x4000 /* MOD_NOREPEAT */, (uint)key);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered) UnregisterHotKey(Handle, Id);
        _registered = false;
    }

    public static bool TryParse(string? combination, out uint modifiers, out Keys key)
    {
        modifiers = 0;
        key = Keys.None;
        if (string.IsNullOrWhiteSpace(combination)) return false;
        foreach (var part in combination.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "strg": modifiers |= 0x2; break;
                case "alt": modifiers |= 0x1; break;
                case "shift" or "umschalt": modifiers |= 0x4; break;
                case "win": modifiers |= 0x8; break;
                default:
                    if (!Enum.TryParse(part, ignoreCase: true, out key)) return false;
                    break;
            }
        }
        return key != Keys.None;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && (int)m.WParam == Id) Pressed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        Unregister();
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

/// <summary>
/// Reads the text selected in the foreground application: sends Ctrl+C, reads the clipboard and puts
/// the previous clipboard content back. Works in browsers, Office, PDF viewers etc. without plugins.
/// </summary>
internal static class SelectionReader
{
    /// <returns>Selected text, or null if nothing was copied (no selection / app refused).</returns>
    public static async Task<string?> GetSelectedTextAsync()
    {
        // The user may still hold the hotkey's modifiers; Ctrl+C must not become Ctrl+Alt+C.
        for (var i = 0; i < 40 && AnyModifierDown(); i++) await Task.Delay(25);

        var backup = Backup();
        var before = GetClipboardSequenceNumber();
        SendCtrlC();
        string? text = null;
        for (var i = 0; i < 25; i++)
        {
            await Task.Delay(30);
            if (GetClipboardSequenceNumber() == before) continue;
            await Task.Delay(30); // let the source app finish writing all formats
            text = TryGetText();
            break;
        }
        if (text is not null) Restore(backup);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>Current clipboard text (used when nothing is selected).</summary>
    public static string? TryGetText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (ExternalException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deep copy of the clipboard content in the common formats only. Copying every format 1:1 crashed
    /// in OleFlushClipboard (2026-11-19, Firefox content): private formats can be references into the
    /// source application that must not be re-published. Text, HTML, RTF, CSV, image and file list are
    /// copied as managed values; other formats are not restored.
    /// </summary>
    private static DataObject? Backup()
    {
        try
        {
            var current = Clipboard.GetDataObject();
            if (current is null) return null;
            var copy = new DataObject();
            foreach (var format in new[] { DataFormats.UnicodeText, DataFormats.Text, DataFormats.Html, DataFormats.Rtf, DataFormats.CommaSeparatedValue })
            {
                if (current.GetDataPresent(format, autoConvert: false) && current.GetData(format, autoConvert: false) is string s)
                    copy.SetData(format, s);
            }
            if (current.GetDataPresent(DataFormats.FileDrop, autoConvert: false) && current.GetData(DataFormats.FileDrop, autoConvert: false) is string[] files)
                copy.SetData(DataFormats.FileDrop, files.ToArray());
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
                copy.SetData(DataFormats.Bitmap, new System.Drawing.Bitmap(image));
            return copy;
        }
        catch (Exception ex) when (ex is ExternalException or OutOfMemoryException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void Restore(DataObject? backup)
    {
        try
        {
            if (backup is null || backup.GetFormats().Length == 0) Clipboard.Clear();
            else Clipboard.SetDataObject(backup, copy: true, retryTimes: 5, retryDelay: 50);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            // Clipboard locked by another app – the copied selection simply stays on the clipboard.
        }
    }

    private static bool AnyModifierDown() =>
        (GetAsyncKeyState(0x10) & 0x8000) != 0 || (GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0
        || (GetAsyncKeyState(0x5B) & 0x8000) != 0 || (GetAsyncKeyState(0x5C) & 0x8000) != 0;

    private static void SendCtrlC()
    {
        var inputs = new[]
        {
            Key(0x11, false), Key(0x43, false), Key(0x43, true), Key(0x11, true),
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    private static Input Key(ushort vk, bool up) => new()
    {
        Type = 1,
        U = new InputUnion { Ki = new KeybdInput { Vk = vk, Flags = up ? 0x0002u : 0u } },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeybdInput Ki;
        [FieldOffset(0)] public MouseInput Mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
