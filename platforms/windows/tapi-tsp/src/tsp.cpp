// 4TS CTI für Vodia – TAPI 2.x Telephony Service Provider (vodiacti.tsp)
//
// Loaded by the Telephony service (TapiSrv, svchost, NT AUTHORITY\NetworkService). Keeps no
// network code: every operation is forwarded over VCTI/1 to the local agent (VodiaCtiAgent service),
// which talks to the Vodia PBX. See docs/tapi-implementation.md for the full contract and mapping.
//
// Threading: TAPI may call TSPI_* concurrently from several threads; events from the agent arrive on
// the IPC reader thread. All provider state is guarded by g_lock (recursive, because TAPI callbacks
// such as LINEEVENT only queue messages and never call back into the TSP synchronously).

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef UNICODE
#define UNICODE
#endif
#define TAPI_CURRENT_VERSION 0x00020002
#include <windows.h>
#include <shellapi.h>
#include <tapi.h>
#include <tspi.h>

#include <cstddef>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "ipc_client.h"
#include "vcti_codec.h"

namespace {

// ---- constants -------------------------------------------------------------------------------

constexpr DWORD kTspiVersionLow = 0x00020000;  // TAPI 2.0
constexpr DWORD kTspiVersionHigh = 0x00020002; // TAPI 2.2 (no TSPI 3.0 MSP support)
constexpr wchar_t kRegKey[] = L"SOFTWARE\\Vodia\\UniversalCti";
constexpr wchar_t kPipeName[] = L"VodiaCti.Tsp.v1";
constexpr wchar_t kProviderInfo[] = L"4TS CTI für Vodia";
constexpr wchar_t kSwitchInfo[] = L"Vodia PBX (CTI mode)";
constexpr wchar_t kDeviceClasses[] = L"tapi/line\0"; // MULTI_SZ, second NUL appended by compiler

// Agent capability bits (Vodia.Cti.Core.Models.PbxCapabilities)
constexpr DWORD kCapDial = 1u << 0;
constexpr DWORD kCapHangup = 1u << 1;
constexpr DWORD kCapAnswer = 1u << 2;
constexpr DWORD kCapHold = 1u << 3;
constexpr DWORD kCapResume = 1u << 4;
constexpr DWORD kCapBlindTransfer = 1u << 5;

constexpr DWORD kCallStates = LINECALLSTATE_IDLE | LINECALLSTATE_OFFERING | LINECALLSTATE_DIALING |
                              LINECALLSTATE_RINGBACK | LINECALLSTATE_CONNECTED | LINECALLSTATE_DISCONNECTED |
                              LINECALLSTATE_ONHOLD | LINECALLSTATE_ONHOLDPENDTRANSFER;
constexpr DWORD kDisconnectModes = LINEDISCONNECTMODE_NORMAL | LINEDISCONNECTMODE_UNKNOWN | LINEDISCONNECTMODE_REJECT |
                                   LINEDISCONNECTMODE_BUSY | LINEDISCONNECTMODE_NOANSWER |
                                   LINEDISCONNECTMODE_UNREACHABLE | LINEDISCONNECTMODE_UNAVAIL;
constexpr DWORD kLineStates = LINEDEVSTATE_CONNECTED | LINEDEVSTATE_DISCONNECTED | LINEDEVSTATE_INSERVICE |
                              LINEDEVSTATE_OUTOFSERVICE | LINEDEVSTATE_OPEN | LINEDEVSTATE_CLOSE | LINEDEVSTATE_REINIT;
constexpr DWORD kPartyIdFlags = LINECALLPARTYID_ADDRESS | LINECALLPARTYID_NAME | LINECALLPARTYID_UNKNOWN | LINECALLPARTYID_UNAVAIL;

#ifndef LINECALLORIGIN_INBOUND
#define LINECALLORIGIN_INBOUND 0x00000080
#endif

// ---- model -----------------------------------------------------------------------------------

struct Line;

struct Call {
    Line* line = nullptr;
    HTAPICALL htCall = nullptr;
    std::string agentCallId;            // empty until DIAL completed
    bool outbound = false;
    std::wstring remoteNumber;
    std::wstring remoteName;
    DWORD state = LINECALLSTATE_IDLE;
    DWORD stateMode = 0;
    SYSTEMTIME stateEntry{};
    DWORD appSpecific = 0;
    DWORD tapiCallId = 0;               // LINECALLINFO.dwCallID
    bool makeCallPending = false;       // TSPI_lineMakeCall not yet completed
    DRV_REQUESTID pendingDropRequest = 0;
    bool idleReported = false;
    bool seenInSync = false;
};

struct Line {
    DWORD deviceId = 0;
    DWORD index = 0;                     // = VCTI line id
    std::wstring extension;
    std::wstring lineName;
    bool pbxConnected = false;           // per line: each extension has its own PBX connection
    HTAPILINE htLine = nullptr;          // non-null while open
    LINEEVENT eventProc = nullptr;
    DWORD statusMessages = kLineStates;
    DWORD mediaDetection = 0;
    std::map<Call*, std::unique_ptr<Call>> calls;
    std::vector<std::vector<std::string>> orphanEvents; // OUT events that may belong to a pending MakeCall
};

struct Provider {
    std::recursive_mutex lock;
    DWORD permanentProviderId = 0;
    DWORD lineDeviceIdBase = 0;
    DWORD numLines = 1;
    ASYNC_COMPLETION completion = nullptr;
    std::wstring configTool;
    bool allowAdminOwnedAgent = false;
    std::vector<std::unique_ptr<Line>> lines;
    std::unique_ptr<vcti::IpcClient> ipc;
    DWORD capabilities = kCapDial | kCapHangup; // refreshed from agent HELLO
    DWORD nextTapiCallId = 1;
};

Provider g;
HINSTANCE g_module = nullptr;

using Lock = std::lock_guard<std::recursive_mutex>;

// ---- helpers ---------------------------------------------------------------------------------

void Trace(const wchar_t* text)
{
    OutputDebugStringW(L"[vodiacti.tsp] ");
    OutputDebugStringW(text);
    OutputDebugStringW(L"\n");
}

std::wstring Widen(const std::string& s)
{
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

std::string Narrow(const std::wstring& w)
{
    if (w.empty()) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    std::string s(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

std::wstring RegString(const wchar_t* name, const std::wstring& fallback)
{
    wchar_t buf[512];
    DWORD size = sizeof(buf);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, kRegKey, name, RRF_RT_REG_SZ, nullptr, buf, &size) == ERROR_SUCCESS) return buf;
    return fallback;
}

DWORD RegDword(const wchar_t* name, DWORD fallback)
{
    DWORD value = 0;
    DWORD size = sizeof(value);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, kRegKey, name, RRF_RT_REG_DWORD, nullptr, &value, &size) == ERROR_SUCCESS) return value;
    return fallback;
}

