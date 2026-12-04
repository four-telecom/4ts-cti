using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vodia.Cti.Core.Configuration;

namespace Vodia.Cti.Providers.Vodia;

public sealed class VodiaAuthenticationException(string message) : Exception(message);

public sealed class VodiaApiException(HttpStatusCode? status, string message) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = status;
}

public sealed record VodiaClientOptions(
    Uri Server,
    string Domain,
    string Extension,
    AuthMethod Auth,
    string Username,
    TimeSpan RequestTimeout);

/// <summary>
/// Thin, thread-safe REST client for the documented Vodia endpoints (see <see cref="VodiaApi"/>).
/// TLS certificates are validated by the platform; there is deliberately no option to disable it.
/// The password is fetched from the credential store for every login and never kept in a field.
/// </summary>
public sealed class VodiaClient : IDisposable
{
    private const int MaxResponseBytes = 1024 * 1024;
    private readonly VodiaClientOptions _options;
    private readonly Func<string?> _secretProvider;
    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private AuthenticationHeaderValue? _basic;
    private volatile bool _loggedIn;

    public VodiaClient(VodiaClientOptions options, Func<string?> secretProvider, HttpMessageHandler? handler = null)
    {
        _options = options;
        _secretProvider = secretProvider;
        handler ??= new SocketsHttpHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AllowAutoRedirect = false, // never follow a redirect with credentials
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = options.RequestTimeout,
        };
        _http = new HttpClient(handler) { BaseAddress = options.Server, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VodiaUniversalCti", typeof(VodiaClient).Assembly.GetName().Version?.ToString() ?? "0"));
    }

    public CookieContainer Cookies => _cookies;
    public bool IsLoggedIn => _loggedIn;
    public AuthenticationHeaderValue? BasicAuthorization => _basic;

    /// <summary>Current session id (for the WebSocket handshake), or null with Basic auth.</summary>
    public string? SessionId => _cookies.GetCookies(_options.Server)[VodiaApi.SessionCookieName]?.Value;

