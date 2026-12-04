using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Security.Principal;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Telephony;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>Notification-area icon: status, menu, dial window, incoming-call notifications, call log.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon = new() { Visible = true, Text = "4TS CTI" };
    private readonly ToolStripMenuItem _statusItem = new() { Enabled = false };
    private readonly AgentConnection _agent;
    private readonly UserSettings _settings = UserSettings.Load();
    private readonly CallHistory _history;
    private readonly Dictionary<string, CallRecord> _active = new(); // agent call id → record (only while running)
    private DialForm? _dialForm;
    private CallsForm? _callsForm;
    private Action? _balloonAction;
    private bool _setupHintShown;
    private readonly Dialer _dialer;
    private readonly HiddenWebPhone? _webPhone;
    private readonly DialRequestServer _dialRequests;
    private readonly GlobalHotkey _hotkey = new();
    private bool _hotkeyBusy;

    public TrayContext()
    {
        _agent = new AgentConnection(SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext());
        _webPhone = new HiddenWebPhone(_agent, (title, text) => Balloon(title, text, ToolTipIcon.Warning, () => _webPhone!.Show()));
        _dialer = new Dialer(_agent, _webPhone);
        _dialRequests = new DialRequestServer(number => _ = DialAndReportAsync(number));
        _history = CallHistory.Load(_settings);
        _hotkey.Pressed += async () => await OnHotkeyAsync();
        var menu = new ContextMenuStrip();
        _hangupItem.Click += async (_, _) => await HangupAllAsync();
        menu.Items.AddRange(
        [
            _statusItem,
            new ToolStripSeparator(),
            _hangupItem,
            new ToolStripMenuItem(T("Anrufen …", "Call …"), null, (_, _) => ShowDial()),
            new ToolStripMenuItem(T("Anrufe und Notizen …", "Calls and notes …"), null, (_, _) => ShowCalls()),
            _deviceMenu,
            new ToolStripSeparator(),
            new ToolStripMenuItem(T("Einrichtung …", "Setup …"), null, (_, _) => StartSetup()),
            new ToolStripMenuItem(T("Optionen …", "Options …"), null, (_, _) => ShowOptions()),
            new ToolStripMenuItem(T("Protokolle öffnen", "Open logs"), null, (_, _) => OpenLogs()),
            new ToolStripSeparator(),
            new ToolStripMenuItem(T("Hilfe / Anleitung", "Help / manual"), null, (_, _) => Branding.OpenHelp()) { ShortcutKeyDisplayString = "F1" },
            new ToolStripMenuItem(T("Über 4TS CTI …", "About 4TS CTI …"), null, (_, _) => ShowAbout()),
            new ToolStripSeparator(),
            new ToolStripMenuItem(T("Beenden", "Exit"), null, (_, _) => ExitThread()),
        ]);
        AddDeviceItems(_deviceMenu.DropDownItems);
        menu.Opening += (_, _) => { UpdateDeviceMenu(); _hangupItem.Visible = _agent.ActiveCalls.Count > 0; };
        _menu = menu;
        _icon.ContextMenuStrip = menu;

        // Left click: only the quick switch of the dial device. Everything else is on the right click.
        _quickMenu.Items.Add(new ToolStripLabel(T("Telefonieren über:", "Place calls via:")) { Font = new Font(_quickMenu.Font, FontStyle.Bold) });
        AddDeviceItems(_quickMenu.Items);
        _quickMenu.Opening += (_, _) => UpdateDeviceMenu();
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OnPrimaryClick();
        };
        _icon.BalloonTipClicked += (_, _) => _balloonAction?.Invoke();
        _agent.StatusChanged += OnStatusChanged;
        _agent.CallChanged += OnCallChanged;
        _agent.DialRequested += (token, number, confirm) => _ = OnTapiDialAsync(token, number, confirm);
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        OnStatusChanged(_agent.Status);
        UpdateDialVia();
        _agent.Start();
        ApplyHotkey(showError: true);
    }

    private readonly ToolStripMenuItem _deviceMenu = new() { Text = T("Telefonieren über", "Place calls via") };
    private readonly ToolStripMenuItem _hangupItem = new() { Text = T("Gespräch beenden", "End call"), Visible = false };
    private readonly ContextMenuStrip _quickMenu = new();
    private ContextMenuStrip _menu = null!;
    private readonly List<ToolStripMenuItem> _deviceItems = [];

    /// <summary>Quick switch of the dial device – applies immediately (no OK needed), per user.</summary>
    private void AddDeviceItems(ToolStripItemCollection target)
    {
        foreach (var (device, text) in new[]
        {
            (DialDevice.DeskPhone, T("Tischtelefon", "Desk phone")),
            (DialDevice.Browser, T("Browser (Vodia-Webtelefon)", "Browser (Vodia web phone)")),
            (DialDevice.VodiaApp, T("Vodia Phone App", "Vodia Phone app")),
        })
        {
            if (device == DialDevice.VodiaApp && !DialPreference.VodiaAppSupported) continue;
            var item = new ToolStripMenuItem(text) { Tag = device };
            item.Click += (_, _) =>
            {
                try
                {
                    DialPreference.WriteUser(device);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    Balloon("4TS CTI", ex.Message, ToolTipIcon.Warning, ShowOptions);
                    return;
                }
                UpdateStatusText();
                UpdateDialVia();
                _ = SyncAppPreferenceAsync();
            };
            target.Add(item);
            _deviceItems.Add(item);
        }
    }

    private void UpdateDeviceMenu()
    {
        var current = _dialer.Device;
        foreach (var item in _deviceItems) item.Checked = (DialDevice)item.Tag! == current;
        _deviceMenu.Text = T("Telefonieren über: ", "Place calls via: ") + DeviceName(current);
    }

    private static string DeviceName(DialDevice d) => d switch
    {
        DialDevice.Browser => T("Browser", "browser"),
        DialDevice.VodiaApp => T("Vodia Phone App", "Vodia Phone app"),
        _ => T("Tischtelefon", "desk phone"),
    };

    /// <summary>Status line and tooltip always show where F8 / the dial window place calls.</summary>
    private void UpdateStatusText()
    {
        var text = StatusText(_agent.Status);
        if (_agent.Status is "CONNECTED" or "CONNECTEDPOLLING") text += T(" – über ", " – via ") + DeviceName(_dialer.Device);
        _statusItem.Text = text;
        _icon.Text = Truncate("4TS CTI – " + text, 127);
        UpdateDeviceMenu();
    }

    private bool NeedsSetup => _agent.Status is "NOTCONFIGURED" or "AUTHENTICATIONFAILED" or "CONFIGURATIONERROR";

    /// <summary>Left click: guided setup while not configured / login failing, otherwise the dial device quick switch.</summary>
    public void OnPrimaryClick()
    {
        if (NeedsSetup) StartSetup();
        else ShowMenuAtTray(_quickMenu);
    }

    /// <summary>Started a second time (e.g. from the Start menu): setup if needed, otherwise the dial window if enabled.</summary>
    public void OnSecondStart()
    {
        if (NeedsSetup) StartSetup();
        else if (_settings.ShowDialWindow) ShowDial();
        else Balloon("4TS CTI", T("4TS CTI läuft bereits. Linksklick auf das Symbol: Telefonieren über wählen, Rechtsklick: alle Funktionen.",
                                    "4TS CTI is already running. Left-click the icon to choose the dial device, right-click for all functions."),
                     ToolTipIcon.Info, () => ShowMenuAtTray(_menu));
    }

    /// <summary>
    /// Opens a menu exactly like the right click does (above the taskbar, closes when clicking elsewhere):
    /// NotifyIcon only offers that for its ContextMenuStrip, so swap it in for the moment.
    /// </summary>
    private void ShowMenuAtTray(ContextMenuStrip menu)
    {
        var show = typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (show is null)
        {
            menu.Show(Cursor.Position);
            return;
        }
        _icon.ContextMenuStrip = menu;
        try
        {
            show.Invoke(_icon, null);
        }
        finally
        {
            _icon.ContextMenuStrip = _menu;
        }
    }

    /// <summary>Right click → "Gespräch beenden": hangs up the running call(s) – needed for the hidden web phone.</summary>
    private async Task HangupAllAsync()
    {
        foreach (var id in _agent.ActiveCalls.Keys.ToList())
            if (!await _agent.HangupAsync(id))
                Balloon(T("Auflegen fehlgeschlagen", "Hang-up failed"), StatusText(_agent.Status), ToolTipIcon.Warning, () => ShowMenuAtTray(_menu));
    }

    private void OnStatusChanged(string status)
    {
        // Red = logged in, CTI/TAPI active; grey = not logged in / inactive (also while connecting or on errors –
        // the reason is in the tooltip, the menu and the notification).
        _icon.Icon = status is "CONNECTED" or "CONNECTEDPOLLING" ? TrayIcons.Active : TrayIcons.Inactive;
        if (status == "AGENTDOWN") CloseActiveRecords();
        if (status is "CONNECTED" or "CONNECTEDPOLLING") _ = SyncAppPreferenceAsync();
        UpdateStatusText();
        if (status == "NOTCONFIGURED" && !_setupHintShown)
        {
            _setupHintShown = true;
            Balloon(T("4TS CTI einrichten", "Set up 4TS CTI"),
                T("Klicken Sie hier oder auf das Telefon-Symbol, um die Verbindung zu Ihrer Nebenstelle einzurichten.",
                  "Click here or the phone icon to connect your extension."), ToolTipIcon.Info, StartSetup);
        }
        else if (status == "AUTHENTICATIONFAILED")
        {
            Balloon(T("Anmeldung fehlgeschlagen", "Login failed"),
                T("Die Telefonanlage hat die Anmeldung abgelehnt. Klicken Sie hier, um Nebenstelle und Passwort zu prüfen.",
                  "The PBX rejected the login. Click here to check extension and password."), ToolTipIcon.Warning, StartSetup);
        }
    }

    /// <summary>
    /// Every call gets a history record from its first event on (so notes can be taken while talking);
    /// the record is completed when the call ends.
    /// </summary>
    private void OnCallChanged(TrayCall call)
    {
        var now = DateTime.Now;
        if (!_active.TryGetValue(call.CallId, out var rec))
        {
            if (call.State == "DISCONNECTED") return; // ended before we saw it
            rec = new CallRecord
            {
                Start = now,
                Direction = call.Direction == "IN" ? "IN" : "OUT",
                Number = call.Number,
                Name = call.Name,
                Active = true,
            };
            _active[call.CallId] = rec;
            _history.Add(rec);
        }
        if (call.Number.Length > 0 && rec.Number != call.Number) rec.Number = call.Number;
        if (call.Name is not null) rec.Name = call.Name;
        if (call.State == "CONNECTED" && rec.ConnectedAt is null)
        {
            rec.ConnectedAt = now;
            rec.Answered = true;
        }

        UpdateIncomingWindow(call, rec);
        if (call.State == "OFFERING" && _settings.NotifyIncoming && !_settings.ShowIncomingWindow)
        {
            var who = string.IsNullOrEmpty(call.Name) ? call.Number : $"{call.Name}\n{call.Number}";
            var url = _settings.BuildIncomingUrl(call.Number, call.Name);
            var id = rec.Id;
            Balloon(T("Eingehender Anruf", "Incoming call"), who + "\n" + T("Klicken für Gesprächsnotiz", "Click to take a note"), ToolTipIcon.Info,
                url is null ? () => ShowCalls(CallsForm.Filter.All, id) : () => { Open(url.AbsoluteUri); /* AbsoluteUri keeps the escaping of {number}/{name}; ToString() would undo it */ ShowCalls(CallsForm.Filter.All, id); });
        }

        if (call.State == "DISCONNECTED")
        {
            _active.Remove(call.CallId);
            Finish(rec, now);
            var declined = _declined.Remove(call.CallId);
            _dismissed.Remove(call.CallId);
            if (rec.Missed && _settings.NotifyIncoming && !declined)
                Balloon(T("Verpasster Anruf", "Missed call"), string.IsNullOrEmpty(rec.Name) ? rec.Number : $"{rec.Name}\n{rec.Number}",
                    ToolTipIcon.None, () => ShowCalls(CallsForm.Filter.Missed, rec.Id));
        }
        else _history.Update(rec, persist: false);
    }

    private readonly Dictionary<string, IncomingCallForm> _incoming = new(); // agent call id → window while it rings
    private readonly HashSet<string> _declined = new(); // declined by the user: no "missed call" notification
    private readonly HashSet<string> _dismissed = new(); // incoming window closed by the user while the call still rings

    /// <summary>
    /// Own window while an incoming call rings: unlike the Windows notification it is not swallowed by
    /// "Nicht stören"/full-screen apps and does not vanish after a few seconds. Closes when the call is answered
    /// (on any device) or ends.
    /// </summary>
    private void UpdateIncomingWindow(TrayCall call, CallRecord rec)
    {
        var ringing = call.Direction == "IN" && call.State == "OFFERING";
        if (_incoming.TryGetValue(call.CallId, out var form))
        {
            if (ringing && !form.IsDisposed)
            {
                form.SetCaller(call.Number, call.Name);
                return;
            }
            _incoming.Remove(call.CallId);
            if (!form.IsDisposed) form.Close();
            return;
        }
        // Closed by the user (×) or after its lifetime: not again for the same call (name updates, SYNC).
        if (!ringing || !_settings.ShowIncomingWindow || _dismissed.Contains(call.CallId)) return;
        var callId = call.CallId;
        var recordId = rec.Id;
        form = new IncomingCallForm(call.Number, call.Name,
            answer: () => _agent.AnswerAsync(callId),
            decline: async () =>
            {
                // Before sending: the agent reports the end of the call before it answers the command.
                _declined.Add(callId);
                var result = await _agent.DeclineAsync(callId);
                if (!result.Ok && _active.ContainsKey(callId)) _declined.Remove(callId);
                return result;
            },
            showNote: () => ShowCalls(CallsForm.Filter.All, recordId),
            contactUrl: _settings.BuildIncomingUrl(call.Number, call.Name),
            openContact: url => Open(url.AbsoluteUri));
        form.FormClosed += (_, _) =>
        {
            if (!_incoming.TryGetValue(callId, out var f) || f != form) return; // closed by a call event
            _incoming.Remove(callId);
            if (_active.ContainsKey(callId)) _dismissed.Add(callId);
        };
        _incoming[callId] = form;
        _incomingOrder.Add(form);
        form.FormClosed += (_, _) => { _incomingOrder.Remove(form); RestackIncoming(); };
        form.Load += (_, _) => RestackIncoming();
        form.SizeChanged += (_, _) => { if (form.Visible) RestackIncoming(); };
        form.Show();
    }

    private readonly List<IncomingCallForm> _incomingOrder = []; // oldest at the bottom
    private Rectangle? _incomingArea;

    /// <summary>Stacks the call windows from the bottom right upwards by their real heights (they grow with messages).</summary>
    private void RestackIncoming()
    {
        _incomingOrder.RemoveAll(f => f.IsDisposed);
        if (_incomingOrder.Count == 0)
        {
            _incomingArea = null; // the next call opens on the screen the user then works on
            return;
        }
        var area = _incomingArea ??= Responsive.CurrentWorkingArea();
        var bottom = area.Bottom - _incomingOrder[0].LogicalToDeviceUnits(12);
        foreach (var f in _incomingOrder.ToList()) bottom = f.PlaceAbove(area, bottom); // copy: a resize may restack re-entrantly
    }

    private void CloseIncomingWindows()
    {
        foreach (var form in _incoming.Values.ToList()) if (!form.IsDisposed) form.Close();
        _incoming.Clear();
        _declined.Clear();
        _dismissed.Clear();
    }

    private void Finish(CallRecord rec, DateTime end)
    {
        rec.Active = false;
        if (rec.ConnectedAt is { } c) rec.Duration = end - c;
        _history.Update(rec);
    }

    /// <summary>Agent connection lost: its call ids restart after a reconnect, so close open records.</summary>
    private void CloseActiveRecords()
    {
        var now = DateTime.Now;
        foreach (var rec in _active.Values) Finish(rec, now);
        _active.Clear();
        CloseIncomingWindows();
    }

    private void ShowDial()
    {
        if (_dialForm is { IsDisposed: false })
        {
            _dialForm.Activate();
            return;
        }
        _dialForm = new DialForm(_agent, _dialer, DialAndReportAsync);
        _dialForm.PlaceNearTray();
        _dialForm.Show();
        _dialForm.Activate();
    }

    private void ShowCalls() => ShowCalls(CallsForm.Filter.All, null);

    private void ShowCalls(CallsForm.Filter filter, Guid? select)
    {
        if (_callsForm is { IsDisposed: false })
        {
            if (select is { } id) _callsForm.Focus(id, filter);
            if (_callsForm.WindowState == FormWindowState.Minimized) _callsForm.WindowState = FormWindowState.Normal;
            _callsForm.Activate();
            return;
        }
        _callsForm = new CallsForm(_history, CallBackAsync, filter, select);
        _callsForm.Show();
        _callsForm.Activate();
    }

    private void ShowOptions()
    {
        using var form = new OptionsForm(_settings);
        if (form.ShowDialog() != DialogResult.OK) return;
        ApplyHotkey(showError: true);
        UpdateStatusText();
        UpdateDialVia();
        _ = SyncAppPreferenceAsync();
    }

    private bool _sessionActive = true;

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                or Microsoft.Win32.SessionSwitchReason.RemoteDisconnect or Microsoft.Win32.SessionSwitchReason.SessionLogoff:
                _sessionActive = false;
                break;
            case Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.ConsoleConnect
                or Microsoft.Win32.SessionSwitchReason.RemoteConnect or Microsoft.Win32.SessionSwitchReason.SessionLogon:
                _sessionActive = true;
                break;
        }
    }

    /// <summary>TAPI programs (Outlook, CRM) follow "Telefonieren über" unless switched off in the options.</summary>
    private void UpdateDialVia() =>
        _agent.SetDialVia(_settings.TapiViaDialDevice ? DialPreference.ToValue(_dialer.Device) : "desk");

    /// <summary>
    /// A TAPI program (e.g. Outlook "Anrufen") dials on this user's line while "Telefonieren über" is browser or app:
    /// place the call there. The agent has already reported the call to TAPI and matches it with the PBX call, so
    /// the program sees its state and can hang up. Terminal server: confirm first (see DialHandlerRegistry).
    /// </summary>
    private async Task OnTapiDialAsync(string token, string number, bool confirm)
    {
        // Desk phone: switched back in the meantime. Session locked or switched away (fast user switching): the
        // request may come from another user's TAPI program, and the web phone / app would start the call without
        // the pick-up on the desk phone – so the desk phone takes it, as before.
        if (!_settings.TapiViaDialDevice || _dialer.Device == DialDevice.DeskPhone || !_sessionActive)
        {
            await _agent.AckDialAsync(token, "DESK", "");
            return;
        }
        if (!PhoneNumber.TryNormalize(number, out var normalized, out var error))
        {
            await _agent.AckDialAsync(token, "FAILED", error);
            return;
        }
        if (confirm)
        {
            using var form = new TelConfirmForm(normalized, _dialer.Device, T("Anruf aus einem Programm (TAPI)", "Call from a program (TAPI)"), TelConfirmForm.TapiTimeout);
            if (form.ShowDialog() != DialogResult.OK)
            {
                await _agent.AckDialAsync(token, "FAILED", "declined");
                return;
            }
        }
        var (ok, message) = await _dialer.DialAsync(normalized);
        await _agent.AckDialAsync(token, ok ? "OK" : "FAILED", message);
        Report(ok, message, normalized);
    }

    private bool _appPrefSyncing;

    /// <summary>
    /// "Gespräche führen" in the Vodia apps follows "Telefonieren über = Vodia Phone App": set to "In dieser App".
    /// Desk phone / browser leave it unchanged on purpose: the setting is per account and also applies to the
    /// mobile apps, which would otherwise stop placing calls themselves. A running app applies it after a restart.
    /// </summary>
    private async Task SyncAppPreferenceAsync()
    {
        if (!_settings.SyncAppPreference || _appPrefSyncing || _agent.Status is not ("CONNECTED" or "CONNECTEDPOLLING")) return;
        var wanted = _dialer.Device == DialDevice.VodiaApp ? "app" : null;
        if (wanted is null) return;
        _appPrefSyncing = true;
        try
        {
            var (ok, current, _) = await _agent.AppPrefAsync(null);
            if (!ok || current == wanted) return;
            var (set, _, message) = await _agent.AppPrefAsync(wanted);
            if (set)
                Balloon(T("Vodia Phone App angepasst", "Vodia Phone app adjusted"),
                    (wanted == "app"
                        ? T("„Gespräche führen“ steht jetzt auf „In dieser App“.", "“Handle calls” is now set to “in this app”.")
                        : T("„Gespräche führen“ steht jetzt auf „Tischtelefon“.", "“Handle calls” is now set to “desk phone”."))
                    + "\n" + T("Bitte die Vodia Phone App neu starten, damit sie die Einstellung übernimmt.", "Please restart the Vodia Phone app so it applies the setting."),
                    ToolTipIcon.Info, ShowOptions);
            else
                Balloon(T("Vodia Phone App nicht angepasst", "Vodia Phone app not adjusted"), message, ToolTipIcon.Warning, ShowOptions);
        }
        finally
        {
            _appPrefSyncing = false;
        }
    }

    private void ApplyHotkey(bool showError)
    {
        _hotkey.Unregister();
        if (!_settings.HotkeyEnabled) return;
        if (!_hotkey.Register(_settings.Hotkey) && showError)
            Balloon(T("Wähltaste nicht verfügbar", "Dial hotkey not available"),
                T($"Die Taste {_settings.Hotkey} wird bereits von einem anderen Programm verwendet. Bitte in den Optionen eine andere Taste wählen.",
                  $"The key {_settings.Hotkey} is already used by another program. Please choose another key in the options."),
                ToolTipIcon.Warning, ShowOptions);
    }

    /// <summary>
    /// Click-to-dial hotkey: dials the number selected in the foreground application right away.
    /// Without a selection only the dial window opens (pre-filled from the clipboard) – never an
    /// unintended call to a stale clipboard number.
    /// </summary>
    private async Task OnHotkeyAsync()
    {
        if (_hotkeyBusy) return;
        _hotkeyBusy = true;
        try
        {
            var selected = await SelectionReader.GetSelectedTextAsync();
            if (selected is null)
            {
                if (_settings.ShowDialWindow) ShowDial();
                else Balloon(T("Keine Rufnummer markiert", "No phone number selected"),
                    T($"Bitte zuerst eine Rufnummer markieren und dann {_settings.Hotkey} drücken.", $"Please select a phone number first, then press {_settings.Hotkey}."),
                    ToolTipIcon.Info, ShowDial);
                return;
            }
            if (!PhoneNumber.TryExtract(selected, out var number))
            {
                Balloon(T("Keine Rufnummer markiert", "No phone number selected"),
                    T("Im markierten Text wurde keine Rufnummer gefunden.", "No phone number was found in the selected text."), ToolTipIcon.Info, ShowDial);
                return;
            }
            if (_settings.ConfirmHotkeyDial)
            {
                using var confirm = new TelConfirmForm(number, _dialer.Device, T("Markierte Nummer anrufen", "Call selected number"));
                if (confirm.ShowDialog() != DialogResult.OK) return;
            }
            await DialAndReportAsync(number);
        }
        finally
        {
            _hotkeyBusy = false;
        }
    }

    /// <summary>Dial from F8 or a tel: link: dial on the configured device and report it.</summary>
    public async Task DialAndReportAsync(string number)
    {
        var (ok, message) = await _dialer.DialAsync(number);
        Report(ok, message, number);
    }

    private void Report(bool ok, string message, string number)
    {
        if (!ok)
        {
            Balloon(T("Anruf fehlgeschlagen", "Call failed"), message.Length > 0 ? message : StatusText(_agent.Status), ToolTipIcon.Warning, ShowDial);
            return;
        }
        // Browser: the web phone runs hidden – call state and hang-up are in the dial window (if enabled),
        // hang-up is always on the right click ("Gespräch beenden").
        if (_dialer.Device == DialDevice.Browser && _settings.ShowDialWindow) ShowDial();
        Balloon(T("Wähle ", "Calling ") + number, _dialer.StartedHint, ToolTipIcon.Info, ShowDial);
    }

    private async Task CallBackAsync(string number)
    {
        if (_dialer.Device == DialDevice.VodiaApp)
        {
            // Same situation as F8: our window out of the way, then hand the number to the app.
            if (_callsForm is { IsDisposed: false }) _callsForm.WindowState = FormWindowState.Minimized;
            await Task.Delay(800);
            await DialAndReportAsync(number);
            return;
        }
        var (ok, message) = await _dialer.DialAsync(number);
        if (!ok) MessageBox.Show(T("Anruf fehlgeschlagen: ", "Call failed: ") + (message.Length > 0 ? message : StatusText(_agent.Status)),
            "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>The wizard needs administrator rights (machine-wide settings): start an elevated instance.</summary>
    public void StartSetup()
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? "";
            var wizard = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--setup --user-sid {sid}") { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory });
            if (wizard is not null) _ = ReloadAfterSetupAsync(wizard);
        }
        catch (Win32Exception)
        {
            // UAC prompt cancelled – nothing to do, the user can start it again from the menu.
        }
    }

    private AboutForm? _aboutForm;

    private void ShowAbout()
    {
        if (_aboutForm is { IsDisposed: false })
        {
            _aboutForm.Activate();
            return;
        }
        _aboutForm = new AboutForm(_agent.PbxVersion, _agent.Extension);
        _aboutForm.Show();
        _aboutForm.Activate();
    }

    /// <summary>The wizard may have changed the hotkey ("Bedienung" page): apply it once it closes.</summary>
    private async Task ReloadAfterSetupAsync(Process wizard)
    {
        using (wizard)
        {
            try
            {
                await wizard.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }
        var fresh = UserSettings.Load();
        _settings.HotkeyEnabled = fresh.HotkeyEnabled;
        _settings.Hotkey = fresh.Hotkey;
        ApplyHotkey(showError: true);
    }

    private static void OpenLogs()
    {
        var dir = Path.Combine(Path.GetDirectoryName(ConfigurationStore.DefaultPath())!, "logs");
        if (Directory.Exists(dir)) Open(dir);
    }

    private static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(ex.Message, "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void Balloon(string title, string text, ToolTipIcon icon, Action onClick)
    {
        _balloonAction = onClick;
        _icon.ShowBalloonTip(8000, title, text, icon);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    protected override void ExitThreadCore()
    {
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        CloseIncomingWindows();
        _hotkey.Dispose();
        _quickMenu.Dispose();
        _dialRequests.Dispose();
        _webPhone?.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _agent.Dispose();
        base.ExitThreadCore();
    }
}
