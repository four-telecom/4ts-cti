using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vodia.Cti.Agent;
using Vodia.Cti.Agent.Logging;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Security;

// 4TS CTI agent.
//   Windows: service "VodiaCtiAgent" (LocalService), or run with --console for debugging.
//   Linux:   systemd user unit, macOS: launchd agent (see platforms/).
// Arguments: [--config <path>] [--console]. No credentials are ever accepted on the command line.
//
// The agent starts even without a configuration (fresh installation) and waits for it. When the
// configuration file changes (e.g. after "vodia-cti setup"), the agent reconnects with the new settings.

var configPath = ConfigurationStore.DefaultPath();
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--config" && i + 1 < args.Length) configPath = args[++i];
    else if (args[i] is "--console") { /* handled by the host: no service control manager */ }
    else if (args[i].Contains("password", StringComparison.OrdinalIgnoreCase))
    {
        Console.Error.WriteLine("Credentials must not be passed on the command line. Use 'vodia-cti credentials set'.");
        return 2;
    }
}
configPath = Path.GetFullPath(configPath);

// Logging settings are taken from the configuration if it already exists, otherwise defaults.
LoggingSection logging;
try
{
    logging = File.Exists(configPath) ? ConfigurationStore.Load(configPath).Logging : new LoggingSection();
}
catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
{
    logging = new LoggingSection();
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
builder.Services.AddWindowsService(o => o.ServiceName = "VodiaCtiAgent");
builder.Services.AddSystemd();
var level = Enum.TryParse<LogLevel>(logging.Level, true, out var l) ? l : LogLevel.Information;
builder.Logging.SetMinimumLevel(level);
var logDir = logging.Directory ?? Path.Combine(Path.GetDirectoryName(configPath)!, "logs");
builder.Logging.AddProvider(new RedactingFileLoggerProvider(logDir, logging.RetentionDays, level));
builder.Services.AddSingleton(new AgentOptions(configPath));
builder.Services.AddSingleton(_ => CredentialStoreFactory.CreateDefault());
builder.Services.AddHostedService<AgentService>();

await builder.Build().RunAsync();
return 0;

internal sealed record AgentOptions(string ConfigPath);

internal sealed class AgentService(AgentOptions options, ICredentialStore credentials, ILoggerFactory loggers, ILogger<AgentService> log) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);
    private AgentRuntime? _runtime;
    private bool _standby;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Sentinel (not null): a missing file has stamp null, so the first pass must always run,
        // otherwise "waiting for configuration" is never reported on a fresh installation.
        DateTime? loadedStamp = DateTime.MinValue;
        string? lastProblem = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var stamp = File.Exists(options.ConfigPath) ? File.GetLastWriteTimeUtc(options.ConfigPath) : (DateTime?)null;
                if (stamp != loadedStamp)
                {
                    var problem = await ApplyAsync(stoppingToken);
                    if (problem != lastProblem && problem is not null) log.LogWarning("{Problem}", problem);
                    lastProblem = problem;
                    loadedStamp = stamp;
                }
                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
    }

    /// <summary>
    /// Loads and validates the configuration BEFORE touching the running runtime: an invalid new file keeps the
    /// previous connection running. Without any usable configuration the agent still holds its pipe names
    /// (standby endpoints without lines), so no other local user can take them over in the meantime.
    /// </summary>
    /// <returns>null on success, otherwise a description of why the agent is waiting.</returns>
    private async Task<string?> ApplyAsync(CancellationToken ct)
    {
        var (config, problem) = LoadValid();
        if (config is null)
        {
            if (_runtime is not null && !_standby) return problem + " – keeping the previous configuration";
            await EnsureStandbyAsync(ct);
            return problem;
        }
        if (_runtime is not null)
        {
            log.LogInformation(_standby ? "Configuration found; starting the PBX connection" : "Configuration changed; restarting the PBX connection");
            await _runtime.DisposeAsync();
            _runtime = null;
        }
        try
        {
            _runtime = await AgentRuntime.StartAsync(config, credentials, loggers, null, ct);
            _standby = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Agent could not start its endpoints");
            await EnsureStandbyAsync(ct);
            return $"Agent could not start: {ex.Message}";
        }
        log.LogInformation("4TS CTI agent started for extension {Extension}@{Domain} ({Mode})", config.Pbx.Extension, config.Pbx.Domain, config.Connection.Mode);
        return null;
    }

    private (CtiConfiguration? Config, string? Problem) LoadValid()
    {
        if (!File.Exists(options.ConfigPath))
            return (null, $"Waiting for configuration {options.ConfigPath} (run 'vodia-cti setup')");
        CtiConfiguration config;
        try
        {
            config = ConfigurationStore.Load(options.ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return (null, $"Configuration {options.ConfigPath} cannot be loaded: {ex.Message}");
        }
        IReadOnlyList<string> errors;
        try
        {
            errors = ConfigurationValidator.Validate(config);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors = [ex.Message];
        }
        return errors.Count > 0 ? (null, "Configuration is invalid: " + string.Join("; ", errors)) : (config, null);
    }

    private async Task EnsureStandbyAsync(CancellationToken ct)
    {
        if (_runtime is not null) return;
        try
        {
            _runtime = AgentRuntime.StartStandby(loggers);
            _standby = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Agent could not hold its IPC endpoints");
        }
        await Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_runtime is not null) await _runtime.DisposeAsync();
    }
}