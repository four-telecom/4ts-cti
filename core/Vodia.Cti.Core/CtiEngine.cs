using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Core.Calls;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Providers;
using Vodia.Cti.Core.Telephony;

namespace Vodia.Cti.Core;

/// <summary>
/// The platform-independent local API (dial/answer/hangup/hold/resume/transfer/getCallState/
/// getExtensionStatus). All platform adapters (TAPI IPC, CLI, tel: handler, D-Bus, macOS) call
/// this class; none of them talk to the PBX directly.
/// </summary>
public sealed class CtiEngine : IAsyncDisposable
{
    private readonly IPbxProvider _provider;
    private readonly CallManager _calls;
    private readonly string _extension;
    private readonly string _domain;
    private readonly Timer _housekeeping;
    private readonly ILogger _log;

    public CtiEngine(IPbxProvider provider, CallManager calls, string extension, string domain, TimeSpan? housekeepingInterval = null, ILogger<CtiEngine>? logger = null)
    {
        _log = (ILogger?)logger ?? NullLogger.Instance;
        _provider = provider;
        _calls = calls;
        _extension = extension;
        _domain = domain;
        _provider.CallsSnapshot += OnSnapshot;
        _provider.StatusChanged += s => StatusChanged?.Invoke(s);
        _calls.CallChanged += c => CallChanged?.Invoke(c);
        var interval = housekeepingInterval ?? TimeSpan.FromSeconds(1);
        _housekeeping = new Timer(_ => _calls.Tick(), null, interval, interval);
    }

    public event Action<CallSnapshot>? CallChanged;
    public event Action<ConnectionStatus>? StatusChanged;

    public PbxCapabilities Capabilities => _provider.Capabilities;

    public Task StartAsync(CancellationToken ct) => _provider.StartAsync(ct);

    /// <param name="handOff">
    /// Optional: places the call somewhere else than click-to-dial (the user's web phone or softphone app, via the
    /// tray app). Gets the local call id and the normalized number; returns null to fall back to click-to-dial.
    /// The call is recorded first, so it is correlated with the PBX call that the other device then places.
    /// </param>
    public async Task<CommandResult> DialAsync(string number, string? idempotencyKey, CancellationToken ct,
        Func<string, string, CancellationToken, Task<CommandResult?>>? handOff = null)
    {
        if (!_provider.Capabilities.HasFlag(PbxCapabilities.Dial))
            return CommandResult.Fail(CommandStatus.NotSupported, "dial not supported by PBX adapter");
        if (_provider.Status is not (ConnectionStatus.Connected or ConnectionStatus.ConnectedPolling))
            return CommandResult.Fail(CommandStatus.NotConnected, "not connected to PBX");

        var request = _calls.RequestDial(number, idempotencyKey);
        if (request.Status != CommandStatus.Ok || request.Call is null)
            return CommandResult.Fail(request.Status, request.Error ?? "dial rejected");
        if (!request.IsNew) return CommandResult.Ok(request.Call.CallId); // duplicate request → same call

        var result = handOff is null ? null : await handOff(request.Call.CallId, request.Call.RemoteNumber!, ct).ConfigureAwait(false);
        result ??= await _provider.DialAsync(request.Call.RemoteNumber!, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            _calls.DialFailed(request.Call.CallId, result.Status == CommandStatus.Rejected ? DisconnectReason.Rejected : DisconnectReason.Failed);
            return result with { CallId = request.Call.CallId };
        }
        return CommandResult.Ok(request.Call.CallId);
    }

    /// <summary>A handed-off dial request was declined by the other device: place it via click-to-dial after all.</summary>
    public async Task<CommandResult> ContinueOnDeskPhoneAsync(string callId, CancellationToken ct)
    {
        var call = _calls.Get(callId);
        if (call is null || call.State == CallState.Disconnected || call.PbxCallId is not null || call.RemoteNumber is null)
            return CommandResult.Fail(CommandStatus.NotFound, "call is no longer waiting to be placed");
        var result = await _provider.DialAsync(call.RemoteNumber, ct).ConfigureAwait(false);
        if (!result.IsSuccess) _calls.DialFailed(callId, result.Status == CommandStatus.Rejected ? DisconnectReason.Rejected : DisconnectReason.Failed);
        return result with { CallId = callId };
    }

    /// <summary>A handed-off dial request failed: end the call unless the PBX has already reported it.</summary>
    public void FailDial(string callId, DisconnectReason reason) => _calls.DialFailed(callId, reason);

