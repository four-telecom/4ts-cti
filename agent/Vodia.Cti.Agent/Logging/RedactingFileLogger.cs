using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Vodia.Cti.Core.Security;

namespace Vodia.Cti.Agent.Logging;

/// <summary>
/// Daily log files (agent-YYYYMMDD.log) with secret redaction and configurable retention.
/// A dedicated writer thread keeps logging off the telephony code paths.
/// </summary>
public sealed class RedactingFileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly int _retentionDays;
    private readonly LogLevel _minLevel;
    private readonly BlockingCollection<string> _queue = new(10_000);
    private readonly Thread _writer;

    /// <summary>
    /// Logging must never take the shared agent down: every file-system error (missing rights, a log file someone
    /// else created, read-only leftovers, an unusable directory) is reported on stderr and logging continues or
    /// stops quietly. Retention is clamped to 0..365 days because the logging section is read before validation.
    /// </summary>
    public RedactingFileLoggerProvider(string directory, int retentionDays, LogLevel minLevel)
    {
        _directory = directory;
        _retentionDays = Math.Clamp(retentionDays, 0, 365);
        _minLevel = minLevel;
        try
        {
            Directory.CreateDirectory(directory);
            ApplyRetention();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"log directory '{directory}' not usable: {ex.Message}");
        }
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "vodia-cti-log" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Enqueue(string line)
    {
        // Never block telephony threads on a slow disk: drop when the queue is full.
        _queue.TryAdd(line);
    }

    private void WriteLoop()
    {
        string? currentDay = null;
        StreamWriter? writer = null;
        try
        {
            foreach (var line in _queue.GetConsumingEnumerable())
            {
                try
                {
                    var day = DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    if (day != currentDay)
                    {
                        writer?.Dispose();
                        writer = OpenDayFile(day);
                        currentDay = day;
                        ApplyRetention();
                    }
                    writer?.WriteLine(line);
                }
                catch (Exception ex)
                {
                    // Never let a logging problem terminate the process (this is a dedicated thread).
                    Console.Error.WriteLine($"log write failed: {ex.Message}");
                    writer?.Dispose();
                    writer = null;
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // queue disposed during shutdown
        }
        finally
        {
            writer?.Dispose();
        }
    }

    /// <summary>
    /// Opens agent-YYYYMMDD.log; if it cannot be used (e.g. created by someone else with a DACL that denies the
    /// agent), a new uniquely named file for the day is created instead.
    /// </summary>
    private StreamWriter? OpenDayFile(string day)
    {
        var candidates = new[] { $"agent-{day}.log", $"agent-{day}-{Environment.ProcessId}-{Guid.NewGuid():N}.log" };
        for (var i = 0; i < candidates.Length; i++)
        {
            try
            {
                var mode = i == 0 ? FileMode.Append : FileMode.CreateNew;
                return new StreamWriter(new FileStream(Path.Combine(_directory, candidates[i]), mode, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Console.Error.WriteLine($"cannot open log {candidates[i]}: {ex.Message}");
            }
        }
        return null;
    }

    private void ApplyRetention()
    {
        if (_retentionDays <= 0) return;
        var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(_directory, "agent-*.log").ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var f in files)
        {
            try
            {
                if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Console.Error.WriteLine($"cannot delete old log {f}: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
        _queue.Dispose();
    }

    private sealed class FileLogger(RedactingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= owner._minLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = Redactor.Redact(formatter(state, exception));
            if (exception is not null) text += Environment.NewLine + Redactor.Redact(exception.ToString());
            owner.Enqueue($"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {Short(logLevel)} {category}: {text}");
        }

        private static string Short(LogLevel l) => l switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            _ => "CRT",
        };
    }
}
