using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// One-click wallet connection (<c>setup_wallet action=connect|status|cancel</c>).
///
/// <para>The relays are a fake <see cref="INostrRelayClient"/> serving REAL signed kind 13194
/// events (signed with <see cref="NostrEvents"/>), so every acceptance gate runs for real. The
/// probe and the save are stubbed: they are the existing paste-path seams, covered elsewhere.</para>
/// </summary>
public class WalletConnectTests
{
    private const string WalletSecretA = "1111111111111111111111111111111111111111111111111111111111111111";
    private const string WalletSecretB = "2222222222222222222222222222222222222222222222222222222222222222";

    // ── fakes ────────────────────────────────────────────────────────────────

    private sealed class RecordingOnboarding : IWalletOnboardingService
    {
        public WalletSetupState State { get; set; } = new(
            false, null, null, false, Array.Empty<string>(), "/tmp/config.json");

        public Queue<NwcProbeResult> Probes { get; } = new();
        public NwcProbeResult DefaultProbe { get; set; } =
            new(true, null, new[] { "pay_invoice", "get_balance" }, 2_100, "test hub");

        public List<string> Probed { get; } = new();
        public List<string> Saved { get; } = new();

        public WalletSetupState Describe() => State;
        public string? ResolveOwnNwcConnectionString() => null;

        public Task<NwcProbeResult> ProbeNwcAsync(string connectionString, CancellationToken ct = default)
        {
            Probed.Add(connectionString);
            return Task.FromResult(Probes.Count > 0 ? Probes.Dequeue() : DefaultProbe);
        }

        public void SaveNwcConnectionString(string connectionString) => Saved.Add(connectionString);
    }

    private sealed class FakeRelays : INostrRelayClient
    {
        /// <summary>Events served by relay URL; a call-count gate lets a test publish "later".</summary>
        public Dictionary<string, List<JsonObject>> Events { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(JsonObject Filter, string Relay, TimeSpan Timeout)> Queries { get; } = new();
        public int ServeAfterPass { get; set; }
        private int _calls;

        public string DefaultRelayUrl => "wss://unused.example";

        public Task<RelayOutcome> PublishAsync(JsonObject ev, string relayUrl, TimeSpan timeout, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<RelayOutcome> QueryAsync(JsonObject filter, string relayUrl, TimeSpan timeout, CancellationToken ct)
        {
            lock (Queries)
            {
                Queries.Add((filter, relayUrl, timeout));
                _calls++;
            }
            var pass = (_calls - 1) / Math.Max(1, RelayCount);
            IReadOnlyList<JsonNode?> events = pass >= ServeAfterPass && Events.TryGetValue(relayUrl, out var list)
                ? list.Select(e => (JsonNode?)e.DeepClone()).ToList()
                : Array.Empty<JsonNode?>();
            return Task.FromResult(new RelayOutcome(true, RelayOutcome.Complete, relayUrl, "", events));
        }

        public int RelayCount { get; set; } = WalletConnectService.DefaultQueryRelays.Count;

        public void Add(string relay, JsonObject ev)
        {
            if (!Events.TryGetValue(relay, out var list)) Events[relay] = list = new List<JsonObject>();
            list.Add(ev);
        }
    }

    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public TimeSpan Slept { get; private set; }

        public Task Delay(TimeSpan d, CancellationToken ct)
        {
            Slept += d;
            Now += d;
            return Task.CompletedTask;
        }
    }

    private sealed record Rig(WalletConnectService Service, RecordingOnboarding Onboarding, FakeRelays Relays, Clock Clock);

    private static Rig NewRig(IServiceScopeFactory? scopes = null)
    {
        var onboarding = new RecordingOnboarding();
        var relays = new FakeRelays();
        var clock = new Clock();
        var service = new WalletConnectService(onboarding, relays, scopes, () => clock.Now, clock.Delay);
        return new Rig(service, onboarding, relays, clock);
    }

    private static string WalletPubkey(string secretHex)
    {
        NostrEvents.TryParseSecretKey(secretHex, out var key).Should().BeTrue();
        return NostrEvents.XOnlyPubkeyHex(key!);
    }

