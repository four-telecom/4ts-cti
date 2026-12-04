using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Vodia.Cti.Cli;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Security;
using Vodia.Cti.Core.Telephony;
using Vodia.Cti.Providers.Vodia;
using static Vodia.Cti.Cli.Text;

// vodia-cti – configuration, diagnostics and command-line control.
// Passwords are never accepted as arguments: they are read from the console (no echo) or stdin.

// Redirected output (files, pipes) is written as UTF-8 so names with umlauts survive.
if (Console.IsOutputRedirected) Console.OutputEncoding = new UTF8Encoding(false);
var a = args.ToList();
var configPath = Take(a, "--config") ?? ConfigurationStore.DefaultPath();
if (a.Any(x => x.Contains("password", StringComparison.OrdinalIgnoreCase) && x.StartsWith("--", StringComparison.Ordinal)))
{
    Console.Error.WriteLine("Passwords must not be passed on the command line. Use 'vodia-cti credentials set'.");
    return 2;
}

try
{
    return (a.ElementAtOrDefault(0), a.ElementAtOrDefault(1)) switch
    {
        ("setup", _) => await Setup(),
        ("config", "init") => ConfigInit(a.Skip(2).ToList()),
        ("config", "show") => ConfigShow(),
        ("credentials", "set") => CredentialsSet(),
        ("credentials", "delete") => CredentialsDelete(),
        ("test-connection", _) => await TestConnection(),
        ("status", _) => await AgentCommand(VctiProtocol.Commands.Status, []),
        ("calls", _) => await AgentCommand(VctiProtocol.Commands.Calls, []),
        ("dial", { } number) => await Dial(number, a.Contains("--yes")),
        ("tel", { } uri) => await Dial(uri, a.Contains("--yes")),
        ("hangup", { } callId) => await AgentCommand(VctiProtocol.Commands.Hangup, [callId]),
        ("monitor", _) => await Monitor(),
        ("diag", "login") => await DiagLogin(Take(a, "--out"), a.Contains("--prompt")),
        ("diag", "events") => await DiagEvents(int.TryParse(Take(a, "--seconds"), out var secs) ? secs : 90, Take(a, "--out"), Take(a, "--dial")),
        ("diag", "export") => await DiagExport(Take(a, "--out") ?? $"vodia-cti-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt"),
        _ => Usage(),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
                               or InvalidOperationException or PlatformNotSupportedException or System.Security.Cryptography.CryptographicException)
{
    Console.Error.WriteLine(Redactor.Redact(ex.Message));
    return 1;
}

int Usage()
{
    Console.WriteLine($"""
        {T("usage")}: vodia-cti <command> [--config <path>]
          setup                           interactive setup (server, extension, password, connection test)
          config init --server https://pbx.example.com --domain example.com --extension 101
                      [--username <login>] [--auth userSession|adminDelegatedSession|basic] [--line-name <name>]
          config show
          credentials set | credentials delete
          test-connection                 direct test against the PBX (no agent needed)
          status | calls | monitor        via the running agent
          dial <number> [--yes]           start a call on the extension (asks for confirmation)
          tel <tel:uri> [--yes]           tel: URI handler
          hangup <callId>
          diag export [--out <file>]      sanitised diagnostic report
        """);
    return 64;
}

// Existing machine configuration is only merged if a trusted principal owns it (a standard user could have
// planted config.json in %ProgramData% before the first setup).
// Agent data (caller names/numbers come from remote callers) is printed without control characters,
// so it cannot inject terminal escape sequences or fake output lines.
static string SafeText(string s) => s.Any(char.IsControl) ? new string(s.Select(c => char.IsControl(c) ? '?' : c).ToArray()) : s;

CtiConfiguration LoadForUpdate()
{
    var machine = OperatingSystem.IsWindows() && string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(ConfigurationStore.DefaultPath()), StringComparison.OrdinalIgnoreCase);
    if (machine) return ConfigurationStore.LoadTrusted(configPath) ?? new CtiConfiguration();
    return File.Exists(configPath) ? ConfigurationStore.Load(configPath) : new CtiConfiguration();
}

