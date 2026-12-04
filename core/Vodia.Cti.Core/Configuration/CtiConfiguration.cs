using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Vodia.Cti.Core.Security;

namespace Vodia.Cti.Core.Configuration;

public enum OperatingMode
{
    /// <summary>Mode A: control an existing extension/device via the PBX API.</summary>
    Cti,
    /// <summary>Mode B: the computer registers as SIP endpoint (phase 4, not implemented yet).</summary>
    Sip,
}

public enum AuthMethod
{
    /// <summary>User login to /rest/system/session ("auth" = "user md5(password)") as in the Vodia PHP example.</summary>
    UserSession,
    /// <summary>Admin credentials mint a single-use token for the extension (documented "third-party login").</summary>
    AdminDelegatedSession,
    /// <summary>HTTP Basic auth on every REST request (admin account with API permission, per click-to-dial doc).</summary>
    Basic,
}

public enum EventTransport
{
    /// <summary>WebSocket, falling back to REST polling if the socket cannot be opened.</summary>
    Auto,
    WebSocket,
    Polling,
}

public sealed class PbxSection
{
    public string Server { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Extension { get; set; } = "";
    /// <summary>Login name. Defaults to "&lt;extension&gt;@&lt;domain&gt;" for user sessions.</summary>
    public string? Username { get; set; }
    public AuthMethod Auth { get; set; } = AuthMethod.UserSession;
}

public sealed class ConnectionSection
{
    public OperatingMode Mode { get; set; } = OperatingMode.Cti;
    public bool AutoReconnect { get; set; } = true;
    public EventTransport Events { get; set; } = EventTransport.Auto;
    public int ReconnectInitialSeconds { get; set; } = 2;
    public int ReconnectMaxSeconds { get; set; } = 60;
    public int RequestTimeoutSeconds { get; set; } = 10;
    /// <summary>Interval for session checks and REST resync while the WebSocket is up.</summary>
    public int HeartbeatSeconds { get; set; } = 30;
    public int PollIntervalSeconds { get; set; } = 3;
}

public sealed class TapiSection
{
    public string LineName { get; set; } = "";
}

public sealed class LoggingSection
{
    public string Level { get; set; } = "Information";
    public int RetentionDays { get; set; } = 7;
    public string? Directory { get; set; }
}

public sealed class IpcSection
{
    /// <summary>Windows SIDs (in addition to SYSTEM/Administrators) allowed to use the control pipe.</summary>
    public List<string> AllowedUserSids { get; set; } = [];
}

public sealed class LineSection
{
    public string Extension { get; set; } = "";
    public string? LineName { get; set; }
    /// <summary>Login name for auth userSession (default: the extension).</summary>
    public string? Username { get; set; }
    /// <summary>Windows users (SIDs) allowed to use this line through the agent (tray app, CLI).</summary>
    public List<string> UserSids { get; set; } = [];

    [JsonIgnore]
    public string EffectiveLineName => string.IsNullOrWhiteSpace(LineName) ? $"Vodia Extension {Extension}" : LineName;
}

public sealed class CtiConfiguration
{
    public PbxSection Pbx { get; set; } = new();
    public ConnectionSection Connection { get; set; } = new();
    public TapiSection Tapi { get; set; } = new();
    public LoggingSection Logging { get; set; } = new();
    public IpcSection Ipc { get; set; } = new();

    /// <summary>
    /// Multi-line / terminal-server mode: one entry per extension, each mapped to Windows users.
    /// Empty = classic single-line mode (pbx.extension, tapi.lineName, ipc.allowedUserSids).
    /// </summary>
    public List<LineSection> Lines { get; set; } = [];

    [JsonIgnore]
    public bool IsMultiLine => Lines.Count > 0;

    /// <summary>The lines this configuration provides (index = IPC/TAPI line id).</summary>
    [JsonIgnore]
    public IReadOnlyList<LineSection> EffectiveLines => IsMultiLine
        ? Lines
        : [new LineSection { Extension = Pbx.Extension, LineName = Tapi.LineName, Username = Pbx.Username, UserSids = Ipc.AllowedUserSids }];

