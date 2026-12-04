using System.Drawing;
using System.Windows.Forms;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Tray.UiTests;

/// <summary>
/// Every window of the tray app is opened on simulated small screens (working areas). It must lie completely
/// within the screen and its command buttons (OK/Cancel, Next/Back/Cancel, Call, …) must be visible and
/// clickable inside the window – content scrolls instead of pushing them out.
/// The windows are shown transparent (Opacity 0) so the test does not flash on the desktop.
/// </summary>
public class WindowLayoutTests
{
    public static TheoryData<int, int> Screens => new()
    {
        { 800, 560 },   // small RDP window / old notebook
        { 1024, 728 },
        { 1280, 680 },  // 1366x768 at 125 %
        { 1366, 728 },
        { 1920, 1040 },
    };

    [Theory]
    [MemberData(nameof(Screens))]
    public void Options_window_fits_and_ok_cancel_stay_reachable(int w, int h) =>
        Check(() => new OptionsForm(new UserSettings()), w, h, "OK", UiText.T("Abbrechen", "Cancel"));

    [Theory]
    [MemberData(nameof(Screens))]
    public void Setup_wizard_fits_and_navigation_stays_reachable(int w, int h) =>
        Check(() => new SetupWizard(null), w, h, UiText.T("Weiter >", "Next >"), UiText.T("Abbrechen", "Cancel"), UiText.T("< Zurück", "< Back"));

    [Theory]
    [MemberData(nameof(Screens))]
    public void Calls_window_fits_and_call_back_stays_reachable(int w, int h) =>
        Check(() => new CallsForm(CallHistory.Load(new UserSettings()), _ => Task.CompletedTask), w, h,
            UiText.T("Zurückrufen", "Call back"), UiText.T("Exportieren (CSV) …", "Export (CSV) …"));

    [Theory]
    [MemberData(nameof(Screens))]
    public void Tel_link_confirmation_fits(int w, int h) =>
        Check(() => new TelConfirmForm("+436641234567", DialDevice.DeskPhone), w, h, UiText.T("Anrufen", "Call"), UiText.T("Abbrechen", "Cancel"));

    [Theory]
    [MemberData(nameof(Screens))]
    public void About_window_fits(int w, int h) => Check(() => new AboutForm(), w, h, "OK");

    [Fact]
    public void Fit_never_exceeds_the_screen_and_respects_minimum_where_possible()
    {
        var area = new Rectangle(100, 50, 800, 560);
        var r = Responsive.Fit(new Size(2000, 1500), new Size(480, 360), area);
        Assert.True(area.Contains(r));
        r = Responsive.Fit(new Size(200, 100), new Size(480, 360), area);
        Assert.Equal(new Size(480, 360), r.Size);
        r = Responsive.Fit(new Size(200, 100), new Size(2000, 2000), area);
        Assert.True(area.Contains(r));
        Assert.Equal(new Point(500, 400), Responsive.KeepOnScreen(new Rectangle(700, 400, 400, 300), new Rectangle(0, 0, 900, 700)));
        Assert.Equal(new Point(0, 0), Responsive.KeepOnScreen(new Rectangle(-50, -20, 400, 300), new Rectangle(0, 0, 900, 700)));
    }

    [Fact]
    public void Dial_window_does_not_open_by_itself_by_default_also_after_an_update()
    {
        Assert.False(new UserSettings().ShowDialWindow);
        // tray.json written by 0.4.20 and older has no such entry → stays off.
        var old = System.Text.Json.JsonSerializer.Deserialize<UserSettings>("""{"NotifyIncoming":true,"Hotkey":"F8"}""")!;
        Assert.False(old.ShowDialWindow);
        var on = System.Text.Json.JsonSerializer.Deserialize<UserSettings>("""{"ShowDialWindow":true}""")!;
        Assert.True(on.ShowDialWindow);
    }

    [Fact]
    public void Left_click_menu_can_open_like_the_right_click_menu()
    {
        // TrayContext.ShowMenuAtTray uses NotifyIcon's own (non-public) ShowContextMenu so the left-click
        // menu sits above the taskbar and closes on an outside click; it falls back to Show(Cursor) otherwise.
        var m = typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(m);
        Assert.Empty(m!.GetParameters());
    }

    [Fact]
    public void Options_window_has_the_dial_window_switch()
    {
        RunSta(() =>
        {
            using var form = new OptionsForm(new UserSettings());
            var box = Find<CheckBox>(form, c => c.Text.StartsWith(UiText.T("Wählfenster automatisch anzeigen", "Show the dial window automatically"), StringComparison.Ordinal));
            Assert.NotNull(box);
            Assert.False(box!.Checked);
        });
    }

    private static T? Find<T>(Control root, Func<T, bool> match) where T : Control
    {
        foreach (Control c in root.Controls)
        {
            if (c is T t && match(t)) return t;
            if (Find(c, match) is { } found) return found;
        }
        return null;
    }

    private static void Check(Func<Form> create, int width, int height, params string[] buttons)
    {
        var area = new Rectangle(0, 0, width, height);
        RunSta(() =>
        {
            using var form = create();
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();
            Responsive.FitToScreen(form, area); // the same call the windows make on Load, with a small screen
            form.PerformLayout();
            Application.DoEvents();

            Assert.True(area.Contains(form.Bounds), $"{form.GetType().Name} {form.Bounds} outside screen {area}");
            var client = form.RectangleToScreen(form.ClientRectangle);
            foreach (var text in buttons)
            {
                var button = FindButton(form, text);
                Assert.True(button is not null, $"{form.GetType().Name}: button '{text}' not found");
                Assert.True(button!.Visible, $"{form.GetType().Name}: '{text}' not visible");
                var r = button.RectangleToScreen(button.ClientRectangle);
                Assert.True(client.Contains(r), $"{form.GetType().Name} on {width}x{height}: '{text}' at {r} not inside window {client}");
                Assert.True(r.Width >= 20 && r.Height >= 15, $"{form.GetType().Name}: '{text}' too small ({r.Size})");
            }
            form.Close();
        });
    }

    private static Button? FindButton(Control root, string text)
    {
        foreach (Control c in root.Controls)
        {
            if (c is Button b && b.Text == text) return b;
            if (FindButton(c, text) is { } found) return found;
        }
        return null;
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
