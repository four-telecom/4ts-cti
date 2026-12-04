using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Connection;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Providers;

namespace Vodia.Cti.Providers.Vodia;

/// <summary>
/// Vodia PBX adapter for operating mode A (CTI control of an existing extension).
///
/// Connection life cycle:
///   login → REST resync → WebSocket (own-calls) → [heartbeat: session check + REST resync]
///   on any failure → exponential back-off with jitter → login again → resync.
/// If the WebSocket cannot be opened (EventTransport.Auto) the adapter keeps working by polling
/// the documented REST call list and retries the WebSocket periodically.
/// </summary>
public sealed class VodiaPbxProvider : IPbxProvider, ICallHandlingPreference, IPbxVersionInfo, ICallRejection
{
    private const int MaxMessageBytes = 1024 * 1024;
    private static readonly TimeSpan WebSocketRetryWhilePolling = TimeSpan.FromMinutes(5);

    private readonly CtiConfiguration _config;
    private readonly VodiaClient _client;
    private readonly VodiaCallMapper _mapper;
    private readonly ReconnectPolicy _reconnect;
    private readonly ILogger _log;
    private readonly object _statusGate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _pushEpoch;
    // Vodia 70.x (verified) sends no "call-state" for own-calls, only "user-change" notifications.
    // Those, a dial command and any active call trigger a REST resync (call list) – see FastResyncAsync.
    private readonly SemaphoreSlim _resyncSignal = new(0);
    private volatile int _activeCalls;
    private long _fastPollUntilTicks;
    private static readonly TimeSpan FastPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FastPollAfterDial = TimeSpan.FromSeconds(60);
    private volatile ConnectionStatus _status = ConnectionStatus.Stopped;
    private volatile string? _lastError;

    public VodiaPbxProvider(CtiConfiguration config, Func<string?> secretProvider, ILogger<VodiaPbxProvider>? logger = null)
    {
        _config = config;
        _log = (ILogger?)logger ?? NullLogger.Instance;
        var options = new VodiaClientOptions(
            new Uri(config.Pbx.Server),
            config.Pbx.Domain,
            config.Pbx.Extension,
            config.Pbx.Auth,
            config.Pbx.Auth == AuthMethod.UserSession ? config.EffectiveUsername : config.Pbx.Username!,
            TimeSpan.FromSeconds(config.Connection.RequestTimeoutSeconds));
        _client = new VodiaClient(options, secretProvider);
        _mapper = new VodiaCallMapper(config.Pbx.Extension);
        _reconnect = new ReconnectPolicy(
            TimeSpan.FromSeconds(config.Connection.ReconnectInitialSeconds),
            TimeSpan.FromSeconds(config.Connection.ReconnectMaxSeconds));
    }

    public ConnectionStatus Status => _status;
    public string? LastError => _lastError;

    /// <summary>What the Vodia REST/WebSocket API (as used by the PBX's own user portal) provides for desk-phone control.</summary>
    public PbxCapabilities Capabilities => PbxCapabilities.Dial | PbxCapabilities.Hangup | PbxCapabilities.Answer | PbxCapabilities.CallEvents;

