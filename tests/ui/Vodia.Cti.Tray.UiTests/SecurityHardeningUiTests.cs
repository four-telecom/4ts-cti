using System.Drawing;
using System.Windows.Forms;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Tray.UiTests;

/// <summary>Regression tests for the tray findings of the security audit of 2026-11-20.</summary>
public class SecurityHardeningUiTests
{
    // tray-call-csv-export-formula-injection
    [Fact]
    public void Csv_export_neutralizes_formula_cells_but_keeps_phone_numbers()
    {
        var csv = CallHistory.ToCsv([
            new CallRecord { Start = new DateTime(2026, 1, 1), Direction = "IN", Number = "+43 664 1234567", Name = "=1+1", Note = "note" },
            new CallRecord { Start = new DateTime(2026, 1, 1), Direction = "IN", Number = "=HYPERLINK(\"x\")", Name = "@SUM(1)", Note = "-2" },
        ]);
        Assert.Contains(";\"'=1+1\";", csv);
        Assert.Contains(";\"+43 664 1234567\";", csv);          // a real number stays as it is
        Assert.Contains(";\"'=HYPERLINK(\"\"x\"\")\";", csv);
        Assert.Contains(";\"'@SUM(1)\";", csv);
        Assert.Contains("\"'-2\"", csv);
        Assert.DoesNotContain(";\"=", csv);
    }

    // tray-crm-url-tostring-unescapes-caller-id: the tray opens AbsoluteUri, which keeps the escaping.
    [Fact]
    public void Crm_url_keeps_caller_values_escaped_in_the_form_that_is_opened()
    {
        var s = new UserSettings { IncomingCallUrl = "https://crm.example.test/search?phone={number}&name={name}" };
        var url = s.BuildIncomingUrl("+15550100", "x&admin=1\" y")!;
        Assert.Contains("name=x%26admin%3D1%22%20y", url.AbsoluteUri);
        Assert.DoesNotContain("&admin=1", url.AbsoluteUri);
    }

    // tray-tel-confirm-default-accept-without-input-delay
    [Fact]
    public void Tel_confirmation_ignores_input_until_armed()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                using var form = new TelConfirmForm("+15550100", DialDevice.DeskPhone) { Opacity = 0, ShowInTaskbar = false };
                form.Show();
                Application.DoEvents();
                Assert.False(form.Armed);
                // An Enter that arrives right away must not confirm.
                Assert.True(InvokeProcessDialogKey(form, Keys.Enter));
                Assert.Equal(DialogResult.None, form.DialogResult);
                var until = DateTime.UtcNow + TelConfirmForm.ArmingDelay + TimeSpan.FromSeconds(3);
                while (!form.Armed && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(20); }
                Assert.True(form.Armed, "dialog must accept input after the arming delay");
                form.Close();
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

    // TAPI hand-off: an unanswered confirmation must end as "no call" before the agent gives up.
    [Fact]
    public void Tapi_confirmation_cancels_itself_when_unanswered()
    {
        DialogResult? result = null;
        var started = DateTime.UtcNow;
        var t = new Thread(() =>
        {
            using var form = new TelConfirmForm("+15550100", DialDevice.Browser, "Anruf aus einem Programm (TAPI)", TimeSpan.FromMilliseconds(400)) { Opacity = 0, ShowInTaskbar = false };
            result = form.ShowDialog();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(10)), "dialog must close by itself");
        Assert.Equal(DialogResult.Cancel, result);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(350));
        Assert.True(TelConfirmForm.TapiTimeout < TimeSpan.FromSeconds(30), "must stay below the agent's hand-off timeout");
    }

    /// <summary>Tray icons come from the same icon files as the program / Start menu icon, in the tray's size.</summary>
    [Fact]
    public void Tray_icons_are_loaded_from_the_branding_files()
    {
        foreach (var icon in new[] { TrayIcons.Active, TrayIcons.Inactive })
        {
            Assert.NotSame(SystemIcons.Application, icon);
            Assert.Equal(SystemInformation.SmallIconSize, icon.Size);
        }
        using var active = TrayIcons.Active.ToBitmap();
        var disc = active.GetPixel(active.Width * 3 / 4, active.Height / 2); // right half: disc, the handset is on the left
        Assert.True(disc.R > 150 && disc.G < 100, "active icon is the red disc");
    }

    /// <summary>The tray shows "Über 4TS CTI" non-modally: OK and Escape must still close it.</summary>
    [Theory]
    [InlineData("click")]
    [InlineData("escape")]
    public void About_window_closes_when_shown_non_modally(string how)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var form = new AboutForm("70.9", "205") { Opacity = 0 };
                var closed = false;
                form.FormClosed += (_, _) => closed = true;
                form.Show(); // as TrayContext.ShowAbout does
                Application.DoEvents();
                var ok = form.Controls.OfType<Button>().Single(b => b.Text == "OK");
                Assert.Same(ok, form.ActiveControl); // Enter goes to OK, not to the manual link
                if (how == "click") ok.PerformClick();
                else Assert.True(InvokeProcessDialogKey(form, Keys.Escape));
                Application.DoEvents();
                Assert.True(closed, "About window must close");
                Assert.True(form.IsDisposed, "a non-modal form is disposed when closed");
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

    private static bool InvokeProcessDialogKey(Form form, Keys key) =>
        (bool)typeof(Form).GetMethod("ProcessDialogKey", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(form, [key])!;
}
