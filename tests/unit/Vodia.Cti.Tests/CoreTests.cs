using System.Text.Json;
using Vodia.Cti.Core.Calls;
using Vodia.Cti.Core.Configuration;
using Vodia.Cti.Core.Connection;
using Vodia.Cti.Core.Ipc;
using Vodia.Cti.Core.Models;
using Vodia.Cti.Core.Security;
using Vodia.Cti.Core.Telephony;
using Vodia.Cti.Providers.Vodia;

namespace Vodia.Cti.Tests;

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public class PhoneNumberTests
{
    [Theory]
    [InlineData("+43 (1) 234-5678", "+4312345678")]
    [InlineData("tel:+43-1-2345678", "+4312345678")]
    [InlineData("tel:%2B4312345678;phone-context=example.com", "+4312345678")]
    [InlineData("T0123/456.789", "0123456789")]
    [InlineData("  101 ", "101")]
    [InlineData("*21#", "*21#")]
    public void Normalizes_valid_numbers(string input, string expected)
    {
        Assert.True(PhoneNumber.TryNormalize(input, out var n, out var err), err);
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("12+34")]
    [InlineData("123;rm -rf")]
    [InlineData("0800 CALL NOW")]
    [InlineData("+")]
    [InlineData("123456789012345678901234567890123")]
    public void Rejects_invalid_numbers(string? input)
    {
        Assert.False(PhoneNumber.TryNormalize(input, out _, out var err));
        Assert.NotEmpty(err);
    }

    [Theory]
    [InlineData("\"Alice\" <sip:101@example.com>", "101")]
    [InlineData("sip:+4312345@pbx.example.com;user=phone", "+4312345")]
    [InlineData("101", "101")]
    [InlineData(null, null)]
    public void Extracts_user_part(string? input, string? expected) => Assert.Equal(expected, PhoneNumber.UserPartOf(input));

    [Theory]
    [InlineData("+43123456789", "0123456789", true)]
    [InlineData("0043123456789", "+43123456789", true)]
    [InlineData("123456789", "123456789", true)]
    [InlineData("101", "102", false)]
    [InlineData("+43123456789", "+43123456788", false)]
    [InlineData("12345", "012345", true)] // identical after trunk-zero removal
    public void Compares_numbers(string a, string b, bool same) => Assert.Equal(same, PhoneNumber.SameNumber(a, b));

    /// <summary>All international spellings end up as +CC… – for every country code (desk phone, browser, app).</summary>
    [Theory]
    // Austria, every common spelling
    [InlineData("+43 664 1234567", "+436641234567")]
    [InlineData("0043 664 1234567", "+436641234567")]
    [InlineData("+43 (0) 664 1234567", "+436641234567")]
    [InlineData("+43(0)664/1234567", "+436641234567")]
    [InlineData("0043 (0) 664 1234567", "+436641234567")]
    [InlineData("0043(0)664-123 45 67", "+436641234567")]
    [InlineData("(+43) 664 1234567", "+436641234567")]
    [InlineData("(+43) (0) 664 1234567", "+436641234567")]
    [InlineData("(0043) 664 1234567", "+436641234567")]
    [InlineData("+43 ( 0 ) 664 1234567", "+436641234567")]
    [InlineData("+43 [0] 664 1234567", "+436641234567")]
    [InlineData("+0043 664 1234567", "+436641234567")]
    [InlineData("00 43 664 123 45 67", "+436641234567")]
    [InlineData("tel:+43(0)6641234567", "+436641234567")]
    [InlineData("tel:0043-664-1234567", "+436641234567")]
    [InlineData("T0043 (0) 1 234 56-78", "+4312345678")]
    [InlineData("+43 664 123–4567", "+436641234567")] // non-breaking / narrow spaces, en dash
    // other countries, 1- to 3-digit country codes
    [InlineData("+49 (0)30 1234567", "+49301234567")]
    [InlineData("0049 (0) 89 1234567", "+49891234567")]
    [InlineData("+41 (0)44 123 45 67", "+41441234567")]
    [InlineData("0041 44 123 45 67", "+41441234567")]
    [InlineData("+44 (0)20 7946 0000", "+442079460000")]
    [InlineData("0044 20 7946 0000", "+442079460000")]
    [InlineData("+1 (212) 555-0100", "+12125550100")]
    [InlineData("001 212 555 0100", "+12125550100")]
    [InlineData("+39 06 1234 5678", "+390612345678")]          // Italy: the 0 belongs to the number and stays
    [InlineData("0039 06 1234 5678", "+390612345678")]
    [InlineData("+420 (0) 123 456 789", "+420123456789")]
    [InlineData("00420 123 456 789", "+420123456789")]
    [InlineData("+386 (0)1 234 56 78", "+38612345678")]
    [InlineData("00971 4 123 4567", "+97141234567")]
    // national numbers, extensions and codes stay as they are
    [InlineData("0664 1234567", "06641234567")]
    [InlineData("(0664) 123 45 67", "06641234567")]
    [InlineData("01 234 56 78", "012345678")]
    [InlineData("205", "205")]
    [InlineData("001", "001")]             // short code, not an international number
    [InlineData("000123456789", "000123456789")] // no country code starts with 0
    [InlineData("*21#", "*21#")]
    public void Normalizes_international_spellings(string input, string expected)
    {
        Assert.True(PhoneNumber.TryNormalize(input, out var n, out var err), err);
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData("Tel.: +43 (0) 664 123 45 67, Fax …", "+436641234567")]
    [InlineData("Mobil 0043 (0)664 1234567", "+436641234567")]
    [InlineData("Büro: 0049 (0) 30 1234567", "+49301234567")]
    [InlineData("call (+44) (0)20 7946 0000 today", "+442079460000")]
    [InlineData("Durchwahl 205", "205")]
    public void Selected_text_is_normalized_the_same_way(string text, string expected)
    {
        Assert.True(PhoneNumber.TryExtract(text, out var n));
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData("+43 (0) 664 1234567", "0043 664 1234567")]
    [InlineData("+436641234567", "06641234567")]       // PBX may report the national form
    public void Spellings_of_one_number_are_the_same_call(string a, string b) => Assert.True(PhoneNumber.SameNumber(a, b));
}

