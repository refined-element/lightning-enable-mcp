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

        /// <summary>When set, the probe blocks on it (after signalling <see cref="Entered"/>).</summary>
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<NwcProbeResult> ProbeNwcAsync(string connectionString, CancellationToken ct = default)
        {
            Probed.Add(connectionString);
            Entered.TrySetResult();
            if (Gate != null) await Gate.Task;
            return Probes.Count > 0 ? Probes.Dequeue() : DefaultProbe;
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

    private sealed record Rig(
        WalletConnectService Service, RecordingOnboarding Onboarding, FakeRelays Relays, Clock Clock,
        Dictionary<string, string?> Env);

    private static Rig NewRig(IServiceScopeFactory? scopes = null)
    {
        var onboarding = new RecordingOnboarding();
        var relays = new FakeRelays();
        var clock = new Clock();
        var env = new Dictionary<string, string?>();
        var service = new WalletConnectService(onboarding, relays, scopes, () => clock.Now, clock.Delay,
            name => env.TryGetValue(name, out var v) ? v : null);
        return new Rig(service, onboarding, relays, clock, env);
    }

    private static string WalletPubkey(string secretHex)
    {
        NostrEvents.TryParseSecretKey(secretHex, out var key).Should().BeTrue();
        return NostrEvents.XOnlyPubkeyHex(key!);
    }

    /// <summary>A real, signed NIP-47 info event, optionally mangled AFTER signing.</summary>
    private static JsonObject InfoEvent(
        string walletSecret, string? pTag, long createdAt, int kind = 13194,
        string content = "pay_invoice get_balance get_info make_invoice lookup_invoice",
        bool upperPubkey = false)
    {
        NostrEvents.TryParseSecretKey(walletSecret, out var key).Should().BeTrue();
        var pubkey = NostrEvents.XOnlyPubkeyHex(key!);
        // Uppercase hex names the same key, so the id (computed over the uppercase string) and
        // the signature stay VALID: only the lowercase rule can reject it.
        if (upperPubkey) pubkey = pubkey.ToUpperInvariant();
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
        // Alby Go reads walletauth links only from Send; its connect screen wants a secret.
        r.GetProperty("hint").GetString().Should().Contain("in Alby Go: Send")
            .And.NotContain("connect screen");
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
        yield return new object[] { "uppercase pubkey (validly signed)", (Func<string, long, JsonObject>)((pk, t) =>
            InfoEvent(WalletSecretA, pk, t, upperPubkey: true)) };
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

    // ── review fixes (PR #143) ──────────────────────────────────────────────

    [Fact]
    public void UppercasePubkeyEvent_PassesSignatureVerification_SoTheLowercaseRuleIsWhatRejectsIt()
    {
        var ev = InfoEvent(WalletSecretA, new string('a', 64), 1_800_000_000, upperPubkey: true);
        NostrEvents.Verify(ev).Should().BeTrue("the fixture must reach the lowercase check");
        WalletConnectService.IsAcceptableInfoEvent(ev, new string('a', 64), 0, out _, out _).Should().BeFalse();
    }

    [Fact]
    public async Task CancelDuringProbe_SavesNothing()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt + 5));
        rig.Onboarding.Gate = new TaskCompletionSource();

        var inFlight = rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None);
        await rig.Onboarding.Entered.Task;
        J(rig.Service.Cancel()).GetProperty("cancelled").GetBoolean().Should().BeTrue();
        rig.Onboarding.Gate.SetResult();
        var r = J((await inFlight)!);

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("status").GetString().Should().Be("cancelled");
        r.GetProperty("error").GetString().Should().Be(
            "The connection request was cancelled or replaced while it was being checked. Nothing was saved.");
        rig.Onboarding.Saved.Should().BeEmpty("the connection was cancelled before the save");
        r.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(new[] { "success", "status", "saved", "error" });
        rig.Service.HasPending.Should().BeFalse();
    }

    [Fact]
    public async Task CancelDuringTheWait_ReturnsCancelledAndSavesNothing()
    {
        var onboarding = new RecordingOnboarding();
        var relays = new FakeRelays { ServeAfterPass = 1 }; // the approval shows up on the second pass
        var clock = new Clock();
        WalletConnectService? service = null;
        // The human cancels while the status call is waiting between passes.
        service = new WalletConnectService(onboarding, relays, null, () => clock.Now,
            (d, ct) => { clock.Now += d; service!.Cancel(); return Task.CompletedTask; },
            _ => null);
        var pk = J(service.Connect(NoWallet, null, null, null, null)).GetProperty("appPubkey").GetString()!;
        relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, clock.Now.ToUnixTimeSeconds()));

        var r = J((await service.CheckPendingAsync(NoWallet, 30, CancellationToken.None))!);

        r.GetProperty("status").GetString().Should().Be("cancelled");
        r.GetProperty("error").GetString().Should().Be(WalletConnectService.CancelledWhileCheckingError);
        onboarding.Probed.Should().BeEmpty();
        onboarding.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task ReconnectDuringProbe_SavesNothing_AndKeepsTheNewPendingConnection()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt + 5));
        rig.Onboarding.Gate = new TaskCompletionSource();

        var inFlight = rig.Service.CheckPendingAsync(NoWallet, 0, CancellationToken.None);
        await rig.Onboarding.Entered.Task;
        var (newPk, _) = Connect(rig);
        rig.Onboarding.Gate.SetResult();
        var r = J((await inFlight)!);

        r.GetProperty("status").GetString().Should().Be("cancelled");
        rig.Onboarding.Saved.Should().BeEmpty();
        rig.Service.HasPending.Should().BeTrue("the replacement connection is still pending");
        newPk.Should().NotBe(pk);
    }

    [Fact]
    public void EnvNwcString_RefusesConnect_EvenWhenAnotherWalletWins()
    {
        // NWC_CONNECTION_STRING beats wallets.nwcConnectionString, so a saved string would be
        // shadowed even when the winner (here LND from the config file) is not from the env.
        var rig = NewRig();
        rig.Env["NWC_CONNECTION_STRING"] = "nostr+walletconnect://x";
        var lnd = new WalletSetupState(true, "LND", "config file (/tmp/config.json)", false,
            new[] { "LND", "NWC" }, "/tmp/config.json");

        var r = J(rig.Service.Connect(lnd, null, null, null, null));

        r.GetProperty("success").GetBoolean().Should().BeFalse();
        r.GetProperty("error").GetString().Should().Contain("NWC_CONNECTION_STRING");
        rig.Service.HasPending.Should().BeFalse();
    }

    [Fact]
    public void UnexpandedEnvNwcString_DoesNotRefuse()
    {
        var rig = NewRig();
        rig.Env["NWC_CONNECTION_STRING"] = "${user_config.nwc_connection_string}";
        J(rig.Service.Connect(NoWallet, null, null, null, null)).GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task EnvNwcString_RefusesTheSaveAtStatus()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));
        rig.Env["NWC_CONNECTION_STRING"] = "nostr+walletconnect://x";

        var r = await Status(rig);

        r.GetProperty("status").GetString().Should().Be("failed");
        r.GetProperty("error").GetString().Should().Contain("NWC_CONNECTION_STRING");
        rig.Onboarding.Saved.Should().BeEmpty();
    }

    private const string PriorityFix =
        "Set wallets.priority to \"nwc\" in the config file (or WALLET_PRIORITY=nwc), or remove the {0} "
        + "credentials, so the new wallet is used.";

    [Theory]
    [InlineData("Strike")]
    [InlineData("OpenNode")]
    public void StrikeOrOpenNodeOnly_NoPriorityWarning_BecauseNwcOutranksThem(string provider)
    {
        var rig = NewRig();
        var state = new WalletSetupState(true, provider, "config file (/tmp/config.json)", false,
            new[] { provider }, "/tmp/config.json");

        var r = J(rig.Service.Connect(state, null, null, null, null));

        r.GetProperty("replaces").GetString().Should().Be(provider);
        r.TryGetProperty("warning", out _).Should().BeFalse();
    }

    [Fact]
    public void LndUnderTheDefaultOrder_Warns()
    {
        var rig = NewRig();
        var state = new WalletSetupState(true, "LND", "config file (/tmp/config.json)", false,
            new[] { "LND" }, "/tmp/config.json");

        var r = J(rig.Service.Connect(state, null, null, null, null));

        r.GetProperty("warning").GetString().Should().Be(
            "LND is configured and outranks NWC, so the server would keep using LND. " + string.Format(PriorityFix, "LND"));
    }

    [Fact]
    public void ExplicitPriorityNamingStrike_Warns()
    {
        var rig = NewRig();
        var state = new WalletSetupState(true, "Strike", "config file (/tmp/config.json)", false,
            new[] { "Strike" }, "/tmp/config.json", Priority: "strike");

        var r = J(rig.Service.Connect(state, null, null, null, null));

        r.GetProperty("warning").GetString().Should().EndWith(string.Format(PriorityFix, "Strike"));
    }

    [Fact]
    public void ExplicitNwcPriority_DoesNotWarnEvenWithLnd()
    {
        var rig = NewRig();
        var state = new WalletSetupState(true, "LND", "config file (/tmp/config.json)", false,
            new[] { "LND" }, "/tmp/config.json", Priority: "nwc");

        J(rig.Service.Connect(state, null, null, null, null)).TryGetProperty("warning", out _).Should().BeFalse();
    }

    [Fact]
    public void NwcInTheConfigFile_GetsTheReplacesNote_EvenWhenItDoesNotWin()
    {
        var rig = NewRig();
        var state = new WalletSetupState(true, "LND", "config file (/tmp/config.json)", false,
            new[] { "LND", "NWC" }, "/tmp/config.json");

        J(rig.Service.Connect(state, null, null, null, null)).GetProperty("replacesNote").GetString()
            .Should().Contain("replaces the NWC connection string");
    }

    [Fact]
    public async Task Connected_NamesTheWalletPubkey_AndAsksToConfirmWithTheUser()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt));

        var r = await Status(rig);

        r.GetProperty("walletPubkey").GetString().Should().Be(WalletPubkey(WalletSecretA));
        r.GetProperty("confirmWithUser").GetString().Should().Be(
            "Confirm with the user that the wallet name and balance above match the wallet they approved "
            + "this connection in. If they do not, remove wallets.nwcConnectionString from the config file "
            + "and delete the \"Lightning Enable MCP\" connection in that wallet.");
    }

    [Fact]
    public async Task PermittedMethods_AreSanitized()
    {
        var rig = NewRig();
        var (pk, createdAt) = Connect(rig);
        var junk = string.Join(' ', Enumerable.Range(0, 100).Select(i => "m" + i))
            + " pay_invoice <script> " + new string('x', 65) + " ok-not";
        rig.Relays.Add("wss://relay.getalby.com", InfoEvent(WalletSecretA, pk, createdAt, content: "pay_invoice bad!tok " + junk));

        var r = await Status(rig);

        var methods = r.GetProperty("permittedMethods").EnumerateArray().Select(e => e.GetString()!).ToList();
        methods.Count.Should().BeLessThanOrEqualTo(32);
        methods.Should().OnlyContain(m => System.Text.RegularExpressions.Regex.IsMatch(m, "^[A-Za-z0-9_]{1,64}$"));
        methods[0].Should().Be("pay_invoice");
    }

    [Fact]
    public void InfoEventSignedByOurOwnAppKey_IsIgnored()
    {
        // Anyone holding the app key (us) could otherwise "approve" its own request.
        var ownPk = WalletPubkey(WalletSecretA);
        WalletConnectService.IsAcceptableInfoEvent(InfoEvent(WalletSecretA, ownPk, 1_800_000_000), ownPk, 0, out _, out _)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData("http://[fd00::1]:8080", true)]
    [InlineData("http://[fc12:3456::1]", true)]
    [InlineData("http://[::ffff:192.168.1.5]:8080", true)]
    [InlineData("http://[::ffff:127.0.0.1]", true)]
    [InlineData("http://[::ffff:8.8.8.8]", false)]
    [InlineData("http://[2001:db8::1]", false)]
    [InlineData("https://hub.example.com\\evil", false)]
    [InlineData("https://hub.example.com/a\\b", false)]
    public void HubUrl_LocalHostParity(string hub, bool ok)
    {
        var rig = NewRig();
        J(rig.Service.Connect(NoWallet, null, hub, null, null)).GetProperty("success").GetBoolean().Should().Be(ok, hub);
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
        r.GetProperty("nextStep").GetString().Should().Contain("action=\"connect\"");
    }

    [Fact]
    public async Task Tool_Report_ManualRoute_IsThePersonSettingTheVariable_NeverPastingIntoChat()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        var manual = r.GetProperty("options").EnumerateArray().ToList()[1];
        var text = manual.GetProperty("how").GetString() + " " + manual.GetProperty("then").GetString();
        text.Should().Contain("NWC_CONNECTION_STRING");
        text.Should().NotContain("setup_wallet with nwcConnectionString", "the agent must not steer a secret into chat");
        text.ToLowerInvariant().Should().Contain("not paste").And.Contain("chat");
        text.ToLowerInvariant().Should().Contain("restart");
    }

    [Fact]
    public async Task Tool_ConnectUnavailable_PointsAtTheVariable_NotAtPastingTheString()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            action: "connect", onboarding: rig.Onboarding, walletConnect: null)).RootElement;

        var hint = r.GetProperty("hint").GetString()!;
        hint.Should().NotContain("Pass nwcConnectionString instead");
        hint.Should().Contain("NWC_CONNECTION_STRING");
    }

    [Fact]
    public async Task Tool_CombinedArguments_HintNeverSuggestsPastingTheString()
    {
        var rig = NewRig();
        var r = JsonDocument.Parse(await SetupWalletTool.SetupWallet(
            action: "connect", nwcConnectionString: "nostr+walletconnect://test-input",
            onboarding: rig.Onboarding, walletConnect: rig.Service)).RootElement;

        r.GetProperty("hint").GetString().Should().NotContain("pass only nwcConnectionString");
    }

    [Fact]
    public async Task Tool_ProbeAndSaveErrors_NeverEchoTheConnectionStringOrItsSecret()
    {
        var secret = "ab" + new string('7', 62);
        var connection = "nostr+walletconnect://" + new string('c', 64) + "?relay=wss%3A%2F%2Frelay.example.com&secret=" + secret;

        var rig = NewRig();
        rig.Onboarding.Probes.Enqueue(NwcProbeResult.Failed("relay refused " + connection + " (secret " + secret + ")"));
        var probe = await SetupWalletTool.SetupWallet(
            nwcConnectionString: connection, onboarding: rig.Onboarding, walletConnect: rig.Service);
        probe.Should().NotContain(connection).And.NotContain(secret);

        var throwing = new ThrowingSaveOnboarding("could not write " + connection + " secret=" + secret);
        var save = await SetupWalletTool.SetupWallet(
            nwcConnectionString: connection, onboarding: throwing, walletConnect: null);
        JsonDocument.Parse(save).RootElement.GetProperty("saved").GetBoolean().Should().BeFalse();
        save.Should().NotContain(connection).And.NotContain(secret);
    }

    [Fact]
    public async Task B8_Tool_ProbeError_EchoingTheSecretInAnotherCase_IsScrubbed()
    {
        var secret = "ab" + new string('e', 62);
        var connection = "nostr+walletconnect://" + new string('c', 64) + "?relay=wss%3A%2F%2Frelay.example.com&secret=" + secret;

        var rig = NewRig();
        rig.Onboarding.Probes.Enqueue(NwcProbeResult.Failed("relay refused key " + secret.ToUpperInvariant()));
        var probe = await SetupWalletTool.SetupWallet(
            nwcConnectionString: connection, onboarding: rig.Onboarding, walletConnect: rig.Service);

        probe.Should().NotContainEquivalentOf(secret);
    }

    private sealed class ThrowingSaveOnboarding(string message) : IWalletOnboardingService
    {
        public WalletSetupState Describe() => new(false, null, null, false, Array.Empty<string>(), "/tmp/config.json");
        public string? ResolveOwnNwcConnectionString() => null;
        public Task<NwcProbeResult> ProbeNwcAsync(string connectionString, CancellationToken ct = default) =>
            Task.FromResult(new NwcProbeResult(true, null, new[] { "pay_invoice" }, 1, "test hub"));
        public void SaveNwcConnectionString(string connectionString) => throw new IOException(message);
    }

    [Fact]
    public async Task AdvertisedConnectionStringArguments_SayDirectConfigurationOnly_AndNeverAskInChat()
    {
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var tools = await host.AdvertisedToolsAsync();
        foreach (var name in new[] { "setup_wallet", "l402_producer" })
        {
            var description = tools.Single(t => t.Name == name).JsonSchema
                .GetProperty("properties").GetProperty("nwcConnectionString").GetProperty("description").GetString()!;
            description.Should().Contain("direct configuration", name);
            description.Should().Contain("never ask", name);
        }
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
[Collection(ProcessEnvironmentCollection.Name)] // reads NWC_CONNECTION_STRING process-wide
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
