using System.Text;
using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Core.Ipc;

/// <summary>
/// VCTI/1 – local IPC protocol between the agent and its clients (TAPI TSP, CLI, config tool,
/// tel: handler). One message per line (LF), UTF-8, fields separated by TAB; '%', TAB, CR and LF
/// inside a field are percent-encoded (%25 %09 %0D %0A). Specified in docs/tapi-implementation.md.
///
///   client → agent:  REQ  &lt;id&gt; &lt;COMMAND&gt; [args...]
///   agent  → client: RES  &lt;id&gt; &lt;STATUS&gt; [values...]
///   agent  → client: EVT  &lt;TYPE&gt; [values...]
/// </summary>
public static class VctiProtocol
{
    public const int Version = 1;
    public const int MaxLineBytes = 8 * 1024;
    public const string WindowsTspPipe = "VodiaCti.Tsp.v1";
    public const string WindowsControlPipe = "VodiaCti.Control.v1";

    public static class Commands
    {
        public const string Hello = "HELLO";       // HELLO <protocolVersion> <clientName> → OK <protocolVersion> <capabilities> <agentVersion>
        public const string Sync = "SYNC";         // SYNC → EVT LINE + EVT CALL for every active call, then OK (end of snapshot)
        public const string Lines = "LINES";       // LINES → OK <n> {<lineId> <extension> <lineName> <connection>}*n
        public const string Status = "STATUS";     // STATUS [lineId] → OK <connection> <capabilities> <activeCalls> <lastError> <lineId> <extension> <pbxVersion>
        public const string Dial = "DIAL";         // DIAL <lineId> <number> [<idempotencyKey>] → OK <callId>
        public const string Hangup = "HANGUP";     // HANGUP <callId> → OK
        public const string Answer = "ANSWER";
        public const string Hold = "HOLD";
        public const string Resume = "RESUME";
        public const string Transfer = "TRANSFER"; // TRANSFER <callId> <destination>
        // APPPREF <lineId> [default|app|desk] → OK <default|app|desk>  (read / set "Gespräche führen" of the PBX user apps)
        public const string AppPref = "APPPREF";
        public const string Calls = "CALLS";       // CALLS → OK <n> {<callId> <direction> <state> <remoteNumber> <remoteName>}*n
        // Control pipe only (tray app of the line's user): DIALVIA <lineId> <desk|browser|app> → OK
        // "browser"/"app": dial requests of TAPI programs (TSP pipe) for this line are handed to this session
        // (EVT DIALREQ) instead of click-to-dial on the desk phone; "desk" ends that.
        public const string DialVia = "DIALVIA";
        // DIALACK <token> <OK|FAILED|DESK> [message] → OK   (answer to EVT DIALREQ; DESK = dial on the desk phone instead)
        public const string DialAck = "DIALACK";
    }

    public static class Events
    {
        public const string Line = "LINE"; // EVT LINE <lineId> <connection> <capabilities>
        public const string Call = "CALL"; // EVT CALL <lineId> <callId> <direction> <state> <reason> <remoteNumber> <remoteName> <sequence>
        // EVT DIALREQ <lineId> <token> <number> <callId> <confirm 0|1>  (to the DIALVIA session; answer with DIALACK)
        public const string DialRequest = "DIALREQ";
    }

    /// <summary>Values of DIALVIA.</summary>
    public static readonly IReadOnlySet<string> DialViaDevices = new HashSet<string>(StringComparer.Ordinal) { "desk", "browser", "app" };

    public static string StatusCode(CommandStatus s) => s switch
    {
        CommandStatus.Ok => "OK",
        CommandStatus.NotSupported => "NOTSUPPORTED",
        CommandStatus.InvalidArgument => "INVALIDARG",
        CommandStatus.NotConnected => "NOTCONNECTED",
        CommandStatus.NotFound => "NOTFOUND",
        CommandStatus.AuthenticationFailed => "AUTHFAILED",
        CommandStatus.Rejected => "REJECTED",
        CommandStatus.Timeout => "TIMEOUT",
        _ => "FAILED",
    };

    public static CommandStatus ParseStatus(string code) => code switch
    {
        "OK" => CommandStatus.Ok,
        "NOTSUPPORTED" => CommandStatus.NotSupported,
        "INVALIDARG" or "BADREQUEST" => CommandStatus.InvalidArgument,
        "NOTCONNECTED" => CommandStatus.NotConnected,
        "NOTFOUND" => CommandStatus.NotFound,
        "AUTHFAILED" => CommandStatus.AuthenticationFailed,
        "REJECTED" => CommandStatus.Rejected,
        "TIMEOUT" => CommandStatus.Timeout,
        _ => CommandStatus.Failed,
    };

    public static string Name(CallDirection d) => d switch
    {
        CallDirection.Outgoing => "OUT",
        CallDirection.Incoming => "IN",
        _ => "UNKNOWN",
    };

    public static string Name(CallState s) => s.ToString().ToUpperInvariant();
    public static string Name(DisconnectReason r) => r.ToString().ToUpperInvariant();
    public static string Name(ConnectionStatus s) => s.ToString().ToUpperInvariant();

    public static string Encode(IEnumerable<string?> fields)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var f in fields)
        {
            if (!first) sb.Append('\t');
            first = false;
            if (f is null) continue;
            foreach (var c in f)
            {
                switch (c)
                {
                    case '%': sb.Append("%25"); break;
                    case '\t': sb.Append("%09"); break;
                    case '\r': sb.Append("%0D"); break;
                    case '\n': sb.Append("%0A"); break;
                    default: sb.Append(c); break;
                }
            }
        }
        return sb.ToString();
    }

    public static string Encode(params string?[] fields) => Encode((IEnumerable<string?>)fields);

    public static string[] Decode(string line)
    {
        var parts = line.TrimEnd('\r').Split('\t');
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].IndexOf('%') < 0) continue;
            var sb = new StringBuilder(parts[i].Length);
            var p = parts[i];
            for (var j = 0; j < p.Length; j++)
            {
                if (p[j] == '%' && j + 2 < p.Length)
                {
                    var hex = p.Substring(j + 1, 2);
                    var decoded = hex.ToUpperInvariant() switch { "25" => '%', "09" => '\t', "0D" => '\r', "0A" => '\n', _ => '\0' };
                    if (decoded != '\0')
                    {
                        sb.Append(decoded);
                        j += 2;
                        continue;
                    }
                }
                sb.Append(p[j]);
            }
            parts[i] = sb.ToString();
        }
        return parts;
    }

    public static string CallEvent(string lineId, CallSnapshot c) => Encode(
        "EVT", Events.Call, lineId, c.CallId, Name(c.Direction), Name(c.State), Name(c.Reason),
        c.RemoteNumber ?? "", c.RemoteName ?? "", c.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static string LineEvent(string lineId, ConnectionStatus s, PbxCapabilities caps) => Encode(
        "EVT", Events.Line, lineId, Name(s), ((int)caps).ToString(System.Globalization.CultureInfo.InvariantCulture));
}