int ConfigInit(List<string> o)
{
    if (OperatingSystem.IsWindows() && !IsWindowsAdmin()
        && string.Equals(Path.GetFullPath(configPath), Path.GetFullPath(ConfigurationStore.DefaultPath()), StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine(T("setup.admin"));
        return 1;
    }
    var config = LoadForUpdate();
    config.Pbx.Server = Take(o, "--server") ?? config.Pbx.Server;
    config.Pbx.Domain = Take(o, "--domain") ?? config.Pbx.Domain;
    config.Pbx.Extension = Take(o, "--extension") ?? config.Pbx.Extension;
    config.Pbx.Username = Take(o, "--username") ?? config.Pbx.Username;
    if (Take(o, "--auth") is { } auth) config.Pbx.Auth = Enum.Parse<AuthMethod>(auth, ignoreCase: true);
    config.Tapi.LineName = Take(o, "--line-name") ?? config.Tapi.LineName;
    if (OperatingSystem.IsWindows())
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        if (!config.Ipc.AllowedUserSids.Contains(sid)) config.Ipc.AllowedUserSids.Add(sid);
    }
    var errors = ConfigurationValidator.Validate(config);
    if (errors.Count > 0)
    {
        Console.Error.WriteLine(T("config.invalid"));
        foreach (var e in errors) Console.Error.WriteLine("  - " + e);
        return 1;
    }
    ConfigurationStore.Save(config, configPath);
    Console.WriteLine(T("config.saved", configPath));
    return 0;
}

int ConfigShow()
{
    var config = LoadConfig();
    if (config is null) return 1;
    Console.WriteLine(JsonSerializer.Serialize(config, CtiConfiguration.JsonOptions));
    return 0;
}

int CredentialsSet()
{
    var config = LoadConfig();
    if (config is null) return 1;
    var account = config.Pbx.Auth == AuthMethod.UserSession ? config.EffectiveUsername : config.Pbx.Username!;
    Console.Write(T("cred.prompt", account));
    var secret = ReadSecret();
    Console.WriteLine();
    if (secret.Length == 0)
    {
        Console.Error.WriteLine(T("cred.empty"));
        return 1;
    }
    CredentialStoreFactory.CreateDefault().Save(config.CredentialKey, secret);
    Console.WriteLine(T("cred.saved", RuntimeInformation.OSDescription));
    return 0;
}

int CredentialsDelete()
{
    var config = LoadConfig();
    if (config is null) return 1;
    Console.WriteLine(CredentialStoreFactory.CreateDefault().Delete(config.CredentialKey) ? T("cred.deleted") : T("cred.none"));
    return 0;
}

