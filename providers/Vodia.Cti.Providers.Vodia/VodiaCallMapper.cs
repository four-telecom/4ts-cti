using System.Text.Json;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Providers.Vodia;

/// <summary>
/// Maps Vodia call objects (documented fields of "call-state".calls[i] in
/// https://doc.vodia.com/docs/websocket-reference: id, type, from, from-name, from-number, to,
/// to-name, to-number, state ∈ {alerting, connected, early, confirmed}, ...) to
/// <see cref="PbxCallInfo"/>. The REST call list (click2dial) is assumed to use the same object
/// shape; this is marked PLANNED/unverified in docs/vodia-api-mapping.md. Input is untrusted:
/// unknown/missing/oversized fields never throw.
/// </summary>
public sealed class VodiaCallMapper
{
    private const int MaxFieldLength = 256;
    private readonly string _extension;

    public VodiaCallMapper(string extension) => _extension = extension;

    public IReadOnlyCollection<PbxCallInfo> MapCalls(JsonElement callsArray)
    {
        var list = new List<PbxCallInfo>();
        if (callsArray.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in callsArray.EnumerateArray())
        {
            var mapped = MapCall(item);
            if (mapped is not null) list.Add(mapped);
            if (list.Count >= 64) break; // defensive upper bound
        }
        return list;
    }

    public PbxCallInfo? MapCall(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object) return null;
        var id = ReadId(call);
        if (id is null) return null;

        var from = Str(call, "from");
        var to = Str(call, "to");
        var fromNumber = Str(call, "from-number") ?? PhoneNumber.UserPartOf(from);
        var toNumber = Str(call, "to-number") ?? PhoneNumber.UserPartOf(to);

        // Direction, most reliable signal first (all verified on a real Vodia 70.x PBX):
        //  1. own extension literally in from/to (documented shape)
        //  2. from == to: click-to-dial, both carry the remote party → outgoing
        //  3. own DID in from/to, e.g. "43123400205" for extension 205 → incoming / outgoing
        //  4. "inbound" flag – last resort: it was true for an outgoing click-to-dial and false for
        //     an incoming call via the attendant on the same PBX, so it is not authoritative.
        var fromUser = PhoneNumber.UserPartOf(from);
        var toUser = PhoneNumber.UserPartOf(to);
        var direction = CallDirection.Unknown;
        if (IsOwn(fromUser) || IsOwn(Str(call, "from-number"))) direction = CallDirection.Outgoing;
        else if (IsOwn(toUser) || IsOwn(Str(call, "to-number"))) direction = CallDirection.Incoming;
        else if (fromUser is not null && string.Equals(fromUser, toUser, StringComparison.OrdinalIgnoreCase)) direction = CallDirection.Outgoing;
        else if (IsOwnDid(toUser) != IsOwnDid(fromUser)) // both DID-like = ambiguous → fall through
            direction = IsOwnDid(toUser) ? CallDirection.Incoming : CallDirection.Outgoing;
        else if (!IsOwnDid(fromUser) && IsRingingHere(call)) // from the own DID = placed by the user
            direction = CallDirection.Incoming;
        else if (call.TryGetProperty("inbound", out var inbound) && inbound.ValueKind is JsonValueKind.True or JsonValueKind.False)
            direction = inbound.ValueKind == JsonValueKind.True ? CallDirection.Incoming : CallDirection.Outgoing;

        var remoteNumber = direction == CallDirection.Outgoing ? toNumber : fromNumber;
        var remoteName = direction == CallDirection.Outgoing
            ? Str(call, "to-name") ?? DisplayName(to)
            : Str(call, "from-name") ?? DisplayName(from);
        var rawState = Str(call, "state") ?? "";

