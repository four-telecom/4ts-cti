using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using Microsoft.Win32;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Telephony;
using Vodia.Cti.Providers.Vodia;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>
/// tel: links (registered by the installer as ProgID "VodiaCti.Tel" → VodiaCtiTray.exe --tel "%1").
/// A link from a web page never dials on its own: the user confirms every call.
/// </summary>
internal static class TelLinks
{
    public const string ProgId = "VodiaCti.Tel";
    public const string RegisteredName = "4TS CTI";

    /// <summary>Is 4TS CTI the current user's handler for tel: (as chosen in Windows settings)?</summary>
    public static bool IsDefaultHandler()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\tel\UserChoice");
            return string.Equals(key?.GetValue("ProgId") as string, ProgId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens the Windows page where the user picks the tel: app. Windows does not let programs set
    /// default apps themselves. Started through explorer.exe so it also opens non-elevated from the
    /// (elevated) setup wizard.
    /// </summary>
    public static void OpenDefaultAppSettings(IWin32Window? owner)
    {
        var uri = Environment.OSVersion.Version.Build >= 22000
            ? "ms-settings:defaultapps?registeredAppMachine=" + Uri.EscapeDataString(RegisteredName) // Windows 11
            : "ms-settings:defaultapps";
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), uri) { UseShellExecute = false });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(owner, ex.Message, "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public static string SettingsHint => Environment.OSVersion.Version.Build >= 22000
        ? T("In den Einstellungen bei „tel“ (bzw. „TEL“) „4TS CTI“ auswählen.", "In the settings, choose “4TS CTI” for “tel” (or “TEL”).")
        : T("In den Einstellungen ganz unten „Standard-Apps nach Protokoll auswählen“ öffnen und bei „TEL“ „4TS CTI“ auswählen.",
            "In the settings, open “Choose default apps by protocol” at the bottom and choose “4TS CTI” for “TEL”.");

    /// <summary>VodiaCtiTray.exe --tel "tel:+43…": confirm, dial on the configured device, show the dial window.</summary>
    public static int Run(string uri)
    {
        if (!PhoneNumber.TryNormalize(uri, out var number, out var error) || number.TrimStart('+').Length < 2)
        {
            MessageBox.Show(T("Dieser Telefonlink enthält keine gültige Rufnummer:\n", "This phone link does not contain a valid number:\n") + uri + "\n\n" + error,
                "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }
        var device = DialPreference.Effective;
        using (var confirm = new TelConfirmForm(number, device))
        {
            if (confirm.ShowDialog() != DialogResult.OK) return 1;
        }
        // Normally the running tray app takes over (same device handling as F8: hidden web phone, …).
        if (DialRequestServer.TryForward(number)) return 0;
        var (ok, message) = DialAsync(number, device).GetAwaiter().GetResult();
        if (!ok)
        {
            MessageBox.Show(T("Anruf fehlgeschlagen: ", "Call failed: ") + message, "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        // The running tray instance opens its dial window: call state and "Hang up".
        if (EventWaitHandle.TryOpenExisting(Program.ShowEventName, out var show))
        {
            using (show) show.Set();
        }
        return 0;
    }

    /// <summary>Fallback when the tray app is not running.</summary>
    private static async Task<(bool Ok, string Message)> DialAsync(string number, DialDevice device)
    {
        if (device == DialDevice.VodiaApp) return await VodiaPhoneApp.DialAsync(number);
        if (device == DialDevice.Browser)
        {
            var config = SetupService.LoadExisting();
            if (config is null || !Uri.TryCreate(config.Pbx.Server, UriKind.Absolute, out var server))
                return (false, T("4TS CTI ist noch nicht eingerichtet.", "4TS CTI is not set up yet."));
            try
            {
                Process.Start(new ProcessStartInfo((await Dialer.BrowserDialUrlAsync(server, number)).AbsoluteUri) { UseShellExecute = true });
                return (true, "");
            }
            catch (Win32Exception ex)
            {
                return (false, ex.Message);
            }
        }
        try
        {
            var timeout = TimeSpan.FromSeconds(10);
            await using var client = await VctiClient.ConnectAsync(null, "tel-link", timeout);
            // The agent lists only the lines of this Windows user (terminal server).
            var lines = await client.RequestAsync(VctiProtocol.Commands.Lines, [], timeout);
            var count = lines.IsSuccess && lines.Values.Length > 0 && int.TryParse(lines.Values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            if (count == 0 || lines.Values.Length < 2) return (false, UiText.StatusText("NOLINE"));
            var r = await client.RequestAsync(VctiProtocol.Commands.Dial, [lines.Values[1], number, Guid.NewGuid().ToString("N")], timeout);
            return (r.IsSuccess, r.IsSuccess ? "" : string.Join(" ", r.Values));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException)
        {
            return (false, UiText.StatusText("AGENTDOWN"));
        }
    }
}

/// <summary>
/// "Call +43 …?" confirmation for tel: links (and optionally F8). Keyboard input is ignored and "Call" is disabled
/// for a short arming delay after the dialog appears: a web page could otherwise time the link so that a key the
/// user is already pressing (Enter/Space) confirms a call the user never looked at.
/// </summary>
internal sealed class TelConfirmForm : Form
{
    internal static readonly TimeSpan ArmingDelay = TimeSpan.FromMilliseconds(800);
    /// <summary>A TAPI call waits for this answer; unanswered, the dialog cancels itself (the agent gives up after 30 s).</summary>
    internal static readonly TimeSpan TapiTimeout = TimeSpan.FromSeconds(15);
    private bool _armed;

    /// <param name="autoCancel">Closes with "Cancel" after this time (no call).</param>
    public TelConfirmForm(string number, DialDevice device, string? heading = null, TimeSpan? autoCancel = null)
    {
        if (autoCancel is { } limit)
        {
            var expire = new System.Windows.Forms.Timer { Interval = (int)limit.TotalMilliseconds };
            expire.Tick += (_, _) =>
            {
                expire.Stop();
                DialogResult = DialogResult.Cancel;
            };
            Shown += (_, _) => expire.Start();
            FormClosed += (_, _) => expire.Dispose();
        }
        Responsive.EnableDpiScaling(this);
        Load += (_, _) => Responsive.FitToScreen(this);
        Text = T("4TS CTI – Anrufen", "4TS CTI – Call");
        Icon = Branding.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        Font = SystemFonts.MessageBoxFont!;
        BackColor = Color.White;
        ClientSize = new Size(420, 210);

        var title = new Label { Text = heading ?? T("Telefonlink anrufen", "Call phone link"), Font = new Font(Font.FontFamily, 12f, FontStyle.Bold) };
        var header = Branding.Header(title, 52);
        var num = new Label { Text = number, Font = new Font(Font.FontFamily, 16f, FontStyle.Bold), AutoSize = true, Location = new Point(24, 72) };
        var via = new Label
        {
            Text = device switch
            {
                DialDevice.Browser => T("über das Vodia-Webtelefon (Headset am PC)", "via the Vodia web phone (headset on the PC)"),
                DialDevice.VodiaApp => T("über die Vodia Phone App", "via the Vodia Phone app"),
                _ => T("über Ihr Tischtelefon – es klingelt zuerst Ihr Telefon", "via your desk phone – your phone rings first"),
            },
            AutoSize = true, ForeColor = SystemColors.GrayText, Location = new Point(26, 108),
        };
        var call = new Button { Text = T("Anrufen", "Call"), DialogResult = DialogResult.OK, Size = new Size(110, 30), Location = new Point(176, 160), Enabled = false };
        var cancel = new Button { Text = T("Abbrechen", "Cancel"), DialogResult = DialogResult.Cancel, Size = new Size(110, 30), Location = new Point(292, 160) };
        Controls.AddRange([num, via, call, cancel, header]);
        CancelButton = cancel;
        var arm = new System.Windows.Forms.Timer { Interval = (int)ArmingDelay.TotalMilliseconds };
        arm.Tick += (_, _) =>
        {
            arm.Stop();
            arm.Dispose();
            _armed = true;
            call.Enabled = true;
            AcceptButton = call;
            call.Focus();
        };
        Shown += (_, _) => { Activate(); ActiveControl = null; arm.Start(); };
    }

    /// <summary>True once the dialog accepts keyboard input.</summary>
    internal bool Armed => _armed;

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) => !_armed && keyData != Keys.Escape || base.ProcessCmdKey(ref msg, keyData);

    protected override bool ProcessDialogKey(Keys keyData) => !_armed && keyData != Keys.Escape || base.ProcessDialogKey(keyData);
}