    public event Action<ConnectionStatus>? StatusChanged;
    public event Action<IReadOnlyCollection<PbxCallInfo>>? CallsSnapshot;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_loop is not null) throw new InvalidOperationException("already started");
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_cts is null || _loop is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // expected on shutdown
        }
        _loop = null;
        SetStatus(ConnectionStatus.Stopped, null);
    }

    public async Task<CommandResult> DialAsync(string normalizedNumber, CancellationToken ct)
    {
        var result = await Execute(() => _client.DialAsync(normalizedNumber, ct), "dial").ConfigureAwait(false);
        if (result.IsSuccess)
        {
            Interlocked.Exchange(ref _fastPollUntilTicks, (DateTimeOffset.UtcNow + FastPollAfterDial).UtcTicks);
            RequestResync();
        }
        return result;
    }

    private void RequestResync()
    {
        if (_resyncSignal.CurrentCount == 0) _resyncSignal.Release();
    }

    public async Task<CommandResult> HangupAsync(string pbxCallId, CancellationToken ct)
    {
        var result = await Execute(() => _client.HangupAsync(pbxCallId, ct), "hangup").ConfigureAwait(false);
        if (result.IsSuccess) _ = ResyncSafeAsync(ct);
        return result;
    }

    /// <summary>
    /// "remote-answer", as the user portal's accept button for a call ringing on another device: the PBX asks the
    /// ringing device to pick up. Whether it does depends on the device (see docs/vodia-api-mapping.md).
    /// </summary>
    public async Task<CommandResult> AnswerAsync(string pbxCallId, CancellationToken ct)
    {
        var result = await Execute(() => _client.CallActionAsync(VodiaApi.CallActions.RemoteAnswer, pbxCallId, ct), "answer").ConfigureAwait(false);
        if (result.IsSuccess) _ = ResyncSafeAsync(ct);
        return result;
    }

    /// <summary>Declines a ringing incoming call ("reject", as the user portal's decline button).</summary>
    public async Task<CommandResult> RejectAsync(string pbxCallId, CancellationToken ct)
    {
        var result = await Execute(() => _client.CallActionAsync(VodiaApi.CallActions.Reject, pbxCallId, ct), "reject").ConfigureAwait(false);
        if (result.IsSuccess) _ = ResyncSafeAsync(ct);
        return result;
    }

    // Not available via the Vodia REST API for desk phones (see docs/technical-feasibility.md).
    // CSTA (HoldCall/RetrieveCall/SingleStepTransferCall) is the planned route once its
    // transport and authentication are verified.
    public Task<CommandResult> HoldAsync(string pbxCallId, CancellationToken ct) => NotSupported("hold");
    public Task<CommandResult> ResumeAsync(string pbxCallId, CancellationToken ct) => NotSupported("resume");
    public Task<CommandResult> BlindTransferAsync(string pbxCallId, string normalizedDestination, CancellationToken ct) => NotSupported("transfer");

    /// <summary>Software version reported by the PBX after login (null if not reported).</summary>
    public string? PbxVersion { get; private set; }

    public async Task<CallHandling?> GetCallHandlingAsync(CancellationToken ct)
    {
        try
        {
            var value = await _client.GetUserSettingAsync(VodiaApi.AppRemoteDialSetting, ct).ConfigureAwait(false);
            return value switch { "true" => CallHandling.DeskPhone, "false" => CallHandling.InApp, _ => CallHandling.Default };
        }
        catch (VodiaApiException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed or System.Net.HttpStatusCode.BadRequest)
        {
            return null; // older PBX versions without per-user app settings
        }
    }

    public async Task<CommandResult> SetCallHandlingAsync(CallHandling value, CancellationToken ct)
    {
        if (await GetCallHandlingAsync(ct).ConfigureAwait(false) is null)
            return CommandResult.Fail(CommandStatus.NotSupported, "this PBX version has no app call-handling setting");
        return await Execute(() => _client.SetUserSettingAsync(VodiaApi.AppRemoteDialSetting,
            value switch { CallHandling.DeskPhone => "true", CallHandling.InApp => "false", _ => "" }, ct), "save call handling").ConfigureAwait(false);
    }

    public async Task ResyncAsync(CancellationToken ct)
    {
        var epoch = Interlocked.Read(ref _pushEpoch);
        using var doc = await _client.GetCallsAsync(ct).ConfigureAwait(false);
        var calls = _mapper.MapCalls(doc.RootElement);
        // A WebSocket push that arrived while the REST request was in flight is newer; drop the REST result.
        if (Interlocked.Read(ref _pushEpoch) != epoch) return;
        _activeCalls = calls.Count;
        CallsSnapshot?.Invoke(calls);
    }

    /// <summary>
    /// Resyncs the call list immediately when signalled (user-change push, dial) and every second
    /// while calls are active or a dial was issued recently. Idle cost: no requests.
    /// </summary>
    private async Task FastResyncAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var signalled = await _resyncSignal.WaitAsync(FastPollInterval, ct).ConfigureAwait(false);
            var busy = _activeCalls > 0 || DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _fastPollUntilTicks);
            if (!signalled && !busy) continue;
            if (signalled) await Task.Delay(150, ct).ConfigureAwait(false); // coalesce bursts of user-change
            await ResyncAsync(ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetStatus(attempt == 0 ? ConnectionStatus.Connecting : ConnectionStatus.Reconnecting, _lastError);
            var authFailed = false;
            try
            {
                await _client.LoginAsync(ct).ConfigureAwait(false);
                await ResyncAsync(ct).ConfigureAwait(false);
                PbxVersion = await _client.GetPbxVersionAsync(ct).ConfigureAwait(false);
                _log.LogInformation("Logged in to Vodia PBX {Server} (version {Version}) as extension {Extension}@{Domain}",
                    _config.Pbx.Server, PbxVersion ?? "unknown", _config.Pbx.Extension, _config.Pbx.Domain);

                var useWebSocket = _config.Connection.Events != EventTransport.Polling;
                if (useWebSocket)
                {
                    ClientWebSocket? socket = null;
                    try
                    {
                        socket = await ConnectWebSocketAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is WebSocketException or HttpRequestException && _config.Connection.Events == EventTransport.Auto)
                    {
                        _log.LogWarning("WebSocket unavailable ({Error}); falling back to REST polling", ex.Message);
                        useWebSocket = false;
                    }
                    if (socket is not null)
                    {
                        using (socket)
                        {
                            attempt = 0;
                            SetStatus(ConnectionStatus.Connected, null);
                            await RunWebSocketAsync(socket, ct).ConfigureAwait(false);
                        }
                    }
                }
                if (!useWebSocket)
                {
                    attempt = 0;
                    SetStatus(ConnectionStatus.ConnectedPolling, null);
                    await RunPollingAsync(ct).ConfigureAwait(false);
                    continue; // periodic WebSocket retry without back-off
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (VodiaAuthenticationException ex)
            {
                authFailed = true;
                SetStatus(ConnectionStatus.AuthenticationFailed, ex.Message);
                _log.LogError("Vodia authentication failed: {Error}", ex.Message);
            }
            catch (Exception ex) when (ex is HttpRequestException or WebSocketException or TimeoutException or VodiaApiException or JsonException or IOException)
            {
                _lastError = ex.Message;
                _log.LogWarning("Connection to Vodia PBX lost: {Error}", ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unexpected: log with stack trace, but keep the connection loop alive.
                _lastError = ex.Message;
                _log.LogError(ex, "Unexpected error in Vodia connection loop");
            }

            if (!_config.Connection.AutoReconnect)
            {
                SetStatus(authFailed ? ConnectionStatus.AuthenticationFailed : ConnectionStatus.Stopped, _lastError);
                break;
            }
            // Wrong credentials: wait the maximum back-off so the account is not locked by retries.
            var delay = authFailed ? _reconnect.Max : _reconnect.NextDelay(attempt++);
            if (!authFailed) SetStatus(ConnectionStatus.Reconnecting, _lastError);
            _log.LogInformation("Reconnecting in {Delay:0.0}s", delay.TotalSeconds);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private async Task<ClientWebSocket> ConnectWebSocketAsync(CancellationToken ct)
    {
        var server = new Uri(_config.Pbx.Server);
        var wsUri = new UriBuilder(server) { Scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;
        var path = VodiaApi.WebSocketPath(_config.Pbx.Domain, _config.Pbx.Extension);
        var target = new Uri(wsUri, path);

        var socket = new ClientWebSocket();
        socket.Options.Cookies = _client.Cookies;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(Math.Max(5, _config.Connection.HeartbeatSeconds / 2));
        if (_client.BasicAuthorization is { } basic) socket.Options.SetRequestHeader("Authorization", basic.ToString());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_config.Connection.RequestTimeoutSeconds));
        try
        {
            await socket.ConnectAsync(target, timeout.Token).ConfigureAwait(false);
            await SendAsync(socket, VodiaApi.Messages.AvoidDisconnect, ct).ConfigureAwait(false);
            await SendAsync(socket, VodiaApi.Messages.SubscribeOwnCalls, ct).ConfigureAwait(false);
            return socket;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new WebSocketException("WebSocket connect timed out");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task RunWebSocketAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Completes (faulted) as soon as either background loop fails; both stop with loopCts.
        var heartbeat = Task.WhenAny(HeartbeatAsync(loopCts.Token), FastResyncAsync(loopCts.Token)).Unwrap();
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                using var message = new MemoryStream();
                while (!ct.IsCancellationRequested)
                {
                    var receiveTask = socket.ReceiveAsync(buffer.AsMemory(), loopCts.Token).AsTask();
                    var finished = await Task.WhenAny(receiveTask, heartbeat).ConfigureAwait(false);
                    if (finished == heartbeat)
                    {
                        await heartbeat.ConfigureAwait(false); // propagates the heartbeat failure
                        throw new WebSocketException("heartbeat stopped");
                    }
                    var result = await receiveTask.ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        throw new WebSocketException($"PBX closed the WebSocket ({socket.CloseStatus} {socket.CloseStatusDescription})");
                    if (message.Length + result.Count > MaxMessageBytes)
                        throw new WebSocketException("WebSocket message too large");
                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;
                    if (result.MessageType == WebSocketMessageType.Text) HandleMessage(message.GetBuffer().AsSpan(0, (int)message.Length));
                    message.SetLength(0);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            await loopCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await heartbeat.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or VodiaAuthenticationException or HttpRequestException or TimeoutException or VodiaApiException)
            {
                // The receive loop already ended; its exception (if any) is what gets reported.
            }
        }
    }

    /// <summary>Detects silent disconnects and expired sessions; also resynchronises the call list.</summary>
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(_config.Connection.HeartbeatSeconds);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, ct).ConfigureAwait(false);
            try
            {
                await _client.VerifySessionAsync(ct).ConfigureAwait(false);
            }
            catch (VodiaAuthenticationException)
            {
                // Session expired (not necessarily wrong credentials): log in again. If that fails,
                // the authentication exception propagates. The WebSocket is re-opened with the new session.
                _log.LogInformation("Vodia session expired; logging in again");
                await _client.LoginAsync(ct).ConfigureAwait(false);
                throw new WebSocketException("session renewed; reconnecting WebSocket");
            }
            await ResyncAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task RunPollingAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(_config.Connection.PollIntervalSeconds);
        var until = DateTimeOffset.UtcNow + WebSocketRetryWhilePolling;
        while (!ct.IsCancellationRequested && (_config.Connection.Events == EventTransport.Polling || DateTimeOffset.UtcNow < until))
        {
            await Task.Delay(interval, ct).ConfigureAwait(false);
            await ResyncAsync(ct).ConfigureAwait(false);
        }
    }

    private void HandleMessage(ReadOnlySpan<byte> utf8)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
                return;
            if (action.GetString() != VodiaApi.Messages.CallStateAction)
            {
                // "user-change" / "missed-calls" announce changes without call data (verified on 70.x).
                if (action.GetString() is "user-change" or "missed-calls") RequestResync();
                else _log.LogDebug("Ignoring WebSocket message {Action}", action.GetString());
                return;
            }
            if (!root.TryGetProperty("calls", out var calls)) return;
            Interlocked.Increment(ref _pushEpoch);
            CallsSnapshot?.Invoke(_mapper.MapCalls(calls));
        }
        catch (JsonException ex)
        {
            _log.LogWarning("Malformed WebSocket message ignored: {Error}", ex.Message);
        }
    }

    private static Task SendAsync(ClientWebSocket socket, string json, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    private async Task ResyncSafeAsync(CancellationToken ct)
    {
        try
        {
            await ResyncAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or VodiaApiException or VodiaAuthenticationException or JsonException or OperationCanceledException)
        {
            _log.LogDebug("Resync after command failed: {Error} (next heartbeat retries)", ex.Message);
        }
    }

    private async Task<CommandResult> Execute(Func<Task> action, string what)
    {
        if (_status is not (ConnectionStatus.Connected or ConnectionStatus.ConnectedPolling))
            return CommandResult.Fail(CommandStatus.NotConnected, "not connected to PBX");
        try
        {
            await action().ConfigureAwait(false);
            return CommandResult.Ok();
        }
        catch (VodiaAuthenticationException ex)
        {
            return CommandResult.Fail(CommandStatus.AuthenticationFailed, ex.Message);
        }
        catch (VodiaApiException ex)
        {
            _log.LogWarning("{What} failed: {Error}", what, ex.Message);
            var status = (int?)ex.StatusCode is >= 400 and < 500 ? CommandStatus.Rejected : CommandStatus.Failed;
            return CommandResult.Fail(status, ex.Message);
        }
        catch (TimeoutException ex)
        {
            return CommandResult.Fail(CommandStatus.Timeout, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return CommandResult.Fail(CommandStatus.NotConnected, ex.Message);
        }
    }

    private static Task<CommandResult> NotSupported(string what) =>
        Task.FromResult(CommandResult.Fail(CommandStatus.NotSupported, $"{what} is not available via the documented Vodia API for desk phones"));

    private void SetStatus(ConnectionStatus status, string? error)
    {
        bool changed;
        lock (_statusGate)
        {
            changed = _status != status;
            _status = status;
            _lastError = error;
        }
        if (changed) StatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _client.Dispose();
        _resyncSignal.Dispose();
        _cts?.Dispose();
    }
}