Line* LineByDevice(DWORD deviceId)
{
    if (deviceId < g.lineDeviceIdBase) return nullptr;
    const DWORD index = deviceId - g.lineDeviceIdBase;
    return index < g.lines.size() ? g.lines[index].get() : nullptr;
}

Line* LineByHandle(HDRVLINE hd)
{
    for (auto& l : g.lines)
        if (reinterpret_cast<HDRVLINE>(l.get()) == hd) return l.get();
    return nullptr;
}

Call* CallByHandle(HDRVCALL hd)
{
    // HDRVCALL is an opaque "const struct*"; look the handle up instead of casting it back,
    // so a stale or forged handle can never be dereferenced.
    for (auto& l : g.lines)
        for (auto& kv : l->calls)
            if (reinterpret_cast<HDRVCALL>(kv.first) == hd) return kv.first;
    return nullptr;
}

Call* CallByAgentId(Line& line, const std::string& id)
{
    for (auto& kv : line.calls)
        if (kv.second->agentCallId == id) return kv.second.get();
    return nullptr;
}

// Appends a wide string to a variable-sized TAPI structure (dwTotalSize/dwNeededSize/dwUsedSize).
void AppendString(void* base, DWORD total, DWORD& used, DWORD& needed, DWORD& sizeField, DWORD& offsetField,
                  const wchar_t* text, size_t charsIncludingNul)
{
    const DWORD bytes = static_cast<DWORD>(charsIncludingNul * sizeof(wchar_t));
    needed += bytes;
    if (used + bytes <= total) {
        std::memcpy(static_cast<BYTE*>(base) + used, text, bytes);
        sizeField = bytes;
        offsetField = used;
        used += bytes;
    } else {
        sizeField = 0;
        offsetField = 0;
    }
}

void AppendString(void* base, DWORD total, DWORD& used, DWORD& needed, DWORD& sizeField, DWORD& offsetField, const std::wstring& s)
{
    AppendString(base, total, used, needed, sizeField, offsetField, s.c_str(), s.size() + 1);
}

// Zeroes everything after dwTotalSize (which TAPI owns and the TSP must not overwrite).
template <typename T>
bool PrepareStruct(T* s, DWORD fixedSize)
{
    if (!s || s->dwTotalSize < fixedSize) return false;
    std::memset(reinterpret_cast<BYTE*>(s) + sizeof(DWORD), 0, fixedSize - sizeof(DWORD));
    s->dwNeededSize = fixedSize;
    s->dwUsedSize = fixedSize;
    return true;
}

LONG MapStatus(const std::string& status, LONG invalidArgError = LINEERR_INVALPARAM)
{
    if (status == "OK") return 0;
    if (status == "NOTSUPPORTED") return LINEERR_OPERATIONUNAVAIL;
    if (status == "INVALIDARG" || status == "BADREQUEST") return invalidArgError;
    if (status == "NOTCONNECTED" || status == "IPCDOWN") return LINEERR_RESOURCEUNAVAIL;
    if (status == "NOTFOUND") return LINEERR_INVALCALLHANDLE;
    if (status == "REJECTED") return LINEERR_CALLUNAVAIL;
    return LINEERR_OPERATIONFAILED; // AUTHFAILED, TIMEOUT, FAILED
}

DWORD DisconnectMode(const std::string& reason)
{
    if (reason == "BUSY") return LINEDISCONNECTMODE_BUSY;
    if (reason == "NOANSWER") return LINEDISCONNECTMODE_NOANSWER;
    if (reason == "REJECTED") return LINEDISCONNECTMODE_REJECT;
    if (reason == "UNREACHABLE") return LINEDISCONNECTMODE_UNREACHABLE;
    if (reason == "FAILED") return LINEDISCONNECTMODE_UNAVAIL;
    if (reason == "UNKNOWN") return LINEDISCONNECTMODE_UNKNOWN;
    return LINEDISCONNECTMODE_NORMAL; // NORMAL, CANCELLED, NONE
}

bool MapState(const std::string& state, const std::string& reason, DWORD& tapiState, DWORD& mode)
{
    mode = 0;
    if (state == "DIALING") tapiState = LINECALLSTATE_DIALING;
    else if (state == "RINGBACK") tapiState = LINECALLSTATE_RINGBACK;
    else if (state == "OFFERING") tapiState = LINECALLSTATE_OFFERING;
    else if (state == "CONNECTED") { tapiState = LINECALLSTATE_CONNECTED; mode = LINECONNECTEDMODE_ACTIVE; }
    else if (state == "ONHOLD") tapiState = LINECALLSTATE_ONHOLD;
    else if (state == "TRANSFERRING") tapiState = LINECALLSTATE_ONHOLDPENDTRANSFER;
    else if (state == "DISCONNECTED") { tapiState = LINECALLSTATE_DISCONNECTED; mode = DisconnectMode(reason); }
    else return false;
    return true;
}

void Complete(DRV_REQUESTID id, LONG result)
{
    if (g.completion) g.completion(id, result);
}

void SendCallState(Call& c, DWORD state, DWORD mode)
{
    if (c.idleReported || !c.htCall || !c.line || !c.line->eventProc) return;
    if (c.state == state && c.stateMode == mode) return; // duplicate
    c.state = state;
    c.stateMode = mode;
    GetSystemTime(&c.stateEntry);
    const DWORD_PTR media = state == LINECALLSTATE_OFFERING ? LINEMEDIAMODE_INTERACTIVEVOICE : 0;
    c.line->eventProc(c.line->htLine, c.htCall, LINE_CALLSTATE, state, mode, media);
    if (state == LINECALLSTATE_IDLE) c.idleReported = true;
}

void SendLineDevState(Line& l, DWORD state)
{
    if (!l.htLine || !l.eventProc) return;
    if ((l.statusMessages & state) == 0 && state != LINEDEVSTATE_REINIT) return;
    l.eventProc(l.htLine, nullptr, LINE_LINEDEVSTATE, state, 0, 0);
}

bool LineInService(const Line& l) { return g.ipc && g.ipc->IsConnected() && l.pbxConnected; }

// VCTI line id (decimal index) → line; nullptr for unknown ids.
Line* LineById(const std::string& id)
{
    if (id.empty() || id.size() > 4 || id.find_first_not_of("0123456789") != std::string::npos) return nullptr;
    const auto index = static_cast<size_t>(std::stoul(id));
    return index < g.lines.size() ? g.lines[index].get() : nullptr;
}

