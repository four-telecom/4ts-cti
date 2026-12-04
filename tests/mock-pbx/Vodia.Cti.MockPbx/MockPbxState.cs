using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Vodia.Cti.MockPbx;

/// <summary>
/// In-memory state of the mock PBX. It simulates ONLY documented Vodia behaviour
/// (docs/vodia-api-mapping.md). Assumptions about undocumented details are marked "ASSUMPTION".
/// </summary>
public sealed class MockPbxState
{
    public sealed record Account(string Domain, string Extension, string Password);

    public sealed class MockCall
    {
        public int Id { get; init; }
        public required string Domain { get; init; }
        public required string Extension { get; init; }
        public required string From { get; init; }
        public string? FromName { get; init; }
        public required string FromNumber { get; init; }
        public required string To { get; init; }
        public string? ToName { get; init; }
        public required string ToNumber { get; init; }
        public string State { get; set; } = "alerting";
        public double Start { get; init; }
        public double? Connect { get; set; }
        /// <summary>Vodia 70.x: "caller" while the user's own device rings (click-to-dial), then "extcall".</summary>
        public string Type { get; set; } = "extcall";
        public bool Inbound { get; set; }
        public bool Outgoing { get; init; }
        public string? RemoteDisplay { get; init; }
        public required string RemoteNumber { get; init; }
        /// <summary>Direct-inward-dial number shown in "to" for incoming 70.x calls (e.g. 43123400205).</summary>
        public string? OwnDid { get; init; }

        public JsonObject ToJson(bool vodia70) => vodia70 ? ToVodia70Json() : new()
        {
            ["id"] = Id,
            ["type"] = "extcall",
            ["from"] = From,
            ["from-name"] = FromName,
            ["from-number"] = FromNumber,
            ["to"] = To,
            ["to-name"] = ToName,
            ["to-number"] = ToNumber,
            ["domain"] = Domain,
            ["start"] = Start,
            ["state"] = State,
        };

        // Shape observed on a real Vodia 70.x PBX (REST call list): string id, from == to == remote party
        // with display name, "inbound" flag, no *-number/*-name fields, "connect" once answered.
        private JsonObject ToVodia70Json()
        {
            var remote = RemoteDisplay is null ? $"<sip:{RemoteNumber}@{Domain}>" : $"{RemoteDisplay} <sip:{RemoteNumber}@{Domain}>";
            var o = new JsonObject
            {
                ["id"] = $"{Id}x@pbx",
                ["type"] = Type,
                ["from"] = remote,
                ["to"] = Outgoing ? remote : $"<sip:{OwnDid ?? Extension}@{Domain}>",
                ["start"] = Start,
                ["now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                ["cmc"] = "",
                ["comment"] = "",
                ["inbound"] = Inbound,
                ["state"] = State,
                ["registrations"] = new JsonObject(),
            };
            if (Connect is { } c) o["connect"] = c;
            return o;
        }
    }

    /// <summary>
    /// Behave like the verified Vodia 70.x PBX: call objects in the 70.x shape and NO "call-state"
    /// pushes for own-calls – only "user-change" notifications.
    /// </summary>
    public bool Vodia70Mode { get; set; }

    public sealed record RequestLogEntry(string Method, string Path, string? Body);

    private readonly object _gate = new();
    private readonly List<Account> _accounts = [];
    private readonly Dictionary<string, (string Domain, string? Extension)> _sessions = new();
    private readonly Dictionary<string, (string Domain, string Extension, DateTimeOffset Expires)> _tokens = new();
    private readonly List<MockCall> _calls = [];
    private readonly List<RequestLogEntry> _requests = [];
    private readonly List<(string Domain, string Extension, Channel<string> Channel, CancellationTokenSource Abort)> _sockets = [];
    private int _nextCallId = 10;

    public string? AdminUser { get; private set; }
    private string? _adminPassword;

    public bool WebSocketEnabled { get; set; } = true;
    /// <summary>When set, the next dial request fails with this HTTP status.</summary>
    public int? FailNextDialStatus { get; set; }
    /// <summary>When true, "remote-answer" fails with 400 (device or PBX version that cannot answer remotely).</summary>
    public bool RemoteAnswerFails { get; set; }
    /// <summary>When true, "reject" is unknown (400) – a PBX version without it.</summary>
    public bool RejectUnsupported { get; set; }
    /// <summary>When true, "reject" succeeds but the call stays listed (alerting) until the test ends it – as a PBX that routes it on.</summary>
    public bool RejectKeepsCall { get; set; }
    /// <summary>ASSUMPTION switch: login returns the session id only in the body instead of Set-Cookie.</summary>
    public bool SessionInBodyOnly { get; set; }

    public static string RandomSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('/', '_').Replace('+', '-');

    public Account AddAccount(string domain, string extension, string? password = null)
    {
        var a = new Account(domain, extension, password ?? RandomSecret());
        lock (_gate) _accounts.Add(a);
        return a;
    }

