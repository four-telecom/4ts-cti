#include "ipc_client.h"

#include "vcti_codec.h"

#include <aclapi.h>
#include <sddl.h>

namespace vcti {

namespace {
constexpr DWORD kWriteTimeoutMs = 5000;
constexpr size_t kMaxLine = 8 * 1024;

void Trace(const char* text)
{
    OutputDebugStringA("[vodiacti.tsp] ");
    OutputDebugStringA(text);
    OutputDebugStringA("\n");
}
} // namespace

IpcClient::IpcClient(std::wstring pipeName, bool allowAdminOwnedServer)
    : pipeName_(std::move(pipeName)), allowAdminOwnedServer_(allowAdminOwnedServer)
{
    stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
}

IpcClient::~IpcClient()
{
    Stop();
    if (stopEvent_) CloseHandle(stopEvent_);
}

void IpcClient::Start(EventHandler onEvent, StateHandler onState)
{
    onEvent_ = std::move(onEvent);
    onState_ = std::move(onState);
    ResetEvent(stopEvent_);
    thread_ = std::thread([this] { Run(); });
}

void IpcClient::Stop()
{
    if (!thread_.joinable()) return;
    SetEvent(stopEvent_);
    {
        // Unblock a pending overlapped read.
        std::lock_guard<std::mutex> lock(writeMutex_);
        if (pipe_ != INVALID_HANDLE_VALUE) CancelIoEx(pipe_, nullptr);
    }
    thread_.join();
}

void IpcClient::Run()
{
    DWORD backoffMs = 1000;
    while (WaitForSingleObject(stopEvent_, 0) == WAIT_TIMEOUT) {
        if (ConnectOnce()) {
            backoffMs = 1000;
            connected_ = true;
            if (onState_) onState_(true);
            ReadLoop();
            Disconnect();
            if (onState_) onState_(false);
        }
        if (WaitForSingleObject(stopEvent_, backoffMs) != WAIT_TIMEOUT) break;
        backoffMs = backoffMs < 10000 ? backoffMs * 2 : 10000;
    }
    Disconnect();
}

bool IpcClient::ConnectOnce()
{
    const std::wstring path = L"\\\\.\\pipe\\" + pipeName_;
    // SECURITY_IDENTIFICATION: the agent may identify, but never impersonate, the Telephony service.
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                           FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        if (GetLastError() == ERROR_PIPE_BUSY) WaitNamedPipeW(path.c_str(), 2000);
        return false;
    }
    if (!VerifyServerOwner(h)) {
        Trace("refusing pipe: server owner is not the agent service account");
        CloseHandle(h);
        return false;
    }
    DWORD mode = PIPE_READMODE_BYTE;
    SetNamedPipeHandleState(h, &mode, nullptr, nullptr);
    {
        std::lock_guard<std::mutex> lock(writeMutex_);
        pipe_ = h;
    }
    return true;
}

// Anti-squatting: the pipe object must be owned by LocalService/LocalSystem (the agent service),
// which an unprivileged user cannot fake. Developer setups may additionally allow Administrators.
bool IpcClient::VerifyServerOwner(HANDLE pipe) const
{
    PSID owner = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (GetSecurityInfo(pipe, SE_KERNEL_OBJECT, OWNER_SECURITY_INFORMATION, &owner, nullptr, nullptr, nullptr, &sd) != ERROR_SUCCESS)
        return false;
    const bool ok = IsWellKnownSid(owner, WinLocalServiceSid) || IsWellKnownSid(owner, WinLocalSystemSid) ||
                    (allowAdminOwnedServer_ && IsWellKnownSid(owner, WinBuiltinAdministratorsSid));
    LocalFree(sd);
    return ok;
}

bool IpcClient::Request(const std::string& command, const std::vector<std::string>& args, ResponseHandler handler,
                        std::chrono::milliseconds timeout)
{
    if (!connected_) return false;
    const unsigned long long id = nextId_++;
    std::vector<std::string> fields{"REQ", std::to_string(id), command};
    fields.insert(fields.end(), args.begin(), args.end());
    {
        std::lock_guard<std::mutex> lock(pendingMutex_);
        pending_[id] = Pending{std::move(handler), std::chrono::steady_clock::now() + timeout};
    }
    if (!WriteLine(Encode(fields))) {
        std::lock_guard<std::mutex> lock(pendingMutex_);
        pending_.erase(id);
        return false;
    }
    return true;
}