    /// <summary>Single-line configuration for one line (used to run one PBX connection per line).</summary>
    public CtiConfiguration ForLine(LineSection line)
    {
        var c = JsonSerializer.Deserialize<CtiConfiguration>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
        c.Lines = [];
        c.Pbx.Extension = line.Extension;
        c.Tapi.LineName = line.LineName ?? "";
        // Extension accounts log in per line; admin methods share the admin account of pbx.username.
        if (c.Pbx.Auth == AuthMethod.UserSession) c.Pbx.Username = IsMultiLine ? line.Username ?? line.Extension : Pbx.Username;
        c.Ipc.AllowedUserSids = [.. line.UserSids];
        return c;
    }

    [JsonIgnore]
    public string EffectiveUsername => string.IsNullOrWhiteSpace(Pbx.Username) ? $"{Pbx.Extension}@{Pbx.Domain}" : Pbx.Username!;

    [JsonIgnore]
    public string EffectiveLineName => string.IsNullOrWhiteSpace(Tapi.LineName) ? $"Vodia Extension {Pbx.Extension}" : Tapi.LineName;

    /// <summary>Key under which the secret is stored in the platform credential store.</summary>
    [JsonIgnore]
    public string CredentialKey => $"vodia-cti:{Pbx.Server.TrimEnd('/')}:{Pbx.Domain}:{(Pbx.Auth == AuthMethod.UserSession ? EffectiveUsername : "admin:" + (Pbx.Username ?? "admin"))}";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public static partial class ConfigurationValidator
{
    [GeneratedRegex(@"^[A-Za-z0-9._\-]{1,64}$")]
    private static partial Regex ExtensionPattern();

    [GeneratedRegex(@"^(?=.{1,253}$)([A-Za-z0-9]([A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)*$")]
    private static partial Regex HostnamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9._\-@+]{1,128}$")]
    private static partial Regex UsernamePattern();

    /// <summary>String form of a Windows SID (S-1-&lt;authority&gt;-&lt;sub&gt;...), as SecurityIdentifier accepts it.</summary>
    [GeneratedRegex(@"^S-1-\d{1,14}(-\d{1,10}){1,15}$")]
    private static partial Regex SidPattern();

    public static bool IsSid(string? s) => s is not null && SidPattern().IsMatch(s);

    public static IReadOnlyList<string> Validate(CtiConfiguration c)
    {
        var errors = new List<string>();
        // JSON "null" for a section deserializes to null: report it instead of crashing the agent.
        if (c.Pbx is null || c.Connection is null || c.Tapi is null || c.Ipc is null || c.Logging is null || c.Lines is null)
        {
            errors.Add("configuration sections (pbx, connection, tapi, ipc, logging, lines) must not be null");
            return errors;
        }
        if (c.Lines.Any(l => l is null || l.UserSids is null) || c.Ipc.AllowedUserSids is null)
        {
            errors.Add("lines[] entries and SID lists must not be null");
            return errors;
        }
        if (!Uri.TryCreate(c.Pbx.Server, UriKind.Absolute, out var uri))
        {
            errors.Add("pbx.server must be an absolute URL, e.g. https://pbx.example.com");
        }
        else
        {
            if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                errors.Add("pbx.server must use https (plain http is only accepted for a local mock PBX on localhost)");
            else if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                errors.Add("pbx.server must use https");
            if (!string.IsNullOrEmpty(uri.UserInfo)) errors.Add("pbx.server must not contain credentials");
            if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query)) errors.Add("pbx.server must not contain a path or query");
        }
        if (!HostnamePattern().IsMatch(c.Pbx.Domain)) errors.Add("pbx.domain must be a valid tenant/domain name");
        if (!c.IsMultiLine && !ExtensionPattern().IsMatch(c.Pbx.Extension)) errors.Add("pbx.extension must be 1-64 characters [A-Za-z0-9._-]");
        if (c.Lines.Count > 500) errors.Add("lines: at most 500 lines are supported");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < c.Lines.Count; i++)
        {
            var l = c.Lines[i];
            if (!ExtensionPattern().IsMatch(l.Extension)) errors.Add($"lines[{i}].extension must be 1-64 characters [A-Za-z0-9._-]");
            else if (!seen.Add(l.Extension)) errors.Add($"lines[{i}].extension '{l.Extension}' is configured twice");
            if (l.LineName is { Length: > 100 }) errors.Add($"lines[{i}].lineName must be at most 100 characters");
            if (l.Username is { Length: > 0 } lu && !UsernamePattern().IsMatch(lu)) errors.Add($"lines[{i}].username contains invalid characters");
            foreach (var sid in l.UserSids)
                if (!IsSid(sid)) errors.Add($"lines[{i}].userSids: '{sid}' is not a SID");
        }
        if (c.Pbx.Username is { Length: > 0 } u && !UsernamePattern().IsMatch(u)) errors.Add("pbx.username contains invalid characters");
        if (c.Pbx.Auth is AuthMethod.AdminDelegatedSession or AuthMethod.Basic && string.IsNullOrWhiteSpace(c.Pbx.Username))
            errors.Add("pbx.username (admin account) is required for auth methods adminDelegatedSession and basic");
        if (c.Connection.Mode == OperatingMode.Sip) errors.Add("connection.mode 'sip' is not implemented yet (phase 4)");
        if (c.Connection.ReconnectInitialSeconds is < 1 or > 300) errors.Add("connection.reconnectInitialSeconds must be 1..300");
        if (c.Connection.ReconnectMaxSeconds < c.Connection.ReconnectInitialSeconds || c.Connection.ReconnectMaxSeconds > 3600)
            errors.Add("connection.reconnectMaxSeconds must be >= reconnectInitialSeconds and <= 3600");
        if (c.Connection.RequestTimeoutSeconds is < 1 or > 120) errors.Add("connection.requestTimeoutSeconds must be 1..120");
        if (c.Connection.HeartbeatSeconds is < 5 or > 600) errors.Add("connection.heartbeatSeconds must be 5..600");
        if (c.Connection.PollIntervalSeconds is < 1 or > 60) errors.Add("connection.pollIntervalSeconds must be 1..60");
        if (c.Tapi.LineName.Length > 100) errors.Add("tapi.lineName must be at most 100 characters");
        if (c.Logging.RetentionDays is < 0 or > 365) errors.Add("logging.retentionDays must be 0..365");
        foreach (var sid in c.Ipc.AllowedUserSids)
            if (!IsSid(sid)) errors.Add($"ipc.allowedUserSids: '{sid}' is not a SID");
        return errors;
    }
}