    /// <summary>A real, signed NIP-47 info event, optionally mangled AFTER signing.</summary>
    private static JsonObject InfoEvent(
        string walletSecret, string? pTag, long createdAt, int kind = 13194,
        string content = "pay_invoice get_balance get_info make_invoice lookup_invoice")
    {
        NostrEvents.TryParseSecretKey(walletSecret, out var key).Should().BeTrue();
        var pubkey = NostrEvents.XOnlyPubkeyHex(key!);
        var tags = new JsonArray();
        if (pTag != null) tags.Add(new JsonArray("p", pTag));
        tags.Add(new JsonArray("encryption", "nip44_v2 nip04"));
        var id = NostrEvents.ComputeId(pubkey, createdAt, kind, tags, content);
        return new JsonObject
        {
            ["id"] = id,
            ["pubkey"] = pubkey,
            ["created_at"] = createdAt,
            ["kind"] = kind,
            ["tags"] = tags,
            ["content"] = content,
            ["sig"] = NostrEvents.SignId(key!, id),
        };
    }

    private static JsonElement J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement;

    private static WalletSetupState NoWallet => new(false, null, null, false, Array.Empty<string>(), "/tmp/config.json");

    private static (string AppPubkey, long CreatedAt) Connect(Rig rig, string? wallet = null, string? relayUrl = null)
    {
        var r = J(rig.Service.Connect(NoWallet, wallet, null, relayUrl, null));
        r.GetProperty("success").GetBoolean().Should().BeTrue();
        return (r.GetProperty("appPubkey").GetString()!, rig.Clock.Now.ToUnixTimeSeconds());
    }

    private static async Task<JsonElement> Status(Rig rig, int? wait = 0)
    {
        var o = await rig.Service.CheckPendingAsync(NoWallet, wait, CancellationToken.None);
        o.Should().NotBeNull();
        return J(o!);
    }

    private static string SecretFrom(string connectionString)
        => connectionString[(connectionString.IndexOf("secret=", StringComparison.Ordinal) + 7)..];

    // ── connect: links ──────────────────────────────────────────────────────

    [Fact]
    public void Connect_AlbyHub_ReturnsAnApprovalLinkWithOnlyThePublicKey()
    {
        var rig = NewRig();
        var json = JsonSerializer.Serialize(rig.Service.Connect(NoWallet, null, null, null, null));
        var r = J(rig.Service.Connect(NoWallet, null, null, null, null));

        r.GetProperty("status").GetString().Should().Be("pending");
        r.GetProperty("wallet").GetString().Should().Be("alby_hub");
        var pk = r.GetProperty("appPubkey").GetString()!;
        NostrEvents.IsHex(pk, 64).Should().BeTrue();

        r.GetProperty("approvalUrl").GetString().Should().Be(
            "https://my.albyhub.com/apps/new?name=Lightning%20Enable%20MCP&pubkey=" + pk
            + "&request_methods=pay_invoice%20get_balance%20get_info%20make_invoice%20lookup_invoice"
            + "&max_amount=10000000&budget_renewal=daily");
        r.GetProperty("requestedPermissions").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("pay_invoice", "get_balance", "get_info", "make_invoice", "lookup_invoice");
        r.GetProperty("dailyBudgetSats").GetInt32().Should().Be(10_000);
        r.GetProperty("expiresAt").GetString().Should().EndWith("Z");
        r.GetProperty("nextStep").GetString().Should().Contain("waitSeconds=60");
        r.GetProperty("note").GetString().Should().Contain("generated on this machine");
        json.Should().NotContain("secret=");
        rig.Service.HasPending.Should().BeTrue();
    }

