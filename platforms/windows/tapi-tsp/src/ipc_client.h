// Named-pipe client used inside the Telephony service (TapiSrv, NT AUTHORITY\NetworkService).
// All network work happens in the agent; this client only exchanges VCTI/1 lines.
#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <atomic>
#include <chrono>
#include <functional>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace vcti {

struct Response {
    std::string status;               // OK, NOTSUPPORTED, NOTCONNECTED, ... or "IPCDOWN"/"TIMEOUT" locally
    std::vector<std::string> values;
};

class IpcClient {
public:
    using ResponseHandler = std::function<void(const Response&)>;
    using EventHandler = std::function<void(const std::vector<std::string>&)>;
    using StateHandler = std::function<void(bool connected)>;

    IpcClient(std::wstring pipeName, bool allowAdminOwnedServer);
    ~IpcClient();
    IpcClient(const IpcClient&) = delete;
    IpcClient& operator=(const IpcClient&) = delete;

    // Handlers are invoked on the client's reader thread.
    void Start(EventHandler onEvent, StateHandler onState);
    void Stop();

    // Sends a request; the handler is called exactly once (response, timeout or disconnect).
    // Returns false if not connected (handler is NOT called in that case).
    bool Request(const std::string& command, const std::vector<std::string>& args, ResponseHandler handler,
                 std::chrono::milliseconds timeout = std::chrono::milliseconds(15000));

    bool IsConnected() const { return connected_.load(); }

private:
    struct Pending {
        ResponseHandler handler;
        std::chrono::steady_clock::time_point deadline;
    };

    void Run();
    bool ConnectOnce();
    bool VerifyServerOwner(HANDLE pipe) const;
    bool WriteLine(const std::string& line);
    void ReadLoop();
    void Dispatch(const std::string& line);
    void FailAllPending(const char* status);
    void ExpirePending();
    void Disconnect();

    const std::wstring pipeName_;
    const bool allowAdminOwnedServer_;
    EventHandler onEvent_;
    StateHandler onState_;
    std::thread thread_;
    HANDLE stopEvent_ = nullptr;
    HANDLE pipe_ = INVALID_HANDLE_VALUE;
    std::mutex writeMutex_;
    std::mutex pendingMutex_;
    std::map<unsigned long long, Pending> pending_;
    std::atomic<unsigned long long> nextId_{1};
    std::atomic<bool> connected_{false};
};

} // namespace vcti