public class CallStateMachineTests
{
    [Fact]
    public void Outgoing_happy_path()
    {
        var m = new CallStateMachine(CallDirection.Outgoing, CallState.Dialing);
        Assert.Equal(TransitionResult.Applied, m.TryTransition(CallState.Ringback));
        Assert.Equal(TransitionResult.Applied, m.TryTransition(CallState.Connected));
        Assert.Equal(TransitionResult.Applied, m.TryTransition(CallState.OnHold));
        Assert.Equal(TransitionResult.Applied, m.TryTransition(CallState.Connected));
        Assert.Equal(TransitionResult.Applied, m.TryTransition(CallState.Disconnected));
    }

    [Fact]
    public void Duplicate_and_late_events_are_ignored()
    {
        var m = new CallStateMachine(CallDirection.Outgoing, CallState.Dialing);
        m.TryTransition(CallState.Connected);
        Assert.Equal(TransitionResult.Duplicate, m.TryTransition(CallState.Connected));
        Assert.Equal(TransitionResult.Stale, m.TryTransition(CallState.Ringback));
        Assert.Equal(CallState.Connected, m.State);
    }

    [Fact]
    public void Disconnected_is_terminal()
    {
        var m = new CallStateMachine(CallDirection.Incoming, CallState.Offering);
        m.TryTransition(CallState.Disconnected);
        Assert.Equal(TransitionResult.Terminal, m.TryTransition(CallState.Connected));
        Assert.Equal(TransitionResult.Terminal, m.TryTransition(CallState.Disconnected));
    }

    [Fact]
    public void Invalid_transitions_are_rejected()
    {
        var incoming = new CallStateMachine(CallDirection.Incoming, CallState.Offering);
        Assert.Equal(TransitionResult.Invalid, incoming.TryTransition(CallState.Ringback));
        Assert.Equal(TransitionResult.Invalid, incoming.TryTransition(CallState.OnHold)); // hold before connect
        var outgoing = new CallStateMachine(CallDirection.Outgoing, CallState.Dialing);
        Assert.Equal(TransitionResult.Invalid, outgoing.TryTransition(CallState.Offering));
    }

    [Theory]
    [InlineData(CallDirection.Outgoing, PbxCallPhase.Alerting, CallState.Ringback)]
    [InlineData(CallDirection.Incoming, PbxCallPhase.Alerting, CallState.Offering)]
    [InlineData(CallDirection.Outgoing, PbxCallPhase.Setup, CallState.Dialing)]
    [InlineData(CallDirection.Incoming, PbxCallPhase.Connected, CallState.Connected)]
    [InlineData(CallDirection.Incoming, PbxCallPhase.Held, CallState.OnHold)]
    public void Maps_phases(CallDirection d, PbxCallPhase p, CallState expected) => Assert.Equal(expected, CallStateMachine.FromPhase(d, p));
}

