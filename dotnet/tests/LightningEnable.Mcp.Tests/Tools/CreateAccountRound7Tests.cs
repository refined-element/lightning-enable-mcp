using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 7 (sixth review) for the signup: the ledger fails closed (contract
/// <c>operationLedger</c>), a wallet-confirmed payment is redeemed only into a writable directory
/// (<c>phases.paying</c> ORDER), a resumed paying state refused before the wallet answers
/// payment_refused, and no answer says "never pays again" unqualified (<c>signupState.wording</c>).
/// </summary>
public partial class CreateAccountToolTests
{
    private static string PythonLedgerLine(string id) =>
        "{\"type\":\"operation\",\"operationId\":\"" + id
        + "\",\"state\":\"submitted\",\"amountSats\":100,\"timestamp\":\"2026-12-23T00:00:00.000Z\"}\n";

    private static string LedgerWriteRefusal(string ledgerFile) =>
        "Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix
        + $"The operation ledger {ledgerFile} could not be written (IOException). The record that guards against a "
        + "double payment could not be saved, so the wallet was not asked and nothing was paid.";

    // ── H1: the ledger read fails closed ─────────────────────────────────────────────

    [Fact]
    public async Task R7_H1_Paying_LedgerHeldOpenForAppendByAnotherProcess_SubmittedLineIsSeen_Unknown()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine(SignupOperationId));
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        SetupPay();

        string raw;
        using (new FileStream(LedgerPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0, "a sharing violation must never read as 'never submitted'");
        _signup.Posts.Should().BeEmpty();
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }

    [Fact]
    public async Task R7_H1_Paying_LedgerUnreadable_IsUnknown_PaysNothing()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine("ln:fixture-string-another-operation"));
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        SetupPay();

        string raw;
        using (new FileStream(LedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        PayCount.Should().Be(0);
        _signup.Posts.Should().BeEmpty();
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }

    [Fact]
    public async Task R6_C1_FailedLedgerAppend_InThisProcess_IsThrown_AndTheUnreadablePathIsUnknown()
    {
        // The ledger path is a directory: an append fails (and is thrown, so no wallet is asked), and
        // a read fails too, which is never "never submitted".
        var blocked = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "ledger-is-a-directory");
        Directory.CreateDirectory(blocked);
        var ledger = new OperationLedger(blocked);
        var append = () => ledger.RecordSubmitted(SignupOperationId, 100, "nwc");
        append.Should().Throw<OperationLedgerWriteException>();
        _realLedger = ledger;
        SaveSignupState(SignupState.Paying);
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0);
        _signup.Posts.Should().BeEmpty();
    }

    // ── H2: the 'submitted' append failed, so the wallet was not asked ───────────────

    [Fact]
    public async Task R7_H2_Fresh_LedgerWriteRefusal_IsPaymentRefused_NamingTheLedger()
    {
        _realLedger = new OperationLedger(LedgerPath);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(LedgerWriteRefusal(LedgerPath)));

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("ledgerFile").GetString().Should().Be(LedgerPath);
        json.GetProperty("message").GetString().Should().Contain(LedgerPath);
        _signup.Posts.Should().ContainSingle("only the 402: nothing was paid, so no retry");
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R7_H2_ResumedPaying_LedgerWriteRefusal_IsPaymentRefused_StaysPaying()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(LedgerWriteRefusal(LedgerPath)));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        J(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
        _signup.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R7_H2_LedgerUnreadableRefusalFromTheWallet_FreshSignup_IsRefused_BackToChallenge()
    {
        // Round 9 (smoke 7, A4): on a FRESH signup the wallet's unreadable-ledger refusal asked no
        // wallet, so it is payment_refused and the state goes back to challenge. The resumed case
        // (still payment_state_unknown) is R9_A4_ResumedPaying_UnreadableRefusalFromTheWallet_StaysUnknown_Paying.
        _realLedger = new OperationLedger(LedgerPath);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Payment failed: " + IdempotentWalletService.LedgerUnreadableRefusalPrefix
                                                       + "The operation ledger fixture could not be read (IOException)."));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Challenge);
    }

    // ── M4: a resumed paying state refused by the budget before the wallet is asked ──

    [Fact]
    public async Task R7_M4_ResumedPaying_ReservationRefused_IsPaymentRefused_Retryable_SameInvoice_StaysPaying()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Budget check failed: fixture-string session limit"));

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("hint").GetString().Should().Contain("same saved invoice");
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
        _signup.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R7_M4_ResumedPaying_GateDenied_IsPaymentRefused_Retryable_SameInvoice_StaysPaying()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.Deny, denial: "fixture-string per-payment limit"));
        SetupPay();

        var raw = await SignupWithBudget();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_refused", raw);
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("hint").GetString().Should().Contain("same saved invoice");
        json.GetProperty("message").GetString().Should().Contain("fixture-string per-payment limit");
        PayCount.Should().Be(0);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }

    // ── M2: a wallet-confirmed payment is redeemed only into a writable directory ────

    [Fact]
    public async Task R7_M2_Paying_WalletSaysSettled_DirectoryNotWritable_RefusedBeforeTheRetry()
    {
        SaveSignupState(SignupState.Paying);
        WalletLookup(PaymentLookupResult.Settled(SignupPreimage));
        _signup.Enqueue(200, AccountJson);

        string raw;
        using (UnwritableDirectories())
            raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        _signup.Posts.Should().BeEmpty("the paid token is not sent: the key it would issue could not be stored");
        PayCount.Should().Be(0);
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R7_M2_Paying_WalletSaysSettled_NotDurableButWritable_StillRedeems()
    {
        _env["LIGHTNING_ENABLE_CONTAINER"] = "1"; // a container without persistent storage
        SaveSignupState(SignupState.Paying);
        WalletLookup(PaymentLookupResult.Settled(SignupPreimage));
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue("durability is not required to redeem a settled payment: " + raw);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R7_Order_Paying_LedgerKnows_StorageNotWritable_AnswersUnknown_NeverAStorageRefusal()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine(SignupOperationId));
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying);

        string raw;
        using (UnwritableDirectories())
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0);
    }

    // ── L6 (pin): a key file's BOM and surrounding whitespace never change its fingerprint ──

    [Theory]
    [InlineData("utf8-bom")]
    [InlineData("bom-char-twice")]
    [InlineData("crlf-and-spaces")]
    public void R7_L6_ReadKeyFileText_DropsTheBomAndSurroundingWhitespace(string shape)
    {
        var path = Path.Combine(Path.GetDirectoryName(ConfigPath)!, $"bom-{shape}.key");
        switch (shape)
        {
            case "utf8-bom":
                File.WriteAllText(path, TestKey + "\n", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                break;
            case "bom-char-twice":
                File.WriteAllText(path, "﻿﻿ " + TestKey + " \r\n", new System.Text.UTF8Encoding(true));
                break;
            default:
                File.WriteAllText(path, "  " + TestKey + "\r\n\r\n");
                break;
        }

        MerchantKeyStore.ReadKeyFileText(path).Should().Be(TestKey);
        MerchantKeyStore.KeySha256(MerchantKeyStore.ReadKeyFileText(path)).Should().Be(MerchantKeyStore.KeySha256(TestKey));
    }

    [Fact]
    public async Task R7_L6_Done_TheRecordedKeyFileHasABom_StillReportsItsStorage()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        File.WriteAllText(keyPath, TestKey + "\r\n", new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey));

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        J(raw).GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
        raw.Should().NotContain(TestKey);
    }

    // ── L2: no answer says "never pays again" without qualification ─────────────────

    [Fact]
    public async Task R7_L2_PaymentStateUnknown_StatesThePayingRule_NeverAnUnqualifiedNeverPaysAgain()
    {
        SaveSignupState(SignupState.Paying);

        var raw = await Signup();

        var decoded = System.Text.Json.Nodes.JsonNode.Parse(raw)!.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        decoded.Should().NotContain("never pays again").And.NotContain("never pays it twice")
            .And.NotContain("never pays this signup");
        decoded.Should().Contain("never requests or pays a new invoice for this signup")
            .And.Contain("a settled invoice cannot be paid twice")
            .And.Contain("only when the operation ledger shows that invoice never reached the wallet");
    }

    // ── Smoke run 6 parity ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("torn")]
    [InlineData("missing")]
    public async Task S6_Paying_TornLastLineOrMissingLedger_IsNoRecord_PaysTheSameSavedInvoiceOnce(string shape)
    {
        if (shape == "torn")
            File.WriteAllText(LedgerPath, PythonLedgerLine(SignupOperationId)[..40]);
        else
            File.Exists(LedgerPath).Should().BeFalse();
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        SetupPay();
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        PayCount.Should().Be(1);
        _l402ClientMock.Verify(c => c.PayChallengeAsync(It.IsAny<string?>(), SignupInvoice, It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_LedgerRecordsTheInvoice_FixedSentence()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine(SignupOperationId));
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));

        var raw = await Signup();

        J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerRecordsSubmission, raw);
        J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_LedgerUnreadable_FixedSentence()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine("ln:fixture-string-another-operation"));
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));

        string raw;
        using (new FileStream(LedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            raw = await Signup();

        J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerUnreadable, raw);
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_ExpiredSavedInvoice_FixedSentence()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(-1));

        var raw = await Signup();

        J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.SavedInvoiceExpired, raw);
    }

    [Fact]
    public async Task S6_PaymentStateUnknown_WalletOutcome_FixedSentence_NeverWalletText()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("fixture-string wallet did not answer"));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        J(raw).GetProperty("paidThisCall").GetString().Should().Be("unknown");
        J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.WalletOutcomeUnclear);
        raw.Should().NotContain("fixture-string wallet did not answer");
    }
}