async Task<int> Setup()
{
    if (OperatingSystem.IsWindows() && !IsWindowsAdmin())
    {
        Console.Error.WriteLine(T("setup.admin"));
        return 1;
    }
    Console.WriteLine(T("setup.title"));
    var config = LoadForUpdate();
    config.Pbx.Server = Ask(T("setup.server"), config.Pbx.Server);
    config.Pbx.Domain = Ask(T("setup.domain"), config.Pbx.Domain);
    config.Pbx.Extension = Ask(T("setup.extension"), config.Pbx.Extension);
    var authDefault = config.Pbx.Auth switch { AuthMethod.AdminDelegatedSession => "2", AuthMethod.Basic => "3", _ => "1" };
    config.Pbx.Auth = Ask(T("setup.auth"), authDefault) switch { "2" => AuthMethod.AdminDelegatedSession, "3" => AuthMethod.Basic, _ => AuthMethod.UserSession };
    var userDefault = config.Pbx.Auth == AuthMethod.UserSession ? (config.Pbx.Username ?? $"{config.Pbx.Extension}@{config.Pbx.Domain}") : (config.Pbx.Username ?? "");
    var user = Ask(config.Pbx.Auth == AuthMethod.UserSession ? T("setup.user") : T("setup.admin.user"), userDefault);
    config.Pbx.Username = config.Pbx.Auth == AuthMethod.UserSession && user == $"{config.Pbx.Extension}@{config.Pbx.Domain}" ? null : user;
    config.Tapi.LineName = Ask(T("setup.linename"), string.IsNullOrEmpty(config.Tapi.LineName) ? $"Vodia Extension {config.Pbx.Extension}" : config.Tapi.LineName);
    if (OperatingSystem.IsWindows())
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        if (!config.Ipc.AllowedUserSids.Contains(sid)) config.Ipc.AllowedUserSids.Add(sid);
    }
    var errors = ConfigurationValidator.Validate(config);
    if (errors.Count > 0)
    {
        Console.Error.WriteLine(T("config.invalid"));
        foreach (var e in errors) Console.Error.WriteLine("  - " + e);
        return 1;
    }

    var account = config.Pbx.Auth == AuthMethod.UserSession ? config.EffectiveUsername : config.Pbx.Username!;
    var store = CredentialStoreFactory.CreateDefault();
    var hasSecret = store.TryGet(config.CredentialKey) is not null;
    Console.Write(T("cred.prompt", account) + (hasSecret ? T("setup.keep") : ""));
    var secret = ReadSecret();
    Console.WriteLine();
    if (secret.Length > 0) store.Save(config.CredentialKey, secret);
    else if (!hasSecret)
    {
        Console.Error.WriteLine(T("cred.empty"));
        return 1;
    }

    ConfigurationStore.Save(config, configPath);
    Console.WriteLine(T("config.saved", configPath));
    if (OperatingSystem.IsWindows()) UpdateTspRegistry(config);

    var result = await TestConnection();
    Console.WriteLine(result == 0 ? T("setup.done") : T("setup.check"));
    return result;
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static bool IsWindowsAdmin()
{
    using var id = WindowsIdentity.GetCurrent();
    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
}

// The TSP reads extension and line name from HKLM at provider start (written by the installer).
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static void UpdateTspRegistry(CtiConfiguration config)
{
    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Vodia\UniversalCti", writable: true);
    if (key is null) return; // TSP not installed (e.g. CLI-only test)
    var changed = !string.Equals(key.GetValue("Extension") as string, config.Pbx.Extension, StringComparison.Ordinal) ||
                  !string.Equals(key.GetValue("LineName") as string, config.EffectiveLineName, StringComparison.Ordinal);
    key.SetValue("Extension", config.Pbx.Extension);
    key.SetValue("LineName", config.EffectiveLineName);
    if (changed) Console.WriteLine(T("setup.tapirestart"));
}

static string Ask(string prompt, string current)
{
    Console.Write(string.IsNullOrEmpty(current) ? $"{prompt}: " : $"{prompt} [{current}]: ");
    var input = Console.ReadLine()?.Trim();
    return string.IsNullOrEmpty(input) ? current : input;
}

async Task<int> TestConnection()
{
    var config = LoadConfig();
    if (config is null) return 1;
    var store = CredentialStoreFactory.CreateDefault();
    var options = new VodiaClientOptions(new Uri(config.Pbx.Server), config.Pbx.Domain, config.Pbx.Extension, config.Pbx.Auth,
        config.Pbx.Auth == AuthMethod.UserSession ? config.EffectiveUsername : config.Pbx.Username!, TimeSpan.FromSeconds(config.Connection.RequestTimeoutSeconds));
    using var client = new VodiaClient(options, () => store.TryGet(config.CredentialKey));
    try
    {
        await client.LoginAsync(CancellationToken.None);
        using var calls = await client.GetCallsAsync(CancellationToken.None);
        Console.WriteLine(T("test.ok", calls.RootElement.GetArrayLength()));
        return 0;
    }
    catch (VodiaAuthenticationException ex)
    {
        Console.Error.WriteLine(T("test.auth", ex.Message));
        return 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or TimeoutException or VodiaApiException or JsonException)
    {
        Console.Error.WriteLine(T("test.fail", Redactor.Redact(ex.Message)));
        return 1;
    }
}