public class CallManagerTests
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 11, 18, 9, 0, 0, TimeSpan.Zero));
    private readonly List<CallSnapshot> _events = [];
    private readonly CallManager _m;

    public CallManagerTests()
    {
        _m = new CallManager(new CallManagerOptions(), _time);
        _m.CallChanged += _events.Add;
    }

    private static PbxCallInfo Pbx(string id, CallDirection d, PbxCallPhase p, string? number = "+4312345678", string? name = null) =>
        new(id, d, p, number, name, p.ToString());

    [Fact]
    public void Dial_is_correlated_with_pbx_call_and_follows_states()
    {
        var dial = _m.RequestDial("+43 1 2345678");
        Assert.True(dial.IsNew);
        _m.ApplySnapshot([Pbx("10", CallDirection.Outgoing, PbxCallPhase.Alerting)]);
        _m.ApplySnapshot([Pbx("10", CallDirection.Outgoing, PbxCallPhase.Connected)]);
        _m.ApplySnapshot([]);

        Assert.Equal([CallState.Dialing, CallState.Ringback, CallState.Connected, CallState.Disconnected], _events.Select(e => e.State));
        Assert.All(_events, e => Assert.Equal(dial.Call!.CallId, e.CallId));
        Assert.Equal("10", _events[^1].PbxCallId);
        Assert.NotNull(_events[^1].ConnectedAt);
    }

    [Fact]
    public void Click_to_dial_leg_reported_as_incoming_is_still_the_outgoing_call()
    {
        var dial = _m.RequestDial("0123456789");
        // Vodia first rings the user's own device; that leg may look "incoming" with the target as remote number.
        _m.ApplySnapshot([Pbx("7", CallDirection.Incoming, PbxCallPhase.Alerting, "+43123456789")]);
        var call = _m.Get(dial.Call!.CallId)!;
        Assert.Equal(CallDirection.Outgoing, call.Direction);
        Assert.Equal("7", call.PbxCallId);
        Assert.Equal("0123456789", call.RemoteNumber); // keeps the number the user dialed
    }

    [Fact]
    public void Repeated_dial_does_not_create_a_second_call()
    {
        var a = _m.RequestDial("+4312345678");
        var b = _m.RequestDial("+43 1 2345678");
        var c = _m.RequestDial("+4399999999", idempotencyKey: "k1");
        var d = _m.RequestDial("+4399999999", idempotencyKey: "k1");
        Assert.True(a.IsNew);
        Assert.False(b.IsNew);
        Assert.Equal(a.Call!.CallId, b.Call!.CallId);
        Assert.False(d.IsNew);
        Assert.Equal(c.Call!.CallId, d.Call!.CallId);
        Assert.Equal(2, _m.GetAll().Count);
    }

    [Fact]
    public void Same_number_can_be_dialed_again_after_dedup_window()
    {
        var a = _m.RequestDial("+4312345678");
        _time.Advance(TimeSpan.FromSeconds(6));
        var b = _m.RequestDial("+4312345678");
        Assert.NotEqual(a.Call!.CallId, b.Call!.CallId);
    }

    [Fact]
    public void Duplicate_snapshots_produce_no_events()
    {
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Alerting, "+4311111111", "Alice")]);
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Alerting, "+4311111111", "Alice")]);
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Alerting, "+4311111111", "Alice"), Pbx("1", CallDirection.Incoming, PbxCallPhase.Alerting)]);
        Assert.Single(_events);
        Assert.Equal(CallState.Offering, _events[0].State);
        Assert.Equal("Alice", _events[0].RemoteName);
    }

    [Fact]
    public void Late_event_after_end_does_not_resurrect_call()
    {
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Connected)]);
        _m.ApplySnapshot([]);
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Connected)]); // delayed message
        Assert.Empty(_m.GetAll());
        Assert.Equal(2, _events.Count);
    }

    [Fact]
    public void Concurrent_calls_are_tracked_independently()
    {
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Connected, "+4311111111")]);
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Held, "+4311111111"), Pbx("2", CallDirection.Incoming, PbxCallPhase.Alerting, "+4322222222")]);
        var calls = _m.GetAll();
        Assert.Equal(2, calls.Count);
        Assert.Equal(CallState.OnHold, calls.Single(c => c.PbxCallId == "1").State);
        Assert.Equal(CallState.Offering, calls.Single(c => c.PbxCallId == "2").State);
        _m.ApplySnapshot([Pbx("2", CallDirection.Incoming, PbxCallPhase.Connected, "+4322222222")]);
        Assert.Single(_m.GetAll());
    }

    [Fact]
    public void Call_answered_at_desk_phone_skips_states()
    {
        // Agent reconnects and first sees the call already connected.
        _m.ApplySnapshot([Pbx("5", CallDirection.Incoming, PbxCallPhase.Connected)]);
        Assert.Equal(CallState.Connected, _events.Single().State);
    }

    [Fact]
    public void Cancel_during_setup_hangs_up_once_pbx_reports_call()
    {
        var dial = _m.RequestDial("+4312345678");
        var (status, pbxId) = _m.RequestHangup(dial.Call!.CallId);
        Assert.Equal(CommandStatus.Ok, status);
        Assert.Null(pbxId);
        var toHangup = _m.ApplySnapshot([Pbx("9", CallDirection.Outgoing, PbxCallPhase.Setup)]);
        Assert.Equal(["9"], toHangup);
        _m.ApplySnapshot([]);
        Assert.Equal(DisconnectReason.Cancelled, _m.Get(dial.Call.CallId)!.Reason);
    }

    [Fact]
    public void Dial_that_never_appears_times_out()
    {
        var dial = _m.RequestDial("+4312345678");
        _time.Advance(TimeSpan.FromSeconds(31));
        _m.Tick();
        var call = _m.Get(dial.Call!.CallId)!;
        Assert.Equal(CallState.Disconnected, call.State);
        Assert.Equal(DisconnectReason.Failed, call.Reason);
    }

    [Fact]
    public void Ended_calls_are_pruned_after_retention()
    {
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Alerting)]);
        _m.ApplySnapshot([]);
        Assert.Single(_m.GetAll(activeOnly: false));
        _time.Advance(TimeSpan.FromMinutes(3));
        _m.Tick();
        Assert.Empty(_m.GetAll(activeOnly: false));
    }

    [Fact]
    public void Pbx_restart_snapshot_ends_all_calls()
    {
        _m.ApplySnapshot([Pbx("1", CallDirection.Incoming, PbxCallPhase.Connected), Pbx("2", CallDirection.Outgoing, PbxCallPhase.Alerting, "+4399999")]);
        _m.ApplySnapshot([]);
        Assert.Empty(_m.GetAll());
        Assert.Equal(2, _events.Count(e => e.State == CallState.Disconnected));
    }

    [Fact]
    public void Invalid_numbers_are_rejected()
    {
        var r = _m.RequestDial("call me");
        Assert.Equal(CommandStatus.InvalidArgument, r.Status);
        Assert.Empty(_events);
    }

    [Fact]
    public void Thread_safety_under_parallel_snapshots()
    {
        Parallel.For(0, 200, i => _m.ApplySnapshot([Pbx((i % 5).ToString(), CallDirection.Incoming, (PbxCallPhase)(i % 3), "+43123" + (i % 5))]));
        Assert.True(_m.GetAll(false).Count <= 5);
        var perCall = _events.GroupBy(e => e.CallId);
        Assert.All(perCall, g => Assert.Equal(g.Select(e => e.Sequence).OrderBy(s => s), g.Select(e => e.Sequence)));
    }
}

