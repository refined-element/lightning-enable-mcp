using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 7 (sixth review) for sell_url: the ledger fails closed (contract <c>operationLedger</c>),
/// a wallet-confirmed payment is redeemed only into a writable directory (<c>phases.paying</c>
/// ORDER), a resumed paying claim refused before the wallet answers payment_refused, and no answer
/// says "never pays again" unqualified (<c>signupState.wording</c>).
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    private static string ClaimLedgerLine(string id) =>
        "{\"type\":\"operation\",\"operationId\":\"" + id
        + "\",\"state\":\"submitted\",\"amountSats\":150,\"timestamp\":\"2026-12-23T00:00:00.000Z\"}\n";

    private static IDisposable UnwritableClaimDirectories() => CredentialFile.Inject(new CredentialFile.Faults
    {
        WriteException = new IOException("fixture-string-read-only-volume"),
        AppliesTo = path => Path.GetFileName(path).StartsWith(".le-write-probe", StringComparison.Ordinal),
    });

    private void PayThrows(string message) =>
        _l402.Setup(c => c.PayChallengeAsync(Macaroon, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(message));

    private string LedgerWriteRefusal() =>
        "Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix
        + $"The operation ledger {ClaimLedgerPath} could not be written (IOException). The record that guards against "
        + "a double payment could not be saved, so the wallet was not asked and nothing was paid.";

    // ── H1 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R7_H1_ResumedPaying_LedgerHeldOpenForAppendByAnotherProcess_SubmittedLineIsSeen_Unknown()
    {
        File.WriteAllText(ClaimLedgerPath, ClaimLedgerLine(ClaimOperationId));
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);

        string raw;
        using (new FileStream(ClaimLedgerPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        VerifyNeverPaid();
        _claim.Posts.Should().BeEmpty();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R7_H1_ResumedPaying_LedgerUnreadable_IsUnknown_PaysNothing()
    {
        File.WriteAllText(ClaimLedgerPath, ClaimLedgerLine("ln:fixture-string-another-operation"));
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);

        string raw;
        using (new FileStream(ClaimLedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        VerifyNeverPaid();
        _claim.Posts.Should().BeEmpty();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    // ── H2 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R7_H2_Fresh_LedgerWriteRefusal_IsPaymentRefused_NamingTheLedger()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        QueueQuoteAndChallenge();
        PayThrows(LedgerWriteRefusal());

        var raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("ledgerFile").GetString().Should().Be(ClaimLedgerPath);
        json.GetProperty("message").GetString().Should().Contain(ClaimLedgerPath);
        _claim.Posts.Should().HaveCount(1, "no phase 2 without a payment");
        AssertNoSecrets(raw);
    }

    [Fact]
    public async Task R7_H2_ResumedPaying_LedgerWriteRefusal_IsPaymentRefused_StaysPaying()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        PayThrows(LedgerWriteRefusal());

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        Parse(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
        _claim.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R7_H2_LedgerUnreadableRefusalFromTheWallet_FreshClaim_IsRefused_BackToChallenge()
    {
        // Round 9 (smoke 7, A4): on a FRESH claim the wallet's unreadable-ledger refusal asked no
        // wallet, so it is payment_refused and the claim goes back to challenge. The resumed case
        // (still payment_state_unknown) is R9_A4_ResumedPaying_UnreadableRefusalFromTheWallet_StaysUnknown_Paying.
        _ledger = new OperationLedger(ClaimLedgerPath);
        QueueQuoteAndChallenge();
        PayThrows("Payment failed: " + IdempotentWalletService.LedgerUnreadableRefusalPrefix
                  + "The operation ledger fixture could not be read (IOException).");

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        OnlyState()["phase"]!.GetValue<string>().Should().Be("challenge");
    }

    // ── M4 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R7_M4_ResumedPaying_BudgetDenied_IsPaymentRefused_Retryable_SameInvoice_StaysPaying()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        SetApproval(ApprovalLevel.Deny, denial: "Payment of 150 sats exceeds the per-payment limit");

        var raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("nextStep").GetString().Should().Contain("same saved invoice");
        VerifyNeverPaid();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R7_M4_Fresh_BudgetDenied_IsPaymentRefused_Retryable()
    {
        SetApproval(ApprovalLevel.Deny, denial: "Payment of 150 sats exceeds the per-payment limit");
        QueueQuoteAndChallenge();

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        Parse(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        Parse(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
    }

    // ── M2 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R7_M2_ResumedPaying_WalletSaysSettled_DirectoryNotWritable_RefusedBeforeRedeem()
    {
        SaveState(ProducerSellUrl.ClaimState.Paying, paymentHash: ClaimHash);
        _l402.Setup(c => c.LookupOutgoingPaymentAsync(ClaimHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLookupResult.Settled(Preimage));
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        string raw;
        using (UnwritableClaimDirectories())
            raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        _claim.Posts.Should().BeEmpty("the paid token is not sent: the key it would issue could not be stored");
        VerifyNeverPaid();
        AssertNoSecrets(raw);
    }

    [Fact]
    public async Task R7_M2_ResumedPaying_WalletSaysSettled_NotDurableButWritable_StillRedeems()
    {
        _envVars["LIGHTNING_ENABLE_CONTAINER"] = "1";
        SaveState(ProducerSellUrl.ClaimState.Paying, paymentHash: ClaimHash);
        _l402.Setup(c => c.LookupOutgoingPaymentAsync(ClaimHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLookupResult.Settled(Preimage));
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue("durability is not required to redeem: " + raw);
        VerifyNeverPaid();
    }

    [Fact]
    public async Task R7_Order_ResumedPaying_LedgerKnows_StorageNotWritable_AnswersUnknown()
    {
        _ledger = LedgerWithRecord().Object;
        SaveState(ProducerSellUrl.ClaimState.Paying);

        string raw;
        using (UnwritableClaimDirectories())
            raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        VerifyNeverPaid();
    }

    // ── L2 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R7_L2_PaymentStateUnknown_StatesThePayingRule_NeverAnUnqualifiedNeverPaysAgain()
    {
        _ledger = LedgerWithRecord().Object;
        SaveState(ProducerSellUrl.ClaimState.Paying);

        var raw = await SellAsync();

        var decoded = Decoded(raw);
        decoded.Should().NotContain("never pays again").And.NotContain("never pays it twice")
            .And.NotContain("never pays this claim");
        decoded.Should().Contain("never requests or pays a new invoice for this claim")
            .And.Contain("a settled invoice cannot be paid twice")
            .And.Contain("only when the operation ledger shows that invoice never reached the wallet");
    }

    // ── Smoke run 6 parity ───────────────────────────────────────────────────────────

    [Fact]
    public async Task S6_TornLastLineNamingTheSavedInvoice_IsNoRecord_PaysTheSameSavedInvoice()
    {
        // Ruling (5): a torn last line counts as no record (the 'submitted' line is flushed before the
        // wallet is asked, so a torn one means the wallet never was).
        File.WriteAllText(ClaimLedgerPath, ClaimLedgerLine(ClaimOperationId)[..40]);
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _l402.Verify(c => c.PayChallengeAsync(Macaroon, Invoice, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task S6_MissingLedgerFile_IsNoRecord_PaysTheSameSavedInvoice()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        File.Exists(ClaimLedgerPath).Should().BeFalse();
        SaveState(ProducerSellUrl.ClaimState.Paying);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _l402.Verify(c => c.PayChallengeAsync(Macaroon, Invoice, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_Resumed_HasPaidThisCallFalse_AndTheFixedLedgerSentence()
    {
        _ledger = LedgerWithRecord().Object;
        SaveState(ProducerSellUrl.ClaimState.Paying);

        var result = Parse(await SellAsync());

        result.GetProperty("error").GetString().Should().Be("payment_state_unknown");
        result.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        result.GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerRecordsSubmission);
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_AfterThisCallAskedTheWallet_HasPaidThisCallUnknown_AndNoWalletText()
    {
        QueueQuoteAndChallenge();
        PayThrows("fixture-string wallet did not answer");

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        result.GetProperty("paidThisCall").GetString().Should().Be("unknown");
        result.GetProperty("detail").GetString().Should().Be(CreateAccountTool.WalletOutcomeUnclear);
        raw.Should().NotContain("fixture-string wallet did not answer", "the detail is a fixed sentence, never wallet text");
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_LedgerUnreadable_HasTheFixedUnreadableSentence()
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Throws(new OperationLedgerUnreadableException(ClaimLedgerPath, "IOException", null));
        _ledger = ledger.Object;
        SaveState(ProducerSellUrl.ClaimState.Paying);

        var result = Parse(await SellAsync());

        result.GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerUnreadable);
        result.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        VerifyNeverPaid();
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_ExpiredSavedInvoice_HasTheFixedExpiredSentence()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        var path = Directory.GetFiles(StateDir, "sell-*.json").Single();
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        node["expiresAt"] = _now.AddMinutes(-5).UtcDateTime.ToString("O");
        File.WriteAllText(path, node.ToJsonString());

        var result = Parse(await SellAsync());

        result.GetProperty("error").GetString().Should().Be("payment_state_unknown");
        result.GetProperty("detail").GetString().Should().Be(CreateAccountTool.SavedInvoiceExpired);
        VerifyNeverPaid();
    }

    [Fact]
    public async Task S6_PaidClaim_401_CarriesRedeemAttempts()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        _claim.Responses.Enqueue(new ClaimHttpResponse(401, Problem(401, "invalid_l402_token", "token expired")));

        var result = Parse(await SellAsync());

        result.GetProperty("error").GetString().Should().Be("invalid_l402_token");
        result.GetProperty("redeemAttempts").GetInt32().Should().Be(1);
    }

    [Fact]
    public void S6_RetryDeadlineNote_WithNoTokenExpiresAt_IsOneClause()
    {
        var body = ProducerSellUrl.BuildBody(TargetUrl, "api.example-weather.dev", "Weather for agents", 21, Address,
            null, null, false, Terms);
        var state = new ProducerSellUrl.ClaimState(StateDir, body) { ChallengedAt = "2026-12-23T01:02:03Z" };

        var note = ProducerSellUrl.RetryDeadlineNote(state);

        note.Should().Contain("(about an hour on current servers, set by the server; the challenge was issued at "
                              + "2026-12-23T01:02:03Z)");
        note.Should().NotContain(") (");
    }
}