async Task<int> Dial(string number, bool yes)
{
    var config = LoadConfig();
    if (config is null) return 1;
    if (!PhoneNumber.TryNormalize(number, out var normalized, out var error))
    {
        Console.Error.WriteLine(T("cmd.fail", "INVALIDARG", error));
        return 1;
    }
    if (!yes)
    {
        Console.Write(T("dial.confirm", normalized, config.Pbx.Extension));
        if (!IsYes(Console.ReadLine()))
        {
            Console.WriteLine(T("dial.cancel"));
            return 1;
        }
    }
    // Dial device chosen in the installer / tray options: the Vodia web phone opens in the browser.
    if (OperatingSystem.IsWindows() && DialPreference.Effective == DialDevice.Browser)
    {
        Console.WriteLine(T("dial.browser", normalized));
        var pbx = new Uri(config.Pbx.Server);
        var hasDialPage = true; // newer PBX versions: dial.htm (makecall.htm was removed); older ones: makecall.htm
        try
        {
            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var head = await probe.GetAsync(VodiaApi.DialPageProbeUrl(pbx), HttpCompletionOption.ResponseHeadersRead);
            hasDialPage = head.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        var url = hasDialPage ? VodiaApi.DialPageUrl(pbx, normalized) : VodiaApi.MakeCallUrl(pbx, normalized);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
        return 0;
    }
    // Vodia Phone app: only the tray app can hand the number to the Store app; the CLI dials via the PBX.
    if (OperatingSystem.IsWindows() && DialPreference.Effective == DialDevice.VodiaApp) Console.WriteLine(T("dial.app"));
    // Terminal-server mode: the agent shows each user only their own line(s); dial on the first one.
    await using var client = await ConnectAgent();
    if (client is null) return 1;
    var lines = await client.RequestAsync(VctiProtocol.Commands.Lines, [], TimeSpan.FromSeconds(10));
    var lineId = lines.IsSuccess && lines.Values.Length >= 2 ? lines.Values[1] : "0";
    var r = await client.RequestAsync(VctiProtocol.Commands.Dial, [lineId, normalized, Guid.NewGuid().ToString("N")], TimeSpan.FromSeconds(20));
    if (!r.IsSuccess)
    {
        Console.Error.WriteLine(T("cmd.fail", r.Status, string.Join(" ", r.Values)));
        return 1;
    }
    Console.WriteLine(T("dial.ok", r.Values.FirstOrDefault()));
    return 0;
}

async Task<int> AgentCommand(string command, string[] cmdArgs, Action<VctiResponse>? onSuccess = null)
{
    await using var client = await ConnectAgent();
    if (client is null) return 1;
    var r = await client.RequestAsync(command, cmdArgs, TimeSpan.FromSeconds(20));
    if (!r.IsSuccess)
    {
        Console.Error.WriteLine(T("cmd.fail", r.Status, string.Join(" ", r.Values)));
        return 1;
    }
    if (onSuccess is not null) onSuccess(r);
    else Console.WriteLine(string.Join("\t", r.Values.Select(SafeText)));
    return 0;
}

async Task<int> Monitor()
{
    await using var client = await ConnectAgent();
    if (client is null) return 1;
    client.EventReceived += e => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {string.Join("  ", e.Select(SafeText))}");
    Console.WriteLine(T("monitor"));
    await client.RequestAsync(VctiProtocol.Commands.Sync, [], TimeSpan.FromSeconds(10));
    var done = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
    await done.Task;
    return 0;
}

// Records raw call-state pushes (WebSocket own-calls) and REST call-list polls of the extension:
// field names, raw "state"/"type" values; numbers/URIs masked to the last 3 digits.
// Optional --dial <number> starts ONE click-to-dial (remote-dial) after the recorder is connected.
async Task<int> DiagEvents(int seconds, string? outPath, string? dial)
{
    var config = LoadConfig();
    if (config is null) return 1;
    var store = CredentialStoreFactory.CreateDefault();
    var report = new StringBuilder();
    void W(string s) { var line = $"{DateTime.Now:HH:mm:ss.fff} {s}"; report.AppendLine(line); Console.WriteLine(line); }
    var options = new VodiaClientOptions(new Uri(config.Pbx.Server), config.Pbx.Domain, config.Pbx.Extension, config.Pbx.Auth,
        config.Pbx.Auth == AuthMethod.UserSession ? config.EffectiveUsername : config.Pbx.Username!, TimeSpan.FromSeconds(10));
    using var client = new VodiaClient(options, () => store.TryGet(config.CredentialKey));
    await client.LoginAsync(CancellationToken.None);
    W("logged in");

    string Mask(string? v) => v is null ? "null" : Redactor.RedactForExport(v);
    string Describe(JsonElement call)
    {
        var parts = new List<string>();
        foreach (var p in call.EnumerateObject())
        {
            var shown = p.Name is "state" or "type" or "direction" or "dir" or "mode" or "hold" or "holding" or "status"
                ? p.Value.GetRawText()
                : p.Value.ValueKind switch
                {
                    JsonValueKind.String => "\"" + Mask(p.Value.GetString()) + "\"",
                    JsonValueKind.Number => p.Value.GetRawText(),
                    JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => p.Value.GetRawText(),
                    _ => p.Value.ValueKind.ToString().ToLowerInvariant(),
                };
            parts.Add($"{p.Name}={shown}");
        }
        return "{" + string.Join(", ", parts) + "}";
    }

    using var ws = new System.Net.WebSockets.ClientWebSocket();
    ws.Options.Cookies = client.Cookies;
    var wsUri = new UriBuilder(new Uri(config.Pbx.Server)) { Scheme = "wss" }.Uri;
    await ws.ConnectAsync(new Uri(wsUri, VodiaApi.WebSocketPath(config.Pbx.Domain, config.Pbx.Extension)), CancellationToken.None);
    foreach (var m in new[] { VodiaApi.Messages.AvoidDisconnect, VodiaApi.Messages.SubscribeOwnCalls })
        await ws.SendAsync(Encoding.UTF8.GetBytes(m), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
    W("websocket connected, own-calls subscribed");

    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    var receive = Task.Run(async () =>
    {
        var buffer = new byte[256 * 1024];
        while (!cts.IsCancellationRequested)
        {
            using var msg = new MemoryStream();
            System.Net.WebSockets.WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, cts.Token);
                msg.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);
            if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) { W("websocket closed by PBX"); return; }
            try
            {
                using var doc = JsonDocument.Parse(msg.ToArray());
                var root = doc.RootElement;
                var action = root.TryGetProperty("action", out var ac) ? ac.ToString() : "(no action)";
                if (action == "call-state" && root.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                {
                    W($"WS call-state: {calls.GetArrayLength()} call(s)");
                    foreach (var c in calls.EnumerateArray()) W("   " + Describe(c));
                }
                else W($"WS {action}: keys [{(root.ValueKind == JsonValueKind.Object ? string.Join(", ", root.EnumerateObject().Select(p => p.Name)) : root.ValueKind.ToString())}]");
            }
            catch (JsonException) { W($"WS non-JSON message ({msg.Length} bytes)"); }
        }
    });
    var poll = Task.Run(async () =>
    {
        string? last = null;
        while (!cts.IsCancellationRequested)
        {
            try
            {
                using var doc = await client.GetCallsAsync(cts.Token);
                var text = string.Join(" | ", doc.RootElement.EnumerateArray().Select(Describe));
                if (text != last) W($"REST calls: [{text}]");
                last = text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { W("REST error: " + Redactor.Redact(ex.Message)); }
            await Task.Delay(1000, cts.Token);
        }
    });
    if (dial is not null)
    {
        await Task.Delay(1500);
        if (!PhoneNumber.TryNormalize(dial, out var n, out var err)) { W("invalid number: " + err); }
        else
        {
            await client.DialAsync(n, CancellationToken.None);
            W($"remote-dial sent to {Redactor.MaskNumber(n)}");
        }
    }
    try { await Task.WhenAll(receive, poll); } catch (OperationCanceledException) { } catch (System.Net.WebSockets.WebSocketException ex) { W("websocket error: " + ex.Message); }
    W("recording finished");
    if (outPath is not null) await File.WriteAllTextAsync(outPath, report.ToString());
    return 0;
}

// Shows the STRUCTURE of the PBX login response (status, header names, cookie names/attributes,
// JSON keys with value types/lengths). Secrets and values are never printed.
async Task<int> DiagLogin(string? outPath, bool prompt)
{
    var config = LoadConfig();
    if (config is null) return 1;
    var stored = CredentialStoreFactory.CreateDefault().TryGet(config.CredentialKey);
    var report = new StringBuilder();
    void W(string s) { report.AppendLine(s); Console.WriteLine(s); }
    W($"diag login – server {config.Pbx.Server}, auth {config.Pbx.Auth}");
    W("stored password: " + (stored is null ? "(none)" : Classes(stored)));
    string secret;
    if (prompt)
    {
        Console.Write(T("cred.prompt", config.EffectiveUsername));
        secret = ReadSecret();
        Console.WriteLine();
        W("typed password:  " + Classes(secret));
        W("typed == stored: " + (stored is not null && string.Equals(secret, stored, StringComparison.Ordinal)));
    }
    else if (stored is null) { Console.Error.WriteLine(T("cred.none")); return 1; }
    else secret = stored;
    // With --prompt exactly one attempt (configured username) is made.
    var users = new List<string> { config.EffectiveUsername };
    var full = $"{config.Pbx.Extension}@{config.Pbx.Domain}";
    if (!prompt && !users.Contains(full)) users.Add(full);

    // Composition only – never the characters themselves.
    static string Classes(string s) =>
        $"length {s.Length}, letters {s.Count(char.IsLetter)}, digits {s.Count(char.IsDigit)}, other {s.Count(c => !char.IsLetterOrDigit(c))}, " +
        $"non-ASCII {s.Count(c => c > 0x7F)}, control/whitespace {s.Count(c => char.IsControl(c) || char.IsWhiteSpace(c))}";

    using var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false };
    using var http = new HttpClient(handler) { BaseAddress = new Uri(config.Pbx.Server), Timeout = TimeSpan.FromSeconds(15) };
    // Header variants: a browser always sends Origin/Referer (and a browser User-Agent) on fetch POSTs.
    var origin = new Uri(config.Pbx.Server).GetLeftPart(UriPartial.Authority);
    var variants = new List<(string Name, Dictionary<string, string> Headers)>();
    if (a.Contains("--browser-headers"))
    {
        variants.Add(("Origin+Referer", new() { ["Origin"] = origin, ["Referer"] = origin + "/" }));
        variants.Add(("Origin+Referer+browser User-Agent", new()
        {
            ["Origin"] = origin, ["Referer"] = origin + "/",
            ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36",
        }));
        users = [config.EffectiveUsername];
    }
    else variants.Add(("plain", new()));
    Dictionary<string, string> extra = [];
    foreach (var (variantName, variantHeaders) in variants)
    foreach (var user in users)
    {
        extra = variantHeaders;
        W($"=== challenge login, username '{user}', headers: {variantName}");
        var jar = new Dictionary<string, string>();
        try
        {
            var (_, s0) = await Step("GET /rest/system/session", HttpMethod.Get, "/rest/system/session", null, jar);
            var (_, s1) = await Step("POST /rest/system/login get-password", HttpMethod.Post, "/rest/system/login",
                JsonSerializer.Serialize(new { method = "get-password", username = user }), jar);
            if (s1 is null || s1.Value.ValueKind != JsonValueKind.Object || !s1.Value.TryGetProperty("challenge", out var ch)) { W("no challenge – stop"); continue; }
            var root = s1.Value;
            var algorithm = root.TryGetProperty("algorithm", out var al) ? al.ToString() : "";
            W($"algorithm = '{algorithm}', totp = {(root.TryGetProperty("totp", out var tp) ? tp.GetRawText() : "(absent)")}");
            var pw = algorithm == "2x" ? Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant() : secret;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{user}:{pw}:{ch.GetString()}"))).ToLowerInvariant();
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject(); w.WriteString("method", "login-password"); w.WritePropertyName("id"); root.GetProperty("id").WriteTo(w);
                w.WriteString("username", user); w.WriteString("hash", hash); w.WriteEndObject();
            }
            var (status, s2) = await Step("POST /rest/system/login login-password", HttpMethod.Post, "/rest/system/login", Encoding.UTF8.GetString(ms.ToArray()), jar);
            if (s2 is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                W("RESULT: login OK for username '" + user + "' with headers " + variantName);
                await Step("GET /rest/system/session (after login)", HttpMethod.Get, "/rest/system/session", null, jar);
                goto done;
            }
            W($"RESULT: rejected (HTTP {status})");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            W("request failed: " + Redactor.Redact(ex.Message));
        }
    }
    done:

    async Task<(int Status, JsonElement? Json)> Step(string title, HttpMethod method, string path, string? json, Dictionary<string, string> jar)
    {
        W("--- " + title);
        using var req = new HttpRequestMessage(method, path);
        if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (jar.Count > 0) req.Headers.Add("Cookie", string.Join("; ", jar.Select(kv => $"{kv.Key}={kv.Value}")));
        foreach (var (k, v) in extra) req.Headers.TryAddWithoutValidation(k, v);
        W("sent cookies: " + (jar.Count == 0 ? "(none)" : string.Join(", ", jar.Keys)));
        using var resp = await http.SendAsync(req);
        W($"status: {(int)resp.StatusCode} {resp.StatusCode}, content-type: {resp.Content.Headers.ContentType}");
        if (resp.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var c in cookies)
            {
                var parts = c.Split(';').Select(p => p.Trim()).ToList();
                var nv = parts[0].Split('=', 2);
                if (nv.Length == 2) jar[nv[0]] = nv[1];
                W($"set-cookie: name='{nv[0]}' valueLength={(nv.Length > 1 ? nv[1].Length : 0)} attributes=[{string.Join("; ", parts.Skip(1))}]");
            }
        else W("set-cookie: (none)");
        var text = await resp.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(text);
            W($"body ({text.Length} chars): " + Shape(doc.RootElement));
            return ((int)resp.StatusCode, doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            W($"body ({text.Length} chars, not JSON): " + new string(text.Take(60).Select(c2 => char.IsLetterOrDigit(c2) ? 'x' : c2).ToArray()));
            return ((int)resp.StatusCode, null);
        }
    }
    if (outPath is not null) await File.WriteAllTextAsync(outPath, report.ToString());
    return 0;

    static string Shape(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(", ", e.EnumerateObject().Select(p => $"\"{p.Name}\": {Shape(p.Value)}")) + "}",
        JsonValueKind.Array => "[" + string.Join(", ", e.EnumerateArray().Take(5).Select(Shape)) + (e.GetArrayLength() > 5 ? ", …" : "") + "]",
        JsonValueKind.String => $"string(len={e.GetString()!.Length})",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => e.GetRawText(),
        _ => e.ValueKind.ToString().ToLowerInvariant(),
    };
}