// ---- agent events ------------------------------------------------------------------------------

void ApplyCallEvent(Line& line, Call& c, const std::vector<std::string>& e)
{
    // e: CALL <lineId> <callId> <direction> <state> <reason> <remoteNumber> <remoteName> <sequence>
    const std::wstring number = Widen(e[6]);
    const std::wstring name = Widen(e[7]);
    DWORD infoChanged = 0;
    if (!c.outbound && number != c.remoteNumber) { c.remoteNumber = number; infoChanged |= LINECALLINFOSTATE_CALLERID; }
    if (name != c.remoteName) { c.remoteName = name; infoChanged |= c.outbound ? LINECALLINFOSTATE_CALLEDID : LINECALLINFOSTATE_CALLERID; }
    if (infoChanged && c.htCall && line.eventProc && c.state != LINECALLSTATE_IDLE)
        line.eventProc(line.htLine, c.htCall, LINE_CALLINFO, infoChanged, 0, 0);

    DWORD state = 0, mode = 0;
    if (!MapState(e[4], e[5], state, mode)) return;
    SendCallState(c, state, mode);
}

void NewCallFromAgent(Line& line, const std::vector<std::string>& e)
{
    if (e[4] == "DISCONNECTED") return; // nothing to report
    auto call = std::make_unique<Call>();
    call->line = &line;
    call->agentCallId = e[2];
    call->outbound = e[3] == "OUT";
    call->remoteNumber = Widen(e[6]);
    call->remoteName = Widen(e[7]);
    call->tapiCallId = g.nextTapiCallId++;
    Call* raw = call.get();
    line.calls[raw] = std::move(call);

    // LINE_NEWCALL: dwParam1 = our HDRVCALL, dwParam2 = LPHTAPICALL that TAPI fills in.
    line.eventProc(line.htLine, nullptr, LINE_NEWCALL, reinterpret_cast<DWORD_PTR>(raw),
                   reinterpret_cast<DWORD_PTR>(&raw->htCall), 0);
    if (!raw->htCall) {
        // TAPI is backlogged and did not accept the call; forget it (documented behaviour).
        line.calls.erase(raw);
        return;
    }
    ApplyCallEvent(line, *raw, e);
}

void OnCallEvent(const std::vector<std::string>& e, bool fromSync)
{
    if (e.size() < 9) return;
    Line* line = LineById(e[1]);
    if (!line || !line->htLine) return;

    if (Call* c = CallByAgentId(*line, e[2])) {
        c->seenInSync = c->seenInSync || fromSync;
        ApplyCallEvent(*line, *c, e);
        return;
    }
    // An OUT event can overtake the DIAL response; park it until the pending MakeCall resolves.
    bool makeCallPending = false;
    for (auto& kv : line->calls) makeCallPending = makeCallPending || kv.second->makeCallPending;
    if (e[3] == "OUT" && makeCallPending) {
        line->orphanEvents.push_back(e);
        return;
    }
    NewCallFromAgent(*line, e);
    if (fromSync)
        if (Call* c = CallByAgentId(*line, e[2])) c->seenInSync = true;
}

void FlushOrphans(Line& line)
{
    bool stillPending = false;
    for (auto& kv : line.calls) stillPending = stillPending || kv.second->makeCallPending;
    if (stillPending) return;
    auto orphans = std::move(line.orphanEvents);
    line.orphanEvents.clear();
    for (auto& e : orphans) OnCallEvent(e, false);
}

void OnLineEvent(const std::vector<std::string>& e)
{
    // LINE <lineId> <connection> <capabilities>
    if (e.size() < 4) return;
    const bool connected = e[2] == "CONNECTED" || e[2] == "CONNECTEDPOLLING";
    try {
        g.capabilities = static_cast<DWORD>(std::stoul(e[3]));
    } catch (...) {
    }
    Line* l = LineById(e[1]);
    if (!l || connected == l->pbxConnected) return;
    l->pbxConnected = connected;
    SendLineDevState(*l, connected ? LINEDEVSTATE_CONNECTED : LINEDEVSTATE_DISCONNECTED);
    SendLineDevState(*l, connected ? LINEDEVSTATE_INSERVICE : LINEDEVSTATE_OUTOFSERVICE);
}

void RequestSync()
{
    // Runs on the IPC reader thread; during TSPI_providerShutdown g.ipc is already gone.
    if (!g.ipc) return;
    for (auto& l : g.lines)
        for (auto& kv : l->calls) kv.second->seenInSync = false;
    g.ipc->Request("SYNC", {}, [](const vcti::Response& r) {
        Lock lock(g.lock);
        if (r.status != "OK") return;
        // Calls the agent no longer knows (agent restart, ended during an outage) are disconnected.
        for (auto& l : g.lines)
            for (auto& kv : l->calls) {
                Call& c = *kv.second;
                if (!c.seenInSync && !c.makeCallPending && !c.agentCallId.empty() && c.state != LINECALLSTATE_DISCONNECTED)
                    SendCallState(c, LINECALLSTATE_DISCONNECTED, LINEDISCONNECTMODE_UNKNOWN);
            }
    });
}

void OnIpcState(bool connected)
{
    Lock lock(g.lock);
    if (!connected) {
        Trace(L"agent connection lost");
        for (auto& l : g.lines) {
            if (!l->pbxConnected) continue;
            l->pbxConnected = false;
            SendLineDevState(*l, LINEDEVSTATE_DISCONNECTED);
            SendLineDevState(*l, LINEDEVSTATE_OUTOFSERVICE);
        }
        // Calls on the desk phone continue; they are re-synchronised once the agent is back.
        return;
    }
    Trace(L"agent connected");
    if (!g.ipc) return; // provider is shutting down (g.ipc moved out before the reader thread stops)
    g.ipc->Request("HELLO", {"1", "tapi-tsp"}, [](const vcti::Response& r) {
        Lock inner(g.lock);
        if (r.status != "OK" || r.values.size() < 2) {
            Trace(L"agent rejected HELLO");
            return;
        }
        try {
            g.capabilities = static_cast<DWORD>(std::stoul(r.values[1]));
        } catch (...) {
        }
        RequestSync();
    });
}

void OnIpcEvent(const std::vector<std::string>& e)
{
    Lock lock(g.lock);
    if (e.empty()) return;
    if (e[0] == "CALL") OnCallEvent(e, false);
    else if (e[0] == "LINE") OnLineEvent(e);
}

