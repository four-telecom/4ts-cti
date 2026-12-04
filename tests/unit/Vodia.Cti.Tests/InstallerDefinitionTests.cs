using System.Xml.Linq;

namespace Vodia.Cti.Tests;

/// <summary>Checks on the MSI definition (platforms/windows/installer/Package.wxs).</summary>
public class InstallerDefinitionTests
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";

    private static XDocument Load() =>
        XDocument.Load(Path.Combine(ConfigurationTests.RepoRoot(), "platforms", "windows", "installer", "Package.wxs"));

    [Fact]
    public void Installer_does_not_ask_for_the_dial_device()
    {
        var doc = Load();
        // No dialog writes DIALDEVICE (the user switches it in the tray), and the wizard goes Welcome → Ready.
        Assert.DoesNotContain(doc.Descendants(Wix + "Control"), c => (string?)c.Attribute("Property") == "DIALDEVICE");
        Assert.DoesNotContain(doc.Descendants(Wix + "Dialog"), d => (string?)d.Attribute("Id") == "DialDeviceDlg");
        Assert.Contains(doc.Descendants(Wix + "Publish"), p => (string?)p.Attribute("Dialog") == "WelcomeDlg"
            && (string?)p.Attribute("Value") == "VerifyReadyDlg" && (string?)p.Attribute("Condition") == "NOT Installed");
        Assert.Contains(doc.Descendants(Wix + "Publish"), p => (string?)p.Attribute("Dialog") == "VerifyReadyDlg"
            && (string?)p.Attribute("Control") == "Back" && (string?)p.Attribute("Value") == "WelcomeDlg"
            && (string?)p.Attribute("Condition") == "NOT Installed");
        // Every dialog the UI navigates to exists (own dialog or a WixUI dialog referenced by DialogRef).
        var known = doc.Descendants(Wix + "Dialog").Select(d => (string?)d.Attribute("Id"))
            .Concat(doc.Descendants(Wix + "DialogRef").Select(d => (string?)d.Attribute("Id")))
            .Append("CancelDlg").ToHashSet();
        foreach (var p in doc.Descendants(Wix + "Publish").Where(p => (string?)p.Attribute("Event") is "NewDialog" or "SpawnDialog"))
            Assert.Contains((string?)p.Attribute("Value"), known);
    }

    [Fact]
    public void Start_with_windows_passes_the_autostart_argument()
    {
        // The tray only honours the per-user "start with Windows" option when started with --autostart.
        var run = Assert.Single(Load().Descendants(Wix + "RegistryValue"), r => (string?)r.Attribute("Key") == @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
        Assert.Equal("\"[INSTALLFOLDER]VodiaCtiTray.exe\" --autostart", (string?)run.Attribute("Value"));
    }

    [Fact]
    public void Program_icon_is_the_tray_icon()
    {
        var csproj = File.ReadAllText(Path.Combine(ConfigurationTests.RepoRoot(), "apps", "Vodia.Cti.Tray", "Vodia.Cti.Tray.csproj"));
        Assert.Contains(@"<ApplicationIcon>..\..\assets\branding\tray-active.ico</ApplicationIcon>", csproj);
        foreach (var ico in new[] { "tray-active.ico", "tray-inactive.ico" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(ConfigurationTests.RepoRoot(), "assets", "branding", ico));
            Assert.Equal(new byte[] { 0, 0, 1, 0 }, bytes[..4]);            // ICO header
            Assert.True(BitConverter.ToUInt16(bytes, 4) >= 6, ico + " must contain the usual sizes (16 … 256)");
        }
    }

    [Fact]
    public void Preset_dial_device_is_limited_to_known_values()
    {
        // DIALDEVICE can still be preset for silent installs; anything else must fall back to "desk" before HKLM is written.
        var set = Assert.Single(Load().Descendants(Wix + "SetProperty"), s => (string?)s.Attribute("Id") == "DIALDEVICE");
        Assert.Equal("desk", (string?)set.Attribute("Value"));
        var condition = (string?)set.Attribute("Condition") ?? "";
        foreach (var v in new[] { "desk", "browser", "app" }) Assert.Contains($"DIALDEVICE ~<> \"{v}\"", condition);
    }
}
