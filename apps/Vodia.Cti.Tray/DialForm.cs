using System.Drawing;
using Vodia.Cti.Core.Telephony;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>Small dial window: number field (pre-filled from the clipboard), active calls with hang-up.</summary>
internal sealed class DialForm : Form
{
    private readonly AgentConnection _agent;
    private readonly Dialer _dialer;
    private readonly TextBox _number = new() { Width = 230, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 12f) };
    private readonly Button _dial = new() { AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(340, 0), ForeColor = SystemColors.GrayText };
    private readonly ListView _calls = new() { View = View.Details, FullRowSelect = true, Width = 340, Height = 110, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    private readonly Button _hangup = new() { AutoSize = true };

    private readonly Func<string, Task>? _handOff;

    public DialForm(AgentConnection agent, Dialer dialer, Func<string, Task>? handOff = null)
    {
        _agent = agent;
        _dialer = dialer;
        _handOff = handOff;
        Responsive.EnableDpiScaling(this);
        Text = T("4TS CTI – Anrufen", "4TS CTI – Call");
        Icon = Branding.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        TopMost = true;
        Font = SystemFonts.MessageBoxFont!;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        _dial.Text = T("Wählen", "Call");
        _hangup.Text = T("Auflegen", "Hang up");
        _calls.Columns.Add(T("Gespräch", "Call"), 120);
        _calls.Columns.Add(T("Status", "State"), 200);

        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        row.Controls.AddRange([_number, _dial]);
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.Add(new Label { Text = T("Rufnummer:", "Number:"), AutoSize = true });
        layout.Controls.Add(row);
        layout.Controls.Add(_status);
        layout.Controls.Add(new Label { Text = T("Laufende Gespräche:", "Active calls:"), AutoSize = true, Margin = new Padding(3, 10, 3, 3) });
        layout.Controls.Add(_calls);
        layout.Controls.Add(_hangup);
        // Browser mode: the web phone runs hidden; its keypad (e.g. for voice menus) on request.
        var showWebPhone = new LinkLabel { Text = T("Webtelefon anzeigen (Tastenfeld)", "Show web phone (keypad)"), AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
        showWebPhone.LinkClicked += (_, _) => _dialer.WebPhone.Show();
        showWebPhone.Visible = _dialer.Device == DialDevice.Browser;
        layout.Controls.Add(showWebPhone);
        Controls.Add(layout);
        AcceptButton = _dial;

        _dial.Click += async (_, _) => await DialAsync();
        _hangup.Click += async (_, _) => await HangupAsync();
        _calls.SelectedIndexChanged += (_, _) => _hangup.Enabled = _calls.SelectedItems.Count > 0 || _calls.Items.Count == 1;
        _agent.CallChanged += OnCallChanged;
        _agent.StatusChanged += _ => UpdateStatus();
        FormClosed += (_, _) => _agent.CallChanged -= OnCallChanged;
        Shown += (_, _) => { PrefillFromClipboard(); _number.Focus(); _number.SelectAll(); };
        RefreshCalls();
        UpdateStatus();
    }

    /// <summary>
    /// Places the window in the bottom-right corner of the screen the user works on (where the tray icon was
    /// clicked) – after DPI scaling, always completely visible.
    /// </summary>
    public void PlaceNearTray()
    {
        var area = Responsive.CurrentWorkingArea();
        void Place()
        {
            var margin = LogicalToDeviceUnits(12);
            var wanted = new Rectangle(area.Right - Width - margin, area.Bottom - Height - margin, Width, Height);
            Location = Responsive.KeepOnScreen(wanted, area);
        }
        Load += (_, _) => Place();
        SizeChanged += (_, _) => { if (Visible) Place(); };
    }

    /// <summary>Pre-fills the number field (hotkey without a selection).</summary>
    public void SetNumber(string number) => _number.Text = number;

    private void PrefillFromClipboard()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText().Trim();
            if (text.Length is > 0 and < 40 && PhoneNumber.TryNormalize(text, out var n, out _) && n.TrimStart('+').Length >= 3)
                _number.Text = n;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // clipboard busy – ignore, the field simply stays empty
        }
    }

    private void UpdateStatus()
    {
        _dial.Enabled = _dialer.CanDial;
        if (!_dialer.CanDial) _status.Text = UiText.StatusText(_agent.Status);
    }

    private async Task DialAsync()
    {
        if (!PhoneNumber.TryNormalize(_number.Text, out var n, out var error))
        {
            _status.ForeColor = Color.FromArgb(0xC6, 0x28, 0x28);
            _status.Text = T("Ungültige Rufnummer: ", "Invalid number: ") + error;
            return;
        }
        _dial.Enabled = false;
        _status.ForeColor = SystemColors.GrayText;
        _status.Text = _dialer.DialingHint;
        // Vodia Phone app: calls handed over by F8 hold, calls handed over from this window were dropped.
        // So the window closes first and the number goes the F8 way (tray app, a moment later).
        if (_dialer.Device == DialDevice.VodiaApp && _handOff is not null)
        {
            var handOff = _handOff;
            Close();
            await Task.Delay(800);
            await handOff(n);
            return;
        }
        var (ok, message) = await _dialer.DialAsync(n);
        if (!ok)
        {
            _status.ForeColor = Color.FromArgb(0xC6, 0x28, 0x28);
            _status.Text = T("Anruf fehlgeschlagen: ", "Call failed: ") + message;
        }
        UpdateStatus();
    }

    private async Task HangupAsync()
    {
        var item = _calls.SelectedItems.Count > 0 ? _calls.SelectedItems[0] : _calls.Items.Count == 1 ? _calls.Items[0] : null;
        if (item?.Tag is string callId) await _agent.HangupAsync(callId);
    }

    private void OnCallChanged(TrayCall call)
    {
        RefreshCalls();
        if (call.Direction == "OUT") _status.Text = $"{call.Number}: {UiText.CallState(call.State)}";
    }

    private void RefreshCalls()
    {
        _calls.BeginUpdate();
        _calls.Items.Clear();
        foreach (var c in _agent.ActiveCalls.Values)
        {
            var who = string.IsNullOrEmpty(c.Name) ? c.Number : $"{c.Name} ({c.Number})";
            var dir = c.Direction == "IN" ? "← " : "→ ";
            _calls.Items.Add(new ListViewItem([dir + who, UiText.CallState(c.State)]) { Tag = c.CallId });
        }
        _calls.EndUpdate();
        _hangup.Enabled = _calls.Items.Count > 0;
    }
}
