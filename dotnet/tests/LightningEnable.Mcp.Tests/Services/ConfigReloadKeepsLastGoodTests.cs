using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// Round 5, item 2: config.json becoming unreadable AFTER a good load must never loosen
/// anything. A reload that cannot parse (or read, or find) the file keeps the last
/// successfully loaded configuration whole: sats limits, USD limits, tiers, the first-payment
/// approval, the confirmation TTL, the wallet section and the API key. One warning names the
/// file, never its contents.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)] // the sats-limit env vars override the file
public class ConfigReloadKeepsLastGoodTests : IDisposable
{
    private static readonly string[] SatsEnv =
    {
        BudgetConfigurationService.MaxPerPaymentSatsEnvVar,
        BudgetConfigurationService.MaxPerSessionSatsEnvVar,
        BudgetConfigurationService.AutoApproveSatsEnvVar,
    };

    private readonly string _dir;
    private readonly string _path;
    private readonly Dictionary<string, string?> _savedEnv = new();

    private const string GoodConfig = """
        {
          "currency": "USD",
          "tiers": { "autoApprove": 0.05, "logAndApprove": 0.5, "formConfirm": 2, "urlConfirm": 20 },
          "limits": { "maxPerPayment": 3, "maxPerSession": 7, "maxPerPaymentSats": 1500, "maxPerSessionSats": 4000, "autoApproveSats": 50 },
          "session": { "requireApprovalForFirstPayment": true, "cooldownSeconds": 5 },
          "confirmation": { "ttlSeconds": 120 },
          "wallets": { "priority": "lnd", "nwcConnectionString": "test-input-nwc-not-a-connection" },
          "lightningEnableApiKey": "test-input-config-key-0001"
        }
        """;

    // The unparseable content carries a marker that must never appear in the warning.
    private const string Marker = "fixture-string-unparseable-marker";

    public ConfigReloadKeepsLastGoodTests()
    {
        foreach (var name in SatsEnv)
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        _dir = Path.Combine(Path.GetTempPath(), "le-reload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "config.json");
        File.WriteAllText(_path, GoodConfig);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv) Environment.SetEnvironmentVariable(name, value);
        try { File.Delete(_path); } catch { }
        try { Directory.Delete(_dir); } catch { }
    }

    private (BudgetConfigurationService Service, List<string> Warnings) Load()
    {
        var warnings = new List<string>();
        var service = new BudgetConfigurationService(_path, warnings.Add);
        return (service, warnings);
    }

    private static void AssertSameAsGood(UserBudgetConfiguration c)
    {
        Assert.Equal(1500, c.Limits.MaxPerPaymentSats);
        Assert.Equal(4000, c.Limits.MaxPerSessionSats);
        Assert.Equal(50, c.Limits.AutoApproveSats);
        Assert.Equal(3m, c.Limits.MaxPerPayment);
        Assert.Equal(7m, c.Limits.MaxPerSession);
        Assert.Equal(0.05m, c.Tiers.AutoApprove);
        Assert.Equal(2m, c.Tiers.FormConfirm);
        Assert.True(c.Session.RequireApprovalForFirstPayment);
        Assert.Equal(5, c.Session.CooldownSeconds);
        Assert.Equal(120, c.Confirmation?.TtlSeconds);
        Assert.Equal("lnd", c.Wallets?.Priority);
        Assert.Equal("test-input-nwc-not-a-connection", c.Wallets?.NwcConnectionString);
        Assert.Equal("test-input-config-key-0001", c.LightningEnableApiKey);
    }

    public static IEnumerable<object[]> BrokenContents() => new[]
    {
        new object[] { "{ \"limits\": { \"maxPerPaymentSats\": " + Marker },
        new object[] { "null" },
        new object[] { Marker + " not json at all" },
        new object[] { "[1, 2, 3]" },
    };