    [Fact]
    public void Connect_Nwa_ReturnsAWalletAuthUriWithEncodedSpacesAndRelays()
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, "nwa", null, "wss://relay.example.com", 5_000));
        var pk = r.GetProperty("appPubkey").GetString()!;

        r.GetProperty("walletAuthUri").GetString().Should().Be(
            "nostr+walletauth://" + pk
            + "?request_methods=pay_invoice%20get_balance%20get_info%20make_invoice%20lookup_invoice"
            + "&name=Lightning%20Enable%20MCP&max_amount=5000000&budget_renewal=daily"
            + "&relay=wss%3A%2F%2Frelay.example.com&relay=wss%3A%2F%2Frelay.getalby.com%2Fv1");
        r.GetProperty("hint").GetString().Should().Contain("Alby Go");
        r.TryGetProperty("approvalUrl", out _).Should().BeFalse();
    }

    [Fact]
    public void Connect_Nwa_DefaultRelayIsTheAlbyV1Relay()
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, "nwa", null, null, null));
        r.GetProperty("walletAuthUri").GetString().Should().EndWith("&relay=wss%3A%2F%2Frelay.getalby.com%2Fv1");
    }

    [Theory]
    [InlineData("https://hub.example.com", "https://hub.example.com/apps/new?")]
    [InlineData("https://hub.example.com/", "https://hub.example.com/apps/new?")]
    [InlineData("https://hub.example.com/sub/", "https://hub.example.com/sub/apps/new?")]
    [InlineData("http://localhost:8080", "http://localhost:8080/apps/new?")]
    [InlineData("http://127.0.0.1:8080", "http://127.0.0.1:8080/apps/new?")]
    [InlineData("http://192.168.1.5:8080", "http://192.168.1.5:8080/apps/new?")]
    [InlineData("http://10.0.0.2", "http://10.0.0.2/apps/new?")]
    [InlineData("http://172.20.0.1", "http://172.20.0.1/apps/new?")]
    [InlineData("http://169.254.1.1", "http://169.254.1.1/apps/new?")]
    [InlineData("http://albyhub.local:8080", "http://albyhub.local:8080/apps/new?")]
    public void HubUrl_Accepted(string hub, string expectedPrefix)
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, null, hub, null, null));
        r.GetProperty("success").GetBoolean().Should().BeTrue();
        r.GetProperty("approvalUrl").GetString().Should().StartWith(expectedPrefix);
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("http://172.32.0.1")]
    [InlineData("http://8.8.8.8")]
    [InlineData("https://user:pw@hub.example.com")]
    [InlineData("https://hub.example.com/?x=1")]
    [InlineData("https://hub.example.com/#frag")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ftp://hub.example.com")]
    [InlineData("not a url")]
    public void HubUrl_Refused_AndNothingIsPending(string hub)
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, null, hub, null, null));
        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("error").GetString().Should().StartWith("hubUrl");
        rig.Service.HasPending.Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10_000_001)]
    public void Budget_OutOfRange_IsRefused(int sats)
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, null, null, null, sats));
        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("error").GetString().Should().Contain("dailyBudgetSats");
        rig.Service.HasPending.Should().BeFalse();
    }

    [Theory]
    [InlineData(1, "max_amount=1000&")]
    [InlineData(10_000_000, "max_amount=10000000000&")]
    public void Budget_IsEmittedInMillisats(int sats, string expected)
    {
        var rig = NewRig();
        var r = J(rig.Service.Connect(NoWallet, null, null, null, sats));
        r.GetProperty("approvalUrl").GetString().Should().Contain(expected);
    }

    [Fact]
    public void UnknownWallet_And_BadRelay_AreRefused()
    {
        var rig = NewRig();
        J(rig.Service.Connect(NoWallet, "phoenix", null, null, null)).GetProperty("error").GetString()
            .Should().Contain("alby_hub").And.Contain("nwa");
        J(rig.Service.Connect(NoWallet, null, null, "https://relay.example.com", null)).GetProperty("error").GetString()
            .Should().StartWith("relayUrl");
        J(rig.Service.Connect(NoWallet, "nwa", "https://hub.example.com", null, null)).GetProperty("success")
            .GetBoolean().Should().BeFalse();
        rig.Service.HasPending.Should().BeFalse();
    }

    [Fact]
    public void EnvironmentSelectedWallet_ConnectIsRefused_NothingPending()
    {
        var rig = NewRig();
        var env = new WalletSetupState(true, "NWC", "environment (NWC_CONNECTION_STRING)", true,
            new[] { "NWC" }, "/tmp/config.json");

        var r = J(rig.Service.Connect(env, null, null, null, null));

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("error").GetString().Should().Contain("NWC_CONNECTION_STRING").And.Contain("precedence");
        rig.Service.HasPending.Should().BeFalse();
    }

    [Fact]
    public void ConfigFileWalletThatOutranksNwc_IsReplacedWithAWarning()
    {
        var rig = NewRig();
        var lnd = new WalletSetupState(true, "LND", "config file (/tmp/config.json)", false,
            new[] { "LND" }, "/tmp/config.json");

        var r = J(rig.Service.Connect(lnd, null, null, null, null));

        r.GetProperty("success").GetBoolean().Should().BeTrue();
        r.GetProperty("replaces").GetString().Should().Be("LND");
        r.GetProperty("warning").GetString().Should().Contain("priority");
    }

    // ── status ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Status_NothingPending_ReturnsNull()
    {
        var rig = NewRig();
        (await rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Status_NoApprovalYet_StaysPendingWithTheSameLink_AndQueriesTheRightFilter()
    {
        var rig = NewRig();
        var connect = J(rig.Service.Connect(NoWallet, null, null, null, null));
        var (pk, createdAt) = (connect.GetProperty("appPubkey").GetString()!, rig.Clock.Now.ToUnixTimeSeconds());

        var r = await Status(rig);

        r.GetProperty("status").GetString().Should().Be("pending");
        r.GetProperty("approvalUrl").GetString().Should().Be(connect.GetProperty("approvalUrl").GetString());
        r.GetProperty("nextStep").GetString().Should().Contain("waitSeconds=60");

        rig.Relays.Queries.Select(q => q.Relay).Should().BeEquivalentTo(WalletConnectService.DefaultQueryRelays);
        var f = rig.Relays.Queries[0].Filter;
        f["kinds"]![0]!.GetValue<int>().Should().Be(13194);
        f["#p"]![0]!.GetValue<string>().Should().Be(pk);
        f["since"]!.GetValue<long>().Should().Be(createdAt - 120);
        f["limit"]!.GetValue<int>().Should().Be(10);
        rig.Relays.Queries.Should().OnlyContain(q => q.Timeout <= TimeSpan.FromSeconds(5));
        rig.Onboarding.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task Status_ApprovedWallet_IsProbedSavedAndReported()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay2.getalby.com", InfoEvent(WalletSecretA, pk, createdAt + 5));

        var json = JsonSerializer.Serialize(await rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None));
        var r = J(JsonNode.Parse(json)!);

        r.GetProperty("success").GetBoolean().Should().BeTrue();
        r.GetProperty("status").GetString().Should().Be("connected");
        r.GetProperty("saved").GetBoolean().Should().BeTrue();
        r.GetProperty("wallet").GetString().Should().Be("NWC");
        r.GetProperty("connectedVia").GetString().Should().Be("alby_hub");
        r.GetProperty("relay").GetString().Should().Be("wss://relay2.getalby.com");
        r.GetProperty("balanceSats").GetInt64().Should().Be(2_100);
        r.GetProperty("canPayL402").GetBoolean().Should().BeTrue();
        r.GetProperty("permittedMethods").EnumerateArray().Select(e => e.GetString()).Should().Contain("pay_invoice");
        r.GetProperty("restartRequired").GetBoolean().Should().BeTrue("no service provider was given to prove otherwise");
        r.GetProperty("nextStep").GetString().Should().Contain("Restart");

        var saved = rig.Onboarding.Saved.Should().ContainSingle().Subject;
        rig.Onboarding.Probed.Should().ContainSingle().Which.Should().Be(saved, "the probed string is the saved one");
        saved.Should().StartWith($"nostr+walletconnect://{WalletPubkey(WalletSecretA)}?relay=wss%3A%2F%2Frelay2.getalby.com&secret=");
        var secret = SecretFrom(saved);
        NostrEvents.IsHex(secret, 64).Should().BeTrue();
        NostrEvents.TryParseSecretKey(secret, out var appKey).Should().BeTrue();
        NostrEvents.XOnlyPubkeyHex(appKey!).Should().Be(pk, "the saved secret is the key behind the approved pubkey");

        json.Should().NotContain(secret).And.NotContain("secret=");
        rig.Service.HasPending.Should().BeFalse();
    }

    public static IEnumerable<object[]> BadEvents()
    {
        // (name, factory(appPubkey, createdAt))
        yield return new object[] { "wrong kind", (Func<string, long, JsonObject>)((pk, t) => InfoEvent(WalletSecretA, pk, t, kind: 23194)) };
        yield return new object[] { "missing p tag", (Func<string, long, JsonObject>)((pk, t) => InfoEvent(WalletSecretA, null, t)) };
        yield return new object[] { "wrong p tag", (Func<string, long, JsonObject>)((pk, t) => InfoEvent(WalletSecretA, WalletPubkey(WalletSecretB), t)) };
        yield return new object[] { "stale", (Func<string, long, JsonObject>)((pk, t) => InfoEvent(WalletSecretA, pk, t - 121)) };
        yield return new object[] { "tampered content", (Func<string, long, JsonObject>)((pk, t) =>
        {
            var e = InfoEvent(WalletSecretA, pk, t);
            e["content"] = "pay_invoice pay_keysend";
            return e;
        }) };
        yield return new object[] { "bad signature", (Func<string, long, JsonObject>)((pk, t) =>
        {
            var e = InfoEvent(WalletSecretA, pk, t);
            var sig = e["sig"]!.GetValue<string>();
            e["sig"] = (sig[0] == 'a' ? "b" : "a") + sig[1..];
            return e;
        }) };
        yield return new object[] { "uppercase pubkey", (Func<string, long, JsonObject>)((pk, t) =>
        {
            var e = InfoEvent(WalletSecretA, pk, t);
            e["pubkey"] = e["pubkey"]!.GetValue<string>().ToUpperInvariant();
            return e;
        }) };
    }

    [Theory]
    [MemberData(nameof(BadEvents))]
    public async Task Status_UntrustworthyInfoEvent_IsIgnored(string why, Func<string, long, JsonObject> make)
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", make(pk, createdAt));

        var r = await Status(rig);

        r.GetProperty("status").GetString().Should().Be("pending", why);
        rig.Onboarding.Probed.Should().BeEmpty(why);
        rig.Onboarding.Saved.Should().BeEmpty(why);
        rig.Service.HasPending.Should().BeTrue();
    }

    [Fact]
    public async Task Status_TwoDifferentWalletsAnswer_FailsClosed()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));
        rig.Relays.Add("wss://relay2.getalby.com", InfoEvent(WalletSecretB, pk, createdAt));

        var r = await Status(rig);

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("status").GetString().Should().Be("failed");
        r.GetProperty("error").GetString().Should().Contain("More than one wallet");
        rig.Onboarding.Probed.Should().BeEmpty();
        rig.Onboarding.Saved.Should().BeEmpty();
        rig.Service.HasPending.Should().BeFalse();
    }

    [Fact]
    public async Task Status_SameWalletOnSeveralRelays_IsOneWallet()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));
        rig.Relays.Add("wss://relay2.getalby.com", InfoEvent(WalletSecretA, pk, createdAt + 1));

        var r = await Status(rig);

        r.GetProperty("status").GetString().Should().Be("connected");
        r.GetProperty("relay").GetString().Should().Be("wss://relay.getalby.com", "the first listed relay wins");
    }

    [Fact]
    public async Task Status_ProbeFails_KeepsPendingAndRetriesLater_WithoutLeakingTheSecret()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));
        // A hostile/buggy probe error that quotes the connection string must not reach the result.
        rig.Onboarding.Probes.Enqueue(NwcProbeResult.Failed("PLACEHOLDER"));

        // First status: we need the secret to craft the hostile message, so peek via a dry run.
        var first = JsonSerializer.Serialize(await rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None));
        var cs = rig.Onboarding.Probed.Single();
        var secret = SecretFrom(cs);

        J(JsonNode.Parse(first)!).GetProperty("status").GetString().Should().Be("failed");
        rig.Onboarding.Saved.Should().BeEmpty();
        rig.Service.HasPending.Should().BeTrue("a failed probe can be retried until expiry");

        rig.Onboarding.Probes.Enqueue(NwcProbeResult.Failed($"relay refused {cs} (secret {secret})"));
        var second = JsonSerializer.Serialize(await rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None));
        var s = J(JsonNode.Parse(second)!);
        s.GetProperty("status").GetString().Should().Be("failed");
        s.GetProperty("stillPending").GetBoolean().Should().BeTrue();
        second.Should().NotContain(secret).And.NotContain("secret=" + secret[..8]);

        var third = J((await rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None))!);
        third.GetProperty("status").GetString().Should().Be("connected");
        rig.Onboarding.Saved.Should().ContainSingle().Which.Should().Be(cs);
    }

    [Fact]
    public async Task Status_AfterExpiry_IsExpiredAndCleared()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Clock.Now += TimeSpan.FromMinutes(15);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));

        var r = await Status(rig);

        r.GetProperty("status").GetString().Should().Be("expired");
        r.GetProperty("nextStep").GetString().Should().Contain("action=\\\"connect\\\"".Replace("\\\"", "\"")).And.Contain("delete");
        rig.Service.HasPending.Should().BeFalse();
        rig.Relays.Queries.Should().BeEmpty("an expired connection is never completed");
        rig.Onboarding.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task Status_WaitSeconds_PollsUntilTheWalletApproves()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt + 10));
        rig.Relays.ServeAfterPass = 2; // the event "appears" on the third pass

        var r = await Status(rig, wait: 60);

        r.GetProperty("status").GetString().Should().Be("connected");
        rig.Relays.Queries.Count.Should().Be(3 * WalletConnectService.DefaultQueryRelays.Count);
        rig.Clock.Slept.Should().Be(TimeSpan.FromSeconds(6), "two ~3 s pauses between three passes");
    }

    [Fact]
    public async Task Status_WaitSeconds_IsClampedTo120()
    {
        var rig = NewRig();
        Connect(rig);

        var r = await Status(rig, wait: 100_000);

        r.GetProperty("status").GetString().Should().Be("pending");
        rig.Clock.Slept.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(120));
        rig.Clock.Slept.Should().BeGreaterThan(TimeSpan.FromSeconds(100));
    }

    [Fact]
    public async Task Reconnect_ReplacesThePendingConnection()
    {
        var rig = NewRig();
        var (oldPk, createdAt) = Connect(rig);
        var (newPk, _) = Connect(rig);
        newPk.Should().NotBe(oldPk);

        // The wallet approves the OLD request: it must not complete the new one.
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, oldPk, createdAt));
        (await Status(rig)).GetProperty("status").GetString().Should().Be("pending");
        rig.Relays.Queries.Last().Filter["#p"]![0]!.GetValue<string>().Should().Be(newPk);
    }

    [Fact]
    public void Cancel_ClearsThePendingConnection()
    {
        var rig = NewRig();
        Connect(rig);

        J(rig.Service.Cancel()).GetProperty("cancelled").GetBoolean().Should().BeTrue();
        rig.Service.HasPending.Should().BeFalse();
        J(rig.Service.Cancel()).GetProperty("cancelled").GetBoolean().Should().BeFalse();
    }

    // ── through the tool ────────────────────────────────────────────────────

    [Fact]
    public async Task Tool_FullFlow_NoOutputEverCarriesTheSecret()
    {
        var rig = NewRig();
        var outputs = new List<string>();
        async Task<JsonElement> Call(string? action = null, int? wait = null, string? wallet = null)
        {
            var s = await SetupWalletTool.SetupWallet(action: action, wallet: wallet, waitSeconds: wait,
                onboarding: rig.Onboarding, walletConnect: rig.Service);
            outputs.Add(s);
            return JsonDocument.Parse(s).RootElement;
        }

        var connect = await Call("connect");
        var pk = connect.GetProperty("appPubkey").GetString()!;
        (await Call()).GetProperty("status").GetString().Should().Be("pending");
        await Call("cancel");
        await Call("connect", wallet: "nwa");
        pk = JsonDocument.Parse(outputs.Last()).RootElement.GetProperty("appPubkey").GetString()!;
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, rig.Clock.Now.ToUnixTimeSeconds()));
        rig.Onboarding.Probes.Enqueue(NwcProbeResult.Failed("no answer"));
        (await Call(wait: 0)).GetProperty("status").GetString().Should().Be("failed");
        (await Call("status", wait: 5)).GetProperty("status").GetString().Should().Be("connected");
        (await Call()).GetProperty("success").GetBoolean().Should().BeTrue(); // back to the report

        var secret = SecretFrom(rig.Onboarding.Saved.Single());
        outputs.Should().OnlyContain(o => !o.Contains(secret, StringComparison.OrdinalIgnoreCase));
        // The report's configFileShape documents "secret=<64-hex>"; no output may carry an actual value.
        outputs.Should().OnlyContain(o => !System.Text.RegularExpressions.Regex.IsMatch(o, "secret=[0-9a-fA-F]"));
    }

    [Fact]
    public async Task Tool_ConnectWithAPastedString_IsRefusedAndNothingHappens()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            action: "connect",
            nwcConnectionString: "nostr+walletconnect://0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                + "?relay=wss://relay.example.com&secret=fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
            onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        rig.Service.HasPending.Should().BeFalse();
        rig.Onboarding.Probed.Should().BeEmpty();
        rig.Onboarding.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task Tool_UnknownAction_ListsTheAllowedValues()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            action: "pair", onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("error").GetString().Should().Contain("status").And.Contain("connect").And.Contain("cancel");
    }

    [Fact]
    public async Task Tool_Report_PutsOneClickConnectFirst_AndMarksPasteAsTheFallback()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        var options = r.GetProperty("options").EnumerateArray().ToList();
        options[0].GetProperty("how").GetString().Should().Contain("action=\"connect\"");
        options[1].GetProperty("wallet").GetString().Should().Contain("fallback");
        options[1].GetProperty("then").GetString().Should().Contain("passes through this chat");
        r.GetProperty("nextStep").GetString().Should().Contain("action=\"connect\"");
    }

    [Fact]
    public async Task Tool_PastePath_CarriesTheSecurityNote()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            nwcConnectionString: "nostr+walletconnect://0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                + "?relay=wss://relay.example.com&secret=fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210",
            onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        r.GetProperty("success").GetBoolean().Should().BeTrue();
        r.GetProperty("security").GetString().Should().Contain("Prefer setup_wallet(action=\"connect\")");

        var bad = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            nwcConnectionString: "https://nope", onboarding: rig.Onboarding)).RootElement;
        bad.GetProperty("security").GetString().Should().Contain("puts the wallet secret in this conversation");
    }
}

