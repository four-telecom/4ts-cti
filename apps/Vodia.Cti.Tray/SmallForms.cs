using System.Drawing;
using Vodia.Cti.Core.Telephony;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>Per-user options: notifications and CRM link for incoming calls.</summary>
internal sealed class OptionsForm : Form
{
    public OptionsForm(UserSettings settings)
    {
        Responsive.EnableDpiScaling(this);
        Text = T("4TS CTI – Optionen", "4TS CTI – Options");
        Icon = Branding.AppIcon;
        // Resizable; content scrolls, OK/Cancel stay docked at the bottom – usable on any screen size.
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont!;
        MinimumSize = new Size(420, 300);

        // Dial device: machine default (installer) or a personal choice.
        var machine = DialPreference.ReadMachine() ?? DialDevice.DeskPhone;
        var user = DialPreference.ReadUser();
        if (!DialPreference.VodiaAppSupported)
        {
            if (machine == DialDevice.VodiaApp) machine = DialDevice.DeskPhone;
            if (user == DialDevice.VodiaApp) user = DialDevice.DeskPhone;
        }
        var machineName = machine switch { DialDevice.Browser => T("Browser", "browser"), DialDevice.VodiaApp => T("Vodia Phone App", "Vodia Phone app"), _ => T("Tischtelefon", "desk phone") };
        var devDefault = new RadioButton { Text = T($"Standard dieses Computers ({machineName})", $"Default of this computer ({machineName})"), AutoSize = true, Checked = user is null };
        var devDesk = new RadioButton { Text = T("Tischtelefon – es klingelt zuerst Ihr Telefon, nach dem Abheben wird verbunden", "Desk phone – your phone rings first, the call connects when you pick up"), AutoSize = true, Checked = user == DialDevice.DeskPhone };
        var devBrowser = new RadioButton { Text = T("Browser – Vodia-Webtelefon mit Headset am PC (einmal im Browser anmelden)", "Browser – Vodia web phone with a headset on the PC (log in once in the browser)"), AutoSize = true, Checked = user == DialDevice.Browser };
        var devices = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var appInstalled = VodiaPhoneApp.IsInstalled;
        var devApp = new RadioButton
        {
            Text = appInstalled ? T("Vodia Phone App – das Gespräch läuft in der Vodia-App am PC", "Vodia Phone app – the call runs in the Vodia app on the PC")
                                : T("Vodia Phone App (nicht installiert – Microsoft Store: „Vodia Phone“)", "Vodia Phone app (not installed – Microsoft Store: “Vodia Phone”)"),
            AutoSize = true, Checked = user == DialDevice.VodiaApp, Enabled = appInstalled || user == DialDevice.VodiaApp,
        };
        devApp.Visible = DialPreference.VodiaAppSupported;
        devices.Controls.AddRange([devDefault, devDesk, devBrowser, devApp]);

        var hotkeyOn = new CheckBox { Text = T("Markierte Rufnummer mit dieser Taste sofort wählen (in jedem Programm, auch im Browser):", "Dial the selected number with this key right away (in any program, also in the browser):"), AutoSize = true, Checked = settings.HotkeyEnabled };
        var hotkey = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
        string[] keys = ["F6", "F7", "F8", "F9", "F10", "F11", "F12", "Ctrl+F8", "Ctrl+F9", "Ctrl+Shift+D", "Ctrl+Alt+W"];
        hotkey.Items.AddRange(keys);
        hotkey.SelectedItem = keys.Contains(settings.Hotkey) ? settings.Hotkey : "F8";
        hotkey.Enabled = hotkeyOn.Checked;
        var confirmHotkey = new CheckBox
        {
            Text = T("Vor dem Wählen mit der Taste nachfragen (schützt davor, dass eine Webseite die kopierte Nummer austauscht)",
                     "Ask before dialing with the key (protects against a web page swapping the copied number)"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.ConfirmHotkeyDial, Enabled = hotkeyOn.Checked,
        };
        hotkeyOn.CheckedChanged += (_, _) => { hotkey.Enabled = hotkeyOn.Checked; confirmHotkey.Enabled = hotkeyOn.Checked; };

        var notify = new CheckBox { Text = T("Benachrichtigung bei eingehenden Anrufen anzeigen", "Show a notification for incoming calls"), AutoSize = true, Checked = settings.NotifyIncoming };
        var url = new TextBox { Width = 440, Text = settings.IncomingCallUrl ?? "" };
        var ok = new Button { Text = "OK", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = T("Abbrechen", "Cancel"), AutoSize = true, DialogResult = DialogResult.Cancel };
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var autoStart = new CheckBox
        {
            Text = T("4TS CTI beim Windows-Start automatisch starten", "Start 4TS CTI automatically with Windows"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.AutoStart, Margin = new Padding(3, 3, 3, 12),
        };
        layout.Controls.Add(autoStart);
        layout.Controls.Add(new Label { Text = T("Telefonieren über:", "Place calls via:"), AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
        layout.Controls.Add(devices);
        var syncApp = new CheckBox
        {
            Text = T("Bei „Vodia Phone App“: „Gespräche führen“ im Vodia-Konto automatisch auf „In dieser App“ stellen (gilt für alle Vodia-Apps dieser Nebenstelle; die App danach neu starten)",
                     "With “Vodia Phone app”: set “Handle calls” in the Vodia account to “in this app” (applies to all Vodia apps of this extension; restart the app afterwards)"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.SyncAppPreference, Margin = new Padding(3, 6, 3, 3),
        };
        var tapiVia = new CheckBox
        {
            Text = T("Auch Anrufe aus Outlook und anderen TAPI-Programmen über Browser bzw. Vodia Phone App führen (ausgeschaltet: immer über das Tischtelefon)",
                     "Also place calls from Outlook and other TAPI programs via the browser or Vodia Phone app (off: always via the desk phone)"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.TapiViaDialDevice, Margin = new Padding(3, 6, 3, 3),
        };
        layout.Controls.Add(tapiVia);
        layout.Controls.Add(syncApp);
        layout.Controls.Add(new Label { Text = T("Wähltaste (Click-to-Dial):", "Dial hotkey (click-to-dial):"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) });
        layout.Controls.Add(hotkeyOn);
        layout.Controls.Add(hotkey);
        layout.Controls.Add(confirmHotkey);
        layout.Controls.Add(new Label { Text = T("Vodia-CTI-Fenster:", "4TS CTI window:"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) });
        var showDial = new CheckBox
        {
            Text = T("Wählfenster automatisch anzeigen (Taste ohne markierte Nummer, Anrufe über den Browser)",
                     "Show the dial window automatically (hotkey without a selected number, calls via the browser)"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.ShowDialWindow,
        };
        layout.Controls.Add(showDial);
        var showIncoming = new CheckBox
        {
            Text = T("Anruffenster bei eingehenden Anrufen anzeigen (Klick auf das Fenster hebt ab)",
                     "Show a call window for incoming calls (clicking the window answers)"),
            AutoSize = true, MaximumSize = new Size(560, 0), Checked = settings.ShowIncomingWindow,
        };
        layout.Controls.Add(new Label
        {
            Text = T("Ausgeschaltet: Linksklick auf das Symbol wechselt nur „Telefonieren über“. Wählfenster und alle anderen Funktionen über Rechtsklick.",
                     "Off: left click on the icon only switches “Place calls via”. Dial window and all other functions via right click."),
            AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText,
        });
        showIncoming.Margin = new Padding(3, 8, 3, 3);
        layout.Controls.Add(showIncoming);
        layout.Controls.Add(new Label { Text = T("Telefonlinks auf Webseiten (tel:):", "Phone links on web pages (tel:):"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) });
        var telState = new Label
        {
            AutoSize = true, MaximumSize = new Size(560, 0),
            Text = TelLinks.IsDefaultHandler() ? T("✔ Telefonlinks öffnen 4TS CTI.", "✔ Phone links open 4TS CTI.") : T("Telefonlinks öffnen derzeit ein anderes Programm.", "Phone links currently open another program."),
        };
        var telButton = new Button { Text = T("Windows-Einstellung öffnen …", "Open Windows setting …"), AutoSize = true };
        telButton.Click += (_, _) => { TelLinks.OpenDefaultAppSettings(this); telState.Text = TelLinks.SettingsHint; };
        layout.Controls.Add(telState);
        layout.Controls.Add(telButton);
        layout.Controls.Add(new Label { Text = T("Benachrichtigungen:", "Notifications:"), AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 14, 3, 3) });
        layout.Controls.Add(notify);
        layout.Controls.Add(new Label { Text = T("Beim Klick auf die Benachrichtigung diese Adresse öffnen (z. B. CRM-Suche):", "On clicking the notification open this address (e.g. CRM search):"), AutoSize = true, Margin = new Padding(3, 12, 3, 3) });
        layout.Controls.Add(url);
        layout.Controls.Add(new Label { Text = T("Platzhalter: {number}, {name}   Beispiel: https://crm.firma.at/suche?tel={number}", "Placeholders: {number}, {name}   Example: https://crm.company.com/search?phone={number}"), AutoSize = true, ForeColor = SystemColors.GrayText });
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16, 12, 16, 8) };
        content.Controls.Add(layout);
        Responsive.WrapTextToWidth(content);
        var buttons = Responsive.ButtonBar(cancel, ok);
        Controls.Add(content);
        Controls.Add(buttons);
        Load += (_, _) =>
        {
            // Preferred size = full content + button bar; then never larger than the screen.
            var pref = layout.GetPreferredSize(Size.Empty);
            ClientSize = new Size(pref.Width + content.Padding.Horizontal + SystemInformation.VerticalScrollBarWidth,
                                  pref.Height + content.Padding.Vertical + buttons.GetPreferredSize(Size.Empty).Height);
            Responsive.FitToScreen(this);
        };
        AcceptButton = ok;
        CancelButton = cancel;
        FormClosing += (_, e) =>
        {
            if (DialogResult != DialogResult.OK) return;
            var u = url.Text.Trim();
            if (u.Length > 0 && !(Uri.TryCreate(u.Replace("{number}", "1").Replace("{name}", "x"), UriKind.Absolute, out var parsed) && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)))
            {
                MessageBox.Show(this, T("Bitte eine http(s)-Adresse eingeben.", "Please enter an http(s) address."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                e.Cancel = true;
                return;
            }
            try
            {
                DialPreference.WriteUser(devDesk.Checked ? DialDevice.DeskPhone : devBrowser.Checked ? DialDevice.Browser : devApp.Checked ? DialDevice.VodiaApp : null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            settings.SyncAppPreference = syncApp.Checked;
            settings.TapiViaDialDevice = tapiVia.Checked;
            settings.AutoStart = autoStart.Checked;
            settings.ShowDialWindow = showDial.Checked;
            settings.ShowIncomingWindow = showIncoming.Checked;
            settings.HotkeyEnabled = hotkeyOn.Checked;
            settings.ConfirmHotkeyDial = confirmHotkey.Checked;
            settings.Hotkey = hotkey.SelectedItem as string ?? "F8";
            settings.NotifyIncoming = notify.Checked;
            settings.IncomingCallUrl = u.Length == 0 ? null : u;
            settings.Save();
        };
    }
}
