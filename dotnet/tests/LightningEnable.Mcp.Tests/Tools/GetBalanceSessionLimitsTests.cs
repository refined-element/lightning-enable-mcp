using System.Text.Json;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Issue #142: with USD limits configured, <c>get_balance</c> reported
/// <c>maxPerRequestSats</c> / <c>maxPerSessionSats</c> / <c>remainingBudgetSats</c> as 0 until
/// the first payment primed the USD-&gt;sats conversion. 0 reads as "no budget". The session
/// block must report the configured limits in their own currency, compute the sats
/// equivalents at read time, and on a price failure report null plus a reason — never 0.
///
/// <para>Reporting only: enforcement is pinned unchanged at the bottom of this file.</para>
///
/// <para>Mirrors <c>python/lightning-enable-mcp/tests/test_get_balance_session_limits.py</c>.</para>
/// </summary>
public class GetBalanceSessionLimitsTests
{
    // 1 USD <-> 1,000 sats (BTC = $100,000). Not a real rate — a round one.
    private const decimal BtcUsd = 100_000m;

    private sealed class FakePriceService : IPriceService
    {
        public bool Available { get; set; } = true;
        public int Calls { get; private set; }

        private void Guard()
        {
            Calls++;
            if (!Available)
            {
                throw new PriceUnavailableException("all price sources failed");
            }
        }

        public Task<decimal> GetBtcPriceAsync(CancellationToken cancellationToken = default)
        {
            Guard();
            return Task.FromResult(BtcUsd);
        }

        public Task<long> UsdToSatsAsync(decimal usd, CancellationToken cancellationToken = default)
        {
            Guard();
            return Task.FromResult((long)(usd * 1_000m));
        }

        public Task<decimal> SatsToUsdAsync(long sats, CancellationToken cancellationToken = default)
        {
            Guard();
            return Task.FromResult(sats / 1_000m);
        }

        public decimal GetCachedBtcPrice() => Available ? BtcUsd : 0m;

        public PriceSnapshot? GetLastSnapshot() => null;
    }

    /// <summary>A price source that never answers (until cancelled).</summary>
    private sealed class HangingPriceService : IPriceService
    {
        public async Task<decimal> GetBtcPriceAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return BtcUsd;
        }

        public async Task<long> UsdToSatsAsync(decimal usd, CancellationToken cancellationToken = default)
            => (long)(usd / await GetBtcPriceAsync(cancellationToken) * 100_000_000m);

        public async Task<decimal> SatsToUsdAsync(long sats, CancellationToken cancellationToken = default)
            => sats / 100_000_000m * await GetBtcPriceAsync(cancellationToken);

        public decimal GetCachedBtcPrice() => 0m;