public class ReconnectPolicyTests
{
    [Fact]
    public void Delay_grows_exponentially_and_is_capped_with_jitter()
    {
        var p = new ReconnectPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), random: new Random(42));
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var bound = Math.Min(30, Math.Pow(2, attempt));
            var d = p.NextDelay(attempt).TotalSeconds;
            Assert.InRange(d, bound / 2, bound);
        }
    }

    [Fact]
    public void Invalid_arguments_throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReconnectPolicy(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReconnectPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1)));
    }
}

public class ConfigurationTests
{
    private static CtiConfiguration Valid() => new()
    {
        Pbx = new PbxSection { Server = "https://pbx.example.com", Domain = "example.com", Extension = "101" },
    };

    [Fact]
    public void Valid_configuration_passes() => Assert.Empty(ConfigurationValidator.Validate(Valid()));

    [Theory]
    [InlineData("http://pbx.example.com")]
    [InlineData("ftp://pbx.example.com")]
    [InlineData("https://user:pw@pbx.example.com")]
    [InlineData("https://pbx.example.com/rest")]
    [InlineData("pbx.example.com")]
    public void Insecure_or_malformed_server_is_rejected(string server)
    {
        var c = Valid();
        c.Pbx.Server = server;
        Assert.NotEmpty(ConfigurationValidator.Validate(c));
    }