// Converts a TAPI dialable address to the plain dial string the agent validates.
// Supported: digits, '+', '*', '#', separators and the 'T'/'P' dial-mode prefix. Anything that
// requires the TSP to wait or interact (W, @, $, ',', ';', '!') is rejected.
// Validates a TAPI dialable address and passes it on WITH its separators: the agent normalises it in one place
// for every client (PhoneNumber.TryNormalize: "+43 (0) 664" and "0043 …" → "+43664…"), and "(0)" can only be
// recognised while the brackets are still there. Only digits, * # and one leading '+' are dialed.
bool ToDialString(const wchar_t* address, std::string& out)
{
    if (!address) return false;
    std::wstring s(address);
    std::wstring result;
    size_t digits = 0;
    bool plus = false;
    for (size_t i = 0; i < s.size(); ++i) {
        const wchar_t c = s[i];
        if ((c >= L'0' && c <= L'9') || c == L'*' || c == L'#') { result += c; ++digits; }
        else if (c == L'+' && digits == 0 && !plus) { result += c; plus = true; }
        else if (c == L' ' || c == L'-' || c == L'(' || c == L')' || c == L'.' || c == L'/') { if (!result.empty() || c == L'(') result += c; }
        else if ((c == L'T' || c == L't' || c == L'P' || c == L'p') && result.empty()) continue;
        else return false;
    }
    while (!result.empty() && result.back() == L' ') result.pop_back();
    if (digits == 0 || digits > 32 || result.size() > 64) return false;
    out = Narrow(result);
    return true;
}

LONG ForwardSimple(DRV_REQUESTID requestId, HDRVCALL hdCall, DWORD requiredCap, const char* command,
                   const std::vector<std::string>& extra = {})
{
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    if ((g.capabilities & requiredCap) == 0) return LINEERR_OPERATIONUNAVAIL;
    if (c->agentCallId.empty()) return LINEERR_INVALCALLSTATE;
    if (!LineInService(*c->line)) return LINEERR_RESOURCEUNAVAIL;
    std::vector<std::string> args{c->agentCallId};
    args.insert(args.end(), extra.begin(), extra.end());
    if (!g.ipc->Request(command, args, [requestId](const vcti::Response& r) { Complete(requestId, MapStatus(r.status)); }))
        return LINEERR_RESOURCEUNAVAIL;
    return static_cast<LONG>(requestId);
}

} // namespace

// =================================================================================================
// TSPI entry points (exported via vodiacti.def). Every entry point catches all exceptions: an
// exception escaping into TapiSrv would take down the Telephony service.
// =================================================================================================

#define TSPI_GUARD_BEGIN try {
#define TSPI_GUARD_END                                                    \
    }                                                                     \
    catch (const std::bad_alloc&) { return LINEERR_NOMEM; }               \
    catch (...) { Trace(L"unexpected exception"); return LINEERR_OPERATIONFAILED; }