bool IpcClient::WriteLine(const std::string& line)
{
    std::lock_guard<std::mutex> lock(writeMutex_);
    if (pipe_ == INVALID_HANDLE_VALUE) return false;
    const std::string data = line + "\n";
    OVERLAPPED ov{};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return false;
    DWORD written = 0;
    BOOL ok = WriteFile(pipe_, data.data(), static_cast<DWORD>(data.size()), nullptr, &ov);
    if (!ok && GetLastError() == ERROR_IO_PENDING) {
        if (WaitForSingleObject(ov.hEvent, kWriteTimeoutMs) != WAIT_OBJECT_0) {
            CancelIoEx(pipe_, &ov);
        }
        ok = GetOverlappedResult(pipe_, &ov, &written, TRUE);
    } else if (ok) {
        ok = GetOverlappedResult(pipe_, &ov, &written, FALSE);
    }
    CloseHandle(ov.hEvent);
    return ok && written == data.size();
}

void IpcClient::ReadLoop()
{
    std::string buffer;
    char chunk[4096];
    OVERLAPPED ov{};
    ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return;
    HANDLE waits[2] = {ov.hEvent, stopEvent_};

    for (;;) {
        ResetEvent(ov.hEvent);
        DWORD read = 0;
        BOOL ok = ReadFile(pipe_, chunk, sizeof(chunk), nullptr, &ov);
        if (!ok && GetLastError() != ERROR_IO_PENDING) break;
        bool stop = false;
        for (;;) {
            const DWORD w = WaitForMultipleObjects(2, waits, FALSE, 500);
            if (w == WAIT_OBJECT_0) break;
            if (w == WAIT_OBJECT_0 + 1) { stop = true; break; }
            ExpirePending();
        }
        if (stop) {
            CancelIoEx(pipe_, &ov);
            GetOverlappedResult(pipe_, &ov, &read, TRUE);
            break;
        }
        if (!GetOverlappedResult(pipe_, &ov, &read, FALSE) || read == 0) break;
        buffer.append(chunk, read);
        size_t nl;
        while ((nl = buffer.find('\n')) != std::string::npos) {
            std::string line = buffer.substr(0, nl);
            buffer.erase(0, nl + 1);
            Dispatch(line);
        }
        if (buffer.size() > kMaxLine) {
            Trace("oversized IPC line; disconnecting");
            break;
        }
        ExpirePending();
    }
    CloseHandle(ov.hEvent);
}

void IpcClient::Dispatch(const std::string& line)
{
    std::vector<std::string> f = Decode(line);
    if (f.size() >= 3 && f[0] == "RES") {
        unsigned long long id = 0;
        try {
            id = std::stoull(f[1]);
        } catch (...) {
            return;
        }
        ResponseHandler handler;
        {
            std::lock_guard<std::mutex> lock(pendingMutex_);
            auto it = pending_.find(id);
            if (it == pending_.end()) return;
            handler = std::move(it->second.handler);
            pending_.erase(it);
        }
        Response r{f[2], std::vector<std::string>(f.begin() + 3, f.end())};
        if (handler) handler(r);
    } else if (f.size() >= 2 && f[0] == "EVT") {
        if (onEvent_) onEvent_(std::vector<std::string>(f.begin() + 1, f.end()));
    }
}

void IpcClient::ExpirePending()
{
    std::vector<ResponseHandler> expired;
    {
        std::lock_guard<std::mutex> lock(pendingMutex_);
        const auto now = std::chrono::steady_clock::now();
        for (auto it = pending_.begin(); it != pending_.end();) {
            if (it->second.deadline <= now) {
                expired.push_back(std::move(it->second.handler));
                it = pending_.erase(it);
            } else {
                ++it;
            }
        }
    }
    for (auto& h : expired)
        if (h) h(Response{"TIMEOUT", {}});
}

void IpcClient::FailAllPending(const char* status)
{
    std::map<unsigned long long, Pending> pending;
    {
        std::lock_guard<std::mutex> lock(pendingMutex_);
        pending.swap(pending_);
    }
    for (auto& p : pending)
        if (p.second.handler) p.second.handler(Response{status, {}});
}

void IpcClient::Disconnect()
{
    const bool was = connected_.exchange(false);
    {
        std::lock_guard<std::mutex> lock(writeMutex_);
        if (pipe_ != INVALID_HANDLE_VALUE) {
            CloseHandle(pipe_);
            pipe_ = INVALID_HANDLE_VALUE;
        }
    }
    if (was) FailAllPending("IPCDOWN");
}

} // namespace vcti
