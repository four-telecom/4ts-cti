// tapitest – TAPI 2.x acceptance test for the 4TS CTI für Vodia provider.
//
// Exercises exactly the documented application-side flow:
//   lineInitializeEx → lineNegotiateAPIVersion → lineGetDevCaps → lineOpen →
//   [lineMakeCall → LINE_REPLY/LINE_CALLSTATE → lineDrop] → lineClose → lineShutdown
//
// Usage:
//   tapitest --list
//   tapitest --monitor 60                      (show incoming/outgoing call events for 60 s)
//   tapitest --dial <number> --confirm-call    (places a REAL call via the PBX; use a test number)
//   options: --device <id>  --wait <seconds>  --api 0x00020002
// Exit code 0 = all executed steps passed.

#ifndef UNICODE
#define UNICODE
#endif
#define TAPI_CURRENT_VERSION 0x00020002
#include <windows.h>
#include <tapi.h>

#include <cstdio>
#include <cwchar>
#include <string>
#include <vector>

namespace {

int g_failures = 0;

void Step(const wchar_t* name, bool ok, LONG code = 0)
{
    if (ok) std::wprintf(L"PASS  %ls\n", name);
    else {
        std::wprintf(L"FAIL  %ls (0x%08lX)\n", name, static_cast<unsigned long>(code));
        ++g_failures;
    }
}

std::wstring VarString(const void* base, DWORD size, DWORD offset)
{
    if (!size) return L"";
    const auto* p = reinterpret_cast<const wchar_t*>(static_cast<const BYTE*>(base) + offset);
    return std::wstring(p, wcsnlen(p, size / sizeof(wchar_t)));
}

template <typename T, typename F>
std::vector<BYTE> GetVarStruct(F&& call, LONG& rc)
{
    std::vector<BYTE> buf(sizeof(T) + 1024);
    for (int i = 0; i < 4; ++i) {
        auto* s = reinterpret_cast<T*>(buf.data());
        s->dwTotalSize = static_cast<DWORD>(buf.size());
        rc = call(s);
        if (rc != 0) return buf;
        if (s->dwNeededSize <= s->dwTotalSize) return buf;
        buf.assign(s->dwNeededSize, 0);
    }
    return buf;
}

const wchar_t* CallStateName(DWORD s)
{
    switch (s) {
    case LINECALLSTATE_IDLE: return L"IDLE";
    case LINECALLSTATE_OFFERING: return L"OFFERING";
    case LINECALLSTATE_DIALING: return L"DIALING";
    case LINECALLSTATE_PROCEEDING: return L"PROCEEDING";
    case LINECALLSTATE_RINGBACK: return L"RINGBACK";
    case LINECALLSTATE_CONNECTED: return L"CONNECTED";
    case LINECALLSTATE_ONHOLD: return L"ONHOLD";
    case LINECALLSTATE_DISCONNECTED: return L"DISCONNECTED";
    default: return L"OTHER";
    }
}

void PrintCallInfo(HCALL call)
{
    LONG rc = 0;
    auto buf = GetVarStruct<LINECALLINFO>([&](LINECALLINFO* i) { return lineGetCallInfoW(call, i); }, rc);
    if (rc != 0) {
        std::wprintf(L"      lineGetCallInfo failed 0x%08lX\n", static_cast<unsigned long>(rc));
        return;
    }
    const auto* i = reinterpret_cast<LINECALLINFO*>(buf.data());
    std::wprintf(L"      origin=0x%lX callerId='%ls' callerName='%ls' calledId='%ls'\n", i->dwOrigin,
                 VarString(i, i->dwCallerIDSize, i->dwCallerIDOffset).c_str(),
                 VarString(i, i->dwCallerIDNameSize, i->dwCallerIDNameOffset).c_str(),
                 VarString(i, i->dwCalledIDSize, i->dwCalledIDOffset).c_str());
}

// Waits for a message; returns false on timeout.
bool NextMessage(HLINEAPP app, LINEMESSAGE& msg, DWORD timeoutMs)
{
    return lineGetMessage(app, &msg, timeoutMs) == 0;
}

} // namespace