    public async Task<CommandResult> HangupAsync(string callId, CancellationToken ct)
    {
        // A ringing incoming call is declined, as the PBX's own portal does (hang-up is for established calls).
        // Neither marked as ended nor as cancelled: the PBX may keep the call listed for a moment or route it on
        // (voicemail, other group members) – a "hang-up" then would cut that off. The snapshot ends it; if it was
        // answered on the device in the meantime and the PBX ignored "reject", it simply goes on.
        if (_provider is ICallRejection rejection && _calls.RingingPbxCallIdOf(callId) is { } ringingId)
        {
            var rejected = await rejection.RejectAsync(ringingId, ct).ConfigureAwait(false);
            if (rejected.IsSuccess || rejected.Status is not (CommandStatus.Rejected or CommandStatus.NotSupported))
                return rejected with { CallId = callId };
            // PBX version without "reject" (undocumented): plain hang-up as before.
        }
        var (status, pbxId) = _calls.RequestHangup(callId);
        if (status != CommandStatus.Ok) return CommandResult.Fail(status, "unknown call");
        if (pbxId is null) return CommandResult.Ok(callId); // still in setup → hung up when it appears
        var result = await _provider.HangupAsync(pbxId, ct).ConfigureAwait(false);
        if (result.IsSuccess) _calls.HangupConfirmed(callId);
        return result with { CallId = callId };
    }

    /// <summary>Only a ringing incoming call can be answered (TAPI lineAnswer, tray "Abheben").</summary>
    public Task<CommandResult> AnswerAsync(string callId, CancellationToken ct)
    {
        if (_provider.Capabilities.HasFlag(PbxCapabilities.Answer) && _calls.Get(callId) is { } call
            && call is not { Direction: CallDirection.Incoming, State: CallState.Offering })
            return Task.FromResult(CommandResult.Fail(CommandStatus.InvalidArgument, "call is not ringing") with { CallId = callId });
        return WithPbxId(callId, PbxCapabilities.Answer, id => _provider.AnswerAsync(id, ct));
    }

    public Task<CommandResult> HoldAsync(string callId, CancellationToken ct) =>
        WithPbxId(callId, PbxCapabilities.Hold, id => _provider.HoldAsync(id, ct));

    public Task<CommandResult> ResumeAsync(string callId, CancellationToken ct) =>
        WithPbxId(callId, PbxCapabilities.Resume, id => _provider.ResumeAsync(id, ct));

    public Task<CommandResult> TransferAsync(string callId, string destination, CancellationToken ct)
    {
        if (!PhoneNumber.TryNormalize(destination, out var normalized, out var error))
            return Task.FromResult(CommandResult.Fail(CommandStatus.InvalidArgument, error));
        return WithPbxId(callId, PbxCapabilities.BlindTransfer, id => _provider.BlindTransferAsync(id, normalized, ct));
    }

    public CallSnapshot? GetCallState(string callId) => _calls.Get(callId);

    public IReadOnlyList<CallSnapshot> GetCalls() => _calls.GetAll();

    public ExtensionStatus GetExtensionStatus() =>
        new(_extension, _domain, _provider.Status, _provider.Capabilities, _calls.GetAll().Count, _provider.LastError);

    public Task ResyncAsync(CancellationToken ct) => _provider.ResyncAsync(ct);

    /// <summary>Call-handling preference of the PBX user app, if the provider supports it.</summary>
    public ICallHandlingPreference? CallHandling => _provider as ICallHandlingPreference;

    /// <summary>Software version of the PBX if the provider reports it (diagnostics, shown in the tray app).</summary>
    public string? PbxVersion => (_provider as IPbxVersionInfo)?.PbxVersion;

    private async Task<CommandResult> WithPbxId(string callId, PbxCapabilities required, Func<string, Task<CommandResult>> action)
    {
        if (!_provider.Capabilities.HasFlag(required))
            return CommandResult.Fail(CommandStatus.NotSupported, $"{required} is not supported by the PBX adapter");
        var pbxId = _calls.PbxCallIdOf(callId);
        if (pbxId is null) return CommandResult.Fail(CommandStatus.NotFound, "unknown call or call not yet established");
        var result = await action(pbxId).ConfigureAwait(false);
        return result with { CallId = callId };
    }

    private void OnSnapshot(IReadOnlyCollection<PbxCallInfo> calls)
    {
        var cancelled = _calls.ApplySnapshot(calls);
        foreach (var pbxId in cancelled)
            _ = HangupCancelledAsync(pbxId);
    }

    private async Task HangupCancelledAsync(string pbxId)
    {
        try
        {
            var r = await _provider.HangupAsync(pbxId, CancellationToken.None).ConfigureAwait(false);
            if (!r.IsSuccess)
                _log.LogWarning("Hang-up of a call cancelled during setup failed: {Status} {Message} (retried on next snapshot)", r.Status, r.Message);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Hang-up of a call cancelled during setup failed (retried on next snapshot)");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _housekeeping.DisposeAsync().ConfigureAwait(false);
        await _provider.DisposeAsync().ConfigureAwait(false);
    }
}