    [Fact]
    public void Http_is_only_allowed_on_loopback()
    {
        var c = Valid();
        c.Pbx.Server = "http://127.0.0.1:8080";
        Assert.Empty(ConfigurationValidator.Validate(c));
    }

    [Theory]
    [InlineData("10 1")]
    [InlineData("../x")]
    [InlineData("")]
    public void Invalid_extension_is_rejected(string ext)
    {
        var c = Valid();
        c.Pbx.Extension = ext;
        Assert.NotEmpty(ConfigurationValidator.Validate(c));
    }

    [Fact]
    public void Admin_auth_requires_username_and_sip_mode_is_not_available_yet()
    {
        var c = Valid();
        c.Pbx.Auth = AuthMethod.AdminDelegatedSession;
        c.Connection.Mode = OperatingMode.Sip;
        var errors = ConfigurationValidator.Validate(c);
        Assert.Contains(errors, e => e.Contains("username"));
        Assert.Contains(errors, e => e.Contains("sip"));
    }

    [Fact]
    public void Roundtrip_and_secret_rejection()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "config.json");
            ConfigurationStore.Save(Valid(), path);
            var loaded = ConfigurationStore.Load(path);
            Assert.Equal("101", loaded.Pbx.Extension);
            Assert.Equal("Vodia Extension 101", loaded.EffectiveLineName);
            Assert.Equal("101@example.com", loaded.EffectiveUsername);
            Assert.DoesNotContain("password", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);

            File.WriteAllText(path, """{ "pbx": { "server": "https://pbx.example.com", "domain": "example.com", "extension": "101", "password": "x" } }""");
            Assert.Throws<InvalidDataException>(() => ConfigurationStore.Load(path));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Example_configuration_in_repository_is_valid()
    {
        var path = Path.Combine(RepoRoot(), "config", "config.example.json");
        var c = ConfigurationStore.Load(path);
        Assert.Empty(ConfigurationValidator.Validate(c));
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VodiaCti.sln"))) dir = dir.Parent;
        if (dir is not null) return dir.FullName;
        // Artifacts may live outside the checkout (VODIA_CTI_ARTIFACTS); fall back to the source path.
        var src = new DirectoryInfo(Path.GetDirectoryName(ThisFile())!);
        while (src is not null && !File.Exists(Path.Combine(src.FullName, "VodiaCti.sln"))) src = src.Parent;
        return src?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}

public class SetupPlannerTests
{
    [Theory]
    [InlineData("pbx.example.com", "https://pbx.example.com")]
    [InlineData(" https://pbx.example.com/ ", "https://pbx.example.com")]
    [InlineData("https://pbx.example.com:8443/welcome.htm", "https://pbx.example.com:8443")]
    public void Server_is_normalized(string input, string expected) => Assert.Equal(expected, SetupPlanner.NormalizeServer(input));

    [Fact]
    public void Domain_is_suggested_from_host() => Assert.Equal("pbx.example.com", SetupPlanner.SuggestDomain("pbx.example.com"));

    [Fact]
    public void Extension_account_defaults_login_to_extension_and_adds_user_sid()
    {
        var (c, errors) = SetupPlanner.Build(null, new SetupRequest("pbx.example.com", "pbx.example.com", "205", AuthMethod.UserSession, "", null, "S-1-5-21-1-2-3-1001"));
        Assert.Empty(errors);
        Assert.Equal("https://pbx.example.com", c.Pbx.Server);
        Assert.Equal("205", c.Pbx.Username);
        Assert.Equal("Vodia Extension 205", c.Tapi.LineName);
        Assert.Contains("S-1-5-21-1-2-3-1001", c.Ipc.AllowedUserSids);
    }

    [Fact]
    public void Existing_settings_are_kept_and_sid_not_duplicated()
    {
        var existing = new CtiConfiguration { Connection = new ConnectionSection { HeartbeatSeconds = 45 } };
        existing.Ipc.AllowedUserSids.Add("S-1-5-21-1-2-3-1001");
        var (c, _) = SetupPlanner.Build(existing, new SetupRequest("https://pbx.example.com", "pbx.example.com", "101", AuthMethod.UserSession, null, "Mein Telefon", "S-1-5-21-1-2-3-1001"));
        Assert.Equal(45, c.Connection.HeartbeatSeconds);
        Assert.Single(c.Ipc.AllowedUserSids);
        Assert.Equal("Mein Telefon", c.Tapi.LineName);
    }

