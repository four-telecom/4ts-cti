using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vodia.Cti.Agent;
using Vodia.Cti.Agent.Ipc;
using Vodia.Cti.Agent.Logging;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Tests;

/// <summary>
/// Regression tests for the security audit of 2026-11-20 (internal report; fixes listed in SECURITY.md).
/// Each test names the finding fingerprint it covers.
/// </summary>
public class SecurityHardeningTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // agent/ipc/vctiserver-line-cap-after-buffering
    [Fact]
    public async Task Bounded_line_reader_stops_at_the_limit_and_reads_normal_lines()
    {
        var ok = new BoundedLineReader(new MemoryStream("REQ\t1\tHELLO\r\nsecond\n"u8.ToArray()), 64);
        Assert.Equal("REQ\t1\tHELLO", await ok.ReadLineAsync(CancellationToken.None));
        Assert.Equal("second", await ok.ReadLineAsync(CancellationToken.None));
        Assert.Null(await ok.ReadLineAsync(CancellationToken.None));

        // 1 MiB without a newline: rejected as soon as the limit is passed, not after buffering everything.
        var endless = new BoundedLineReader(new MemoryStream(new byte[1024 * 1024]), VctiProtocol.MaxLineBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => endless.ReadLineAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Server_disconnects_a_client_that_sends_an_endless_line()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var env = await TestEnvironment.CreateAsync();
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(pipe, [WindowsIdentity.GetCurrent().User!])], CancellationToken.None);
        await using var raw = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await raw.ConnectAsync(5000);
        var chunk = Encoding.ASCII.GetBytes(new string('A', 4096));
        var closed = false;
        try
        {
            for (var i = 0; i < 256; i++) await raw.WriteAsync(chunk); // 1 MiB, no newline
            var buf = new byte[16];
            closed = await raw.ReadAsync(buf).AsTask().WaitAsync(Timeout) == 0;
        }
        catch (IOException)
        {
            closed = true; // pipe broken: the server dropped us
        }
        Assert.True(closed, "the server must close the session after MaxLineBytes without a newline");
    }

    // agent/ipc/vctiserver-global-client-cap-no-per-user-quota
    [Fact]
    public async Task One_user_cannot_hold_more_than_the_per_user_session_limit()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var env = await TestEnvironment.CreateAsync();
        var pipe = "VodiaCti.Test." + Guid.NewGuid().ToString("N");
        await using var runtime = await AgentRuntime.StartAsync(env.Config, env.Credentials, NullLoggerFactory.Instance,
            [new WindowsPipeListener(pipe, [WindowsIdentity.GetCurrent().User!])], CancellationToken.None);
        var held = new List<VctiClient>();
        try
        {
            for (var i = 0; i < 16; i++) held.Add(await VctiClient.ConnectAsync(pipe, "holder", Timeout));
            await Assert.ThrowsAnyAsync<Exception>(() => VctiClient.ConnectAsync(pipe, "one-too-many", TimeSpan.FromSeconds(3)));
        }
        finally
        {
            foreach (var c in held) await c.DisposeAsync();
        }
        // Slots are released again.
        var reconnected = false;
        for (var i = 0; i < 20 && !reconnected; i++)
        {
            try
            {
                await using var c = await VctiClient.ConnectAsync(pipe, "after", TimeSpan.FromSeconds(2));
                reconnected = true;
            }
            catch (Exception)
            {
                await Task.Delay(250);
            }
        }
        Assert.True(reconnected, "slots must be released when clients disconnect");
    }

    // core/Vodia.Cti.Core/Configuration/CtiConfiguration.cs:ConfigurationStore.Save:preexisting-tmp-reuse
    [Fact]
    public void Config_save_never_reuses_a_planted_temp_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vcti-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "config.json");
            var planted = path + ".tmp";
            File.WriteAllText(planted, "planted");
            using (var hold = new FileStream(planted, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                ConfigurationStore.Save(TestConfig(), path);
                hold.Position = 0;
                Assert.Equal("planted", new StreamReader(hold, leaveOpen: true).ReadToEnd()); // untouched – not the file that became config.json
            }
            Assert.Equal("101", ConfigurationStore.Load(path).Pbx.Extension);
            Assert.Empty(Directory.GetFiles(dir, ".config.json.*.tmp")); // no leftovers
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // core/Vodia.Cti.Core/Configuration/SetupPlanner.cs:Build:existing-allowedUserSids-carried-forward
    [Fact]
    public void Configuration_not_owned_by_administrators_is_not_trusted()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The test process runs as a normal user: a file it creates is owned by that user (unless elevated).
        if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return;
        var path = Path.Combine(Path.GetTempPath(), "vcti-" + Guid.NewGuid().ToString("N") + ".json");
        ConfigurationStore.Save(TestConfig(), path);
        try
        {
            Assert.Null(ConfigurationStore.LoadTrusted(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // agent/Vodia.Cti.Agent/AgentRuntime.cs:WindowsListeners:sid-parse-outside-validator (hardening)
    [Theory]
    [InlineData("S-1-x")]
    [InlineData("S-1-5-21-1-2-3-100x")]
    [InlineData("S-1-5-21-1-2-3-1001 ")]
    [InlineData("S-1-")]
    public void Malformed_sids_are_rejected_by_the_validator(string sid)
    {
        var c = TestConfig();
        c.Ipc.AllowedUserSids.Add(sid);
        Assert.Contains(ConfigurationValidator.Validate(c), e => e.Contains("is not a SID", StringComparison.Ordinal));
        Assert.True(ConfigurationValidator.IsSid("S-1-5-21-1111111111-2222222222-3333333333-1001"));
    }

    [Fact]
    public void Null_sections_are_reported_instead_of_crashing_the_agent()
    {
        var json = """{"pbx":{"server":"https://pbx.example.com","domain":"pbx.example.com","extension":"101"},"ipc":null}""";
        var c = JsonSerializer.Deserialize<CtiConfiguration>(json, CtiConfiguration.JsonOptions)!;
        var errors = ConfigurationValidator.Validate(c);
        Assert.Contains(errors, e => e.Contains("must not be null", StringComparison.Ordinal));
    }

    // agent/Vodia.Cti.Agent/Logging/RedactingFileLogger.cs:WriteLoop:user-precreated-log-unhandled-access-denied
    [Fact]
    public void File_logger_survives_absurd_retention_and_undeletable_old_logs()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vcti-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var old = Path.Combine(dir, "agent-20000101.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetAttributes(old, FileAttributes.ReadOnly);
        try
        {
            using (var p = new RedactingFileLoggerProvider(dir, 1_000_000, LogLevel.Information)) { } // no exception
            using (var p = new RedactingFileLoggerProvider(dir, 7, LogLevel.Information))              // read-only file: no exception
            {
                p.CreateLogger("t").LogInformation("still logging");
            }
            Assert.True(Directory.GetFiles(dir, "agent-*.log").Length >= 1);
        }
        finally
        {
            File.SetAttributes(old, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void File_logger_falls_back_when_todays_file_cannot_be_opened()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "vcti-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var today = Path.Combine(dir, $"agent-{DateTime.UtcNow:yyyyMMdd}.log");
        File.WriteAllText(today, "");
        File.SetAttributes(today, FileAttributes.ReadOnly); // FileMode.Append fails with UnauthorizedAccessException
        try
        {
            using (var p = new RedactingFileLoggerProvider(dir, 7, LogLevel.Information))
                p.CreateLogger("t").LogInformation("fallback line");
            Assert.Contains(Directory.GetFiles(dir, "agent-*.log"), f => f != today && File.ReadAllText(f).Contains("fallback line", StringComparison.Ordinal));
        }
        finally
        {
            File.SetAttributes(today, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    // providers/Vodia.Cti.Providers.Vodia/VodiaCallMapper.cs:Limit:control-characters-in-caller-id
    [Fact]
    public void Caller_id_control_and_bidi_characters_are_removed()
    {
        using var doc = JsonDocument.Parse("""
            {"id":"1","from":"\"x\" <sip:+4311111111@d>","to":"sip:101@d","state":"alerting",
             "from-name":"A\u001b]0;T\u0007\u001b[2JEvil\r\nEVT FAKE‮txt","from-number":"ab\u001bc"}
            """);
        var call = new VodiaCallMapper("101").MapCall(doc.RootElement)!;
        Assert.DoesNotContain(call.RemoteName!, c => char.IsControl(c) || c == '‮');
        Assert.StartsWith("A]0;T[2JEvil", call.RemoteName);
        if (call.RemoteNumber is { } n) Assert.DoesNotContain(n, char.IsControl);
    }

    private static CtiConfiguration TestConfig()
    {
        var c = new CtiConfiguration();
        c.Pbx.Server = "https://pbx.example.com";
        c.Pbx.Domain = "pbx.example.com";
        c.Pbx.Extension = "101";
        return c;
    }
}