    public async Task LoginAsync(CancellationToken ct)
    {
        await _loginLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _loggedIn = false;
            ClearSessionCookie();
            var secret = _secretProvider() ?? throw new VodiaAuthenticationException("no password stored for this account – run 'vodia-cti credentials set'");
            switch (_options.Auth)
            {
                case AuthMethod.UserSession:
                    await UserSessionLoginAsync(secret, ct).ConfigureAwait(false);
                    break;
                case AuthMethod.AdminDelegatedSession:
                    await DelegatedLoginAsync(secret, ct).ConfigureAwait(false);
                    break;
                case AuthMethod.Basic:
                    _basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Username}:{secret}")));
                    break;
            }
            await VerifySessionAsync(ct).ConfigureAwait(false);
            _loggedIn = true;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    /// <summary>GET /rest/system/session – documented way to check that a session is still valid.</summary>
    public async Task VerifySessionAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, VodiaApi.SessionPath, null, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _loggedIn = false;
            throw new VodiaAuthenticationException("session rejected by PBX");
        }
        await EnsureSuccessAsync(response, "session check", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// PBX software version from the logged-in session (GET /rest/system/session → "version"; the user portal
    /// stores the same field, pbx-login-form.js). Null if the PBX does not report it. Diagnostics only.
    /// </summary>
    public async Task<string?> GetPbxVersionAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(HttpMethod.Get, VodiaApi.SessionPath, null, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = ParseObject(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
            if (doc is null || !doc.RootElement.TryGetProperty("version", out var v)) return null;
            var text = v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null };
            return string.IsNullOrWhiteSpace(text) ? null : text.Length > 40 ? text[..40] : text.Trim();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or VodiaApiException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>GET /rest/user/{ext}@{domain}/calls → JSON array.</summary>
    public async Task<JsonDocument> GetCallsAsync(CancellationToken ct)
    {
        using var response = await SendAuthorizedAsync(HttpMethod.Get, CallsPath, null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "call list", ct).ConfigureAwait(false);
        var body = await ReadLimitedAsync(response, ct).ConfigureAwait(false);
        var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            doc.Dispose();
            throw new VodiaApiException(response.StatusCode, "call list is not a JSON array");
        }
        return doc;
    }

    /// <summary>POST /rest/user/{ext}@{domain}/calls {"remote-dial": number}.</summary>
    public async Task DialAsync(string normalizedNumber, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["remote-dial"] = normalizedNumber });
        // A 401 means the request was not executed, so one retry after re-login cannot double-dial.
        using var response = await SendAuthorizedAsync(HttpMethod.Post, CallsPath, body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "dial", ct).ConfigureAwait(false);
    }

    /// <summary>POST /rest/user/{ext}@{domain}/calls {"hangup": id}.</summary>
    public Task HangupAsync(string pbxCallId, CancellationToken ct) => CallActionAsync(VodiaApi.CallActions.Hangup, pbxCallId, ct);

    /// <summary>
    /// POST /rest/user/{ext}@{domain}/calls {action: id} – "hangup", "reject" (ringing call) or "remote-answer"
    /// (the PBX makes the ringing device pick up), exactly as the Vodia user portal sends them (modules/api.js).
    /// </summary>
    public async Task CallActionAsync(string action, string pbxCallId, CancellationToken ct)
    {
        // Numeric ids as numbers, but only if that is lossless ("00123" stays a string).
        object id = long.TryParse(pbxCallId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var numeric)
            && numeric.ToString(System.Globalization.CultureInfo.InvariantCulture) == pbxCallId ? numeric : pbxCallId;
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { [action] = id });
        using var response = await SendAuthorizedAsync(HttpMethod.Post, CallsPath, body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, action, ct).ConfigureAwait(false);
    }

    private string CallsPath => VodiaApi.UserCallsPath(_options.Extension, _options.Domain);

    /// <summary>GET user_settings → value of one user-level setting ("" if not set for the user).</summary>
    public async Task<string> GetUserSettingAsync(string name, CancellationToken ct)
    {
        using var response = await SendAuthorizedAsync(HttpMethod.Get, VodiaApi.UserSettingsPath(_options.Domain, _options.Extension), null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "user settings", ct).ConfigureAwait(false);
        using var doc = ParseObject(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
        if (doc is not null && doc.RootElement.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
            && settings.TryGetProperty(name, out var entry) && entry.ValueKind == JsonValueKind.Object
            && entry.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString()!;
        return "";
    }

    /// <summary>POST user_settings {"table":"users","settings":[{"name":n,"value":v}]} (as the user portal saves it).</summary>
    public async Task SetUserSettingAsync(string name, string value, CancellationToken ct)
    {
        var body = Json(w =>
        {
            w.WriteString("table", "users");
            w.WriteStartArray("settings");
            w.WriteStartObject();
            w.WriteString("name", name);
            w.WriteString("value", value);
            w.WriteEndObject();
            w.WriteEndArray();
        });
        using var response = await SendAuthorizedAsync(HttpMethod.Post, VodiaApi.UserSettingsPath(_options.Domain, _options.Extension), body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "save user setting", ct).ConfigureAwait(false);
    }

    private async Task UserSessionLoginAsync(string secret, CancellationToken ct)
    {
        if (await ChallengeLoginAsync(secret, ct).ConfigureAwait(false)) return;
        await LegacyMd5LoginAsync(secret, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Challenge-response login used by the PBX's own web login (not described in doc.vodia.com):
    ///   POST /rest/system/login {"method":"get-password","username":u} → {id, challenge[, algorithm][, totp][, timeout]}
    ///   p = algorithm "1x" → password; algorithm "2x" or no algorithm → md5hex(password)
    ///   POST /rest/system/login {"method":"login-password","id":id,"username":u,"hash":sha256hex(u:p:challenge)} → {success} | {error[, retry]}
    /// Verified: Vodia 70.x (js/welcome.js: algorithm "1x" = plain password) and the version installed on
    /// the test PBX on 2026-11-20 (custom/pbx-login-form.js: no "algorithm" field, password always md5-hashed;
    /// HTTP 429 + Retry-After when rate limited).
    /// The session is the "session" cookie. Returns false if the PBX does not offer this endpoint.
    /// </summary>
    private async Task<bool> ChallengeLoginAsync(string secret, CancellationToken ct)
    {
        // Obtain the (anonymous) session cookie first, as the browser does by loading the page.
        using (var prime = await SendAsync(HttpMethod.Get, VodiaApi.SessionPath, null, ct).ConfigureAwait(false)) { }

        var user = _options.Username;
        JsonElement id;
        string challenge, algorithm;
        using (var response = await SendAsync(HttpMethod.Post, VodiaApi.LoginPath, Json(w => { w.WriteString("method", "get-password"); w.WriteString("username", user); }), ct).ConfigureAwait(false))
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return false; // older PBX
            ThrowIfRateLimited(response);
            await EnsureSuccessAsync(response, "login challenge", ct).ConfigureAwait(false);
            using var doc = ParseObject(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
            if (doc is null) return false;
            var root = doc.RootElement;
            if (!root.TryGetProperty("challenge", out var c) || c.ValueKind != JsonValueKind.String || !root.TryGetProperty("id", out var i))
                throw new VodiaAuthenticationException("login challenge rejected (unknown account?)");
            if (root.TryGetProperty("totp", out var totp) && totp.ValueKind is JsonValueKind.True or JsonValueKind.String or JsonValueKind.Number)
                throw new VodiaAuthenticationException("a second factor (TOTP) is enabled for this account – use the auth method adminDelegatedSession");
            id = i.Clone();
            challenge = c.GetString()!;
            algorithm = root.TryGetProperty("algorithm", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : "";
        }

        // Only the explicit "1x" of older versions uses the plain password; newer versions send no algorithm
        // and always hash it (pbx-login-form.js: "if (password) password = MD5(password)").
        var password = algorithm == "1x" ? secret : Hex(MD5.HashData(Encoding.UTF8.GetBytes(secret)));
        var hash = Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"{user}:{password}:{challenge}")));
        var body = Json(w =>
        {
            w.WriteString("method", "login-password");
            w.WritePropertyName("id");
            id.WriteTo(w);
            w.WriteString("username", user);
            w.WriteString("hash", hash);
        });
        using var login = await SendAsync(HttpMethod.Post, VodiaApi.LoginPath, body, ct).ConfigureAwait(false);
        ThrowIfRateLimited(login);
        if (login.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new VodiaAuthenticationException("login rejected by PBX");
        await EnsureSuccessAsync(login, "login", ct).ConfigureAwait(false);
        using var result = ParseObject(await ReadLimitedAsync(login, ct).ConfigureAwait(false));
        if (result is null || !result.RootElement.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            var error = result is not null && result.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            throw new VodiaAuthenticationException(error switch
            {
                "totp" => "a second factor (TOTP) is enabled for this account – use the auth method adminDelegatedSession",
                "rate" => "too many login attempts – the PBX blocks logins for a while",
                _ => "login rejected by PBX (wrong account or password, or API access not allowed for this account)" + (error is { Length: > 0 and < 40 } ? $" [{error}]" : ""),
            });
        }
        if (SessionId is null)
            throw new VodiaAuthenticationException("login succeeded but the PBX set no session cookie");
        return true;
    }

    /// <summary>Newer PBX versions answer HTTP 429 with Retry-After when too many logins were tried.</summary>
    private static void ThrowIfRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests) return;
        var seconds = response.Headers.RetryAfter?.Delta?.TotalSeconds;
        throw new VodiaAuthenticationException("too many login attempts – the PBX blocks logins" + (seconds is > 0 ? $" for {seconds:0} s" : " for a while"));
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static string Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonDocument? ParseObject(byte[] body)
    {
        try
        {
            var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Legacy: PUT /rest/system/session {"name":"auth","value":"<user> <md5(password)>"} (Vodia PHP REST
    // example). An empty JSON string "" as response means the login was rejected.
    private async Task LegacyMd5LoginAsync(string secret, CancellationToken ct)
    {
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();
        var body = JsonSerializer.Serialize(new { name = "auth", value = $"{_options.Username} {hash}" });
        using var response = await SendAsync(HttpMethod.Put, VodiaApi.SessionPath, body, ct).ConfigureAwait(false);
        await HandleLoginResponseAsync(response, ct).ConfigureAwait(false);
    }

    // https://doc.vodia.com/docs/thirdparty: admin Basic auth mints a single-use (~10 s) token for
    // the extension, which is then activated without credentials and yields the session cookie.
    private async Task DelegatedLoginAsync(string secret, CancellationToken ct)
    {
        var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.Username}:{secret}")));
        var mint = JsonSerializer.Serialize(new { name = "3rd", username = _options.Extension, domain = _options.Domain });
        string token;
        using (var response = await SendAsync(HttpMethod.Post, VodiaApi.SessionPath, mint, ct, basic).ConfigureAwait(false))
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new VodiaAuthenticationException("admin credentials rejected (or API access not enabled under Settings → Security → Login)");
            await EnsureSuccessAsync(response, "session token", ct).ConfigureAwait(false);
            token = ParseJsonString(await ReadLimitedAsync(response, ct).ConfigureAwait(false))
                    ?? throw new VodiaApiException(response.StatusCode, "PBX returned no session token");
        }
        var activate = JsonSerializer.Serialize(new { name = "session", value = token });
        using var activation = await SendAsync(HttpMethod.Post, VodiaApi.SessionPath, activate, ct).ConfigureAwait(false);
        await HandleLoginResponseAsync(activation, ct).ConfigureAwait(false);
    }

    private async Task HandleLoginResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new VodiaAuthenticationException("login rejected by PBX");
        await EnsureSuccessAsync(response, "login", ct).ConfigureAwait(false);
        if (SessionId is not null) return; // Set-Cookie: session=...
        // Fallback: session id returned as JSON string body.
        var sessionId = ParseJsonString(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
        if (sessionId is { Length: 0 }) // verified on Vodia 70.x: 200 OK with "" = credentials rejected
            throw new VodiaAuthenticationException("login rejected by PBX (wrong account or password)");
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 256 || sessionId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new VodiaAuthenticationException("login succeeded but the PBX returned no usable session");
        _cookies.Add(_options.Server, new Cookie(VodiaApi.SessionCookieName, sessionId, "/") { Secure = _options.Server.Scheme == Uri.UriSchemeHttps, HttpOnly = true });
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(HttpMethod method, string path, string? json, CancellationToken ct)
    {
        if (!_loggedIn) await LoginAsync(ct).ConfigureAwait(false);
        var response = await SendAsync(method, path, json, ct, _basic).ConfigureAwait(false);
        if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) || _options.Auth == AuthMethod.Basic)
            return response;
        response.Dispose();
        await LoginAsync(ct).ConfigureAwait(false);
        return await SendAsync(method, path, json, ct, _basic).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json, CancellationToken ct, AuthenticationHeaderValue? auth = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.RequestTimeout);
        using var request = new HttpRequestMessage(method, path);
        if (auth is not null) request.Headers.Authorization = auth;
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"PBX did not answer {method} {path} within {_options.RequestTimeout.TotalSeconds:0}s");
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new VodiaAuthenticationException($"{what}: not authorised ({(int)response.StatusCode})");
        string detail;
        try
        {
            detail = Encoding.UTF8.GetString(await ReadLimitedAsync(response, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or VodiaApiException)
        {
            detail = "";
        }
        if (detail.Length > 200) detail = detail[..200];
        throw new VodiaApiException(response.StatusCode, $"{what} failed: HTTP {(int)response.StatusCode} {Core.Security.Redactor.Redact(detail)}".TrimEnd());
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new VodiaApiException(response.StatusCode, "response too large");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes) throw new VodiaApiException(response.StatusCode, "response too large");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static string? ParseJsonString(byte[] body)
    {
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ClearSessionCookie()
    {
        foreach (Cookie c in _cookies.GetCookies(_options.Server))
            if (c.Name == VodiaApi.SessionCookieName) c.Expired = true;
    }

    public void Dispose()
    {
        _http.Dispose();
        _loginLock.Dispose();
    }
}