    [Fact]
    public void Admin_methods_require_an_admin_account_and_invalid_input_is_reported()
    {
        var (_, errors) = SetupPlanner.Build(null, new SetupRequest("http://pbx.example.com", "pbx.example.com", "5 40", AuthMethod.AdminDelegatedSession, null, null, null));
        Assert.Contains(errors, e => e.Contains("https"));
        Assert.Contains(errors, e => e.Contains("extension"));
        Assert.Contains(errors, e => e.Contains("username"));
    }
}

public class MultiLineConfigurationTests
{
    private static CtiConfiguration Multi() => new()
    {
        Pbx = new PbxSection { Server = "https://pbx.example.com", Domain = "example.com", Auth = AuthMethod.AdminDelegatedSession, Username = "admin" },
        Lines =
        [
            new() { Extension = "101", UserSids = ["S-1-5-21-1-2-3-1001"] },
            new() { Extension = "102", LineName = "Empfang", UserSids = ["S-1-5-21-1-2-3-1002"] },
        ],
    };

    [Fact]
    public void Multi_line_configuration_is_valid_without_pbx_extension() => Assert.Empty(ConfigurationValidator.Validate(Multi()));

    [Fact]
    public void ForLine_creates_single_line_configuration_sharing_the_admin_credential()
    {
        var c = Multi();
        var l1 = c.ForLine(c.Lines[1]);
        Assert.False(l1.IsMultiLine);
        Assert.Equal("102", l1.Pbx.Extension);
        Assert.Equal("Empfang", l1.EffectiveLineName);
        Assert.Equal("admin", l1.Pbx.Username);
        Assert.Equal(c.CredentialKey, l1.CredentialKey);
        Assert.Equal(["S-1-5-21-1-2-3-1002"], l1.Ipc.AllowedUserSids);
        Assert.Equal(2, c.Lines.Count); // original untouched
    }

    [Fact]
    public void Duplicate_extensions_and_bad_sids_are_rejected()
    {
        var c = Multi();
        c.Lines.Add(new LineSection { Extension = "101", UserSids = ["bob"] });
        var errors = ConfigurationValidator.Validate(c);
        Assert.Contains(errors, e => e.Contains("twice"));
        Assert.Contains(errors, e => e.Contains("not a SID"));
    }

    [Fact]
    public void BuildMulti_requires_admin_login_and_users()
    {
        var (_, errors) = SetupPlanner.BuildMulti(null, "pbx.example.com", "example.com", AuthMethod.UserSession, "",
            [new LineAssignment("101", null, [])]);
        Assert.Contains(errors, e => e.Contains("admin login"));
        Assert.Contains(errors, e => e.Contains("no Windows user"));
        var (ok, okErrors) = SetupPlanner.BuildMulti(null, "pbx.example.com", "example.com", AuthMethod.AdminDelegatedSession, "admin",
            [new LineAssignment("101", "Chef", ["S-1-5-21-1-2-3-1001"]), new LineAssignment("102", null, ["S-1-5-21-1-2-3-1002"])]);
        Assert.Empty(okErrors);
        Assert.Equal(2, ok.EffectiveLines.Count);
        Assert.Equal("Chef", ok.EffectiveLines[0].EffectiveLineName);
    }

    [Fact]
    public void Switching_back_to_single_workstation_clears_lines()
    {
        var (c, errors) = SetupPlanner.Build(Multi(), new SetupRequest("pbx.example.com", "example.com", "101", AuthMethod.UserSession, null, null, null));
        Assert.Empty(errors);
        Assert.False(c.IsMultiLine);
    }
}

public class CredentialStoreTests
{
    [Fact]
    public void Dpapi_store_roundtrip_user_scope()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new DpapiCredentialStore(dir.FullName, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            store.Save("k", "s3cr3t-ÄÖÜ");
            Assert.Equal("s3cr3t-ÄÖÜ", store.TryGet("k"));
            var file = Directory.GetFiles(dir.FullName).Single();
            Assert.DoesNotContain("s3cr3t", File.ReadAllText(file));
            Assert.True(store.Delete("k"));
            Assert.Null(store.TryGet("k"));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}

public class VodiaCallMapperTests
{
    private readonly VodiaCallMapper _mapper = new("101");

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Fact]
    public void Maps_documented_incoming_call()
    {
        var info = _mapper.MapCall(Json("""{"id":10,"type":"extcall","from":"\"Alice\" <sip:+4311111111@example.com>","from-name":"Alice","from-number":"+4311111111","to":"sip:101@example.com","to-number":"101","state":"alerting"}"""))!;
        Assert.Equal("10", info.PbxCallId);
        Assert.Equal(CallDirection.Incoming, info.Direction);
        Assert.Equal(PbxCallPhase.Alerting, info.Phase);
        Assert.Equal("+4311111111", info.RemoteNumber);
        Assert.Equal("Alice", info.RemoteName);
    }

