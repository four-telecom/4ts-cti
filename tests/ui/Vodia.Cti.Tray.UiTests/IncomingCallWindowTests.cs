using System.Runtime.InteropServices;
using Vodia.Cti.Tray;
using Xunit;

namespace Vodia.Cti.Tray.UiTests;

/// <summary>Incoming-call window (0.4.29): click = answer, decline, no focus theft, always on top.</summary>
public sealed class IncomingCallWindowTests
{
    private static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                body();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static IncomingCallForm Create(Func<Task<(bool, string)>> answer, Func<Task<(bool, string)>> decline) =>
        new("+43664123456", "Max Muster", answer, decline, () => { }, null, _ => { }) { Opacity = 0 };

    private static void Click(Control c) =>
        typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, [EventArgs.Empty]);

    private static IEnumerable<Control> All(Control root) => root.Controls.Cast<Control>().SelectMany(c => All(c).Prepend(c));

    [Fact]
    public void Clicking_the_window_answers_once()
    {
        RunSta(() =>
        {
            var answers = 0;
            using var form = Create(() => { answers++; return Task.FromResult((true, "")); }, () => Task.FromResult((true, "")));
            form.Show();
            Application.DoEvents();
            var name = All(form).OfType<Label>().First(l => l.Text == "Max Muster");
            Click(name);
            Application.DoEvents();
            Assert.Equal(1, answers);
            Click(form); // while the answer is pending: no second request
            Application.DoEvents();
            Assert.Equal(1, answers);
            Assert.False(All(form).OfType<Button>().Any(b => b.Enabled), "buttons wait for the PBX");
        });
    }

    [Fact]
    public void Failed_answer_is_shown_and_can_be_retried()
    {
        RunSta(() =>
        {
            var answers = 0;
            using var form = Create(() => { answers++; return Task.FromResult((false, "nicht unterstützt")); }, () => Task.FromResult((true, "")));
            form.Show();
            Application.DoEvents();
            All(form).OfType<Button>().First(b => b.Text is "Abheben" or "Answer").PerformClick();
            Application.DoEvents();
            Assert.Contains(All(form).OfType<Label>(), l => l.Text.Contains("nicht unterstützt"));
            Assert.True(All(form).OfType<Button>().All(b => b.Enabled));
            Click(form);
            Application.DoEvents();
            Assert.Equal(2, answers);
        });
    }

    [Fact]
    public void Declining_closes_the_window_without_answering()
    {
        RunSta(() =>
        {
            var answers = 0;
            var declines = 0;
            var form = Create(() => { answers++; return Task.FromResult((true, "")); }, () => { declines++; return Task.FromResult((true, "")); });
            var closed = false;
            form.FormClosed += (_, _) => closed = true;
            form.Show();
            Application.DoEvents();
            All(form).OfType<Button>().First(b => b.Text is "Ablehnen" or "Decline").PerformClick();
            Application.DoEvents();
            Assert.Equal(1, declines);
            Assert.Equal(0, answers);
            Assert.True(closed);
        });
    }

    [Fact]
    public void Window_is_topmost_and_does_not_take_the_focus()
    {
        RunSta(() =>
        {
            using var form = Create(() => Task.FromResult((true, "")), () => Task.FromResult((true, "")));
            form.Show();
            Application.DoEvents();
            Assert.NotEqual(0, GetWindowLong(form.Handle, -20 /* GWL_EXSTYLE */) & 0x8 /* WS_EX_TOPMOST */);
            Assert.NotEqual(form.Handle, GetForegroundWindow());
            Assert.False(form.ShowInTaskbar);
        });
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
}
