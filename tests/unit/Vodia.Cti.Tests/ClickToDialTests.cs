using Vodia.Cti.Core.Telephony;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Tests;

/// <summary>Click-to-dial: number from selected text, dial device preference, Vodia web phone URL.</summary>
public class ClickToDialTests
{
    [Theory]
    [InlineData("0664 123 45 67", "06641234567")]
    [InlineData("Tel.: +43 (0) 664 123 45 67, Fax +43 1 999", "+436641234567")]
    [InlineData("Rufen Sie uns an: +49 (30) 1234-567!", "+49301234567")]
    [InlineData("tel:+4312345678", "+4312345678")]
    [InlineData("Durchwahl 205", "205")]
    [InlineData("Mobil: +43 664 1234567", "+436641234567")]
    [InlineData("  01/234 56-78\r\n", "012345678")]
    public void Extracts_first_number_from_selection(string text, string expected)
    {
        Assert.True(PhoneNumber.TryExtract(text, out var n));
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Hallo Welt")]
    [InlineData("Zimmer 12")]
    [InlineData(null)]
    public void Rejects_selection_without_number(string? text)
    {
        Assert.False(PhoneNumber.TryExtract(text, out _));
    }

    [Fact]
    public void Rejects_overlong_selection()
    {
        Assert.False(PhoneNumber.TryExtract(new string('x', 2001) + " 0664 1234567", out _));
    }

    [Theory]
    [InlineData("desk", DialDevice.DeskPhone)]
    [InlineData("DeskPhone", DialDevice.DeskPhone)]
    [InlineData("browser", DialDevice.Browser)]
    [InlineData(" WebRTC ", DialDevice.Browser)]
    [InlineData("app", DialDevice.VodiaApp)]
    [InlineData("Vodia-Phone", DialDevice.VodiaApp)]
    [InlineData("", null)]
    [InlineData("fax", null)]
    public void Parses_dial_device(string value, DialDevice? expected)
    {
        Assert.Equal(expected, DialPreference.Parse(value));
    }

    [Fact]
    public void Dial_device_roundtrip()
    {
        foreach (var d in Enum.GetValues<DialDevice>()) Assert.Equal(d, DialPreference.Parse(DialPreference.ToValue(d)));
    }

    [Theory]
    [InlineData("https://pbx1.example.com", "+436641234567", "https://pbx1.example.com/makecall.htm?destnumber=%2B436641234567")]
    [InlineData("https://pbx1.example.com:8443/", "205", "https://pbx1.example.com:8443/makecall.htm?destnumber=205")]
    [InlineData("https://pbx1.example.com/some/path?x=1", "*97", "https://pbx1.example.com/makecall.htm?destnumber=%2A97")]
    public void Builds_legacy_web_phone_url_without_credentials(string server, string number, string expected)
    {
        var url = VodiaApi.MakeCallUrl(new Uri(server), number);
        Assert.Equal(expected, url.AbsoluteUri);
        Assert.DoesNotContain("pass", url.Query, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("user", url.Query, StringComparison.OrdinalIgnoreCase);
    }

    // Newer PBX versions: the portal's own tel: handler address (dial.htm?dest=%s); "+" → international prefix 00.
    [Theory]
    [InlineData("https://pbx1.example.com", "+436641234567", "https://pbx1.example.com/dial.htm?dest=00436641234567")]
    [InlineData("https://pbx1.example.com", "+4366012345678", "https://pbx1.example.com/dial.htm?dest=004366012345678")]
    [InlineData("https://pbx1.example.com", "06641234567", "https://pbx1.example.com/dial.htm?dest=06641234567")]
    [InlineData("https://pbx1.example.com:8443/some/path", "205", "https://pbx1.example.com:8443/dial.htm?dest=205")]
    public void Builds_portal_dial_url_without_credentials(string server, string number, string expected)
    {
        Assert.Equal(expected, VodiaApi.DialPageUrl(new Uri(server), number).AbsoluteUri);
        Assert.Equal(new Uri(server).GetLeftPart(UriPartial.Authority) + "/dial.htm", VodiaApi.DialPageProbeUrl(new Uri(server)).AbsoluteUri);
    }

    /// <summary>
    /// What the portal's service worker does with "dest" (service-worker.js on the test PBX, 2026-11-25):
    /// url.searchParams.get('dest'), strip "tel:", keep only digits. The number it dials must still be the
    /// intended international number: "+43…" → "0043…" (not "43…" as in 0.4.24, not "243…" as in 0.4.25/26).
    /// </summary>
    [Theory]
    [InlineData("+4366012345678", "004366012345678")]
    [InlineData("+49301234567", "0049301234567")]
    [InlineData("+12125550100", "0012125550100")]
    [InlineData("06641234567", "06641234567")]
    [InlineData("205", "205")]
    public void Number_survives_the_portal_service_worker(string number, string dialed)
    {
        var url = VodiaApi.DialPageUrl(new Uri("https://pbx1.example.com"), number);
        var raw = Uri.UnescapeDataString(url.Query["?dest=".Length..].Replace('+', ' '));      // URLSearchParams.get
        var serviceWorker = new string(System.Text.RegularExpressions.Regex.Replace(raw, "^tel:", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Where(char.IsAsciiDigit).ToArray());                                                  // .replace(/\D/g, '')
        Assert.Equal(dialed, serviceWorker);
        Assert.True(PhoneNumber.TryNormalize(serviceWorker, out var back, out _));
        Assert.True(PhoneNumber.SameNumber(number, back)); // the PBX call is still matched with the request
    }
}