    public void SetAdmin(string user, string password)
    {
        AdminUser = user;
        _adminPassword = password;
    }

    // ---- authentication -----------------------------------------------------------------

    public string? LoginWithMd5(string value)
    {
        // "<user> <md5(password)>" where user is "ext@domain" (or bare extension with a single domain)
        var parts = value.Split(' ', 2);
        if (parts.Length != 2) return null;
        lock (_gate)
        {
            var account = _accounts.FirstOrDefault(a =>
                (parts[0] == $"{a.Extension}@{a.Domain}" || parts[0] == a.Extension) &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Md5Hex(a.Password)), Encoding.ASCII.GetBytes(parts[1].ToLowerInvariant())));
            return account is null ? null : NewSession(account.Domain, account.Extension);
        }
    }

    public bool CheckAdminBasic(string? authorizationHeader)
    {
        if (AdminUser is null || _adminPassword is null || authorizationHeader is null || !authorizationHeader.StartsWith("Basic ", StringComparison.Ordinal)) return false;
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorizationHeader[6..]));
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(decoded), Encoding.UTF8.GetBytes($"{AdminUser}:{_adminPassword}"));
    }

    /// <summary>When false, /rest/system/login answers 404 (PBX versions without challenge login).</summary>
    public bool ChallengeLoginEnabled { get; set; } = true;

    /// <summary>
    /// "algorithm" in the get-password answer: "2x" (md5 of the password), "1x" (plain password, real
    /// Vodia 70.x) or null = field omitted (version installed on the test PBX 2026-11-20; the password is md5-hashed).
    /// </summary>
    public string? LoginAlgorithm { get; set; } = "2x";

    /// <summary>Software version reported in the logged-in session (null = not reported, older versions).</summary>
    public string? PbxVersion { get; set; }

    /// <summary>When false, /rest/domain/…/user_settings answers 404 (older versions).</summary>
    public bool UserSettingsEnabled { get; set; } = true;

    private readonly Dictionary<(string Domain, string Ext, string Name), string> _userSettings = new();

    public IReadOnlyList<(string Name, string Value)> UserSettings(string domain, string ext)
    {
        lock (_gate) return _userSettings.Where(kv => kv.Key.Domain == domain && kv.Key.Ext == ext).Select(kv => (kv.Key.Name, kv.Value)).ToList();
    }

    public void SetUserSetting(string domain, string ext, string name, string value)
    {
        lock (_gate) _userSettings[(domain, ext, name)] = value;
    }

    private readonly Dictionary<int, (string Challenge, string User)> _challenges = new();
    private int _nextChallengeId = 1;

    /// <summary>get-password: returns (id, challenge). Algorithm "2x" = password is md5-hashed first.</summary>
    public (int Id, string Challenge) CreateChallenge(string user)
    {
        lock (_gate)
        {
            var id = _nextChallengeId++;
            var challenge = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _challenges[id] = (challenge, user);
            return (id, challenge);
        }
    }

    /// <summary>login-password: verifies sha256(user:p:challenge), p per <see cref="LoginAlgorithm"/>; single use.</summary>
    public string? LoginWithChallenge(int id, string user, string hash)
    {
        lock (_gate)
        {
            if (!_challenges.Remove(id, out var c) || c.User != user) return null;
            var account = _accounts.FirstOrDefault(a => user == $"{a.Extension}@{a.Domain}" || user == a.Extension);
            if (account is null) return null;
            var secret = LoginAlgorithm == "1x" ? account.Password : Md5Hex(account.Password);
            var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{user}:{secret}:{c.Challenge}"))).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(hash.ToLowerInvariant()))
                ? NewSession(account.Domain, account.Extension)
                : null;
        }
    }

    public string MintToken(string domain, string extension)
    {
        var token = RandomSecret();
        lock (_gate) _tokens[token] = (domain, extension, DateTimeOffset.UtcNow.AddSeconds(10));
        return token;
    }

    public string? ActivateToken(string token)
    {
        lock (_gate)
        {
            if (!_tokens.Remove(token, out var t) || t.Expires < DateTimeOffset.UtcNow) return null; // single use, ~10 s
            return NewSession(t.Domain, t.Extension);
        }
    }

    public (string Domain, string? Extension)? Session(string? id)
    {
        if (id is null) return null;
        lock (_gate) return _sessions.TryGetValue(id, out var s) ? s : null;
    }

    public void ExpireAllSessions()
    {
        lock (_gate) _sessions.Clear();
    }

    private string NewSession(string domain, string? extension)
    {
        var id = RandomSecret();
        _sessions[id] = (domain, extension);
        return id;
    }

    // ---- calls ----------------------------------------------------------------------------

    public IReadOnlyList<RequestLogEntry> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    public void Log(string method, string path, string? body)
    {
        lock (_gate) _requests.Add(new RequestLogEntry(method, path, body));
    }

    public JsonArray CallsJson(string domain, string extension)
    {
        lock (_gate) return new JsonArray(_calls.Where(c => c.Domain == domain && c.Extension == extension).Select(c => (JsonNode)c.ToJson(Vodia70Mode)).ToArray());
    }

    public IReadOnlyList<MockCall> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    /// <summary>
    /// Click-to-dial. Classic mode: from = own extension, to = target. Vodia70Mode (verified on a real
    /// PBX): type "caller", inbound=false, state "alerting" while the user's own device rings.
    /// </summary>
    public int Dial(string domain, string extension, string number)
    {
        int id;
        lock (_gate)
        {
            id = _nextCallId++;
            _calls.Add(new MockCall
            {
                Id = id, Domain = domain, Extension = extension,
                From = $"sip:{extension}@{domain}", FromNumber = extension,
                To = $"sip:{number}@{domain}", ToNumber = number,
                State = Vodia70Mode ? "alerting" : "early", Start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                Type = Vodia70Mode ? "caller" : "extcall", Inbound = false, Outgoing = true, RemoteNumber = number,
            });
        }
        Push(domain, extension);
        return id;
    }

    /// <param name="calledNumber">Vodia70Mode: number in "to" (default the DID of the extension; e.g. a hunt group or the main number).</param>
    public int AddIncoming(string domain, string extension, string fromNumber, string? fromName = null, string? calledNumber = null)
    {
        int id;
        lock (_gate)
        {
            id = _nextCallId++;
            _calls.Add(new MockCall
            {
                Id = id, Domain = domain, Extension = extension,
                From = $"\"{fromName}\" <sip:{fromNumber}@{domain}>", FromName = fromName, FromNumber = fromNumber,
                To = $"sip:{extension}@{domain}", ToNumber = extension,
                State = "alerting", Start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                // 70.x (verified): incoming via attendant, inbound=false, "to" = DID of the extension.
                Type = Vodia70Mode ? "attendant" : "extcall", Inbound = !Vodia70Mode, OwnDid = calledNumber ?? "4350260" + extension,
                RemoteNumber = fromNumber, RemoteDisplay = fromName,
            });
        }
        Push(domain, extension);
        return id;
    }

    public bool SetState(int id, string state)
    {
        MockCall? call;
        lock (_gate)
        {
            call = _calls.FirstOrDefault(c => c.Id == id);
            if (call is null) return false;
            call.State = state;
            // Observed on 70.x: once the target is being called, the click-to-dial call turns into
            // type "extcall" with inbound=true; "connect" is set when answered.
            if (call.Type == "caller" && state != "alerting") { call.Type = "extcall"; call.Inbound = true; }
            if (state == "connected" && call.Connect is null) call.Connect = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        }
        Push(call.Domain, call.Extension);
        return true;
    }

    public bool Hangup(int id)
    {
        MockCall? call;
        lock (_gate)
        {
            call = _calls.FirstOrDefault(c => c.Id == id);
            if (call is null) return false;
            _calls.Remove(call);
        }
        Push(call.Domain, call.Extension);
        return true;
    }

    /// <summary>Simulates a PBX restart: sessions, calls and sockets are gone.</summary>
    public void Restart()
    {
        lock (_gate)
        {
            _sessions.Clear();
            _calls.Clear();
        }
        DropWebSockets();
    }

    // ---- websocket ------------------------------------------------------------------------

    public (Channel<string> Channel, CancellationTokenSource Abort) RegisterSocket(string domain, string extension)
    {
        var channel = Channel.CreateUnbounded<string>();
        var abort = new CancellationTokenSource();
        lock (_gate) _sockets.Add((domain, extension, channel, abort));
        return (channel, abort);
    }

    public void UnregisterSocket(Channel<string> channel)
    {
        lock (_gate) _sockets.RemoveAll(s => s.Channel == channel);
    }

    public int SocketCount
    {
        get { lock (_gate) return _sockets.Count; }
    }

    public void DropWebSockets()
    {
        List<CancellationTokenSource> aborts;
        lock (_gate) aborts = _sockets.Select(s => s.Abort).ToList();
        foreach (var a in aborts) a.Cancel();
    }

    public string CallStateMessage(string domain, string extension) => new JsonObject
    {
        ["action"] = "call-state",
        ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        ["calls"] = CallsJson(domain, extension),
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    private void Push(string domain, string extension)
    {
        List<Channel<string>> targets;
        lock (_gate) targets = _sockets.Where(s => s.Domain == domain && s.Extension == extension).Select(s => s.Channel).ToList();
        if (targets.Count == 0) return;
        // Vodia 70.x only announces that something changed for the extension (no call data).
        var message = Vodia70Mode
            ? new JsonObject { ["action"] = "user-change", ["extensions"] = new JsonArray(extension) }.ToJsonString()
            : CallStateMessage(domain, extension);
        foreach (var t in targets) t.Writer.TryWrite(message);
    }

    public static string Md5Hex(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
