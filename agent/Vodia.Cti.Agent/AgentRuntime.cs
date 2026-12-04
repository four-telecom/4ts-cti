using System.Globalization;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Vodia.Cti.Agent.Ipc;
using Vodia.Cti.Core;
using Vodia.Cti.Core.Calls;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Security;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Agent;

/// <summary>
/// Composition root of the agent: configuration → one PBX connection + engine per line →
/// IPC endpoints. Used by the service host and by integration tests (with custom endpoints).
/// Terminal-server mode (config.lines): the TSP pipe sees all lines, the control pipe (tray app, CLI)
/// only the lines mapped to the connected Windows user.
/// </summary>
public sealed class AgentRuntime : IAsyncDisposable
{
    private readonly List<VctiServer> _servers = [];

    private AgentRuntime(IReadOnlyList<AgentLine> lines, CtiConfiguration config)
    {
        Lines = lines;
        Configuration = config;
    }

    public IReadOnlyList<AgentLine> Lines { get; }
    /// <summary>First line's engine (single-line mode).</summary>
    public CtiEngine Engine => Lines[0].Engine;
    public CtiConfiguration Configuration { get; }

    /// <summary>Dial hand-offs between the TSP pipe and the tray apps (TAPI calls via web phone / app).</summary>
    public DialHandlerRegistry DialHandlers { get; private init; } = new(false);

    /// <param name="listeners">Custom endpoints (tests); null = default Windows pipes / Unix socket.</param>
    /// <param name="access">Access mode for custom endpoints; default: per user in multi-line mode.</param>
    /// <param name="roles">Roles of the custom endpoints (same order); default: none.</param>
    /// <param name="dialHandlers">Registry to use (tests); default: one per runtime.</param>
    public static async Task<AgentRuntime> StartAsync(
        CtiConfiguration config,
        ICredentialStore credentials,
        ILoggerFactory loggers,
        IEnumerable<IIpcListener>? listeners,
        CancellationToken ct,
        LineAccess? access = null,
        IReadOnlyList<ServerRole>? roles = null,
        DialHandlerRegistry? dialHandlers = null)
    {
        var errors = ConfigurationValidator.Validate(config);
        if (errors.Count > 0) throw new InvalidDataException("invalid configuration: " + string.Join("; ", errors));

        var lines = new List<AgentLine>();
        var effective = config.EffectiveLines;
        for (var i = 0; i < effective.Count; i++)
        {
            var lineConfig = config.ForLine(effective[i]);
            var key = lineConfig.CredentialKey;
            var provider = new VodiaPbxProvider(lineConfig, () => credentials.TryGet(key), loggers.CreateLogger<VodiaPbxProvider>());
            var engine = new CtiEngine(provider, new CallManager(), lineConfig.Pbx.Extension, lineConfig.Pbx.Domain, logger: loggers.CreateLogger<CtiEngine>());
            lines.Add(new AgentLine(i.ToString(CultureInfo.InvariantCulture), engine, lineConfig.Pbx.Extension, lineConfig.EffectiveLineName,
                effective[i].UserSids.ToHashSet(StringComparer.OrdinalIgnoreCase)));
        }

        var runtime = new AgentRuntime(lines, config) { DialHandlers = dialHandlers ?? new DialHandlerRegistry(confirmRequests: config.IsMultiLine) };
        var log = loggers.CreateLogger("Vodia.Cti.Agent.Ipc");
        var endpoints = listeners is null
            ? DefaultListeners(config)
            : listeners.Select((l, i) => (l, access ?? (config.IsMultiLine ? LineAccess.PerUser : LineAccess.All), roles is not null && i < roles.Count ? roles[i] : ServerRole.None)).ToList();
        foreach (var (listener, mode, role) in endpoints)
        {
            var server = new VctiServer(listener, lines, mode, log, runtime.DialHandlers, role);
            runtime._servers.Add(server);
            server.Start();
        }
        foreach (var line in lines) await line.Engine.StartAsync(ct).ConfigureAwait(false);
        return runtime;
    }

    /// <summary>
    /// Endpoints without lines while there is no usable configuration (Windows): the agent keeps both pipe names,
    /// so no other local user can create them first. Clients see zero lines; only SYSTEM, Administrators and
    /// (TSP pipe) the Telephony service may connect.
    /// </summary>
    public static AgentRuntime StartStandby(ILoggerFactory loggers)
    {
        var runtime = new AgentRuntime([], new CtiConfiguration());
        if (!OperatingSystem.IsWindows()) return runtime;
        var log = loggers.CreateLogger("Vodia.Cti.Agent.Ipc");
        var system = WindowsPipeListener.Sid(WellKnownSidType.LocalSystemSid);
        var admins = WindowsPipeListener.Sid(WellKnownSidType.BuiltinAdministratorsSid);
        var networkService = WindowsPipeListener.Sid(WellKnownSidType.NetworkServiceSid);
        foreach (var listener in new IIpcListener[]
                 {
                     new WindowsPipeListener(VctiProtocol.WindowsTspPipe, [system, admins, networkService]),
                     new WindowsPipeListener(VctiProtocol.WindowsControlPipe, [system, admins]),
                 })
        {
            var server = new VctiServer(listener, [], LineAccess.All, log);
            runtime._servers.Add(server);
            server.Start();
        }
        return runtime;
    }

    public static IReadOnlyList<(IIpcListener Listener, LineAccess Access, ServerRole Role)> DefaultListeners(CtiConfiguration config) =>
        OperatingSystem.IsWindows() ? WindowsListeners(config) : [(new UnixSocketListener(VctiClient.DefaultUnixSocketPath()), LineAccess.All, ServerRole.None)];

    /// <summary>
    /// TSP pipe: TAPI dials may be handed to the tray app of the line. Control pipe: tray apps register for their
    /// own (visible) lines. Never the other way round: TapiSrv cannot register, and dials from the tray app or CLI
    /// are never redirected.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IReadOnlyList<(IIpcListener, LineAccess, ServerRole)> WindowsListeners(CtiConfiguration config)
    {
        var system = WindowsPipeListener.Sid(WellKnownSidType.LocalSystemSid);
        var admins = WindowsPipeListener.Sid(WellKnownSidType.BuiltinAdministratorsSid);
        // The Telephony service (TapiSrv) runs as NT AUTHORITY\NetworkService and loads the TSP.
        var networkService = WindowsPipeListener.Sid(WellKnownSidType.NetworkServiceSid);
        var users = config.EffectiveLines.SelectMany(l => l.UserSids).Concat(config.Ipc.AllowedUserSids)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(s => new SecurityIdentifier(s));
        var controlUsers = users.Append(system).Append(admins).ToList();
        return
        [
            (new WindowsPipeListener(VctiProtocol.WindowsTspPipe, [system, admins, networkService]), LineAccess.All, ServerRole.RoutesDialsToHandlers),
            (new WindowsPipeListener(VctiProtocol.WindowsControlPipe, controlUsers), config.IsMultiLine ? LineAccess.PerUser : LineAccess.All, ServerRole.AcceptsDialHandlers),
        ];
    }

    /// <summary>PBX connections first, pipes last: keeps the window in which the pipe names are free as short as possible.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var l in Lines) await l.Engine.DisposeAsync().ConfigureAwait(false);
        foreach (var s in _servers) await s.DisposeAsync().ConfigureAwait(false);
    }
}
