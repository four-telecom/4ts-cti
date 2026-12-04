using System.Drawing;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>
/// Window for a ringing incoming call, bottom right above the tray. Clicking the window (anywhere outside the
/// other buttons) or "Abheben" asks the PBX to pick up on the ringing device; "Ablehnen" declines the call.
/// It never takes the keyboard focus (typing elsewhere goes on), stays on top and closes when the call is
/// answered (anywhere) or ends – <see cref="TrayContext"/> closes it on those call events.
/// </summary>
internal sealed class IncomingCallForm : Form
{
    /// <summary>After a successful answer request: if the call still rings then, the device did not pick up.</summary>
    internal static readonly TimeSpan AnswerCheckDelay = TimeSpan.FromSeconds(6);
    /// <summary>Safety net if the end of the call is never reported (e.g. lost connection to the agent).</summary>
    internal static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(3);

    private static readonly Color Green = Color.FromArgb(0x2E, 0x7D, 0x32);
    private static readonly Color Red = Color.FromArgb(0xC6, 0x28, 0x28);

    private readonly Func<Task<(bool Ok, string Message)>> _answer;
    private readonly Func<Task<(bool Ok, string Message)>> _decline;
    private readonly Label _name = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly Label _number = new() { AutoSize = true, MaximumSize = new Size(300, 0) };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(300, 0), ForeColor = SystemColors.GrayText };
    private readonly Button _answerButton = new() { AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Green };
    private readonly Button _declineButton = new() { AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Red };
    private readonly System.Windows.Forms.Timer _check = new();
    private readonly System.Windows.Forms.Timer _lifetime = new() { Interval = (int)MaxLifetime.TotalMilliseconds };
    private bool _busy;

    public IncomingCallForm(string number, string? name,
        Func<Task<(bool Ok, string Message)>> answer, Func<Task<(bool Ok, string Message)>> decline,
        Action showNote, Uri? contactUrl, Action<Uri> openContact)
    {
        _answer = answer;
        _decline = decline;
        Responsive.EnableDpiScaling(this);
        Text = T("Eingehender Anruf", "Incoming call");
        Icon = Branding.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Font = SystemFonts.MessageBoxFont!;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12, 8, 12, 10);
        Cursor = Cursors.Hand;

        _name.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
        _number.Font = new Font(Font.FontFamily, 11f);
        _answerButton.Text = T("Abheben", "Answer");
        _declineButton.Text = T("Ablehnen", "Decline");
        _answerButton.FlatAppearance.BorderSize = _declineButton.FlatAppearance.BorderSize = 0;
        _answerButton.Padding = _declineButton.Padding = new Padding(10, 3, 10, 3);
        _answerButton.Cursor = _declineButton.Cursor = Cursors.Hand;
        _status.Text = T("Klicken Sie auf dieses Fenster, um abzuheben.", "Click this window to answer.");

        var note = new LinkLabel { Text = T("Notiz", "Note"), AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
        note.LinkClicked += (_, _) => showNote();
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        buttons.Controls.AddRange([_answerButton, _declineButton, note]);
        if (contactUrl is not null)
        {
            var contact = new LinkLabel { Text = T("Kontakt öffnen", "Open contact"), AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
            contact.LinkClicked += (_, _) => openContact(contactUrl);
            buttons.Controls.Add(contact);
        }
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        layout.Controls.AddRange([_name, _number, _status, buttons]);
        Controls.Add(layout);
        SetCaller(number, name);

        // Clicking the window answers – everywhere except on the other buttons and links.
        foreach (Control c in new Control[] { this, layout, buttons, _name, _number, _status })
            c.Click += async (_, _) => await Guarded(AnswerAsync);
        _answerButton.Click += async (_, _) => await Guarded(AnswerAsync);
        _declineButton.Click += async (_, _) => await Guarded(DeclineAsync);
        _check.Tick += (_, _) =>
        {
            _check.Stop();
            if (IsDisposed) return;
            _busy = false;
            _answerButton.Enabled = _declineButton.Enabled = true;
            SetStatus(T("Ihr Telefon hat nicht selbst abgehoben – bitte am Gerät abheben.", "Your phone did not pick up by itself – please answer on the device."), Red);
        };
        _lifetime.Tick += (_, _) => Close();
        _lifetime.Start();
        FormClosed += (_, _) => { _check.Dispose(); _lifetime.Dispose(); };
    }

    /// <summary>Do not take the focus from the program the user is typing in.</summary>
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST – the TopMost property would activate the window
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE – clicks work, the keyboard stays where the user types
            return cp;
        }
    }

    /// <summary>A click (also on a label or button) must not activate the window: the focus stays in the other program.</summary>
    protected override void WndProc(ref Message m)
    {
        const int WmMouseActivate = 0x0021, MaNoActivate = 3;
        if (m.Msg == WmMouseActivate)
        {
            m.Result = (IntPtr)MaNoActivate;
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>An unexpected error must not end the tray app (async void click handlers).</summary>
    private async Task Guarded(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsDisposed) return;
            _busy = false;
            _answerButton.Enabled = _declineButton.Enabled = true;
            SetStatus(ex.Message, Red);
        }
    }

    /// <summary>Number / name may arrive with a later event of the same call.</summary>
    public void SetCaller(string number, string? name)
    {
        var hasName = !string.IsNullOrWhiteSpace(name) && name != number;
        _name.Text = hasName ? name! : (number.Length > 0 ? number : T("Unbekannte Nummer", "Unknown number"));
        _number.Text = hasName ? number : "";
        _number.Visible = hasName && number.Length > 0;
    }

    /// <summary>Places the window with its bottom edge at <paramref name="bottom"/>, right-aligned in <paramref name="area"/>; returns its top edge.</summary>
    public int PlaceAbove(Rectangle area, int bottom)
    {
        var margin = LogicalToDeviceUnits(12);
        Location = Responsive.KeepOnScreen(new Rectangle(area.Right - Width - margin, bottom - Height, Width, Height), area);
        return Top - margin;
    }

    internal async Task AnswerAsync()
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        _answerButton.Enabled = _declineButton.Enabled = false;
        SetStatus(T("Hebe ab …", "Answering …"), SystemColors.GrayText);
        var (ok, message) = await _answer();
        if (IsDisposed) return;
        if (!ok)
        {
            _busy = false;
            _answerButton.Enabled = _declineButton.Enabled = true;
            SetStatus(T("Abheben nicht möglich: ", "Cannot answer: ") + message + T(" Bitte am Gerät abheben.", " Please answer on the device."), Red);
            return;
        }
        // The window closes with the CONNECTED event. Without it the device did not pick up (not every phone allows it).
        _check.Interval = (int)AnswerCheckDelay.TotalMilliseconds;
        _check.Start();
    }

    private async Task DeclineAsync()
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        _answerButton.Enabled = _declineButton.Enabled = false;
        SetStatus(T("Lehne ab …", "Declining …"), SystemColors.GrayText);
        var (ok, message) = await _decline();
        if (IsDisposed) return;
        if (ok)
        {
            Close();
            return;
        }
        _busy = false;
        _answerButton.Enabled = _declineButton.Enabled = true;
        SetStatus(T("Ablehnen nicht möglich: ", "Cannot decline: ") + message, Red);
    }

    private void SetStatus(string text, Color color)
    {
        _status.ForeColor = color;
        _status.Text = text;
    }
}
