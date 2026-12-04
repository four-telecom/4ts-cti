using System.Globalization;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Tray;

internal sealed record TrayCall(string CallId, string Direction, string State, string Number, string? Name, string Reason);

/// <summary>
/// Keeps a VCTI/1 connection to the local agent (control pipe), reconnects automatically and raises
/// all events on the UI thread. Status values: the agent's line status, or NOTCONFIGURED/AGENTDOWN.
/// </summary>
internal sealed class AgentConnection : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _cts = new();
    private VctiClient? _client;

    public AgentConnection(SynchronizationContext ui) => _ui = ui;

    public string Status { get; private set; } = "AGENTDOWN";
    public string? LastError { get; private set; }
    /// <summary>The line of the logged-on Windows user (terminal server: assigned by the administrator).</summary>
    public string? LineId { get; private set; }
    public string? Extension { get; private set; }
    /// <summary>Software version of the PBX as reported by the agent (diagnostics).</summary>
    public string? PbxVersion { get; private set; }
    public Dictionary<string, TrayCall> ActiveCalls { get; } = new();

    public event Action<string>? StatusChanged;
    public event Action<TrayCall>? CallChanged;
    /// <summary>A TAPI program dials on this user's line (token, number, confirm first); answer with <see cref="AckDialAsync"/>.</summary>
    public event Action<string, string, bool>? DialRequested;

    private string _dialVia = "desk";

    /// <summary>
    /// Where TAPI programs (Outlook, CRM) of this line place their calls: "desk" (click-to-dial, the agent's default),
    /// "browser" or "app" (the agent hands the number to this tray app). Sent again after every reconnect.
    /// </summary>
    public void SetDialVia(string device)
    {
        Volatile.Write(ref _dialVia, device);
        var c = _client;
        var line = LineId;
        if (c is not null && line is not null) _ = SendDialViaAsync(c, line, device);
    }

    private async Task SendDialViaAsync(VctiClient c, string lineId, string device)
    {
        try
        {
            await c.RequestAsync(VctiProtocol.Commands.DialVia, [lineId, device], Timeout);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // Connection lost: sent again after the reconnect.
        }
    }

    /// <summary>Answer to a TAPI dial request: "OK", "FAILED" (the TAPI call ends) or "DESK" (desk phone after all).</summary>
    public async Task AckDialAsync(string token, string status, string message)
    {
        var c = _client;
        if (c is null) return; // the agent fails the request on its own
        try
        {
            await c.RequestAsync(VctiProtocol.Commands.DialAck, [token, status, message], Timeout);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The agent ends the request itself after its timeout.
        }
    }

    public void Start() => _ = Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (!File.Exists(ConfigurationStore.DefaultPath()))
            {
                Post(() => SetStatus("NOTCONFIGURED"));
                await Delay(3);
                continue;
            }
            VctiClient? client = null;
            try
            {
                client = await VctiClient.ConnectAsync(null, "tray", TimeSpan.FromSeconds(3), _cts.Token);
                client.EventReceived += e => Post(() => OnEvent(e));
                _client = client;
                var lines = await client.RequestAsync(VctiProtocol.Commands.Lines, [], Timeout, _cts.Token);
                var count = lines.IsSuccess && lines.Values.Length > 0 && int.TryParse(lines.Values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
                var lineId = count > 0 && lines.Values.Length >= 3 ? lines.Values[1] : null;
                var ext = count > 0 && lines.Values.Length >= 3 ? lines.Values[2] : null;
                Post(() => { LineId = lineId; Extension = ext; });
                await client.RequestAsync(VctiProtocol.Commands.Sync, [], Timeout, _cts.Token);
                if (lineId is null) Post(() => SetStatus("NOLINE"));
                else
                {
                    await client.RequestAsync(VctiProtocol.Commands.DialVia, [lineId, Volatile.Read(ref _dialVia)], Timeout, _cts.Token);
                    await RefreshErrorAsync(client);
                }
                // Wait until the connection drops (a failing STATUS request reveals it).
                while (!_cts.IsCancellationRequested)
                {
                    await Delay(5);
                    if (lineId is null) { await client.RequestAsync(VctiProtocol.Commands.Lines, [], Timeout, _cts.Token); continue; }
                    var status = await client.RequestAsync(VctiProtocol.Commands.Status, [lineId], Timeout, _cts.Token);
                    var err = status.Values.Length > 3 ? status.Values[3] : "";
                    var version = status.Values.Length > 6 && status.Values[6].Length > 0 ? status.Values[6] : null;
                    Post(() => { LastError = err.Length == 0 ? null : err; PbxVersion = version; });
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
            {
                // Agent stopped, still waiting for its configuration, or pipe not accessible.
            }
            finally
            {
                _client = null;
                if (client is not null) await client.DisposeAsync();
            }
            Post(() =>
            {
                ActiveCalls.Clear();
                LineId = null;
                SetStatus("AGENTDOWN");
            });
            await Delay(3);
        }
    }

    private async Task RefreshErrorAsync(VctiClient client)
    {
        var status = await client.RequestAsync(VctiProtocol.Commands.Status, LineId is null ? [] : [LineId], Timeout, _cts.Token);
        if (status.IsSuccess && status.Values.Length > 0)
        {
            var s = status.Values[0];
            var err = status.Values.Length > 3 ? status.Values[3] : "";
            var version = status.Values.Length > 6 && status.Values[6].Length > 0 ? status.Values[6] : null;
            Post(() => { LastError = err.Length == 0 ? null : err; PbxVersion = version; SetStatus(s); });
        }
    }

    private void OnEvent(string[] e)
    {
        if (e.Length >= 3 && e[0] == "LINE") { if (e[1] == LineId) SetStatus(e[2]); }
        else if (e.Length >= 9 && e[0] == "CALL")
        {
            var call = new TrayCall(e[2], e[3], e[4], e[6], e[7].Length == 0 ? null : e[7], e[5]);
            if (call.State == "DISCONNECTED") ActiveCalls.Remove(call.CallId);
            else ActiveCalls[call.CallId] = call;
            CallChanged?.Invoke(call);
        }
        // EVT DIALREQ <lineId> <token> <number> <callId> <confirm>: only for the own line.
        else if (e.Length >= 6 && e[0] == VctiProtocol.Events.DialRequest && e[1] == LineId) DialRequested?.Invoke(e[2], e[3], e[5] == "1");
    }

    private void SetStatus(string status)
    {
        if (Status == status) return;
        Status = status;
        StatusChanged?.Invoke(status);
    }

    public async Task<(bool Ok, string Message)> DialAsync(string number)
    {
        var c = _client;
        if (c is null || LineId is null) return (false, UiText.StatusText(Status));
        var r = await c.RequestAsync(VctiProtocol.Commands.Dial, [LineId, number, Guid.NewGuid().ToString("N")], Timeout);
        return (r.IsSuccess, r.IsSuccess ? "" : string.Join(" ", r.Values));
    }

    /// <summary>Reads (value null) or sets "Gespräche führen" of the Vodia apps: "default" | "app" | "desk".</summary>
    public async Task<(bool Ok, string Current, string Message)> AppPrefAsync(string? value)
    {
        var c = _client;
        if (c is null || LineId is null) return (false, "", UiText.StatusText(Status));
        var r = await c.RequestAsync(VctiProtocol.Commands.AppPref, value is null ? [LineId] : [LineId, value], Timeout);
        return r.IsSuccess ? (true, r.Values.FirstOrDefault() ?? "", "") : (false, "", string.Join(" ", r.Values));
    }

    public async Task<bool> HangupAsync(string callId) => (await CallCommandAsync(VctiProtocol.Commands.Hangup, callId)).Ok;

    /// <summary>Asks the PBX to pick up a ringing incoming call on the device that rings (Vodia "remote-answer").</summary>
    public Task<(bool Ok, string Message)> AnswerAsync(string callId) => CallCommandAsync(VctiProtocol.Commands.Answer, callId);

    /// <summary>Hang-up; for a ringing incoming call the agent declines it.</summary>
    public Task<(bool Ok, string Message)> DeclineAsync(string callId) => CallCommandAsync(VctiProtocol.Commands.Hangup, callId);

    private async Task<(bool Ok, string Message)> CallCommandAsync(string command, string callId)
    {
        var c = _client;
        if (c is null) return (false, UiText.StatusText(Status));
        try
        {
            var r = await c.RequestAsync(command, [callId], Timeout);
            var detail = string.Join(" ", r.Values);
            return r.Status switch
            {
                CommandStatus.Ok => (true, ""),
                CommandStatus.NotFound => (false, UiText.T("Der Anruf ist nicht mehr vorhanden.", "The call no longer exists.")),
                CommandStatus.NotSupported => (false, UiText.T("Die Telefonanlage unterstützt das nicht.", "The PBX does not support this.")),
                CommandStatus.NotConnected => (false, UiText.StatusText(Status)),
                CommandStatus.Rejected => (false, UiText.T("Die Telefonanlage hat den Befehl abgelehnt: ", "The PBX refused the command: ") + detail),
                _ => (false, detail.Length > 0 ? detail : r.Status.ToString()),
            };
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            return (false, UiText.StatusText("AGENTDOWN"));
        }
    }

    private void Post(Action a) => _ui.Post(_ => a(), null);

    private Task Delay(int seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), _cts.Token).ContinueWith(_ => { }, TaskScheduler.Default);

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }

    public static string FormatDuration(TimeSpan? d) =>
        d is null ? "" : d.Value.TotalHours >= 1 ? d.Value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : d.Value.ToString(@"m\:ss", CultureInfo.InvariantCulture);
}