        public PriceSnapshot? GetLastSnapshot() => null;
    }

    private sealed class FakeConfigService : IBudgetConfigurationService
    {
        public FakeConfigService(PaymentLimits limits, string currency = "USD")
        {
            Configuration = new UserBudgetConfiguration
            {
                Currency = currency,
                Limits = limits,
                Session = new SessionSettings
                {
                    RequireApprovalForFirstPayment = false,
                    CooldownSeconds = 0,
                },
            };
        }

        public UserBudgetConfiguration Configuration { get; }
        public string ConfigFilePath => "/tmp/config.json";
        public bool ConfigFileExists => true;
        public void Reload() { }
    }

    // The issue's configuration: currency USD, maxPerPayment $500, maxPerSession $100.
    private static PaymentLimits UsdLimits() => new() { MaxPerPayment = 500m, MaxPerSession = 100m };

    private static IWalletService NwcWallet()
    {
        var wallet = new Mock<IWalletService>();
        wallet.Setup(w => w.IsConfigured).Returns(true);
        wallet.Setup(w => w.ProviderName).Returns("NWC");
        wallet.Setup(w => w.GetBalanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NwcBalanceInfo { BalanceMsat = 50_000_000 });
        return wallet.Object;
    }

    private static async Task<JsonElement> SessionOf(IBudgetService budget)
    {
        var result = await GetBalanceTool.GetBalance(NwcWallet(), budget);
        var root = JsonDocument.Parse(result).RootElement;
        root.GetProperty("success").GetBoolean().Should().BeTrue();
        return root.GetProperty("session");
    }

    [Fact]
    public async Task FreshSession_UsdLimits_ReportsSatsEquivalents_NotZero()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());

        var session = await SessionOf(budget);

        // Before the fix these were all 0 until the first payment.
        session.GetProperty("maxPerRequestSats").GetInt64().Should().Be(500_000);
        session.GetProperty("maxPerSessionSats").GetInt64().Should().Be(100_000);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(100_000);
        session.GetProperty("spentSats").GetInt64().Should().Be(0);
        session.GetProperty("requestCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task FreshSession_UsdLimits_ReportsLimitsInConfiguredCurrency()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());

        var session = await SessionOf(budget);

        session.GetProperty("currency").GetString().Should().Be("USD");
        session.GetProperty("maxPerPaymentUsd").GetDecimal().Should().Be(500m);
        session.GetProperty("maxPerSessionUsd").GetDecimal().Should().Be(100m);
        session.GetProperty("spentUsd").GetDecimal().Should().Be(0m);
        session.GetProperty("remainingSessionUsd").GetDecimal().Should().Be(100m);
        session.GetProperty("satsEquivalentNote").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task PriceUnavailable_SatsFieldsAreNullWithReason_NeverZero_AndGetBalanceSucceeds()
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits()), new FakePriceService { Available = false });

        var session = await SessionOf(budget);

        session.GetProperty("maxPerRequestSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("maxPerSessionSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("remainingBudgetSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("satsEquivalentNote").GetString()
            .Should().Contain("not yet computed").And.Contain("BTC price unavailable");
        // The configured limits are still reported in their own currency.
        session.GetProperty("maxPerPaymentUsd").GetDecimal().Should().Be(500m);
        session.GetProperty("maxPerSessionUsd").GetDecimal().Should().Be(100m);
        // Nothing spent: remaining USD is known without a price.
        session.GetProperty("remainingSessionUsd").GetDecimal().Should().Be(100m);
    }

    [Fact]
    public async Task PriceLookupThatHangs_IsBounded_AndReportsNullWithReason()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new HangingPriceService())
        {
            ReportPriceTimeout = TimeSpan.FromMilliseconds(50),
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var session = await SessionOf(budget);
        sw.Stop();

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        session.GetProperty("maxPerRequestSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("satsEquivalentNote").GetString().Should().Contain("BTC price unavailable");
    }

    [Fact]
    public async Task SatsOnlyLimits_ReportSatsWithoutAPrice()
    {
        var limits = new PaymentLimits
        {
            MaxPerPayment = null,
            MaxPerSession = null,
            MaxPerPaymentSats = 2_500,
            MaxPerSessionSats = 40_000,
        };
        var price = new FakePriceService { Available = false };
        var budget = new BudgetService(new FakeConfigService(limits), price);

        var session = await SessionOf(budget);

        session.GetProperty("maxPerRequestSats").GetInt64().Should().Be(2_500);
        session.GetProperty("maxPerSessionSats").GetInt64().Should().Be(40_000);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(40_000);
        session.GetProperty("maxPerPaymentUsd").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("maxPerSessionUsd").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("satsEquivalentNote").ValueKind.Should().Be(JsonValueKind.Null);
        price.Calls.Should().Be(0, "no USD limit is configured, so no price lookup is needed");
    }

    [Fact]
    public async Task NoLimitsConfigured_ReportsNullWithReason_NotZero()
    {
        var limits = new PaymentLimits { MaxPerPayment = null, MaxPerSession = null };
        var budget = new BudgetService(new FakeConfigService(limits), new FakePriceService());

        var session = await SessionOf(budget);

        session.GetProperty("maxPerRequestSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("maxPerSessionSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("remainingBudgetSats").ValueKind.Should().Be(JsonValueKind.Null);
        session.GetProperty("satsEquivalentNote").GetString().Should().Contain("no limit configured");
    }

    [Fact]
    public async Task MixedLimits_ReportTheStricterCap()
    {
        // USD $500 = 500,000 sats per payment vs a 2,500-sat cap: the sats cap binds.
        // USD $100 = 100,000 sats per session vs 400,000: the USD cap binds.
        var limits = new PaymentLimits
        {
            MaxPerPayment = 500m,
            MaxPerSession = 100m,
            MaxPerPaymentSats = 2_500,
            MaxPerSessionSats = 400_000,
        };
        var budget = new BudgetService(new FakeConfigService(limits), new FakePriceService());

        var session = await SessionOf(budget);

        session.GetProperty("maxPerRequestSats").GetInt64().Should().Be(2_500);
        session.GetProperty("maxPerSessionSats").GetInt64().Should().Be(100_000);
    }

    [Fact]
    public async Task AfterSpend_RemainingReflectsSpendInBothCurrencies()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());
        budget.RecordSpend(30_000); // $30 at the fake rate

        var session = await SessionOf(budget);

        session.GetProperty("spentSats").GetInt64().Should().Be(30_000);
        session.GetProperty("spentUsd").GetDecimal().Should().Be(30m);
        session.GetProperty("remainingSessionUsd").GetDecimal().Should().Be(70m);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(70_000);
    }

    [Fact]
    public async Task RuntimeTightenCap_IsReflectedInTheReportedSatsCaps()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());
        (await budget.ConfigureBudgetAsync(1_000, 5_000)).Success.Should().BeTrue();

        var session = await SessionOf(budget);

        session.GetProperty("maxPerRequestSats").GetInt64().Should().Be(1_000);
        session.GetProperty("maxPerSessionSats").GetInt64().Should().Be(5_000);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(5_000);
    }

    // ---------------------------------------------------------------------------------
    // Enforcement is unchanged: #142 is a reporting fix. A get_balance call must neither
    // loosen nor tighten what the budget gate decides, and must not prime its cache.
    // ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(50_000L)]   // $50: within both caps
    [InlineData(100_001L)]  // just over the $100 session cap
    [InlineData(600_000L)]  // over the $500 per-payment cap
    public async Task Enforcement_IsIdenticalWithOrWithoutAGetBalanceCall(long amountSats)
    {
        var untouched = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());
        var afterBalance = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());

        await SessionOf(afterBalance);

        var expected = await untouched.CheckApprovalLevelAsync(amountSats);
        var actual = await afterBalance.CheckApprovalLevelAsync(amountSats);

        actual.Level.Should().Be(expected.Level);
        actual.DenialReason.Should().Be(expected.DenialReason);
    }

    [Fact]
    public async Task Enforcement_OverTheUsdSessionCapIsStillDenied_AfterGetBalance()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());
        await SessionOf(budget);

        var result = await budget.CheckApprovalLevelAsync(100_001);

        result.Level.Should().Be(ApprovalLevel.Deny);
    }

    [Fact]
    public async Task GetBalance_DoesNotMutateBudgetState()
    {
        var budget = new BudgetService(new FakeConfigService(UsdLimits()), new FakePriceService());
        var before = budget.GetConfig();
        var capsBefore = budget.GetEffectiveCaps();

        await SessionOf(budget);

        var after = budget.GetConfig();
        var capsAfter = budget.GetEffectiveCaps();
        after.MaxSatsPerRequest.Should().Be(before.MaxSatsPerRequest);
        after.MaxSatsPerSession.Should().Be(before.MaxSatsPerSession);
        after.SessionSpent.Should().Be(before.SessionSpent);
        after.RequestCount.Should().Be(before.RequestCount);
        capsAfter.Should().BeEquivalentTo(capsBefore);
    }

    // ---------------------------------------------------------------------------------
    // Review of PR #144: the report must agree with the reservation gate.
    // ---------------------------------------------------------------------------------

    /// <summary>The REAL conversions: UsdToSats rounds up, SatsToUsd rounds to cents.</summary>
    private sealed class RealRoundingPriceService : IPriceService
    {
        private readonly decimal _price;

        public RealRoundingPriceService(decimal price) => _price = price;

        public Task<decimal> GetBtcPriceAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_price);

        public Task<long> UsdToSatsAsync(decimal usd, CancellationToken cancellationToken = default)
            => Task.FromResult((long)Math.Ceiling(usd / _price * 100_000_000m));

        public Task<decimal> SatsToUsdAsync(long sats, CancellationToken cancellationToken = default)
            => Task.FromResult(Math.Round(sats / 100_000_000m * _price, 2));

        public decimal GetCachedBtcPrice() => _price;

        public PriceSnapshot? GetLastSnapshot() => null;
    }

    private static async Task PayAsync(BudgetService budget, long sats)
    {
        var r = await budget.TryReserveAsync(sats);
        r.Success.Should().BeTrue(r.DenialReason);
        budget.CommitReservation(r.ReservationId!, sats);
    }

    [Fact]
    public async Task ManySmallPayments_AreCounted()
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits()), new RealRoundingPriceService(100_000m));
        for (var i = 0; i < 4_000; i++)
        {
            await PayAsync(budget, 4);
        }

        var session = await SessionOf(budget);

        session.GetProperty("spentSats").GetInt64().Should().Be(16_000);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(84_000);
        session.GetProperty("spentUsd").GetDecimal().Should().Be(16m);
        session.GetProperty("remainingSessionUsd").GetDecimal().Should().Be(84m);
    }

    [Fact]
    public async Task ASubCentPayment_IsNotRoundedAway()
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits()), new RealRoundingPriceService(100_000m));
        await PayAsync(budget, 4);

        var session = await SessionOf(budget);

        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(99_996);
    }

    [Fact]
    public async Task InFlightReservations_AreSubtracted()
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits()), new RealRoundingPriceService(100_000m));
        (await budget.TryReserveAsync(10_000)).Success.Should().BeTrue(); // not committed

        var session = await SessionOf(budget);

        session.GetProperty("spentSats").GetInt64().Should().Be(0);
        session.GetProperty("spentUsd").GetDecimal().Should().Be(0m);
        session.GetProperty("remainingBudgetSats").GetInt64().Should().Be(90_000);
        session.GetProperty("remainingSessionUsd").GetDecimal().Should().Be(90m);
    }

    [Theory]
    [InlineData("100000")]
    [InlineData("97531.17")]
    public async Task Remaining_IsExactlyWhatTryReserveWillAllow(string btcUsd)
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits()),
            new RealRoundingPriceService(decimal.Parse(btcUsd, System.Globalization.CultureInfo.InvariantCulture)));
        for (var i = 0; i < 250; i++)
        {
            await PayAsync(budget, 7);
        }
        await PayAsync(budget, 12_345);
        (await budget.TryReserveAsync(3_333)).Success.Should().BeTrue();

        var session = await SessionOf(budget);
        var remaining = session.GetProperty("remainingBudgetSats").GetInt64();
        remaining.Should().BePositive();

        (await budget.TryReserveAsync(remaining + 1)).Success.Should().BeFalse();
        var exact = await budget.TryReserveAsync(remaining);
        exact.Success.Should().BeTrue(exact.DenialReason);
    }

    [Fact]
    public async Task BlankCurrency_FallsBackToUsd()
    {
        var budget = new BudgetService(
            new FakeConfigService(UsdLimits(), currency: "   "), new FakePriceService());

        var session = await SessionOf(budget);

        session.GetProperty("currency").GetString().Should().Be("USD");
    }
}