extern "C" {

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

LONG TSPIAPI TSPI_lineNegotiateTSPIVersion(DWORD dwDeviceID, DWORD dwLowVersion, DWORD dwHighVersion, LPDWORD lpdwTSPIVersion)
{
    TSPI_GUARD_BEGIN
    if (!lpdwTSPIVersion) return LINEERR_INVALPOINTER;
    if (dwDeviceID != INITIALIZE_NEGOTIATION) {
        Lock lock(g.lock);
        if (!LineByDevice(dwDeviceID)) return LINEERR_BADDEVICEID;
    }
    if (dwHighVersion < kTspiVersionLow || dwLowVersion > kTspiVersionHigh) return LINEERR_INCOMPATIBLEAPIVERSION;
    *lpdwTSPIVersion = dwHighVersion < kTspiVersionHigh ? dwHighVersion : kTspiVersionHigh;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_providerEnumDevices(DWORD dwPermanentProviderID, LPDWORD lpdwNumLines, LPDWORD lpdwNumPhones,
                                      HPROVIDER, LINEEVENT, PHONEEVENT)
{
    TSPI_GUARD_BEGIN
    if (!lpdwNumLines || !lpdwNumPhones) return LINEERR_INVALPOINTER;
    Lock lock(g.lock);
    g.permanentProviderId = dwPermanentProviderID;
    // Terminal-server / multi-line mode: HKLM\...\Lines = n with Extension<i>/LineName<i>; otherwise 1 line.
    const DWORD configured = RegDword(L"Lines", 0);
    g.numLines = configured == 0 ? 1 : (configured > 500 ? 500 : configured);
    *lpdwNumLines = g.numLines;
    *lpdwNumPhones = 0;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_providerInit(DWORD dwTSPIVersion, DWORD dwPermanentProviderID, DWORD dwLineDeviceIDBase,
                               DWORD, DWORD_PTR dwNumLines, DWORD_PTR, ASYNC_COMPLETION lpfnCompletionProc,
                               LPDWORD lpdwTSPIOptions)
{
    TSPI_GUARD_BEGIN
    (void)dwTSPIVersion;
    Lock lock(g.lock);
    g.permanentProviderId = dwPermanentProviderID;
    g.lineDeviceIdBase = dwLineDeviceIDBase;
    g.completion = lpfnCompletionProc;
    if (lpdwTSPIOptions) *lpdwTSPIOptions = 0; // fully re-entrant
    g.configTool = RegString(L"ConfigTool", L"");
    g.allowAdminOwnedAgent = RegDword(L"AllowAdminOwnedAgent", 0) != 0;
    const bool multi = RegDword(L"Lines", 0) != 0;
    g.lines.clear();
    for (DWORD i = 0; i < static_cast<DWORD>(dwNumLines); ++i) {
        auto l = std::make_unique<Line>();
        l->index = i;
        l->deviceId = dwLineDeviceIDBase + i;
        const std::wstring suffix = multi ? std::to_wstring(i) : L"";
        l->extension = RegString((L"Extension" + suffix).c_str(), L"");
        l->lineName = RegString((L"LineName" + suffix).c_str(),
                                l->extension.empty() ? L"Vodia Extension" : L"Vodia Extension " + l->extension);
        g.lines.push_back(std::move(l));
    }
    g.ipc = std::make_unique<vcti::IpcClient>(kPipeName, g.allowAdminOwnedAgent);
    g.ipc->Start(OnIpcEvent, OnIpcState);
    Trace(L"provider initialised");
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_providerShutdown(DWORD, DWORD)
{
    TSPI_GUARD_BEGIN
    std::unique_ptr<vcti::IpcClient> ipc;
    {
        Lock lock(g.lock);
        ipc = std::move(g.ipc);
    }
    if (ipc) ipc->Stop(); // outside the lock: the reader thread may be waiting for it
    Lock lock(g.lock);
    g.lines.clear();
    g.completion = nullptr;
    Trace(L"provider shut down");
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetDevCaps(DWORD dwDeviceID, DWORD dwTSPIVersion, DWORD, LPLINEDEVCAPS lpLineDevCaps)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByDevice(dwDeviceID);
    if (!line) return LINEERR_BADDEVICEID;
    const DWORD fixed = dwTSPIVersion >= 0x00020002 ? static_cast<DWORD>(sizeof(LINEDEVCAPS))
                                                    : static_cast<DWORD>(offsetof(LINEDEVCAPS, PermanentLineGuid));
    if (!PrepareStruct(lpLineDevCaps, fixed)) return LINEERR_STRUCTURETOOSMALL;
    LINEDEVCAPS* c = lpLineDevCaps;
    DWORD used = fixed, needed = fixed;
    AppendString(c, c->dwTotalSize, used, needed, c->dwProviderInfoSize, c->dwProviderInfoOffset, kProviderInfo);
    AppendString(c, c->dwTotalSize, used, needed, c->dwSwitchInfoSize, c->dwSwitchInfoOffset, kSwitchInfo);
    AppendString(c, c->dwTotalSize, used, needed, c->dwLineNameSize, c->dwLineNameOffset, line->lineName);
    AppendString(c, c->dwTotalSize, used, needed, c->dwDeviceClassesSize, c->dwDeviceClassesOffset, kDeviceClasses,
                 sizeof(kDeviceClasses) / sizeof(wchar_t));
    c->dwPermanentLineID = (g.permanentProviderId << 16) | line->index;
    c->dwStringFormat = STRINGFORMAT_UNICODE;
    c->dwAddressModes = LINEADDRESSMODE_ADDRESSID;
    c->dwNumAddresses = 1;
    c->dwBearerModes = LINEBEARERMODE_VOICE;
    c->dwMediaModes = LINEMEDIAMODE_INTERACTIVEVOICE;
    c->dwMaxNumActiveCalls = 1;
    c->dwAnswerMode = LINEANSWERMODE_NONE;
    c->dwRingModes = 1;
    c->dwLineStates = kLineStates;
    c->dwLineFeatures = LINEFEATURE_MAKECALL;
    c->dwDevCapFlags = 0; // calls are NOT dropped on lineClose: they live on the desk phone
    if (dwTSPIVersion >= 0x00020002 && fixed == sizeof(LINEDEVCAPS)) {
        // {6A2D4E10-5B1C-4C3E-9F2A-7D1B0C0FFEE0} + line index: stable per line, unique per product.
        c->PermanentLineGuid = GUID{0x6A2D4E10 + line->index, 0x5B1C, 0x4C3E, {0x9F, 0x2A, 0x7D, 0x1B, 0x0C, 0x0F, 0xFE, 0xE0}};
    }
    c->dwNeededSize = needed;
    c->dwUsedSize = used;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetAddressCaps(DWORD dwDeviceID, DWORD dwAddressID, DWORD, DWORD, LPLINEADDRESSCAPS lpAddressCaps)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* addrLine = LineByDevice(dwDeviceID);
    if (!addrLine) return LINEERR_BADDEVICEID;
    if (dwAddressID != 0) return LINEERR_INVALADDRESSID;
    if (!PrepareStruct(lpAddressCaps, static_cast<DWORD>(sizeof(LINEADDRESSCAPS)))) return LINEERR_STRUCTURETOOSMALL;
    LINEADDRESSCAPS* a = lpAddressCaps;
    DWORD used = sizeof(LINEADDRESSCAPS), needed = used;
    AppendString(a, a->dwTotalSize, used, needed, a->dwAddressSize, a->dwAddressOffset, addrLine->extension);
    a->dwLineDeviceID = dwDeviceID;
    a->dwAddressSharing = LINEADDRESSSHARING_PRIVATE;
    a->dwCallInfoStates = LINECALLINFOSTATE_CALLERID | LINECALLINFOSTATE_CALLEDID | LINECALLINFOSTATE_APPSPECIFIC;
    a->dwCallerIDFlags = kPartyIdFlags;
    a->dwCalledIDFlags = kPartyIdFlags;
    a->dwCallStates = kCallStates;
    a->dwDisconnectModes = kDisconnectModes;
    a->dwMaxNumActiveCalls = 1;
    a->dwAddrCapFlags = LINEADDRCAPFLAGS_DIALED; // destination must be given in lineMakeCall
    DWORD features = LINECALLFEATURE_DROP;
    if (g.capabilities & kCapAnswer) features |= LINECALLFEATURE_ANSWER;
    if (g.capabilities & kCapHold) features |= LINECALLFEATURE_HOLD;
    if (g.capabilities & kCapResume) features |= LINECALLFEATURE_UNHOLD;
    if (g.capabilities & kCapBlindTransfer) features |= LINECALLFEATURE_BLINDTRANSFER;
    a->dwCallFeatures = features;
    a->dwAddressFeatures = LINEADDRFEATURE_MAKECALL;
    a->dwAvailableMediaModes = LINEMEDIAMODE_INTERACTIVEVOICE;
    a->dwNeededSize = needed;
    a->dwUsedSize = used;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetAddressID(HDRVLINE hdLine, LPDWORD lpdwAddressID, DWORD dwAddressMode, LPCWSTR lpsAddress, DWORD)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    if (!LineByHandle(hdLine)) return LINEERR_INVALLINEHANDLE;
    if (!lpdwAddressID) return LINEERR_INVALPOINTER;
    if (dwAddressMode != LINEADDRESSMODE_DIALABLEADDR || !lpsAddress) return LINEERR_INVALADDRESSMODE;
    if (LineByHandle(hdLine)->extension != lpsAddress) return LINEERR_INVALADDRESS;
    *lpdwAddressID = 0;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetNumAddressIDs(HDRVLINE hdLine, LPDWORD lpdwNumAddressIDs)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    if (!LineByHandle(hdLine)) return LINEERR_INVALLINEHANDLE;
    if (!lpdwNumAddressIDs) return LINEERR_INVALPOINTER;
    *lpdwNumAddressIDs = 1;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetAddressStatus(HDRVLINE hdLine, DWORD dwAddressID, LPLINEADDRESSSTATUS lpAddressStatus)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    if (dwAddressID != 0) return LINEERR_INVALADDRESSID;
    if (!PrepareStruct(lpAddressStatus, static_cast<DWORD>(sizeof(LINEADDRESSSTATUS)))) return LINEERR_STRUCTURETOOSMALL;
    DWORD active = 0;
    for (auto& kv : line->calls)
        if (kv.second->state != LINECALLSTATE_IDLE && kv.second->state != LINECALLSTATE_DISCONNECTED) ++active;
    lpAddressStatus->dwNumInUse = active ? 1 : 0;
    lpAddressStatus->dwNumActiveCalls = active;
    lpAddressStatus->dwAddressFeatures = LineInService(*line) && active == 0 ? LINEADDRFEATURE_MAKECALL : 0;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetLineDevStatus(HDRVLINE hdLine, LPLINEDEVSTATUS lpLineDevStatus)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    if (!PrepareStruct(lpLineDevStatus, static_cast<DWORD>(sizeof(LINEDEVSTATUS)))) return LINEERR_STRUCTURETOOSMALL;
    DWORD active = 0;
    for (auto& kv : line->calls)
        if (kv.second->state != LINECALLSTATE_IDLE && kv.second->state != LINECALLSTATE_DISCONNECTED) ++active;
    lpLineDevStatus->dwNumActiveCalls = active;
    lpLineDevStatus->dwLineFeatures = LineInService(*line) ? LINEFEATURE_MAKECALL : 0;
    lpLineDevStatus->dwDevStatusFlags = LineInService(*line) ? (LINEDEVSTATUSFLAGS_CONNECTED | LINEDEVSTATUSFLAGS_INSERVICE) : 0;
    lpLineDevStatus->dwAvailableMediaModes = LINEMEDIAMODE_INTERACTIVEVOICE;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineSetStatusMessages(HDRVLINE hdLine, DWORD dwLineStates, DWORD)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    line->statusMessages = dwLineStates;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetID(HDRVLINE hdLine, DWORD dwAddressID, HDRVCALL hdCall, DWORD dwSelect, LPVARSTRING lpDeviceID,
                            LPCWSTR lpszDeviceClass, HANDLE)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = nullptr;
    if (dwSelect == LINECALLSELECT_CALL) {
        Call* c = CallByHandle(hdCall);
        if (!c) return LINEERR_INVALCALLHANDLE;
        line = c->line;
    } else {
        line = LineByHandle(hdLine);
        if (!line) return LINEERR_INVALLINEHANDLE;
        if (dwSelect == LINECALLSELECT_ADDRESS && dwAddressID != 0) return LINEERR_INVALADDRESSID;
    }
    if (!lpszDeviceClass || _wcsicmp(lpszDeviceClass, L"tapi/line") != 0) return LINEERR_INVALDEVICECLASS;
    if (!PrepareStruct(lpDeviceID, static_cast<DWORD>(sizeof(VARSTRING)))) return LINEERR_STRUCTURETOOSMALL;
    lpDeviceID->dwNeededSize = sizeof(VARSTRING) + sizeof(DWORD);
    lpDeviceID->dwStringFormat = STRINGFORMAT_BINARY;
    if (lpDeviceID->dwTotalSize >= lpDeviceID->dwNeededSize) {
        lpDeviceID->dwStringSize = sizeof(DWORD);
        lpDeviceID->dwStringOffset = sizeof(VARSTRING);
        *reinterpret_cast<DWORD*>(reinterpret_cast<BYTE*>(lpDeviceID) + sizeof(VARSTRING)) = line->deviceId;
        lpDeviceID->dwUsedSize = lpDeviceID->dwNeededSize;
    }
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineOpen(DWORD dwDeviceID, HTAPILINE htLine, LPHDRVLINE lphdLine, DWORD, LINEEVENT lpfnEventProc)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByDevice(dwDeviceID);
    if (!line) return LINEERR_BADDEVICEID;
    if (!lphdLine) return LINEERR_INVALPOINTER;
    if (line->htLine) return LINEERR_ALLOCATED; // TAPI opens a device once and multiplexes apps
    line->htLine = htLine;
    line->eventProc = lpfnEventProc;
    line->statusMessages = kLineStates;
    *lphdLine = reinterpret_cast<HDRVLINE>(line);
    // Report calls that already exist on the extension (e.g. CRM opened during a call).
    if (g.ipc && g.ipc->IsConnected()) RequestSync();
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineClose(HDRVLINE hdLine)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    // Calls are not dropped (no LINEDEVCAPFLAGS_CLOSEDROP): they continue on the phone.
    // Drop requests parked for a pending MakeCall must still be completed exactly once.
    for (auto& kv : line->calls)
        if (kv.second->pendingDropRequest) Complete(kv.second->pendingDropRequest, 0);
    line->calls.clear();
    line->orphanEvents.clear();
    line->htLine = nullptr;
    line->eventProc = nullptr;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineSetDefaultMediaDetection(HDRVLINE hdLine, DWORD dwMediaModes)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    if (dwMediaModes & ~(LINEMEDIAMODE_INTERACTIVEVOICE | LINEMEDIAMODE_UNKNOWN)) return LINEERR_INVALMEDIAMODE;
    line->mediaDetection = dwMediaModes;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineConditionalMediaDetection(HDRVLINE hdLine, DWORD dwMediaModes, LPLINECALLPARAMS const)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    if (!LineByHandle(hdLine)) return LINEERR_INVALLINEHANDLE;
    return (dwMediaModes & ~(LINEMEDIAMODE_INTERACTIVEVOICE | LINEMEDIAMODE_UNKNOWN)) ? LINEERR_INVALMEDIAMODE : 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineMakeCall(DRV_REQUESTID dwRequestID, HDRVLINE hdLine, HTAPICALL htCall, LPHDRVCALL lphdCall,
                               LPCWSTR lpszDestAddress, DWORD, LPLINECALLPARAMS const lpCallParams)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Line* line = LineByHandle(hdLine);
    if (!line) return LINEERR_INVALLINEHANDLE;
    if (!lphdCall) return LINEERR_INVALPOINTER;
    if (lpCallParams && lpCallParams->dwMediaMode && (lpCallParams->dwMediaMode & ~LINEMEDIAMODE_INTERACTIVEVOICE))
        return LINEERR_INVALMEDIAMODE;
    std::string number;
    if (!lpszDestAddress) return LINEERR_INVALADDRESS; // no dial tone / lineDial support
    if (!ToDialString(lpszDestAddress, number)) return LINEERR_INVALADDRESS;
    if (!(g.capabilities & kCapDial)) return LINEERR_OPERATIONUNAVAIL;
    if (!LineInService(*line)) return LINEERR_RESOURCEUNAVAIL;

    auto call = std::make_unique<Call>();
    call->line = line;
    call->htCall = htCall;
    call->outbound = true;
    call->remoteNumber = Widen(number);
    call->makeCallPending = true;
    call->tapiCallId = g.nextTapiCallId++;
    Call* raw = call.get();
    line->calls[raw] = std::move(call);
    *lphdCall = reinterpret_cast<HDRVCALL>(raw);

    // The TAPI request id doubles as idempotency key: a retransmitted request never dials twice.
    const std::string key = "tapi-" + std::to_string(dwRequestID);
    const DWORD generation = raw->tapiCallId;
    const bool sent = g.ipc->Request("DIAL", {std::to_string(line->index), number, key}, [raw, generation, dwRequestID](const vcti::Response& r) {
        Lock inner(g.lock);
        Call* c = CallByHandle(reinterpret_cast<HDRVCALL>(raw));
        if (!c || c->tapiCallId != generation) {
            // Line or call closed meanwhile: the request must still be completed exactly once.
            Complete(dwRequestID, r.status == "OK" ? LINEERR_INVALCALLHANDLE : MapStatus(r.status, LINEERR_INVALADDRESS));
            return;
        }
        c->makeCallPending = false;
        if (r.status != "OK" || r.values.empty() || r.values[0].empty()) {
            Complete(dwRequestID, MapStatus(r.status, LINEERR_INVALADDRESS));
            if (c->pendingDropRequest) Complete(c->pendingDropRequest, 0);
            Line& owner = *c->line;
            owner.calls.erase(c); // hdCall is invalid after a failed MakeCall; c is freed here
            FlushOrphans(owner);
            return;
        }
        c->agentCallId = r.values[0];
        Complete(dwRequestID, 0);
        SendCallState(*c, LINECALLSTATE_DIALING, 0);
        Line& l = *c->line;
        // Replay events that arrived before the DIAL response.
        std::vector<std::vector<std::string>> mine, rest;
        for (auto& e : l.orphanEvents) (e.size() >= 3 && e[2] == c->agentCallId ? mine : rest).push_back(e);
        l.orphanEvents = std::move(rest);
        for (auto& e : mine) ApplyCallEvent(l, *c, e);
        if (c->pendingDropRequest) {
            const DRV_REQUESTID dropId = c->pendingDropRequest;
            c->pendingDropRequest = 0;
            const bool queued = g.ipc && g.ipc->Request("HANGUP", {c->agentCallId}, [raw, generation, dropId](const vcti::Response& hr) {
                Lock l2(g.lock);
                Complete(dropId, MapStatus(hr.status));
                if (Call* cc = CallByHandle(reinterpret_cast<HDRVCALL>(raw)); cc && cc->tapiCallId == generation && hr.status == "OK")
                    SendCallState(*cc, LINECALLSTATE_IDLE, 0);
            });
            if (!queued) Complete(dropId, LINEERR_RESOURCEUNAVAIL);
        }
        FlushOrphans(l);
    });
    if (!sent) {
        line->calls.erase(raw);
        return LINEERR_RESOURCEUNAVAIL;
    }
    return static_cast<LONG>(dwRequestID);
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineDrop(DRV_REQUESTID dwRequestID, HDRVCALL hdCall, LPCSTR, DWORD)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    if (c->makeCallPending) {
        // Cancel during setup: hang up as soon as the agent returned the call id.
        if (c->pendingDropRequest) return LINEERR_INVALCALLSTATE;
        c->pendingDropRequest = dwRequestID;
        return static_cast<LONG>(dwRequestID);
    }
    if (c->state == LINECALLSTATE_DISCONNECTED || c->state == LINECALLSTATE_IDLE || c->agentCallId.empty()) {
        // Already gone at the PBX: just release the call on the TAPI side.
        Complete(dwRequestID, 0);
        SendCallState(*c, LINECALLSTATE_IDLE, 0);
        return static_cast<LONG>(dwRequestID);
    }
    if (!(g.capabilities & kCapHangup)) return LINEERR_OPERATIONUNAVAIL;
    if (!g.ipc || !g.ipc->IsConnected()) return LINEERR_RESOURCEUNAVAIL;
    Call* raw = c;
    const DWORD generation = c->tapiCallId;
    if (!g.ipc->Request("HANGUP", {c->agentCallId}, [raw, generation, dwRequestID](const vcti::Response& r) {
            Lock inner(g.lock);
            Complete(dwRequestID, MapStatus(r.status));
            if (Call* cc = CallByHandle(reinterpret_cast<HDRVCALL>(raw)); cc && cc->tapiCallId == generation && r.status == "OK")
                SendCallState(*cc, LINECALLSTATE_IDLE, 0);
        }))
        return LINEERR_RESOURCEUNAVAIL;
    return static_cast<LONG>(dwRequestID);
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineCloseCall(HDRVCALL hdCall)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    if (c->pendingDropRequest) Complete(c->pendingDropRequest, 0);
    c->line->calls.erase(c);
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineAnswer(DRV_REQUESTID dwRequestID, HDRVCALL hdCall, LPCSTR, DWORD)
{
    TSPI_GUARD_BEGIN
    return ForwardSimple(dwRequestID, hdCall, kCapAnswer, "ANSWER");
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineHold(DRV_REQUESTID dwRequestID, HDRVCALL hdCall)
{
    TSPI_GUARD_BEGIN
    return ForwardSimple(dwRequestID, hdCall, kCapHold, "HOLD");
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineUnhold(DRV_REQUESTID dwRequestID, HDRVCALL hdCall)
{
    TSPI_GUARD_BEGIN
    return ForwardSimple(dwRequestID, hdCall, kCapResume, "RESUME");
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineBlindTransfer(DRV_REQUESTID dwRequestID, HDRVCALL hdCall, LPCWSTR lpszDestAddress, DWORD)
{
    TSPI_GUARD_BEGIN
    std::string dest;
    if (!ToDialString(lpszDestAddress, dest)) return LINEERR_INVALADDRESS;
    return ForwardSimple(dwRequestID, hdCall, kCapBlindTransfer, "TRANSFER", {dest});
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetCallAddressID(HDRVCALL hdCall, LPDWORD lpdwAddressID)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    if (!CallByHandle(hdCall)) return LINEERR_INVALCALLHANDLE;
    if (!lpdwAddressID) return LINEERR_INVALPOINTER;
    *lpdwAddressID = 0;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineSetAppSpecific(HDRVCALL hdCall, DWORD dwAppSpecific)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    c->appSpecific = dwAppSpecific;
    if (c->line->eventProc) c->line->eventProc(c->line->htLine, c->htCall, LINE_CALLINFO, LINECALLINFOSTATE_APPSPECIFIC, 0, 0);
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetCallInfo(HDRVCALL hdCall, LPLINECALLINFO lpCallInfo)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    if (!PrepareStruct(lpCallInfo, static_cast<DWORD>(sizeof(LINECALLINFO)))) return LINEERR_STRUCTURETOOSMALL;
    LINECALLINFO* i = lpCallInfo;
    DWORD used = sizeof(LINECALLINFO), needed = used;
    i->dwLineDeviceID = c->line->deviceId;
    i->dwAddressID = 0;
    i->dwBearerMode = LINEBEARERMODE_VOICE;
    i->dwMediaMode = LINEMEDIAMODE_INTERACTIVEVOICE;
    i->dwAppSpecific = c->appSpecific;
    i->dwCallID = c->tapiCallId;
    i->dwCallStates = kCallStates;
    i->dwOrigin = c->outbound ? LINECALLORIGIN_OUTBOUND : LINECALLORIGIN_INBOUND;
    i->dwReason = LINECALLREASON_DIRECT;
    i->dwTrunk = 0xFFFFFFFF;
    const std::wstring& own = c->line->extension;
    const std::wstring& remote = c->remoteNumber;
    auto party = [&](DWORD& flags, DWORD& idSize, DWORD& idOffset, DWORD& nameSize, DWORD& nameOffset,
                     const std::wstring& number, const std::wstring& name) {
        flags = 0;
        if (!number.empty()) {
            flags |= LINECALLPARTYID_ADDRESS;
            AppendString(i, i->dwTotalSize, used, needed, idSize, idOffset, number);
        }
        if (!name.empty()) {
            flags |= LINECALLPARTYID_NAME;
            AppendString(i, i->dwTotalSize, used, needed, nameSize, nameOffset, name);
        }
        if (!flags) flags = LINECALLPARTYID_UNKNOWN;
    };
    if (c->outbound) {
        party(i->dwCallerIDFlags, i->dwCallerIDSize, i->dwCallerIDOffset, i->dwCallerIDNameSize, i->dwCallerIDNameOffset, own, L"");
        party(i->dwCalledIDFlags, i->dwCalledIDSize, i->dwCalledIDOffset, i->dwCalledIDNameSize, i->dwCalledIDNameOffset, remote, c->remoteName);
    } else {
        party(i->dwCallerIDFlags, i->dwCallerIDSize, i->dwCallerIDOffset, i->dwCallerIDNameSize, i->dwCallerIDNameOffset, remote, c->remoteName);
        party(i->dwCalledIDFlags, i->dwCalledIDSize, i->dwCalledIDOffset, i->dwCalledIDNameSize, i->dwCalledIDNameOffset, own, L"");
    }
    i->dwConnectedIDFlags = LINECALLPARTYID_UNAVAIL;
    i->dwRedirectionIDFlags = LINECALLPARTYID_UNAVAIL;
    i->dwRedirectingIDFlags = LINECALLPARTYID_UNAVAIL;
    i->dwNeededSize = needed;
    i->dwUsedSize = used;
    return 0;
    TSPI_GUARD_END
}

LONG TSPIAPI TSPI_lineGetCallStatus(HDRVCALL hdCall, LPLINECALLSTATUS lpCallStatus)
{
    TSPI_GUARD_BEGIN
    Lock lock(g.lock);
    Call* c = CallByHandle(hdCall);
    if (!c) return LINEERR_INVALCALLHANDLE;
    if (!PrepareStruct(lpCallStatus, static_cast<DWORD>(sizeof(LINECALLSTATUS)))) return LINEERR_STRUCTURETOOSMALL;
    lpCallStatus->dwCallState = c->state;
    lpCallStatus->dwCallStateMode = c->stateMode;
    DWORD features = 0;
    if (c->state != LINECALLSTATE_IDLE) features |= LINECALLFEATURE_DROP;
    if (c->state == LINECALLSTATE_OFFERING && (g.capabilities & kCapAnswer)) features |= LINECALLFEATURE_ANSWER;
    if (c->state == LINECALLSTATE_CONNECTED && (g.capabilities & kCapHold)) features |= LINECALLFEATURE_HOLD;
    if (c->state == LINECALLSTATE_ONHOLD && (g.capabilities & kCapResume)) features |= LINECALLFEATURE_UNHOLD;
    if (c->state == LINECALLSTATE_CONNECTED && (g.capabilities & kCapBlindTransfer)) features |= LINECALLFEATURE_BLINDTRANSFER;
    lpCallStatus->dwCallFeatures = features;
    lpCallStatus->tStateEntryTime = c->stateEntry;
    return 0;
    TSPI_GUARD_END
}

// ---- installation entry points -----------------------------------------------------------------

// Mandatory because the TSP implements TUISPI functions: returns the DLL that contains them
// (this module itself). The buffer is at least MAX_PATH characters (TSPI_providerUIIdentify docs).
LONG TSPIAPI TSPI_providerUIIdentify(LPWSTR lpszUIDLLName)
{
    TSPI_GUARD_BEGIN
    if (!lpszUIDLLName) return LINEERR_INVALPOINTER;
    const DWORD n = GetModuleFileNameW(g_module, lpszUIDLLName, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return LINEERR_OPERATIONFAILED;
    return 0;
    TSPI_GUARD_END
}

// Obsolete since TAPI 2.0, but the lineAddProvider documentation states that TAPI verifies a
// provider by calling TSPI_providerInstall; exported as a no-op for that check.
LONG TSPIAPI TSPI_providerInstall(HWND, DWORD)
{
    return 0;
}

LONG TSPIAPI TSPI_providerRemove(HWND, DWORD)
{
    return 0;
}

// ---- TUISPI (run in the calling application's process, e.g. the installer or Control Panel) ----

LONG TSPIAPI TUISPI_providerInstall(TUISPIDLLCALLBACK, HWND, DWORD)
{
    // All files/registry/service setup is done by the MSI; nothing else to install here.
    return 0;
}

LONG TSPIAPI TUISPI_providerRemove(TUISPIDLLCALLBACK, HWND, DWORD)
{
    return 0;
}

LONG TSPIAPI TUISPI_providerConfig(TUISPIDLLCALLBACK, HWND hwndOwner, DWORD)
{
    TSPI_GUARD_BEGIN
    // Opens the configuration tool registered by the installer (HKLM, admin-writable only).
    const std::wstring tool = RegString(L"ConfigTool", L"");
    const std::wstring toolArgs = RegString(L"ConfigToolArgs", L"");
    if (tool.empty()) return LINEERR_OPERATIONUNAVAIL;
    const auto r = reinterpret_cast<INT_PTR>(ShellExecuteW(hwndOwner, L"open", tool.c_str(), toolArgs.empty() ? nullptr : toolArgs.c_str(),
                                                           nullptr, SW_SHOWNORMAL));
    return r > 32 ? 0 : LINEERR_OPERATIONFAILED;
    TSPI_GUARD_END
}

} // extern "C"
