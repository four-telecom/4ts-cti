namespace Vodia.Cti.Core.Configuration;

/// <summary>Inputs collected by a setup wizard (tray app or CLI).</summary>
public sealed record SetupRequest(
    string Server,
    string Domain,
    string Extension,
    AuthMethod Auth,
    string? Username,
    string? LineName,
    string? UserSid);

/// <summary>One row of the terminal-server table: extension, line name and the Windows users (SIDs).</summary>
public sealed record LineAssignment(string Extension, string? LineName, IReadOnlyList<string> UserSids);

/// <summary>Turns wizard input into a validated configuration (platform independent, unit-tested).</summary>
public static class SetupPlanner
{
    /// <summary>
    /// Terminal-server mode: several extensions, each mapped to Windows users. Requires an admin
    /// method (one admin account creates the sessions of all extensions – no per-user passwords).
    /// </summary>
    public static (CtiConfiguration Config, IReadOnlyList<string> Errors) BuildMulti(
        CtiConfiguration? existing, string server, string domain, AuthMethod auth, string adminUser, IReadOnlyList<LineAssignment> lines)
    {
        var c = existing ?? new CtiConfiguration();
        c.Pbx.Server = NormalizeServer(server);
        c.Pbx.Domain = domain.Trim();
        c.Pbx.Auth = auth;
        c.Pbx.Username = string.IsNullOrWhiteSpace(adminUser) ? null : adminUser.Trim();
        c.Lines = lines.Select(l => new LineSection
        {
            Extension = l.Extension.Trim(),
            LineName = string.IsNullOrWhiteSpace(l.LineName) ? null : l.LineName.Trim(),
            UserSids = l.UserSids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        }).ToList();
        c.Pbx.Extension = c.Lines.FirstOrDefault()?.Extension ?? "";
        c.Tapi.LineName = "";
        var errors = ConfigurationValidator.Validate(c).ToList();
        if (auth == AuthMethod.UserSession) errors.Add("terminal-server mode requires an admin login (adminDelegatedSession or basic)");
        if (c.Lines.Count == 0) errors.Add("at least one extension is required");
        for (var i = 0; i < c.Lines.Count; i++)
            if (c.Lines[i].UserSids.Count == 0) errors.Add($"extension {c.Lines[i].Extension}: no Windows user assigned");
        return (c, errors);
    }

    /// <summary>Normalises a typed server address: adds https://, removes trailing path/slash.</summary>
    public static string NormalizeServer(string input)
    {
        var s = input.Trim();
        if (s.Length == 0) return s;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (Uri.TryCreate(s, UriKind.Absolute, out var u)) return u.GetLeftPart(UriPartial.Authority);
        return s;
    }

    /// <summary>Suggested tenant/domain for a server address: its host name.</summary>
    public static string SuggestDomain(string server) =>
        Uri.TryCreate(NormalizeServer(server), UriKind.Absolute, out var u) ? u.Host : "";

    public static (CtiConfiguration Config, IReadOnlyList<string> Errors) Build(CtiConfiguration? existing, SetupRequest r)
    {
        var c = existing ?? new CtiConfiguration();
        c.Lines = []; // single-workstation mode
        c.Pbx.Server = NormalizeServer(r.Server);
        c.Pbx.Domain = r.Domain.Trim();
        c.Pbx.Extension = r.Extension.Trim();
        c.Pbx.Auth = r.Auth;
        var user = string.IsNullOrWhiteSpace(r.Username) ? null : r.Username.Trim();
        // For the extension account the default login is the extension itself (verified on Vodia 70.x).
        c.Pbx.Username = r.Auth == AuthMethod.UserSession ? (user ?? c.Pbx.Extension) : user;
        c.Tapi.LineName = string.IsNullOrWhiteSpace(r.LineName) ? $"Vodia Extension {c.Pbx.Extension}" : r.LineName.Trim();
        if (r.UserSid is { Length: > 0 } sid && !c.Ipc.AllowedUserSids.Contains(sid)) c.Ipc.AllowedUserSids.Add(sid);
        return (c, ConfigurationValidator.Validate(c));
    }
}
