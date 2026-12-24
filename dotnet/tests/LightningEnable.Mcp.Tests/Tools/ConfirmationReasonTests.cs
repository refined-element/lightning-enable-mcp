using System.Text.Json;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Issue #154: with the default configuration (session.requireApprovalForFirstPayment: true) the
/// first payment of a server session needs a confirmation code whatever the amount. The tool result
/// and the console line used to call that "above the auto-approve threshold" and print a sub-cent
/// amount as "$0.00". The budget service now reports why (ConfirmationReason), the paying tools word
/// their message and console line from it, add confirmationReason to the result, and print an
/// amount under one cent as "under $0.01". Mocks only; no network, no payment.
/// </summary>
public class ConfirmationReasonTests
{
    private const string FirstRule = "first payment of this session";
    private const string Setting = "session.requireApprovalForFirstPayment";
    private const string Threshold = "auto-approve threshold";

    // ── The budget service reports why ──────────────────────────────────────────────────

    private static BudgetService RealBudget(bool firstPaymentRule = true)
    {
        var config = new Mock<IBudgetConfigurationService>();
        config.Setup(c => c.Configuration).Returns(new UserBudgetConfiguration
        {
            Currency = "USD",
            Tiers = new TierThresholds { AutoApprove = 0.10m, LogAndApprove = 1.00m, FormConfirm = 10.00m, UrlConfirm = 100.00m },
            Limits = new PaymentLimits { MaxPerPayment = 500.00m, MaxPerSession = 100.00m },
            Session = new SessionSettings { RequireApprovalForFirstPayment = firstPaymentRule, CooldownSeconds = 0 }
        });
        var price = new Mock<IPriceService>();
        // BTC = $100,000: 1 sat = $0.001.
        price.Setup(p => p.SatsToUsdAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long sats, CancellationToken _) => sats / 1000m);
        price.Setup(p => p.UsdToSatsAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal usd, CancellationToken _) => (long)(usd * 1000));
        price.Setup(p => p.GetBtcPriceAsync(It.IsAny<CancellationToken>())).ReturnsAsync(100000m);
        return new BudgetService(config.Object, price.Object);
    }

    [Fact]
    public async Task FirstPaymentRule_IsReportedAsFirstPayment()
    {
        var result = await RealBudget().CheckApprovalLevelAsync(1);
        result.RequiresConfirmation.Should().BeTrue();
        result.ConfirmationReason.Should().Be("first_payment");
        (result.ConfirmationMessage ?? "").Should().NotContain("$0.00");
    }

    [Fact]
    public async Task LaterPaymentOverTheThreshold_IsReportedAsAboveThreshold()
    {
        var budget = RealBudget();
        budget.RecordSpend(1); // the session's first payment has happened
        var result = await budget.CheckApprovalLevelAsync(5000); // $5.00
        result.RequiresConfirmation.Should().BeTrue();
        result.ConfirmationReason.Should().Be("above_threshold");
    }

    [Fact]
    public async Task NoReason_WhenNoConfirmationIsNeeded()
    {
        var result = await RealBudget(firstPaymentRule: false).CheckApprovalLevelAsync(1);
        result.RequiresConfirmation.Should().BeFalse();
        result.ConfirmationReason.Should().BeNull();
    }

    [Theory]
    [InlineData("0.004", "under $0.01")]
    [InlineData("0.01", "$0.01")]
    [InlineData("12.5", "$12.50")]
    [InlineData("1234.5", "$1,234.50")]
    public void UsdText_NeverPrintsZeroForAPaymentUnderOneCent(string amount, string expected)
    {
        ConfirmationText.UsdText(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture))
            .Should().Be(expected);
    }

    // ── The paying tools word their answer from that reason ─────────────────────────────

    private static Mock<IBudgetService> Budget(string reason, decimal usd)
    {
        var budget = new Mock<IBudgetService>();
        budget.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApprovalCheckResult
            {
                Level = ApprovalLevel.FormConfirm,
                AmountSats = 1,
                AmountUsd = usd,
                RemainingSessionBudgetUsd = 95.00m,
                ConfirmationReason = reason
            });
        budget.Setup(b => b.GetUserConfiguration()).Returns(new UserBudgetConfiguration());
        ConfirmationTestSetup.SetupDelivered(budget, ConfirmationChannelKind.Stderr, "ABC123", 1, usd, "any");
        return budget;
    }

    private static async Task<string> Call(string tool, Mock<IBudgetService> budget)
    {
        var l402 = new Mock<IL402HttpClient>();
        var price = new Mock<IPriceService>();
        price.Setup(p => p.SatsToUsdAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long sats, CancellationToken _) => sats / 1000m);
        switch (tool)
        {
            case "pay_invoice":
                var wallet = new Mock<IWalletService>();
                wallet.Setup(w => w.IsConfigured).Returns(true);
                return await PayInvoiceTool.PayInvoice(
                    invoice: TestInvoices.Build("lnbc10n"), walletService: wallet.Object,
                    budgetService: budget.Object, priceService: price.Object);
            case "pay_l402_challenge":
                return await PayL402ChallengeTool.PayL402Challenge(
                    invoice: TestInvoices.Build("lnbc10n"), macaroon: "fixture-string-macaroon",
                    l402Client: l402.Object, budgetService: budget.Object, priceService: price.Object);
            default:
                return await AccessL402ResourceTool.AccessL402Resource(
                    url: "https://api.example.com/data", l402Client: l402.Object,
                    budgetService: budget.Object, priceService: price.Object);
        }
    }

    public static TheoryData<string> Tools => new() { "pay_invoice", "pay_l402_challenge", "access_l402_resource" };

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task FirstPaymentConfirmation_NamesTheRule(string tool)
    {
        var budget = Budget("first_payment", 0.001m);
        var result = await Call(tool, budget);
        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("requiresConfirmation").GetBoolean().Should().BeTrue(result);
        json.GetProperty("confirmationReason").GetString().Should().Be("first_payment");
        var message = json.GetProperty("message").GetString()!;
        message.Should().Contain(FirstRule).And.Contain(Setting).And.NotContain(Threshold);
        message.Should().NotContain("$0.00").And.Contain("under $0.01");
        budget.Verify(b => b.RequestConfirmationAsync(
            It.Is<ConfirmationRequest>(r => r.Summary.Contains(FirstRule) && r.Summary.Contains(Setting)
                                            && !r.Summary.Contains("$0.00") && r.Summary.Contains("under $0.01")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task OverThresholdConfirmation_KeepsTheThresholdWording(string tool)
    {
        var budget = Budget("above_threshold", 5.00m);
        var result = await Call(tool, budget);
        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("confirmationReason").GetString().Should().Be("above_threshold");
        var message = json.GetProperty("message").GetString()!;
        message.Should().Contain(Threshold).And.NotContain(FirstRule).And.Contain("$5.00");
        budget.Verify(b => b.RequestConfirmationAsync(
            It.Is<ConfirmationRequest>(r => r.Summary.Contains(Threshold) && r.Summary.Contains("$5.00")),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
