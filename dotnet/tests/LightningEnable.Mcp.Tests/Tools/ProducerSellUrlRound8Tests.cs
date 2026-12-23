using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 8 (seventh review) for sell_url, item H2: a fresh claim refused before the wallet was
/// asked never consults the ledger (an unreadable one included) and goes back to challenge with
/// payment_refused. A resumed paying claim is unchanged.
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    [Fact]
    public async Task R8_H2_Fresh_BudgetDenied_WithAnUnreadableLedger_IsRefused_BackToChallenge()
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Throws(new OperationLedgerUnreadableException(ClaimLedgerPath, "IOException", null));
        _ledger = ledger.Object;
        SetApproval(ApprovalLevel.Deny, denial: "Payment of 150 sats exceeds the per-payment limit");
        QueueQuoteAndChallenge();

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        Parse(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("challenge");
        VerifyNeverPaid();
    }

    [Fact]
    public async Task R8_H2_Fresh_LedgerWriteRefusal_WithAnUnreadableLedger_IsRefused_BackToChallenge()
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Throws(new OperationLedgerUnreadableException(ClaimLedgerPath, "IOException", null));
        _ledger = ledger.Object;
        PayThrows(LedgerWriteRefusal());
        QueueQuoteAndChallenge();

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        OnlyState()["phase"]!.GetValue<string>().Should().Be("challenge");
    }
}
