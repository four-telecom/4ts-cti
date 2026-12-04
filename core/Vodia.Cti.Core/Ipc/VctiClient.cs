using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Vodia.Cti.Core.Models;

namespace Vodia.Cti.Core.Ipc;

public sealed record VctiResponse(CommandStatus Status, string[] Values)
{
    public bool IsSuccess => Status == CommandStatus.Ok;
}

/// <summary>Client for the agent's control endpoint (CLI, config tool, tel: handler, tests).</summary>
public sealed class VctiClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly BoundedLineReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<VctiResponse>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private long _nextId;

    private VctiClient(Stream stream)
    {
        _stream = stream;
        // Replies (e.g. CALLS with many calls) may exceed one request line; still bounded.
        _reader = new BoundedLineReader(stream, 8 * VctiProtocol.MaxLineBytes);
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public event Action<string[]>? EventReceived;

    public static string DefaultUnixSocketPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime))
            runtime = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".vodia-cti");
        return Path.Combine(runtime, "vodia-cti", "control.sock");
    }

    /// <param name="endpoint">Windows: pipe name. Unix: socket path. Null: default control endpoint.</param>
    public static async Task<VctiClient> ConnectAsync(string? endpoint, string clientName, TimeSpan timeout, CancellationToken ct = default)
    {
        Stream stream;
        if (OperatingSystem.IsWindows())
        {
            // Identification (not impersonation): the agent may read who we are to select our lines.
            var pipe = new NamedPipeClientStream(".", endpoint ?? VctiProtocol.WindowsControlPipe, PipeDirection.InOut, PipeOptions.Asynchronous,
                System.Security.Principal.TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync((int)timeout.TotalMilliseconds, ct).ConfigureAwait(false);
            if (endpoint is null) VerifyAgentPipe(pipe);
            stream = pipe;
        }
        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(timeout);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint ?? DefaultUnixSocketPath()), t.Token).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
        }

        var client = new VctiClient(stream);
        var hello = await client.RequestAsync(VctiProtocol.Commands.Hello, [VctiProtocol.Version.ToString(CultureInfo.InvariantCulture), clientName], timeout, ct).ConfigureAwait(false);
        if (!hello.IsSuccess)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"agent rejected HELLO: {hello.Status}");
        }
        return client;
    }

    /// <summary>
    /// Anti-spoofing: the default control pipe must belong to the agent service (LocalService) or SYSTEM.
    /// While the agent is not running, any local user could create a pipe with that name; without this check
    /// the tray, tel: handler and CLI would send dialed numbers to it and trust its call events.
    /// Administrators are accepted only on test systems (HKLM AllowAdminOwnedAgent=1, same switch as the TSP).
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void VerifyAgentPipe(NamedPipeClientStream pipe)
    {
        System.Security.Principal.SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier)) as System.Security.Principal.SecurityIdentifier;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            pipe.Dispose();
            throw new UnauthorizedAccessException("cannot verify the owner of the agent pipe", ex);
        }
        var ok = owner is not null && (owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalServiceSid)
                                       || owner.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid)
                                       || (owner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid) && AdminOwnedAgentAllowed()));
        if (!ok)
        {
            pipe.Dispose();
            throw new UnauthorizedAccessException($"the pipe {VctiProtocol.WindowsControlPipe} does not belong to the 4TS CTI agent (owner {owner?.Value ?? "unknown"})");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool AdminOwnedAgentAllowed()
    {
        try
        {
            using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64)
                .OpenSubKey(@"SOFTWARE\Vodia\UniversalCti");
            return key?.GetValue("AllowAdminOwnedAgent") is int v && v == 1;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public async Task<VctiResponse> RequestAsync(string command, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<VctiResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var fields = new List<string?> { "REQ", id.ToString(CultureInfo.InvariantCulture), command };
            fields.AddRange(args);
            var line = VctiProtocol.Encode(fields) + "\n";
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(Encoding.UTF8.GetBytes(line), ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
            return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null) break;
                var f = VctiProtocol.Decode(line);
                if (f.Length >= 3 && f[0] == "RES" && long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    if (_pending.TryGetValue(id, out var tcs))
                        tcs.TrySetResult(new VctiResponse(VctiProtocol.ParseStatus(f[2]), f[3..]));
                }
                else if (f.Length >= 2 && f[0] == "EVT")
                {
                    EventReceived?.Invoke(f[1..]);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
        {
            // Connection closed. Pending requests fail below.
        }
        foreach (var p in _pending.Values) p.TrySetException(new IOException("connection to agent closed"));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _readLoop.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // already closed
        }
        _writeLock.Dispose();
        _cts.Dispose();
    }
}
