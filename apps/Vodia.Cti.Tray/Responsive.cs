using System.Drawing;

namespace Vodia.Cti.Tray;

/// <summary>
/// Makes every window usable on any screen: scales with the Windows display scaling (96-dpi design units)
/// and never gets larger than the working area of the screen it appears on (taskbar excluded). Windows
/// keep their buttons docked at the bottom; content above them scrolls when space is short.
/// </summary>
internal static class Responsive
{
    /// <summary>Fraction of the working area a window may use at most.</summary>
    private const double MaxShare = 0.92;

    /// <summary>Call first in a form constructor: sizes given in the code are 96-dpi units.</summary>
    public static void EnableDpiScaling(Form form)
    {
        form.AutoScaleDimensions = new SizeF(96F, 96F);
        form.AutoScaleMode = AutoScaleMode.Dpi;
    }

    /// <summary>The working area of the screen the user is working on (mouse position, e.g. near the tray icon).</summary>
    public static Rectangle CurrentWorkingArea() => Screen.FromPoint(Cursor.Position).WorkingArea;

    /// <summary>
    /// Pure calculation (testable): window bounds no larger than <paramref name="area"/> (minus a margin),
    /// at least <paramref name="minimum"/> where possible, centred in the area.
    /// </summary>
    public static Rectangle Fit(Size wanted, Size minimum, Rectangle area)
    {
        var maxW = Math.Max(1, (int)(area.Width * MaxShare));
        var maxH = Math.Max(1, (int)(area.Height * MaxShare));
        var w = Math.Min(Math.Max(wanted.Width, Math.Min(minimum.Width, maxW)), maxW);
        var h = Math.Min(Math.Max(wanted.Height, Math.Min(minimum.Height, maxH)), maxH);
        return new Rectangle(area.Left + (area.Width - w) / 2, area.Top + (area.Height - h) / 2, w, h);
    }

    /// <summary>Clamps the form to the screen and centres it (after DPI scaling, i.e. on Load).</summary>
    public static void FitToScreen(Form form, Rectangle? area = null)
    {
        var a = area ?? CurrentWorkingArea();
        var bounds = Fit(form.Size, form.MinimumSize, a);
        // A minimum size larger than the screen would push the window off it.
        if (form.MinimumSize.Width > bounds.Width || form.MinimumSize.Height > bounds.Height)
            form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, bounds.Width), Math.Min(form.MinimumSize.Height, bounds.Height));
        form.StartPosition = FormStartPosition.Manual;
        form.Bounds = bounds;
    }

    /// <summary>Keeps a window that is placed at a fixed point (e.g. above the tray) fully on its screen.</summary>
    public static Point KeepOnScreen(Rectangle bounds, Rectangle area)
    {
        var x = Math.Max(area.Left, Math.Min(bounds.Left, area.Right - bounds.Width));
        var y = Math.Max(area.Top, Math.Min(bounds.Top, area.Bottom - bounds.Height));
        return new Point(x, y);
    }

    /// <summary>
    /// Long texts (labels, check boxes, radio buttons) wrap at the visible width of <paramref name="host"/>
    /// instead of forcing horizontal scrolling; tables take the available width.
    /// </summary>
    public static void WrapTextToWidth(Control host)
    {
        void Apply()
        {
            var width = host.ClientSize.Width - host.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 12;
            if (width < 120) return;
            foreach (var c in Descendants(host))
            {
                switch (c)
                {
                    case Label { AutoSize: true } or CheckBox { AutoSize: true } or RadioButton { AutoSize: true }:
                        c.MaximumSize = new Size(width - c.Margin.Horizontal - Indent(c, host), 0);
                        break;
                    case DataGridView or TextBox { Multiline: true }:
                        c.Width = Math.Max(160, width - c.Margin.Horizontal - Indent(c, host));
                        break;
                }
            }
        }
        host.SizeChanged += (_, _) => Apply();
        host.ControlAdded += (_, _) => Apply();
        Apply();
    }

    private static int Indent(Control c, Control host)
    {
        var x = 0;
        for (var p = c; p is not null && p != host; p = p.Parent) x += p.Left;
        return Math.Max(0, x);
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    /// <summary>Standard bottom button bar (right-aligned, always visible).</summary>
    public static FlowLayoutPanel ButtonBar(params Control[] buttonsRightToLeft)
    {
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(12, 8, 12, 8),
            WrapContents = false,
        };
        bar.Controls.AddRange(buttonsRightToLeft);
        return bar;
    }
}