/// <summary>
/// "No restart needed" is claimed only when PROVEN: these tests build the server's real wallet
/// registration (<see cref="WalletRegistration.AddWallet{TWallet}"/>, the same call
/// <c>Program</c> makes) over a real config file, save a connection string through the real
/// onboarding service, and resolve the wallet again the way the next tool call does.
/// </summary>
public class WalletConnectRestartTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "le-mcp-connect-" + Guid.NewGuid().ToString("N"));
    private string ConfigPath => Path.Combine(_dir, "config.json");

    private const string WalletPubkey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string NewConnection = "nostr+walletconnect://" + WalletPubkey
        + "?relay=wss%3A%2F%2Frelay.example.com&secret=fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    public WalletConnectRestartTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { File.Delete(ConfigPath); Directory.Delete(_dir); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private static bool EnvSelectsAWallet() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NWC_CONNECTION_STRING"));

    private ServiceProvider Build(Action<IServiceCollection> addWallet, out BudgetConfigurationService config)
    {
        config = new BudgetConfigurationService(ConfigPath);
        var services = new ServiceCollection();
        services.AddSingleton<IBudgetConfigurationService>(config);
        services.AddSingleton(Mock.Of<IReceiptService>());
        services.AddSingleton(Mock.Of<IBudgetService>());
        services.AddSingleton(Mock.Of<IOperationLedger>());
        addWallet(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void DefaultNwcRegistration_PicksUpTheSavedWalletWithoutARestart()
    {
        if (EnvSelectsAWallet()) return; // env beats config; this machine's env would mask the test

        using var sp = Build(s => WalletRegistration.AddWallet<NwcWalletService>(s), out var config);

        using (var before = sp.CreateScope())
        {
            before.ServiceProvider.GetRequiredService<IWalletService>().IsConfigured
                .Should().BeFalse("the server started with no wallet");
        }

        new WalletOnboardingService(config).SaveNwcConnectionString(NewConnection);

        using (var after = sp.CreateScope())
        {
            var wallet = after.ServiceProvider.GetRequiredService<IWalletService>();
            wallet.IsConfigured.Should().BeTrue("a freshly resolved wallet reads the reloaded config");
            wallet.ProviderName.Should().Be("NWC");
            after.ServiceProvider.GetRequiredService<NwcWalletService>().GetConfig()!.WalletPubkey
                .Should().Be(WalletPubkey);
        }

        var connect = new WalletConnectService(
            new WalletOnboardingService(config), Mock.Of<INostrRelayClient>(),
            sp.GetRequiredService<IServiceScopeFactory>());
        connect.RunningServerUses(WalletPubkey).Should().BeTrue();
        connect.RunningServerUses(new string('f', 64)).Should().BeFalse();
    }

    [Fact]
    public void ServerStartedOnAnotherWallet_StillNeedsARestart()
    {
        if (EnvSelectsAWallet()) return;

        var strike = new Mock<IWalletService>();
        strike.SetupGet(w => w.IsConfigured).Returns(true);
        strike.SetupGet(w => w.ProviderName).Returns("Strike");
        using var sp = Build(s => s.AddTransient(_ => strike.Object), out var config);

        new WalletOnboardingService(config).SaveNwcConnectionString(NewConnection);

        new WalletConnectService(new WalletOnboardingService(config), Mock.Of<INostrRelayClient>(),
                sp.GetRequiredService<IServiceScopeFactory>())
            .RunningServerUses(WalletPubkey).Should().BeFalse();
    }
}
