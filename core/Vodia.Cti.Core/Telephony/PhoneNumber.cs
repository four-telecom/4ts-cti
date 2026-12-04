using System.Text;

namespace Vodia.Cti.Core.Telephony;

/// <summary>
/// Validation and normalisation of dial strings coming from applications (TAPI, tel: URIs, CLI, F8, dial window).
/// The result only contains '+', digits, '*' and '#'. Anything else is rejected rather than
/// silently dropped, so that a malformed request never dials an unintended number.
///
/// International numbers are brought into one form for every country code:
/// "+43 664 …", "0043 664 …", "+43 (0) 664 …", "0043 (0)664 …", "(+43) 664 …", "+0043 …" → "+43664…".
/// "(0)" is the national trunk prefix written in brackets (E.123 style); it is not dialed from abroad and is
/// removed only in international numbers. A plain "0" after the country code stays (Italy: +39 06 …).
/// National numbers ("0664 …") and extensions / feature codes ("205", "*21#") stay as they are.
/// </summary>
public static class PhoneNumber
{
    public const int MaxDigits = 32;
    /// <summary>"00" becomes "+" only with at least this many digits after it (keeps short internal codes like "001").</summary>
    private const int MinInternationalDigits = 7;

    // "(0)" or "[0]", also with spaces inside.
    private static readonly System.Text.RegularExpressions.Regex BracketedTrunkZero =
        new(@"[\(\[]\s*0\s*[\)\]]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // Visual separators that are safe to remove (E.123 / TAPI canonical formatting), also the non-breaking /
    // thin spaces and dashes that Outlook and web pages use.
    private static readonly HashSet<char> Separators = [' ', '-', '(', ')', '/', '.', ' ', ' ', ' ', ' ', '‐', '‑', '‒', '–'];

    public static bool TryNormalize(string? input, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "empty number";
            return false;
        }

        var s = input.Trim();
        if (s.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            s = Uri.UnescapeDataString(s[4..]);
            // RFC 3966 parameters (;phone-context=..., ;ext=...) are not supported for dialing.
            var semi = s.IndexOf(';');
            if (semi >= 0) s = s[..semi];
        }

        // TAPI dialable address prefixes: 'T' (tone) / 'P' (pulse) are dial-mode hints.
        if (s.Length > 1 && (s[0] == 'T' || s[0] == 't' || s[0] == 'P' || s[0] == 'p') && IsDialChar(s[1]))
            s = s[1..];

        // "+43 (0) 664 …" / "0043 (0) 664 …": the bracketed trunk zero is not part of the international number.
        if (StartsInternational(s)) s = BracketedTrunkZero.Replace(s, " ");

        // Canonical TAPI address "+CC (Area) Number" is covered by separator removal.
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (Separators.Contains(c)) continue;
            if (c == '+')
            {
                if (sb.Length != 0)
                {
                    error = "'+' is only allowed as first character";
                    return false;
                }
                sb.Append(c);
                continue;
            }
            if (char.IsAsciiDigit(c) || c == '*' || c == '#')
            {
                sb.Append(c);
                continue;
            }
            error = $"invalid character '{c}' at position {i + 1}";
            return false;
        }

        // International call prefix "00" → "+" ("0043…" = "+43…"; "+0043…" written by mistake as well).
        // A country code never starts with 0, so "000…" is left alone.
        var start = sb.Length > 0 && sb[0] == '+' ? 1 : 0;
        if (sb.Length - start >= 2 + MinInternationalDigits && sb[start] == '0' && sb[start + 1] == '0' && sb[start + 2] is >= '1' and <= '9'
            && IsDigitsOnly(sb, start + 2))
        {
            sb.Remove(0, start + 2);
            sb.Insert(0, '+');
        }