        // type "caller" = the PBX is ringing the user's own device for click-to-dial (verified): still dialing.
        var phase = IsClickToDialLeg(call) && MapPhase(rawState) == PbxCallPhase.Alerting
            ? PbxCallPhase.Setup
            : MapPhase(rawState);
        return new PbxCallInfo(id, direction, phase, Clean(remoteNumber), remoteName, rawState);
    }

    public static PbxCallPhase MapPhase(string state) => state.ToLowerInvariant() switch
    {
        "alerting" => PbxCallPhase.Alerting,
        "early" => PbxCallPhase.Alerting,
        "ringback" => PbxCallPhase.Alerting,   // verified on Vodia 70.x (not in doc.vodia.com)
        "ringing" => PbxCallPhase.Alerting,
        "connected" => PbxCallPhase.Connected,
        "confirmed" => PbxCallPhase.Connected,
        // Not in the documented list; accepted defensively, see docs/vodia-api-mapping.md.
        var s when s.Contains("hold") => PbxCallPhase.Held,
        _ => PbxCallPhase.Setup,
    };

    /// <summary>Display name from <c>"Alice" &lt;sip:…&gt;</c> or <c>Alice &lt;sip:…&gt;</c>.</summary>
    public static string? DisplayName(string? uri)
    {
        if (uri is null) return null;
        var lt = uri.IndexOf('<');
        if (lt <= 0) return null;
        var name = uri[..lt].Trim().Trim('"').Trim();
        return name.Length == 0 ? null : Limit(name);
    }

    private static bool IsClickToDialLeg(JsonElement call) => string.Equals(Str(call, "type"), "caller", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// State "alerting" outside click-to-dial = the PBX rings the user's own devices: an incoming call. The Vodia
    /// user portal decides the same way (pbx-mycalls.js: notification and "accept" buttons only for state
    /// "alerting"; an outgoing call shows "ringback"). Needed for calls via a hunt group, queue or the main number:
    /// their "to" is neither the extension nor its DID, and "inbound" is false for incoming calls (verified).
    /// </summary>
    private static bool IsRingingHere(JsonElement call) =>
        !IsClickToDialLeg(call) && string.Equals(Str(call, "state"), "alerting", StringComparison.OrdinalIgnoreCase);

    private bool IsOwn(string? userPart) => userPart is not null && string.Equals(userPart, _extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Direct-inward-dial number of the extension: digits ending with the (numeric) extension and at
    /// least 4 digits longer, e.g. "43123400205" / "+43123400205" for "205". Only used after the exact
    /// and from==to checks, so a remote number that merely ends with the extension cannot win there.
    /// </summary>
    private bool IsOwnDid(string? userPart)
    {
        if (userPart is null || _extension.Length == 0 || !_extension.All(char.IsAsciiDigit)) return false;
        var digits = userPart.TrimStart('+');
        return digits.Length >= _extension.Length + 4 && digits.All(char.IsAsciiDigit) && digits.EndsWith(_extension, StringComparison.Ordinal);
    }

    private static string? ReadId(JsonElement call)
    {
        if (!call.TryGetProperty("id", out var id)) return null;
        return id.ValueKind switch
        {
            JsonValueKind.Number => id.GetRawText(),
            JsonValueKind.String => Limit(id.GetString()),
            _ => null,
        };
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Limit(v.GetString()) : null;

    /// <summary>
    /// Caller-controlled text (display name, number) is cut to MaxFieldLength and freed of control and
    /// bidirectional-override characters: they would otherwise reach terminals (CLI), notifications, TAPI
    /// caller ID and exported files unchanged (escape sequences, fake line breaks, reversed text).
    /// </summary>
    private static string? Limit(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (s.Length > MaxFieldLength) s = s[..MaxFieldLength];
        if (s.Any(IsUnsafe)) s = new string(s.Where(c => !IsUnsafe(c)).ToArray());
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static bool IsUnsafe(char c) =>
        char.IsControl(c) || c is >= '\u200B' and <= '\u200F' || c is >= '\u202A' and <= '\u202E' || c is >= '\u2066' and <= '\u2069' || c == '\uFEFF';

    /// <summary>Remote numbers from the PBX are display data; keep them only if they look like a dial string.</summary>
    private static string? Clean(string? number) =>
        number is not null && PhoneNumber.TryNormalize(number, out var n, out _) ? n : number is null ? null : Limit(number);
}
