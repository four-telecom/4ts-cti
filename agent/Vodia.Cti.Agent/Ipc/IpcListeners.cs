using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Vodia.Cti.Agent.Ipc;

public interface IIpcListener : IAsyncDisposable
{
    string Description { get; }
    Task<Stream> AcceptAsync(CancellationToken ct);

    /// <summary>Windows user (SID) of the connected client, or null if it cannot be determined.</summary>
    string? GetClientSid(Stream stream) => null;
}

/// <summary>
/// Windows named pipe with an explicit DACL. The first instance is created with
/// FILE_FLAG_FIRST_PIPE_INSTANCE so that another process cannot squat the name before the agent;
/// a listening instance is kept open at all times, and only the agent's account may create further
/// instances. Network logons are denied explicitly by the DACL (NETWORK SID). Clients such as the
/// TSP additionally verify the identity of the server process (see docs/tapi-implementation.md).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPipeListener : IIpcListener
{
    private readonly string _name;
    private readonly PipeSecurity _security;
    private bool _first = true;

    public WindowsPipeListener(string name, IEnumerable<SecurityIdentifier> allowed)
    {
        _name = name;
        _security = new PipeSecurity();
        _security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // The agent's own account needs full control to create further instances.
        var self = WindowsIdentity.GetCurrent().User!;
        _security.AddAccessRule(new PipeAccessRule(self, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in allowed.Distinct())
            _security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        _security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
    }

    public string Description => $@"\\.\pipe\{_name}";

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        var options = PipeOptions.Asynchronous | (_first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        var server = NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 4096, 4096, _security);
        try
        {
            // A later instance (no FirstPipeInstance) would silently join a pipe that someone else created in a
            // gap without agent instances. Only use instances of a pipe object the agent itself owns.
            var owner = server.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || owner != OwnSid)
                throw new UnauthorizedAccessException($"pipe {_name} is owned by {owner?.Value ?? "unknown"}, not by the agent");
            _first = false;
            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Identifies (not impersonates) the pipe client: clients connect with SecurityIdentification,
    /// which lets the agent read the user SID from the client token and nothing more.
    /// </summary>
    public string? GetClientSid(Stream stream)
    {
        if (stream is not NamedPipeServerStream pipe) return null;
        string? sid = null;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                sid = identity.User?.Value;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            sid = null; // anonymous/unidentifiable client gets no line
        }
        return sid;
    }

    public static SecurityIdentifier Sid(WellKnownSidType t) => new(t, null);

    /// <summary>Owner a pipe created by this process gets: the token's default owner (LocalService for the service).</summary>
    private static SecurityIdentifier OwnSid { get; } = WindowsIdentity.GetCurrent().Owner ?? WindowsIdentity.GetCurrent().User!;
}

/// <summary>Unix domain socket in a 0700 directory (Linux/macOS user agent).</summary>
public sealed class UnixSocketListener : IIpcListener
{
    private readonly string _path;
    private readonly Socket _socket;

    [UnsupportedOSPlatform("windows")]
    public UnixSocketListener(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (File.Exists(path)) File.Delete(path); // stale socket from a crashed agent; directory is private
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _socket.Listen(16);
    }

    public string Description => _path;

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        var client = await _socket.AcceptAsync(ct).ConfigureAwait(false);
        return new NetworkStream(client, ownsSocket: true);
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
            // best effort
        }
        return ValueTask.CompletedTask;
    }
}