        var digits = sb.Length - (sb.Length > 0 && sb[0] == '+' ? 1 : 0);
        if (digits == 0)
        {
            error = "no digits";
            return false;
        }
        if (digits > MaxDigits)
        {
            error = $"number longer than {MaxDigits} digits";
            return false;
        }

        normalized = sb.ToString();
        return true;
    }

    // A phone-number-like run inside free text: optional "+" or "(", digits with the usual separators.
    private static readonly System.Text.RegularExpressions.Regex Candidate =
        new(@"(?:tel:)?\+?\(?\d[\d   \-/().]{1,40}\d", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Finds the first dialable number in selected text (e.g. "Tel.: +43 (0) 664 123 45 67, Fax …").
    /// Requires at least 3 digits. Normalised like every other number (see the class summary).
    /// </summary>
    public static bool TryExtract(string? text, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2000) return false;
        foreach (System.Text.RegularExpressions.Match m in Candidate.Matches(text))
        {
            var s = m.Value.Trim();
            if (TryNormalize(s, out var n, out _) && n.TrimStart('+').Length >= 3)
            {
                normalized = n;
                return true;
            }
        }
        return false;
    }

    /// <summary>"+…" or "00[1-9]…", ignoring separators and brackets in front ("(+43)", "(0043)").</summary>
    private static bool StartsInternational(string s)
    {
        var lead = new StringBuilder(3);
        foreach (var c in s)
        {
            if (Separators.Contains(c) || c == '[' || c == ']') continue;
            lead.Append(c);
            if (lead.Length == 3) break;
        }
        var t = lead.ToString();
        return t.StartsWith('+') || (t.Length == 3 && t[0] == '0' && t[1] == '0' && t[2] is >= '1' and <= '9');
    }

    private static bool IsDigitsOnly(StringBuilder sb, int from)
    {
        for (var i = from; i < sb.Length; i++)
            if (!char.IsAsciiDigit(sb[i])) return false;
        return true;
    }

    private static bool IsDialChar(char c) => char.IsAsciiDigit(c) || c == '+' || c == '*' || c == '#' || c == ' ' || c == '(';

    /// <summary>
    /// Extracts the user part from a SIP URI or display string, e.g.
    /// <c>"Alice" &lt;sip:101@example.com&gt;</c> → <c>101</c>. Returns null if nothing usable is found.
    /// </summary>
    public static string? UserPartOf(string? uriOrNumber)
    {
        if (string.IsNullOrWhiteSpace(uriOrNumber)) return null;
        var s = uriOrNumber.Trim();
        var lt = s.IndexOf('<');
        var gt = s.LastIndexOf('>');
        if (lt >= 0 && gt > lt) s = s[(lt + 1)..gt];
        if (s.StartsWith("sips:", StringComparison.OrdinalIgnoreCase)) s = s[5..];
        else if (s.StartsWith("sip:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        else if (s.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        var at = s.IndexOf('@');
        if (at >= 0) s = s[..at];
        var semi = s.IndexOf(';');
        if (semi >= 0) s = s[..semi];
        s = s.Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Loose comparison used to correlate PBX calls with pending dial requests.</summary>
    public static bool SameNumber(string? a, string? b)
    {
        if (a is null || b is null) return false;
        if (!TryNormalize(a, out var na, out _) || !TryNormalize(b, out var nb, out _)) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (na == nb) return true;
        // The PBX may present "+43123456" while the app dialed "0123456" (or with an outside-line
        // prefix). Strip '+' and trunk zeros, then accept a suffix match of >= 6 significant
        // digits where the longer number has at most 4 extra leading digits.
        var da = na.TrimStart('+').TrimStart('0');
        var db = nb.TrimStart('+').TrimStart('0');
        if (da == db) return da.Length > 0;
        var (shorter, longer) = da.Length <= db.Length ? (da, db) : (db, da);
        return shorter.Length >= 6 && longer.EndsWith(shorter, StringComparison.Ordinal) && longer.Length - shorter.Length <= 4;
    }
}
