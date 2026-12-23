using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 9 (smoke 7, A4) for sell_url: another process holds the operation ledger open with no
/// sharing, so the idempotent wallet refuses before the wallet is asked. A fresh claim goes back
/// to challenge with payment_refused (retryable, naming the ledger file); a resumed paying claim
/// keeps answering payment_state_unknown.
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    [Fact]
    public async Task R9_A4_Fresh_LedgerHeldWithNoSharing_IsPaymentRefused_BackToChallenge()
    {
        File.WriteAllText(ClaimLedgerPath, ClaimLedgerLine("ln:fixture-string-another-operation"));
        _ledger = new OperationLedger(ClaimLedgerPath);
        var refusal = await CreateAccountToolTests.RealUnreadableLedgerRefusal(ClaimLedgerPath, Invoice);
        PayThrows(refusal);
        QueueQuoteAndChallenge();

        string raw;
        using (new FileStream(ClaimLedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            raw = await SellAsync();

        var result = Parse(raw);
        result.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        result.GetProperty("retryable").GetBoolean().Should().BeTrue();
        result.GetProperty("paid").GetBoolean().Should().BeFalse();
        result.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        result.GetProperty("ledgerFile").GetString().Should().Be(Path.GetFullPath(ClaimLedgerPath));
        result.GetProperty("nextStep").GetString().Should().Contain("could not be read")
            .And.Contain("reuses the saved invoice while it is valid");
        raw.Should().NotContain("after the wallet was asked");
        _claim.Posts.Should().HaveCount(1, "only the challenge request; no paid retry");
        OnlyState()["phase"]!.GetValue<string>().Should().Be("challenge");
    }

    [Fact]
    public async Task R9_A4_ResumedPaying_UnreadableRefusalFromTheWallet_StaysUnknown_Paying()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        var refusal = await CreateAccountToolTests.RealUnreadableLedgerRefusal(ClaimLedgerPath, Invoice);
        PayThrows(refusal);

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        Parse(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerUnreadable, raw);
        _claim.Posts.Should().BeEmpty();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }
}