    [Fact]
    public void Maps_outgoing_call_from_uris_only()
    {
        var info = _mapper.MapCall(Json("""{"id":"7swcwut@pbx","from":"sip:101@example.com","to":"sip:0123456@example.com","state":"confirmed"}"""))!;
        Assert.Equal(CallDirection.Outgoing, info.Direction);
        Assert.Equal(PbxCallPhase.Connected, info.Phase);
        Assert.Equal("0123456", info.RemoteNumber);
    }

    [Theory]
    [InlineData("""{"state":"alerting"}""")]
    [InlineData("""{"id":true}""")]
    [InlineData("""[]""")]
    [InlineData("""42""")]
    public void Ignores_malformed_objects(string json) => Assert.Null(_mapper.MapCall(Json(json)));

    [Fact]
    public void Unknown_state_is_setup_and_oversized_fields_are_cut()
    {
        var big = new string('x', 10_000);
        var info = _mapper.MapCall(Json($$"""{"id":1,"from":"sip:101@d","to":"sip:5@d","to-name":"{{big}}","state":"weird"}"""))!;
        Assert.Equal(PbxCallPhase.Setup, info.Phase);
        Assert.Equal(256, info.RemoteName!.Length);
    }

    // Shapes observed on a real Vodia 70.x PBX during click-to-dial (numbers/names replaced by fictitious values).
    [Fact]
    public void Vodia70_click_to_dial_own_device_ringing_is_still_dialing()
    {
        var info = _mapper.MapCall(Json("""{"id":"h8vklbu@pbx","type":"caller","from":"Max Muster <sip:06641234567@example.com>","to":"Max Muster <sip:06641234567@example.com>","start":1795011006.8,"now":1795011007.4,"cmc":"","comment":"","inbound":false,"state":"alerting","registrations":{}}"""))!;
        Assert.Equal("h8vklbu@pbx", info.PbxCallId);
        Assert.Equal(CallDirection.Outgoing, info.Direction);
        Assert.Equal(PbxCallPhase.Setup, info.Phase);
        Assert.Equal("06641234567", info.RemoteNumber);
        Assert.Equal("Max Muster", info.RemoteName);
    }

    [Fact]
    public void Vodia70_ringback_and_connected_states()
    {
        var ringback = _mapper.MapCall(Json("""{"id":"h8vklbu@pbx","type":"extcall","from":"Max Muster <sip:06641234567@example.com>","to":"Max Muster <sip:06641234567@example.com>","inbound":true,"state":"ringback"}"""))!;
        Assert.Equal(PbxCallPhase.Alerting, ringback.Phase);
        var connected = _mapper.MapCall(Json("""{"id":"h8vklbu@pbx","type":"extcall","from":"<sip:06641234567@example.com>","to":"<sip:06641234567@example.com>","connect":1795011009.7,"inbound":true,"state":"connected"}"""))!;
        Assert.Equal(PbxCallPhase.Connected, connected.Phase);
        Assert.Null(connected.RemoteName);
    }

    [Fact]
    public void Vodia70_incoming_call_via_attendant_to_did_is_incoming()
    {
        // Real shape (fictitious numbers): inbound=false although incoming; "to" is the DID of extension 101.
        var info = _mapper.MapCall(Json("""{"id":"15cf69a6@198.51.100.7:5060","type":"attendant","from":"\"Max Muster\" <sip:06641234567@example.com>","to":"\"Max Muster\" <sip:4350260101@example.com>","inbound":false,"state":"alerting"}"""))!;
        Assert.Equal(CallDirection.Incoming, info.Direction);
        Assert.Equal(PbxCallPhase.Alerting, info.Phase);
        Assert.Equal("06641234567", info.RemoteNumber);
        Assert.Equal("Max Muster", info.RemoteName);
    }