int wmain(int argc, wchar_t** argv)
{
    bool list = false, confirm = false;
    int monitorSeconds = 0, waitSeconds = 30, holdSeconds = 0, dropAfter = 0;
    DWORD device = 0xFFFFFFFF, api = 0x00020002;
    std::wstring dial;
    for (int i = 1; i < argc; ++i) {
        const std::wstring a = argv[i];
        if (a == L"--list") list = true;
        else if (a == L"--confirm-call") confirm = true;
        else if (a == L"--monitor" && i + 1 < argc) monitorSeconds = _wtoi(argv[++i]);
        else if (a == L"--wait" && i + 1 < argc) waitSeconds = _wtoi(argv[++i]);
        else if (a == L"--hold" && i + 1 < argc) holdSeconds = _wtoi(argv[++i]);
        else if (a == L"--drop-after" && i + 1 < argc) dropAfter = _wtoi(argv[++i]);
        else if (a == L"--device" && i + 1 < argc) device = static_cast<DWORD>(_wtoi(argv[++i]));
        else if (a == L"--api" && i + 1 < argc) api = static_cast<DWORD>(wcstoul(argv[++i], nullptr, 16));
        else if (a == L"--dial" && i + 1 < argc) dial = argv[++i];
    }
    if (!dial.empty() && !confirm) {
        std::wprintf(L"Refusing to place a real call without --confirm-call (use a controlled test number).\n");
        return 2;
    }

    // 1. lineInitializeEx
    HLINEAPP app = 0;
    DWORD numDevs = 0, apiVersion = api;
    LINEINITIALIZEEXPARAMS params{};
    params.dwTotalSize = sizeof(params);
    params.dwOptions = LINEINITIALIZEEXOPTION_USEEVENT;
    LONG rc = lineInitializeExW(&app, GetModuleHandleW(nullptr), nullptr, L"Vodia TAPI test", &numDevs, &apiVersion, &params);
    Step(L"lineInitializeEx", rc == 0, rc);
    if (rc != 0) return 1;
    std::wprintf(L"      %lu line device(s)\n", numDevs);

    // 2./3. lineNegotiateAPIVersion + lineGetDevCaps; find the Vodia line
    DWORD negotiated = 0;
    for (DWORD d = 0; d < numDevs; ++d) {
        DWORD ver = 0;
        LINEEXTENSIONID ext{};
        if (lineNegotiateAPIVersion(app, d, 0x00010004, api, &ver, &ext) != 0) continue;
        LONG crc = 0;
        auto buf = GetVarStruct<LINEDEVCAPS>([&](LINEDEVCAPS* c) { return lineGetDevCapsW(app, d, ver, 0, c); }, crc);
        if (crc != 0) continue;
        const auto* caps = reinterpret_cast<LINEDEVCAPS*>(buf.data());
        const std::wstring provider = VarString(caps, caps->dwProviderInfoSize, caps->dwProviderInfoOffset);
        const std::wstring name = VarString(caps, caps->dwLineNameSize, caps->dwLineNameOffset);
        std::wprintf(L"      [%lu] %ls | %ls | api 0x%08lX | features 0x%lX\n", d, name.c_str(), provider.c_str(), ver, caps->dwLineFeatures);
        if (device == 0xFFFFFFFF && provider == L"4TS CTI für Vodia") {
            device = d;
            negotiated = ver;
        } else if (d == device) {
            negotiated = ver;
        }
    }
    Step(L"lineNegotiateAPIVersion/lineGetDevCaps: Vodia line found", device != 0xFFFFFFFF && negotiated != 0);
    if (list || device == 0xFFFFFFFF || negotiated == 0) {
        lineShutdown(app);
        return g_failures ? 1 : 0;
    }

    // 4. lineOpen
    HLINE line = 0;
    rc = lineOpenW(app, device, &line, negotiated, 0, 0, LINECALLPRIVILEGE_OWNER | LINECALLPRIVILEGE_MONITOR,
                   LINEMEDIAMODE_INTERACTIVEVOICE, nullptr);
    Step(L"lineOpen", rc == 0, rc);
    if (rc != 0) {
        lineShutdown(app);
        return 1;
    }
    lineSetStatusMessages(line, LINEDEVSTATE_CONNECTED | LINEDEVSTATE_DISCONNECTED | LINEDEVSTATE_INSERVICE | LINEDEVSTATE_OUTOFSERVICE | LINEDEVSTATE_REINIT, 0);

    LINEMESSAGE msg{};
    if (!dial.empty()) {
        // 5. lineMakeCall (asynchronous: positive request id, then LINE_REPLY)
        HCALL call = 0;
        const LONG req = lineMakeCallW(line, &call, dial.c_str(), 0, nullptr);
        Step(L"lineMakeCall accepted", req > 0, req);
        bool replied = false, connectedOrRinging = false, idle = false, dropped = false;
        DWORD connectedAt = 0;
        const DWORD start = GetTickCount();
        const DWORD until = start + static_cast<DWORD>(waitSeconds) * 1000;
        // 6. telephony events
        while (req > 0 && GetTickCount() < until && !idle) {
            // --hold: drop only after the call has been CONNECTED for holdSeconds.
            if (holdSeconds > 0 && connectedAt && !dropped && GetTickCount() - connectedAt >= static_cast<DWORD>(holdSeconds) * 1000) {
                PrintCallInfo(call);
                const LONG drop = lineDrop(call, nullptr, 0);
                dropped = true;
                Step(L"lineDrop accepted (after hold)", drop > 0, drop);
            }
            if (!NextMessage(app, msg, 500)) continue;
            if (msg.dwMessageID == LINE_CALLSTATE && static_cast<HCALL>(msg.hDevice) == call)
                std::wprintf(L"      [+%5.1fs] ", (GetTickCount() - start) / 1000.0);
            if (msg.dwMessageID == LINE_REPLY && static_cast<LONG>(msg.dwParam1) == req) {
                replied = true;
                Step(L"LINE_REPLY for lineMakeCall", static_cast<LONG>(msg.dwParam2) == 0, static_cast<LONG>(msg.dwParam2));
                if (static_cast<LONG>(msg.dwParam2) != 0) break;
            } else if (msg.dwMessageID == LINE_CALLSTATE && static_cast<HCALL>(msg.hDevice) == call) {
                std::wprintf(L"LINE_CALLSTATE %ls (mode 0x%lX)\n", CallStateName(static_cast<DWORD>(msg.dwParam1)), static_cast<DWORD>(msg.dwParam2));
                const DWORD s = static_cast<DWORD>(msg.dwParam1);
                if (s == LINECALLSTATE_RINGBACK || s == LINECALLSTATE_CONNECTED) connectedOrRinging = true;
                if (s == LINECALLSTATE_CONNECTED && !connectedAt) connectedAt = GetTickCount();
                if (!dropped && (s == LINECALLSTATE_DISCONNECTED || (s == LINECALLSTATE_CONNECTED && holdSeconds == 0))) {
                    {
                        dropped = s != LINECALLSTATE_DISCONNECTED;
                        PrintCallInfo(call);
                        // 7. lineDrop
                        const LONG drop = lineDrop(call, nullptr, 0);
                        Step(L"lineDrop accepted", drop > 0, drop);
                    }
                }
                if (s == LINECALLSTATE_IDLE) idle = true;
            }
        }
        Step(L"LINE_REPLY received", replied);
        Step(L"call reached RINGBACK or CONNECTED", connectedOrRinging);
        if (call && !idle) {
            const LONG drop = lineDrop(call, nullptr, 0);
            std::wprintf(L"      final lineDrop -> %ld\n", drop);
            for (int i = 0; i < 20 && !idle; ++i)
                if (NextMessage(app, msg, 500) && msg.dwMessageID == LINE_CALLSTATE && static_cast<DWORD>(msg.dwParam1) == LINECALLSTATE_IDLE) idle = true;
        }
        Step(L"call returned to IDLE", idle);
        if (call) Step(L"lineDeallocateCall", lineDeallocateCall(call) == 0);
    }

    if (monitorSeconds > 0) {
        std::wprintf(L"      monitoring for %d s – place or receive calls on the extension now\n", monitorSeconds);
        const DWORD start = GetTickCount();
        const DWORD until = start + static_cast<DWORD>(monitorSeconds) * 1000;
        HCALL connectedCall = 0;
        DWORD connectedAt = 0;
        while (GetTickCount() < until) {
            // --drop-after: hang up a connected call from the PC (tests lineDrop → PBX hangup).
            if (dropAfter > 0 && connectedCall && GetTickCount() - connectedAt >= static_cast<DWORD>(dropAfter) * 1000) {
                const LONG drop = lineDrop(connectedCall, nullptr, 0);
                Step(L"lineDrop on connected call (from PC)", drop > 0, drop);
                connectedCall = 0;
            }
            if (!NextMessage(app, msg, 500)) continue;
            const double t = (GetTickCount() - start) / 1000.0;
            switch (msg.dwMessageID) {
            case LINE_APPNEWCALL: std::wprintf(L"      [+%5.1fs] LINE_APPNEWCALL\n", t); break;
            case LINE_REPLY: std::wprintf(L"      [+%5.1fs] LINE_REPLY result 0x%08lX\n", t, static_cast<DWORD>(msg.dwParam2)); break;
            case LINE_CALLSTATE: {
                const DWORD s = static_cast<DWORD>(msg.dwParam1);
                const auto h = static_cast<HCALL>(msg.hDevice);
                std::wprintf(L"      [+%5.1fs] LINE_CALLSTATE %ls (mode 0x%lX)\n", t, CallStateName(s), static_cast<DWORD>(msg.dwParam2));
                if (s == LINECALLSTATE_OFFERING || s == LINECALLSTATE_CONNECTED) PrintCallInfo(h);
                if (s == LINECALLSTATE_CONNECTED && dropAfter > 0 && !connectedCall) { connectedCall = h; connectedAt = GetTickCount(); }
                if (s == LINECALLSTATE_DISCONNECTED && h == connectedCall) connectedCall = 0;
                if (s == LINECALLSTATE_DISCONNECTED) lineDrop(h, nullptr, 0); // release on the TAPI side
                if (s == LINECALLSTATE_IDLE) lineDeallocateCall(h);
                break;
            }
            case LINE_LINEDEVSTATE: std::wprintf(L"      LINE_LINEDEVSTATE 0x%lX\n", static_cast<DWORD>(msg.dwParam1)); break;
            case LINE_CALLINFO: std::wprintf(L"      LINE_CALLINFO 0x%lX\n", static_cast<DWORD>(msg.dwParam1)); break;
            default: break;
            }
        }
    }

    // 8./9. lineClose + lineShutdown
    rc = lineClose(line);
    Step(L"lineClose", rc == 0, rc);
    rc = lineShutdown(app);
    Step(L"lineShutdown", rc == 0, rc);
    std::wprintf(g_failures ? L"RESULT: %d step(s) failed\n" : L"RESULT: all steps passed\n", g_failures);
    return g_failures ? 1 : 0;
}