async Task<int> DiagExport(string outPath)
{
    var sb = new StringBuilder();
    sb.AppendLine($"4TS CTI für Vodia diagnostic report – {DateTimeOffset.Now:O}");
    sb.AppendLine($"Version: {typeof(VctiProtocol).Assembly.GetName().Version}");
    sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), .NET {Environment.Version}");
    var config = File.Exists(configPath) ? ConfigurationStore.Load(configPath) : null;
    if (config is not null)
    {
        config.Ipc.AllowedUserSids = config.Ipc.AllowedUserSids.Select(_ => "S-1-…").ToList();
        sb.AppendLine("Configuration (secrets are never stored there):");
        sb.AppendLine(Redactor.RedactForExport(JsonSerializer.Serialize(config, CtiConfiguration.JsonOptions)));
        var hasSecret = CredentialStoreFactory.CreateDefault().TryGet(config.CredentialKey) is not null;
        sb.AppendLine($"Credential stored: {(hasSecret ? "yes" : "no")}");
        var problems = ConfigurationValidator.Validate(config);
        sb.AppendLine($"Validation: {(problems.Count == 0 ? "OK" : string.Join("; ", problems))}");
    }
    else sb.AppendLine($"No configuration at {configPath}");

    try
    {
        await using var client = await VctiClient.ConnectAsync(null, "diag", TimeSpan.FromSeconds(3));
        var status = await client.RequestAsync(VctiProtocol.Commands.Status, [], TimeSpan.FromSeconds(5));
        sb.AppendLine($"Agent status: {status.Status} {Redactor.RedactForExport(string.Join(" ", status.Values))}");
    }
    catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or System.Net.Sockets.SocketException)
    {
        sb.AppendLine($"Agent: not reachable ({ex.GetType().Name})");
    }

    var logDir = config?.Logging.Directory ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "logs");
    if (Directory.Exists(logDir))
    {
        var latest = Directory.GetFiles(logDir, "agent-*.log").OrderDescending().FirstOrDefault();
        if (latest is not null)
        {
            sb.AppendLine($"--- last 200 lines of {Path.GetFileName(latest)} (phone numbers masked) ---");
            using var fs = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var lines = new Queue<string>();
            while (reader.ReadLine() is { } l)
            {
                lines.Enqueue(l);
                if (lines.Count > 200) lines.Dequeue();
            }
            foreach (var l in lines) sb.AppendLine(Redactor.RedactForExport(l));
        }
    }
    await File.WriteAllTextAsync(outPath, sb.ToString());
    Console.WriteLine(T("diag.saved", Path.GetFullPath(outPath)));
    return 0;
}

async Task<VctiClient?> ConnectAgent()
{
    try
    {
        return await VctiClient.ConnectAsync(null, "cli", TimeSpan.FromSeconds(3));
    }
    catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or System.Net.Sockets.SocketException)
    {
        Console.Error.WriteLine(T("agent.down", ex.GetType().Name));
        return null;
    }
}

CtiConfiguration? LoadConfig()
{
    if (!File.Exists(configPath))
    {
        Console.Error.WriteLine(T("config.missing", configPath));
        return null;
    }
    return ConfigurationStore.Load(configPath);
}

static string ReadSecret()
{
    if (Console.IsInputRedirected) return Console.In.ReadLine() ?? "";
    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
    }
    return sb.ToString();
}

static string? Take(List<string> list, string name)
{
    var i = list.IndexOf(name);
    if (i < 0 || i + 1 >= list.Count) return null;
    var value = list[i + 1];
    list.RemoveRange(i, 2);
    return value;
}