    [Fact]
    public void Vodia70_incoming_call_via_hunt_group_or_main_number_is_incoming()
    {
        // "to" is neither the extension nor its DID (main number / hunt group), inbound=false: before 0.4.29 this
        // fell through to the inbound flag and became an OUTGOING call – no incoming-call window.
        foreach (var to in new[] { "<sip:4312340@example.com>", "\"Zentrale\" <sip:500@example.com>" })
        {
            var info = _mapper.MapCall(Json($$"""{"id":"x1","type":"attendant","from":"\"Max\" <sip:06641234567@example.com>","to":{{JsonSerializer.Serialize(to)}},"inbound":false,"state":"alerting"}"""))!;
            Assert.Equal(CallDirection.Incoming, info.Direction);
            Assert.Equal(PbxCallPhase.Alerting, info.Phase);
            Assert.Equal("06641234567", info.RemoteNumber);
        }
        // Not ringing here (ringback / click-to-dial leg / from the own DID): unchanged.
        Assert.Equal(CallDirection.Outgoing, _mapper.MapCall(Json("""{"id":"x2","from":"<sip:4312340@d>","to":"<sip:06641234567@d>","inbound":false,"state":"ringback"}"""))!.Direction);
        Assert.Equal(CallDirection.Outgoing, _mapper.MapCall(Json("""{"id":"x3","type":"caller","from":"<sip:4312340@d>","to":"<sip:06641234567@d>","inbound":false,"state":"alerting"}"""))!.Direction);
        Assert.Equal(CallDirection.Outgoing, _mapper.MapCall(Json("""{"id":"x4","from":"<sip:4350260101@d>","to":"<sip:06641234567@d>","inbound":false,"state":"alerting"}"""))!.Direction);
    }

    [Fact]
    public void Remote_number_ending_with_extension_is_not_mistaken_for_own()
    {
        // click-to-dial to a number that happens to end with "101": from == to → outgoing
        var c2d = _mapper.MapCall(Json("""{"id":"a","type":"extcall","from":"<sip:06641230101@d>","to":"<sip:06641230101@d>","inbound":true,"state":"ringback"}"""))!;
        Assert.Equal(CallDirection.Outgoing, c2d.Direction);
        // both sides DID-like → ambiguous → inbound flag decides
        var ambiguous = _mapper.MapCall(Json("""{"id":"b","from":"<sip:4350260101@d>","to":"<sip:06641230101@d>","inbound":false,"state":"alerting"}"""))!;
        Assert.Equal(CallDirection.Outgoing, ambiguous.Direction);
    }

    [Theory]
    [InlineData("\"Alice\" <sip:1@d>", "Alice")]
    [InlineData("Max Muster <sip:1@d>", "Max Muster")]
    [InlineData("<sip:1@d>", null)]
    [InlineData("sip:1@d", null)]
    public void Display_name_is_parsed(string uri, string? expected) => Assert.Equal(expected, VodiaCallMapper.DisplayName(uri));

    [Fact]
    public void Maps_arrays_and_skips_bad_entries()
    {
        var list = _mapper.MapCalls(Json("""[{"id":1,"from":"sip:101@d","to":"sip:5@d"}, {"nope":1}, 5]"""));
        Assert.Single(list);
    }
}

public class VctiProtocolTests
{
    [Fact]
    public void Roundtrip_with_special_characters()
    {
        var fields = new[] { "EVT", "CALL", "a\tb", "100%", "line1\nline2\r", "", "Müller ☎" };
        var line = VctiProtocol.Encode(fields);
        Assert.DoesNotContain('\n', line);
        Assert.Equal(fields, VctiProtocol.Decode(line));
    }

    [Fact]
    public void Unknown_escapes_are_kept_literally() => Assert.Equal(["%41", "%"], VctiProtocol.Decode("%41\t%"));

    [Fact]
    public void Call_event_has_fixed_layout()
    {
        var snap = new CallSnapshot("c000001", "10", CallDirection.Incoming, CallState.Offering, "+43111", "Alice", DateTimeOffset.UnixEpoch, null, null, DisconnectReason.None, 3);
        Assert.Equal(["EVT", "CALL", "0", "c000001", "IN", "OFFERING", "NONE", "+43111", "Alice", "3"], VctiProtocol.Decode(VctiProtocol.CallEvent("0", snap)));
    }
}

public class RedactorTests
{
    [Theory]
    [InlineData("Authorization: Basic YWRtaW46c2VjcmV0", "secret")]
    [InlineData("Cookie: session=abcdef123456", "abcdef123456")]
    [InlineData("""{"name":"auth","value":"101@example.com 5f4dcc3b5aa765d61d8327deb882cf99"}""", "5f4dcc3b")]
    [InlineData("password=hunter2&x=1", "hunter2")]
    public void Secrets_are_removed(string input, string secret)
    {
        var redacted = Redactor.Redact(input);
        Assert.DoesNotContain(secret, redacted);
        Assert.DoesNotContain("YWRtaW46c2VjcmV0", redacted);
    }

    [Fact]
    public void Export_masks_phone_numbers() => Assert.Equal("call to xxxxxxxx678", Redactor.RedactForExport("call to +4312345678"));
}
