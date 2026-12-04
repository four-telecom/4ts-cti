namespace Vodia.Cti.Providers.Vodia;

/// <summary>
/// Every Vodia endpoint/message used by this adapter, with the documentation page it comes from.
/// Nothing outside this list may be used without first adding it to docs/vodia-api-mapping.md.
/// </summary>
public static class VodiaApi
{
    /// <summary>
    /// Session login/activation/check. https://doc.vodia.com/docs/vodia-php-rest-api (PUT "auth"),
    /// https://doc.vodia.com/docs/thirdparty (POST "3rd" / "session"),
    /// https://doc.vodia.com/docs/websocket-reference (GET to verify the session).
    /// </summary>
    public const string SessionPath = "/rest/system/session";

    /// <summary>
    /// Challenge-response login (get-password / login-password). Not in doc.vodia.com; verified from the
    /// web login code (js/welcome.js) of a Vodia 70.x PBX. See docs/vodia-api-mapping.md.
    /// </summary>
    public const string LoginPath = "/rest/system/login";

    /// <summary>
    /// User call list / click-to-dial / hang-up. https://doc.vodia.com/docs/click2dial
    /// GET → JSON array of calls (items have "id"); POST {"remote-dial": n} → dial; POST {"hangup": id}.
    /// </summary>
    public static string UserCallsPath(string extension, string domain) =>
        $"/rest/user/{Uri.EscapeDataString(extension)}@{Uri.EscapeDataString(domain)}/calls";

    /// <summary>
    /// Browser (WebRTC) call through the Vodia web phone. https://doc.vodia.com/docs/webrtc-clicktocall
    /// "makecall.htm?destnumber=…" on the PBX host; the user logs in once in the browser ("remember login").
    /// The documented pre-authenticated variant (user/pass in the URL) is deliberately NOT used.
    /// </summary>
    public static Uri MakeCallUrl(Uri server, string number) =>
        new(new Uri(server.GetLeftPart(UriPartial.Authority) + "/"), "makecall.htm?destnumber=" + Uri.EscapeDataString(number));

    /// <summary>
    /// PBX 70.9 (the test PBX since 2026-11-20): makecall.htm was removed. The user portal registers itself as
    /// tel: handler with "dial.htm?dest=%s" (pbx-form-preferences.js, navigator.registerProtocolHandler); the
    /// logged-in portal places the call itself.
    /// dial.htm is no page on the server (404): the portal's service worker answers the navigation and keeps only
    /// the DIGITS of "dest" (service-worker.js: <c>raw.replace(/^tel:/i,'').replace(/\D/g,'')</c>, read on the test PBX
    /// 2026-11-25), then hands them to the open portal tab (BroadcastChannel "vodia_dialer"). A "+" can therefore
    /// never get through (+43… arrived as 43…; double escaping arrived as 2 43…): an international number is passed
    /// with the international call prefix "00" instead (+43… → 0043…), which the PBX dials as international.
    /// '*' and '#' are dropped by the service worker as well.
    /// </summary>
    public static Uri DialPageUrl(Uri server, string number) =>
        new(new Uri(server.GetLeftPart(UriPartial.Authority) + "/"), "dial.htm?dest=" + Uri.EscapeDataString(DigitsForDialPage(number)));

    /// <summary>International call prefix used instead of "+" on the portal dial page (ITU-T E.164 recommendation, Europe).</summary>
    public const string InternationalPrefix = "00";

    /// <summary>"+43664…" → "0043664…"; national numbers stay as they are.</summary>
    public static string DigitsForDialPage(string number) =>
        number.StartsWith('+') ? InternationalPrefix + number[1..] : number;

    /// <summary>Probe target (anonymous GET): 200 on PBX versions with the new dial page, 404 on older ones.</summary>
    public static Uri DialPageProbeUrl(Uri server) => new(new Uri(server.GetLeftPart(UriPartial.Authority) + "/"), "dial.htm");

    /// <summary>
    /// User-level settings of an account, read and written by the PBX's own user portal
    /// (modules/api.js getAllSettings/setSettings; not described in doc.vodia.com – verified on the test PBX,
    /// see docs/vodia-api-mapping.md). GET → {"settings":{name:{"value":…}}};
    /// POST {"table":"users","settings":[{"name":…,"value":…}]}.
    /// </summary>
    public static string UserSettingsPath(string domain, string extension) =>
        $"/rest/domain/{Uri.EscapeDataString(domain)}/account/{Uri.EscapeDataString(extension)}/user_settings";

    /// <summary>"Gespräche führen" / dial preference of the Vodia apps: "" (default), "false" (in this app), "true" (desk phone).</summary>
    public const string AppRemoteDialSetting = "appremotedial";

    /// <summary>WebSocket. https://doc.vodia.com/docs/websocket and /docs/websocket-reference</summary>
    public static string WebSocketPath(string domain, string user) =>
        $"/websocket?domain={Uri.EscapeDataString(domain)}&user={Uri.EscapeDataString(user)}";

    public const string SessionCookieName = "session";

    /// <summary>
    /// Actions on the user call list (POST {action: call id}). "hangup" is documented (click2dial); "reject" and
    /// "remote-answer" are not on doc.vodia.com but used by the PBX's own user portal (modules/api.js callReject /
    /// remoteAnswer, pbx-mycalls.js: "accept" for a call ringing on another device of the user), verified on 70.9.
    /// </summary>
    public static class CallActions
    {
        public const string Hangup = "hangup";
        public const string Reject = "reject";
        public const string RemoteAnswer = "remote-answer";
    }

    public static class Messages
    {
        /// <summary>Sent by the official client right after connecting (websocket-reference).</summary>
        public const string AvoidDisconnect = """{"action":"avoid-disconnect"}""";
        /// <summary>Subscribe to the user's own calls (websocket-reference bootstrap).</summary>
        public const string SubscribeOwnCalls = """{"action":"own-calls","subscribe":true}""";
        /// <summary>Push message carrying the full list of current calls; "calls":[] means no calls.</summary>
        public const string CallStateAction = "call-state";
    }
}