public static class ConfigurationStore
{
    private static readonly string[] ForbiddenKeys = ["password", "passwd", "secret", "token", "session"];

    public static CtiConfiguration Load(string path)
    {
        var json = File.ReadAllText(path);
        using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
            RejectSecrets(doc.RootElement, "");
        return JsonSerializer.Deserialize<CtiConfiguration>(json, CtiConfiguration.JsonOptions)
               ?? throw new InvalidDataException("configuration file is empty");
    }

    /// <summary>
    /// Writes the configuration atomically. The temp file is created exclusively with a random name, so a
    /// file a standard user planted next to config.json can never become config.json. When saving the
    /// machine-wide configuration (%ProgramData%\VodiaCti), the folder is first locked down
    /// (owner Administrators, protected DACL) – it lets every user create files by default.
    /// </summary>
    public static void Save(CtiConfiguration config, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows() && string.Equals(Path.TrimEndingDirectorySeparator(dir),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(SecureFiles.MachineDataDirectory())), StringComparison.OrdinalIgnoreCase))
            SecureFiles.ProtectMachineDataDirectories(dir);
        SecureFiles.WriteAllBytesAtomic(path, System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config, CtiConfiguration.JsonOptions)));
    }

    /// <summary>
    /// Loads the machine configuration only if a trusted principal (Administrators/SYSTEM) owns it –
    /// a config.json that a standard user planted before the first setup is ignored (fresh start).
    /// </summary>
    public static CtiConfiguration? LoadTrusted(string path)
    {
        if (!File.Exists(path)) return null;
        if (OperatingSystem.IsWindows() && !SecureFiles.IsOwnedByTrustedPrincipal(path)) return null;
        return Load(path);
    }

    /// <summary>Credentials must never be stored in the JSON file; refuse to load such a file.</summary>
    private static void RejectSecrets(JsonElement e, string path)
    {
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in e.EnumerateObject())
            {
                if (ForbiddenKeys.Any(k => p.Name.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"configuration must not contain secrets ('{path}{p.Name}'); use the credential store");
                RejectSecrets(p.Value, path + p.Name + ".");
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray()) RejectSecrets(item, path);
        }
    }

    public static string DefaultPath()
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VodiaCti", "config.json");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "VodiaCti", "config.json");
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var baseDir = string.IsNullOrEmpty(xdg) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config") : xdg;
        return Path.Combine(baseDir, "vodia-cti", "config.json");
    }
}
