using System.Text.RegularExpressions;

namespace Vodia.Cti.Core.Security;

/// <summary>Removes secrets and personal data from log lines and diagnostic reports.</summary>
public static partial class Redactor
{
    [GeneratedRegex(@"(?i)(authorization\s*[:=]\s*)(basic|bearer)?\s*[A-Za-z0-9+/=._\-]+")]
    private static partial Regex AuthHeader();

    [GeneratedRegex(@"(?i)(session\s*[=:]\s*""?)[A-Za-z0-9._\-]{6,}")]
    private static partial Regex SessionCookie();

    // JSON: "password": "..." (whole quoted value, may contain spaces such as "user md5hash")
    [GeneratedRegex(@"(?i)(""(password|passwd|pass|secret|token|value)""\s*:\s*"")(?:[^""\\]|\\.)*")]
    private static partial Regex SecretJsonField();

    // key=value / key: value (query strings, headers, free text)
    [GeneratedRegex(@"(?i)(\b(password|passwd|pass|secret|token)\s*[:=]\s*)[^""&\s,}]+")]
    private static partial Regex SecretField();

    [GeneratedRegex(@"\+?\d[\d\s\-/]{5,}\d")]
    private static partial Regex PhoneNumberPattern();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var s = AuthHeader().Replace(text, "$1***");
        s = SessionCookie().Replace(s, "$1***");
        s = SecretJsonField().Replace(s, "$1***");
        s = SecretField().Replace(s, "$1***");
        return s;
    }

    /// <summary>Additional masking for exported diagnostics: phone numbers keep only the last 3 digits.</summary>
    public static string RedactForExport(string? text) =>
        PhoneNumberPattern().Replace(Redact(text), m => new string('x', Math.Max(0, m.Value.Length - 3)) + m.Value[^3..]);

    public static string MaskNumber(string? number) =>
        string.IsNullOrEmpty(number) ? "" : number.Length <= 3 ? "***" : new string('x', number.Length - 3) + number[^3..];
}