    [Theory]
    [MemberData(nameof(BrokenContents))]
    public void AnUnparseableReload_KeepsTheLastGoodConfiguration(string broken)
    {
        var (service, warnings) = Load();
        AssertSameAsGood(service.Configuration);
        warnings.Clear();

        File.WriteAllText(_path, broken);
        service.Reload();

        AssertSameAsGood(service.Configuration);
        var warning = Assert.Single(warnings);
        Assert.Contains(_path, warning);
        Assert.DoesNotContain(Marker, warning);
        Assert.DoesNotContain("maxPerPaymentSats", warning);
    }

    [Fact]
    public void ARepeatedUnparseableReload_WarnsEachTime_AndStillKeepsTheLimits()
    {
        var (service, warnings) = Load();
        warnings.Clear();
        File.WriteAllText(_path, "{ broken " + Marker);

        service.Reload();
        service.Reload();

        AssertSameAsGood(service.Configuration);
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.DoesNotContain(Marker, w));
    }

    [Fact]
    public void AFileRemovedAfterStartup_KeepsTheLastGoodConfiguration_AndCreatesNoDefaultFile()
    {
        var (service, warnings) = Load();
        warnings.Clear();
        File.Delete(_path);

        service.Reload();

        AssertSameAsGood(service.Configuration);
        Assert.False(File.Exists(_path), "a default file would loosen the limits on the next reload");
        Assert.Contains(_path, Assert.Single(warnings));
    }

    [Fact]
    public void AGoodReload_AfterABadOne_TakesTheNewValues()
    {
        var (service, _) = Load();
        File.WriteAllText(_path, "{ broken");
        service.Reload();

        File.WriteAllText(_path, GoodConfig.Replace("1500", "900"));
        service.Reload();

        Assert.Equal(900, service.Configuration.Limits.MaxPerPaymentSats);
    }

    [Fact]
    public void AnUnparseableFileAtStartup_StillUsesTheDefaults()
    {
        File.WriteAllText(_path, "{ broken " + Marker);
        var (service, warnings) = Load();

        Assert.Null(service.Configuration.Limits.MaxPerPaymentSats);
        Assert.Equal(500m, service.Configuration.Limits.MaxPerPayment);
        Assert.Equal(100m, service.Configuration.Limits.MaxPerSession);
        Assert.True(service.Configuration.Session.RequireApprovalForFirstPayment);
        Assert.All(warnings, w => Assert.DoesNotContain(Marker, w));
    }

    [Fact]
    public async Task AfterAnUnparseableReload_ASatsBudgetedPayment_IsStillDecidedBySatsLimits_WithNoPriceFeed()
    {
        // Sats limits only: the budget needs no price feed at all.
        File.WriteAllText(_path, """
            { "limits": { "maxPerPayment": null, "maxPerSession": null, "maxPerPaymentSats": 1500, "maxPerSessionSats": 4000 },
              "session": { "requireApprovalForFirstPayment": false, "cooldownSeconds": 0 } }
            """);
        var (service, _) = Load();
        Assert.Equal(1500, service.Configuration.Limits.MaxPerPaymentSats);
        var budget = new BudgetService(service, new NoPriceService());

        File.WriteAllText(_path, "{ broken");
        service.Reload();

        var withinCap = await budget.TryReserveAsync(1000);
        Assert.True(withinCap.Success, withinCap.DenialReason);
        budget.ReleaseReservation(withinCap.ReservationId!);

        var overCap = await budget.TryReserveAsync(1501);
        Assert.False(overCap.Success);
    }

    private sealed class NoPriceService : IPriceService
    {
        public Task<decimal> GetBtcPriceAsync(CancellationToken cancellationToken = default) =>
            throw new PriceUnavailableException("no price feed in this test");
        public Task<long> UsdToSatsAsync(decimal usd, CancellationToken cancellationToken = default) =>
            throw new PriceUnavailableException("no price feed in this test");
        public Task<decimal> SatsToUsdAsync(long sats, CancellationToken cancellationToken = default) =>
            throw new PriceUnavailableException("no price feed in this test");
        public decimal GetCachedBtcPrice() => 0m;
        public PriceSnapshot? GetLastSnapshot() => null;
    }
}
