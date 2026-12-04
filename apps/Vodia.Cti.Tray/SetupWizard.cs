using System.Drawing;
using System.Runtime.Versioning;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Telephony;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>
/// Guided setup (runs elevated). Two modes:
///  • workstation: PBX → extension/login → password → test → finish
///  • terminal server: PBX → admin account → table Windows user ↔ extension → admin password → test (every line) → finish
/// Nothing is saved before the connection test succeeded.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SetupWizard : Form
{
    private enum Step { Welcome, Mode, Pbx, Extension, Admin, Users, Password, Test, Operation, Finish }

    private readonly string? _userSid;
    private readonly CtiConfiguration? _existing;
    private readonly Dictionary<Step, Panel> _pages = new();
    private int _pos;

    // mode
    private readonly RadioButton _modeSingle = new() { AutoSize = true, Checked = true };
    private readonly RadioButton _modeMulti = new() { AutoSize = true };
    // pbx
    private readonly TextBox _server = new() { Width = 320 };
    private readonly TextBox _domain = new() { Width = 320 };
    // single extension
    private readonly TextBox _extension = new() { Width = 120 };
    private readonly RadioButton _authUser = new() { AutoSize = true, Checked = true };
    private readonly RadioButton _authDelegated = new() { AutoSize = true };
    private readonly RadioButton _authBasic = new() { AutoSize = true };
    private readonly TextBox _user = new() { Width = 220 };
    private readonly Label _userLabel = new() { AutoSize = true };
    private readonly TextBox _lineName = new() { Width = 320 };
    // terminal server
    private readonly RadioButton _tsDelegated = new() { AutoSize = true, Checked = true };
    private readonly RadioButton _tsBasic = new() { AutoSize = true };
    private readonly TextBox _adminUser = new() { Width = 220 };
    private readonly DataGridView _grid = new()
    {
        Width = 560, Height = 210, AllowUserToAddRows = true, AllowUserToDeleteRows = true, RowHeadersWidth = 24,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SystemColors.Window,
    };
    // password / test / finish
    private readonly Label _passwordLabel = new() { AutoSize = true };
    private readonly TextBox _password = new() { Width = 220, UseSystemPasswordChar = true };
    private readonly Label _passwordHint = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
    private readonly Label _testResult = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
    private readonly Button _retest = new() { AutoSize = true };
    private readonly Label _summary = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
    private readonly CheckBox _restartTapi = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
    // operation (hotkey = settings of the signed-in user). The dial device is not asked here:
    // every user switches it with one click on the tray icon.
    private readonly Label _deviceNote = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
    private readonly CheckBox _hotkeyOn = new() { AutoSize = true, Checked = true };
    private readonly ComboBox _hotkey = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly Label _hotkeyNote = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(560, 0) };
    private readonly Button _telButton = new() { AutoSize = true };
    private readonly Label _telState = new() { AutoSize = true, MaximumSize = new Size(560, 0) };
    // frame
    private readonly Button _back = new() { AutoSize = true };
    private readonly Button _next = new() { AutoSize = true };
    private readonly Button _cancel = new() { AutoSize = true };
    private readonly Label _title = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 13f, FontStyle.Bold) };
    private readonly Panel _host = new() { Dock = DockStyle.Fill, Padding = new Padding(24, 8, 24, 8) };

    private CtiConfiguration? _built;
    private bool _testOk;
    private bool _hasStoredPassword;

    private bool Multi => _modeMulti.Checked;

    private IReadOnlyList<Step> Sequence => Multi
        ? [Step.Welcome, Step.Mode, Step.Pbx, Step.Admin, Step.Users, Step.Password, Step.Test, Step.Operation, Step.Finish]
        : [Step.Welcome, Step.Mode, Step.Pbx, Step.Extension, Step.Password, Step.Test, Step.Operation, Step.Finish];

    private Step Current => Sequence[_pos];

    public SetupWizard(string? userSid)
    {
        _userSid = userSid;
        _existing = SetupService.LoadExisting();
        Responsive.EnableDpiScaling(this);
        Text = T("4TS CTI – Einrichtung", "4TS CTI – Setup");
        Icon = Branding.AppIcon;
        StartPosition = FormStartPosition.CenterScreen;
        // Resizable; header and buttons docked, page content scrolls and wraps – usable on any screen size.
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ClientSize = new Size(660, 470);
        MinimumSize = new Size(480, 360);
        Font = SystemFonts.MessageBoxFont!;
        Load += (_, _) => Responsive.FitToScreen(this);

        _modeSingle.Text = T("Dieser Arbeitsplatz – eine Nebenstelle für den angemeldeten Benutzer", "This workstation – one extension for the signed-in user");
        _modeMulti.Text = T("Terminalserver – mehrere Windows-Benutzer, jeder mit eigener Nebenstelle", "Terminal server – several Windows users, each with their own extension");
        _authUser.Text = T("Konto der Nebenstelle (empfohlen)", "Extension account (recommended)");
        _authDelegated.Text = T("Admin-Konto erzeugt Sitzung für die Nebenstelle", "Admin account creates a session for the extension");
        _authBasic.Text = T("Admin-Konto mit Basic-Auth", "Admin account with Basic auth");
        _tsDelegated.Text = T("Admin-Konto erzeugt Sitzungen für die Nebenstellen (empfohlen)", "Admin account creates sessions for the extensions (recommended)");
        _tsBasic.Text = T("Admin-Konto mit Basic-Auth", "Admin account with Basic auth");
        _retest.Text = T("Erneut testen", "Test again");
        _back.Text = T("< Zurück", "< Back");
        _cancel.Text = T("Abbrechen", "Cancel");
        _restartTapi.Text = T("Telefoniedienst jetzt neu starten, damit TAPI-Programme die Leitungen sofort sehen (VPN-/Einwahlverbindungen werden dabei kurz unterbrochen)",
            "Restart the Telephony service now so TAPI applications see the lines immediately (VPN/dial-up connections are briefly interrupted)");
        _grid.Columns.Add("user", T("Windows-Benutzer (DOMÄNE\\name, mehrere mit Komma)", "Windows user (DOMAIN\\name, several with comma)"));
        _grid.Columns.Add("ext", T("Nebenstelle", "Extension"));
        _grid.Columns.Add("name", T("Leitungsname (optional)", "Line name (optional)"));
        _grid.Columns[0].FillWeight = 50;
        _grid.Columns[1].FillWeight = 18;
        _grid.Columns[2].FillWeight = 32;

        Prefill();
        BuildPages();

        var buttons = Responsive.ButtonBar(_cancel, _next, _back);
        var header = Branding.Header(_title);
        var help = new LinkLabel { Text = T("Hilfe", "Help"), AutoSize = true, Margin = new Padding(12, 10, 3, 3) };
        help.LinkClicked += (_, _) => Branding.OpenHelp(this, "einrichtung");
        buttons.Controls.Add(help);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.F1) Branding.OpenHelp(this, "einrichtung"); };
        Controls.Add(_host);
        Controls.Add(buttons);
        Controls.Add(header);

        _back.Click += (_, _) => GoTo(_pos - 1);
        _next.Click += async (_, _) => await NextAsync();
        _cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _retest.Click += async (_, _) => await RunTestAsync();
        _authUser.CheckedChanged += (_, _) => UpdateAuthLabels();
        _authDelegated.CheckedChanged += (_, _) => UpdateAuthLabels();
        _server.Leave += (_, _) => { if (_domain.Text.Length == 0) _domain.Text = SetupPlanner.SuggestDomain(_server.Text); };
        _extension.TextChanged += (_, _) => { if (_lineName.Tag is null) _lineName.Text = $"Vodia Extension {_extension.Text.Trim()}"; };
        _lineName.KeyPress += (_, _) => _lineName.Tag = "edited";
        GoTo(0);
    }

    private void Prefill()
    {
        if (_existing is null) return;
        _server.Text = _existing.Pbx.Server;
        _domain.Text = _existing.Pbx.Domain;
        if (_existing.IsMultiLine)
        {
            _modeMulti.Checked = true;
            _tsBasic.Checked = _existing.Pbx.Auth == AuthMethod.Basic;
            _adminUser.Text = _existing.Pbx.Username ?? "";
            foreach (var l in _existing.Lines)
                _grid.Rows.Add(string.Join(", ", l.UserSids.Select(SetupService.SidToName)), l.Extension, l.LineName ?? "");
            return;
        }
        _extension.Text = _existing.Pbx.Extension;
        _user.Text = _existing.Pbx.Username ?? "";
        _authUser.Checked = _existing.Pbx.Auth == AuthMethod.UserSession;
        _authDelegated.Checked = _existing.Pbx.Auth == AuthMethod.AdminDelegatedSession;
        _authBasic.Checked = _existing.Pbx.Auth == AuthMethod.Basic;
        _lineName.Text = _existing.EffectiveLineName;
        _lineName.Tag = "edited";
    }

    private void BuildPages()
    {
        _pages[Step.Welcome] = Page(T("Willkommen", "Welcome"),
            Para(T("Dieser Assistent verbindet diesen Computer mit der Vodia-Telefonanlage.\n\n" +
                   "Danach können Sie aus Programmen (CRM, Outlook, Windows-Wählhilfe) und über das Symbol in der Taskleiste anrufen, " +
                   "und eingehende Anrufe werden angezeigt.\n\nSie benötigen: die Adresse der Telefonanlage, die Nebenstelle(n) und das passende Passwort.",
                   "This assistant connects this computer to the Vodia PBX.\n\n" +
                   "Afterwards you can place calls from applications (CRM, Outlook, Windows dialer) and from the taskbar icon, " +
                   "and incoming calls are shown.\n\nYou need: the PBX address, the extension(s) and the matching password.")));

        _pages[Step.Mode] = Page(T("Betriebsart", "Mode"), _modeSingle, _modeMulti,
            Para(T("Terminalserver: Jeder Windows-Benutzer bekommt seine eigene Nebenstelle. In der Taskleisten-App sieht und steuert jeder nur seine Nebenstelle. " +
                   "In TAPI-Programmen (z. B. CRM) wählt jeder Benutzer einmal seine Leitung aus – Windows bietet für lokale Terminalserver-Sitzungen keine Leitungsfilterung pro Benutzer.",
                   "Terminal server: every Windows user gets their own extension. In the taskbar app everyone sees and controls only their own extension. " +
                   "In TAPI applications (e.g. CRM) each user selects their line once – Windows offers no per-user line filtering for local terminal-server sessions.")));

        _pages[Step.Pbx] = Page(T("Telefonanlage", "Phone system"),
            Row(T("Adresse der Telefonanlage:", "PBX address:"), _server, T("z. B. pbx.firma.at oder https://pbx.firma.at", "e.g. pbx.company.com or https://pbx.company.com")),
            Row(T("Mandant / Domain:", "Tenant / domain:"), _domain, T("meist gleich dem Hostnamen der Anlage", "usually the PBX host name")));

        _pages[Step.Extension] = Page(T("Nebenstelle und Anmeldung", "Extension and login"),
            Row(T("Nebenstelle:", "Extension:"), _extension, null),
            Row(T("Anmeldung:", "Login:"), Stack(_authUser, _authDelegated, _authBasic), null),
            RowWithLabel(_userLabel, _user),
            Row(T("Name der Telefonleitung:", "Phone line name:"), _lineName, T("so erscheint die Leitung in TAPI-Programmen", "as shown in TAPI applications")));

        _pages[Step.Admin] = Page(T("Admin-Konto der Telefonanlage", "PBX admin account"),
            Para(T("Für den Terminalserver meldet sich der Dienst mit einem Admin- bzw. Mandanten-Admin-Konto an und erzeugt daraus die Sitzungen aller Nebenstellen. " +
                   "Die Benutzer brauchen dadurch keine eigenen Passwörter. In der Telefonanlage muss für dieses Konto der API-Zugriff erlaubt sein (Settings → Security → Login).",
                   "On a terminal server the service logs in with an admin or tenant-admin account and creates the sessions of all extensions from it, so users need no passwords. " +
                   "API access must be enabled for this account on the PBX (Settings → Security → Login).")),
            Row(T("Anmeldeverfahren:", "Login method:"), Stack(_tsDelegated, _tsBasic), null),
            Row(T("Admin-Konto:", "Admin account:"), _adminUser, null));

        _pages[Step.Users] = Page(T("Benutzer und Nebenstellen", "Users and extensions"),
            Para(T("Ordnen Sie jeder Nebenstelle die Windows-Benutzer zu, die sie verwenden dürfen.", "Assign the Windows users allowed to use each extension.")),
            _grid);

        _pages[Step.Password] = Page(T("Passwort", "Password"), RowWithLabel(_passwordLabel, _password), _passwordHint);
        _pages[Step.Test] = Page(T("Verbindungstest", "Connection test"), _testResult, _retest);
        _deviceNote.Text = T("Tischtelefon, Browser oder Vodia Phone App: jederzeit mit einem Linksklick auf das 4TS-CTI-Symbol in der Taskleiste umschalten. " +
                             "Ohne Auswahl wird über das Tischtelefon telefoniert.",
                             "Desk phone, browser or Vodia Phone app: switch at any time with a left click on the Vodia icon in the taskbar. " +
                             "Without a choice, calls go via the desk phone.");
        _hotkeyOn.Text = T("Markierte Rufnummer mit dieser Taste sofort wählen (in jedem Programm, auch im Browser):", "Dial the selected number with this key right away (in any program, also in the browser):");
        _hotkey.Items.AddRange(["F6", "F7", "F8", "F9", "F10", "F11", "F12", "Ctrl+F8", "Ctrl+F9", "Ctrl+Shift+D", "Ctrl+Alt+W"]);
        _hotkeyOn.CheckedChanged += (_, _) => _hotkey.Enabled = _hotkeyOn.Checked;
        _telButton.Text = T("Telefonlinks (tel:) mit 4TS CTI öffnen …", "Open phone links (tel:) with 4TS CTI …");
        _telButton.Click += (_, _) => { TelLinks.OpenDefaultAppSettings(this); _telState.Text = TelLinks.SettingsHint; };
        var settings = UserSettings.Load();
        _hotkeyOn.Checked = settings.HotkeyEnabled;
        _hotkey.SelectedItem = _hotkey.Items.Contains(settings.Hotkey) ? settings.Hotkey : "F8";
        _hotkey.Enabled = _hotkeyOn.Checked;
        _pages[Step.Operation] = Page(T("Bedienung", "Operation"),
            Row(T("Telefonieren über:", "Place calls via:"), _deviceNote, null),
            Row(T("Wähltaste (Click-to-Dial):", "Dial hotkey (click-to-dial):"), Stack(_hotkeyOn, _hotkey, _hotkeyNote), null),
            Row(T("Telefonlinks auf Webseiten (tel:):", "Phone links on web pages (tel:):"), Stack(_telButton, _telState), null));

        _pages[Step.Finish] = Page(T("Fertigstellen", "Finish"), _summary, _restartTapi);
        UpdateAuthLabels();
    }

    private void UpdateAuthLabels() =>
        _userLabel.Text = _authUser.Checked ? T("Anmeldename (meist die Nebenstelle):", "Login name (usually the extension):") : T("Admin-Konto:", "Admin account:");

    private void GoTo(int pos)
    {
        _pos = Math.Clamp(pos, 0, Sequence.Count - 1);
        _host.Controls.Clear();
        var page = _pages[Current];
        _host.Controls.Add(page);
        _title.Text = (string)page.Tag!;
        _back.Enabled = _pos > 0;
        _next.Text = Current == Step.Finish ? T("Fertigstellen", "Finish") : T("Weiter >", "Next >");
        _next.Enabled = Current != Step.Test || _testOk;
        AcceptButton = Current == Step.Users ? null : _next; // Enter edits grid cells there
        switch (Current)
        {
            case Step.Operation:
                _hotkeyNote.Text = IsSignedInUser
                    ? T("Die Taste gilt für Ihren Windows-Benutzer; andere Benutzer haben F8, änderbar unter Optionen.", "The key applies to your Windows user; other users get F8, changeable in the options.")
                    : T("Die Einrichtung läuft unter einem anderen Administrator-Konto: Die Taste wird hier nicht gespeichert, jeder Benutzer hat F8 (änderbar unter Optionen).",
                        "Setup runs under another administrator account: the key is not saved here, every user gets F8 (changeable in the options).");
                _hotkeyOn.Enabled = IsSignedInUser;
                _hotkey.Enabled = IsSignedInUser && _hotkeyOn.Checked;
                _telButton.Enabled = IsSignedInUser;
                _telState.ForeColor = SystemColors.ControlText;
                _telState.Text = !IsSignedInUser
                    ? T("Jeder Benutzer wählt das selbst: 4TS CTI → Optionen → Telefonlinks.", "Each user chooses this: 4TS CTI → Options → Phone links.")
                    : TelLinks.IsDefaultHandler()
                        ? T("✔ Telefonlinks öffnen bereits 4TS CTI.", "✔ Phone links already open 4TS CTI.")
                        : T("Windows lässt Programme die Standard-App nicht selbst festlegen. Der Knopf öffnet die passende Windows-Einstellung.",
                            "Windows does not let programs set the default app themselves. The button opens the matching Windows setting.");
                break;
            case Step.Password:
                _hasStoredPassword = _built is not null && SetupService.HasStoredPassword(_built);
                _passwordLabel.Text = Multi ? T("Passwort des Admin-Kontos:", "Password of the admin account:") : T("Passwort:", "Password:");
                _passwordHint.Text = _hasStoredPassword
                    ? T("Es ist bereits ein Passwort gespeichert. Leer lassen, um es beizubehalten.", "A password is already stored. Leave empty to keep it.")
                    : Multi
                        ? T("Es wird verschlüsselt auf diesem Server gespeichert.", "It is stored encrypted on this server.")
                        : T("Das Web-Passwort der Nebenstelle (wie bei der Anmeldung im Browser). Es wird verschlüsselt auf diesem Computer gespeichert.",
                            "The web password of the extension (as used in the browser). It is stored encrypted on this computer.");
                _password.Focus();
                break;
            case Step.Finish:
                var lines = _built!.EffectiveLines;
                var list = string.Join("\n", lines.Take(12).Select(l => $"  {l.Extension}  –  {l.EffectiveLineName}" +
                    "  (" + string.Join(", ", l.UserSids.Select(SetupService.SidToName)) + ")")); // who gets access – always shown
                if (lines.Count > 12) list += $"\n  … +{lines.Count - 12}";
                _summary.Text = T($"Die Einstellungen werden jetzt gespeichert:\n\n  Anlage: {_built.Pbx.Server} ({_built.Pbx.Domain})\n{list}\n\nDer Hintergrunddienst übernimmt die Einstellungen automatisch.",
                                  $"The settings will now be saved:\n\n  PBX: {_built.Pbx.Server} ({_built.Pbx.Domain})\n{list}\n\nThe background service picks them up automatically.");
                _restartTapi.Checked = _existing is null || !_existing.EffectiveLines.Select(l => (l.Extension, l.EffectiveLineName))
                    .SequenceEqual(lines.Select(l => (l.Extension, l.EffectiveLineName)));
                break;
        }
    }

    private async Task NextAsync()
    {
        switch (Current)
        {
            case Step.Pbx when string.IsNullOrWhiteSpace(_server.Text):
                Warn(T("Bitte die Adresse der Telefonanlage eingeben.", "Please enter the PBX address."));
                return;
            case Step.Pbx when _domain.Text.Length == 0:
                _domain.Text = SetupPlanner.SuggestDomain(_server.Text);
                break;
            case Step.Extension:
                var auth = _authDelegated.Checked ? AuthMethod.AdminDelegatedSession : _authBasic.Checked ? AuthMethod.Basic : AuthMethod.UserSession;
                var (config, errors) = SetupPlanner.Build(SetupService.LoadExisting(), new SetupRequest(_server.Text, _domain.Text, _extension.Text, auth, _user.Text, _lineName.Text, _userSid));
                if (!Accept(config, errors)) return;
                break;
            case Step.Admin when string.IsNullOrWhiteSpace(_adminUser.Text):
                Warn(T("Bitte das Admin-Konto eingeben.", "Please enter the admin account."));
                return;
            case Step.Users:
                if (!BuildMultiFromGrid()) return;
                break;
            case Step.Password when _password.Text.Length == 0 && !_hasStoredPassword:
                Warn(T("Bitte das Passwort eingeben.", "Please enter the password."));
                return;
            case Step.Password:
                GoTo(_pos + 1);
                await RunTestAsync();
                return;
            case Step.Finish:
                await FinishAsync();
                return;
        }
        GoTo(_pos + 1);
    }

    private bool Accept(CtiConfiguration config, IReadOnlyList<string> errors)
    {
        if (errors.Count > 0)
        {
            Warn(T("Bitte die Eingaben prüfen:", "Please check your input:") + "\n\n• " + string.Join("\n• ", errors));
            return false;
        }
        _built = config;
        return true;
    }

    /// <summary>Reads the user table, resolves Windows accounts to SIDs and writes canonical names back.</summary>
    private bool BuildMultiFromGrid()
    {
        _grid.EndEdit();
        var assignments = new List<LineAssignment>();
        var problems = new List<string>();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.IsNewRow) continue;
            var users = (row.Cells[0].Value as string ?? "").Trim();
            var ext = (row.Cells[1].Value as string ?? "").Trim();
            var name = (row.Cells[2].Value as string ?? "").Trim();
            if (users.Length == 0 && ext.Length == 0 && name.Length == 0) continue;
            var sids = new List<string>();
            var canonical = new List<string>();
            foreach (var u in users.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var resolved = SetupService.ResolveUser(u);
                if (resolved is null) problems.Add(T($"Windows-Benutzer „{u}“ nicht gefunden", $"Windows user '{u}' not found"));
                else { sids.Add(resolved.Value.Sid); canonical.Add(resolved.Value.Name); }
            }
            if (canonical.Count > 0) row.Cells[0].Value = string.Join(", ", canonical);
            assignments.Add(new LineAssignment(ext, name, sids));
        }
        if (problems.Count > 0)
        {
            Warn(string.Join("\n", problems));
            return false;
        }
        var auth = _tsBasic.Checked ? AuthMethod.Basic : AuthMethod.AdminDelegatedSession;
        var (config, errors) = SetupPlanner.BuildMulti(SetupService.LoadExisting(), _server.Text, _domain.Text, auth, _adminUser.Text, assignments);
        return Accept(config, errors);
    }

    private async Task RunTestAsync()
    {
        _testOk = false;
        _next.Enabled = _retest.Enabled = _back.Enabled = false;
        _testResult.ForeColor = SystemColors.ControlText;
        _testResult.Text = T("Verbinde mit der Telefonanlage …", "Connecting to the PBX …");
        var (ok, message) = await SetupService.TestAllAsync(_built!, _password.Text);
        _testOk = ok;
        _testResult.ForeColor = ok ? Color.FromArgb(0x2E, 0x7D, 0x32) : Color.FromArgb(0xC6, 0x28, 0x28);
        _testResult.Text = (Multi ? "" : ok ? "✔ " : "✖ ") + message + (ok ? "" : "\n\n" + T("Mit „Zurück“ können Sie die Angaben korrigieren.", "Use “Back” to correct your input."));
        _next.Enabled = ok;
        _retest.Enabled = _back.Enabled = true;
    }

    private async Task FinishAsync()
    {
        _next.Enabled = _back.Enabled = _cancel.Enabled = false;
        UseWaitCursor = true;
        try
        {
            var restart = _restartTapi.Checked;
            var password = _password.Text;
            if (IsSignedInUser)
            {
                var settings = UserSettings.Load();
                settings.HotkeyEnabled = _hotkeyOn.Checked;
                settings.Hotkey = _hotkey.SelectedItem as string ?? "F8";
                settings.Save();
            }
            // The dial device is left as it is (each user's tray choice, or the installer default).
            await Task.Run(() =>
            {
                SetupService.Save(_built!, password);
                SetupService.EnsureAgentRunning();
                if (restart) SetupService.RestartTelephony();
            });
            MessageBox.Show(this, Multi
                    ? T("Die Einrichtung ist abgeschlossen.\n\nJeder zugeordnete Benutzer sieht nach seiner Anmeldung das rote (aktive) Telefon-Symbol mit seiner Nebenstelle.",
                        "Setup is complete.\n\nEvery assigned user sees the red (active) phone icon with their extension after signing in.")
                    : T("Die Einrichtung ist abgeschlossen.\n\nDas Symbol in der Taskleiste wird rot (aktiv), sobald die Verbindung steht. Linksklick darauf wechselt „Telefonieren über“, Rechtsklick zeigt alle Funktionen.",
                        "Setup is complete.\n\nThe taskbar icon turns red (active) once connected. Left-click it to switch “Place calls via”, right-click for all functions."),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
        {
            Warn(T("Speichern fehlgeschlagen: ", "Saving failed: ") + ex.Message);
            _next.Enabled = _back.Enabled = _cancel.Enabled = true;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    /// <summary>
    /// The elevated wizard runs as the user who started it (same account in the UAC prompt) – only then
    /// are per-user settings (hotkey, tel: choice) written to the right profile.
    /// </summary>
    private bool IsSignedInUser
    {
        get
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            return _userSid is null || string.Equals(me.User?.Value, _userSid, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void Warn(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    // ---- layout helpers ----------------------------------------------------------------------

    private static Panel Page(string title, params Control[] rows)
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Tag = title };
        foreach (var r in rows)
        {
            r.Margin = new Padding(0, 6, 0, 6);
            flow.Controls.Add(r);
        }
        Responsive.WrapTextToWidth(flow);
        return flow;
    }

    private static Label Para(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(570, 0) };

    private static Control Row(string label, Control input, string? hint)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        p.Controls.Add(new Label { Text = label, AutoSize = true });
        p.Controls.Add(input);
        if (hint is not null) p.Controls.Add(new Label { Text = hint, AutoSize = true, ForeColor = SystemColors.GrayText });
        return p;
    }

    private static Control RowWithLabel(Label label, Control input)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        p.Controls.Add(label);
        p.Controls.Add(input);
        return p;
    }

    private static Control Stack(params Control[] controls)
    {
        var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        p.Controls.AddRange(controls);
        return p;
    }
}
