using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>Manufacturer branding (Four Telecom): logo, program icon, version/copyright, help.</summary>
internal static class Branding
{
    public const string Manufacturer = "Four Telecom";
    public const string ProductName = "4TS CTI für Vodia";
    public const string HelpFileName = "4TS-CTI-Anleitung.html";

    /// <summary>A new copy for every use: GDI+ images must not be shared between windows on different threads.</summary>
    public static Image Logo => LoadImage("Branding.Logo.png");
    public static readonly Icon AppIcon = LoadIcon("Branding.App.ico");

    public static string Version
    {
        get
        {
            var v = typeof(Branding).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var plus = v.IndexOf('+');
            return plus > 0 ? v[..plus] : v;
        }
    }

    public static string Copyright =>
        typeof(Branding).Assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? $"© 2026 {Manufacturer}";

    /// <summary>The manual installed next to the program (Hilfe\4TS-CTI-Anleitung.html).</summary>
    public static string HelpPath => Path.Combine(AppContext.BaseDirectory, "Hilfe", HelpFileName);

    public static void OpenHelp(IWin32Window? owner = null, string? anchor = null)
    {
        var path = HelpPath;
        if (!File.Exists(path))
        {
            MessageBox.Show(owner, T("Die Anleitung wurde nicht gefunden:\n", "The manual was not found:\n") + path, "4TS CTI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            var target = anchor is null ? path : new Uri(path).AbsoluteUri + "#" + anchor;
            Process.Start(new ProcessStartInfo(anchor is null ? path : target) { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
            // No browser associated with file: URLs – fall back to the plain file.
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
    }

    /// <summary>A white header strip with the logo on the right (used by the dialogs).</summary>
    public static Panel Header(Control title, int height = 56)
    {
        var header = new Panel { Dock = DockStyle.Top, Height = height, BackColor = Color.White, Padding = new Padding(24, 0, 16, 0) };
        var logoHeight = 22;
        var image = Logo;
        var logo = new PictureBox
        {
            Image = image,
            SizeMode = PictureBoxSizeMode.Zoom,
            Dock = DockStyle.Right,
            Width = image.Width * logoHeight / Math.Max(1, image.Height),
            Margin = Padding.Empty,
        };
        var logoHost = new Panel { Dock = DockStyle.Right, Width = logo.Width, Padding = new Padding(0, (height - logoHeight) / 2, 0, (height - logoHeight) / 2) };
        logoHost.Controls.Add(logo);
        title.Dock = DockStyle.Fill;
        if (title is Label l)
        {
            l.AutoSize = false;
            l.TextAlign = ContentAlignment.MiddleLeft;
        }
        header.Controls.Add(title);
        header.Controls.Add(logoHost);
        var accent = new Panel { Dock = DockStyle.Bottom, Height = 3, BackColor = Color.FromArgb(0xB1, 0xC9, 0x03) };
        header.Controls.Add(accent);
        return header;
    }

    private static Image LoadImage(string name)
    {
        using var s = typeof(Branding).Assembly.GetManifestResourceStream(name);
        if (s is null) return new Bitmap(1, 1);
        using var tmp = Image.FromStream(s);
        return new Bitmap(tmp); // detach from the stream
    }

    private static Icon LoadIcon(string name)
    {
        using var s = typeof(Branding).Assembly.GetManifestResourceStream(name);
        return s is null ? SystemIcons.Application : new Icon(s);
    }
}

/// <summary>"Über 4TS CTI": product, version, manufacturer, copyright.</summary>
internal sealed class AboutForm : Form
{
    public AboutForm(string? pbxVersion = null, string? extension = null)
    {
        Responsive.EnableDpiScaling(this);
        Load += (_, _) => Responsive.FitToScreen(this);
        Text = T("Über 4TS CTI", "About 4TS CTI");
        Icon = Branding.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont!;
        BackColor = Color.White;
        ClientSize = new Size(460, 330);

        var logo = new PictureBox { Image = Branding.Logo, SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(30, 28, 400, 46) };
        var accent = new Panel { BackColor = Color.FromArgb(0xB1, 0xC9, 0x03), Bounds = new Rectangle(30, 90, 400, 3) };
        var product = new Label
        {
            Text = Branding.ProductName,
            Font = new Font(Font.FontFamily, 14f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(28, 108),
        };
        var info = new Label
        {
            Text = T("TAPI-Treiber und Anrufsteuerung für die Vodia-Telefonanlage", "TAPI driver and call control for the Vodia PBX") + "\n\n"
                 + T("Version ", "Version ") + Branding.Version + "\n"
                 + T("Hersteller: ", "Manufacturer: ") + Branding.Manufacturer + "\n"
                 + T("Telefonanlage: Vodia ", "Phone system: Vodia ") + (pbxVersion ?? T("(Version nicht ermittelt)", "(version not detected)"))
                 + (extension is null ? "" : T(", Nebenstelle ", ", extension ") + extension) + "\n"
                 + Branding.Copyright,
            AutoSize = true,
            Location = new Point(30, 142),
        };
        var help = new LinkLabel { Text = T("Anleitung öffnen", "Open manual"), AutoSize = true, Location = new Point(30, 272) };
        help.LinkClicked += (_, _) => Branding.OpenHelp(this);
        // The tray shows this window non-modally (Show), where DialogResult on a button does not close it:
        // OK closes it explicitly; Enter and Escape click OK (AcceptButton / CancelButton).
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Size = new Size(90, 28), Location = new Point(340, 286) };
        ok.Click += (_, _) => Close();
        Controls.AddRange([logo, accent, product, info, help, ok]);
        AcceptButton = ok;
        CancelButton = ok;
        ActiveControl = ok; // focus on OK, not on the manual link (Enter would open the manual)
    }
}
