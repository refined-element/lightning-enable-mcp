using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 9 (smoke 7, A4) for the signup: another process holds the operation ledger open with no
/// sharing. The idempotent wallet cannot read it, so it refuses before the wallet is asked. A
/// state THIS call moved from challenge to paying goes back to challenge with payment_refused
/// (retryable, naming the ledger file); a resumed paying state keeps answering
/// payment_state_unknown.
/// </summary>
public partial class CreateAccountToolTests
{
    /// <summary>
    /// The exact refusal the real chain raises (IdempotentWalletService over a real ledger that
    /// another handle holds with no sharing, wrapped by L402HttpClient.PayChallengeAsync), so the
    /// tool is tested against the wording it really sees.
    /// </summary>
    internal static async Task<string> RealUnreadableLedgerRefusal(string ledgerPath, string invoice)
    {
        var inner = new Mock<IWalletService>(MockBehavior.Strict);
        inner.SetupGet(w => w.IsConfigured).Returns(true);
        NwcPaymentResult result;
        using (new FileStream(ledgerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            result = await new IdempotentWalletService(inner.Object, new OperationLedger(ledgerPath)).PayInvoiceAsync(invoice);
        result.ErrorCode.Should().Be(IdempotentWalletService.LedgerUnreadableCode, "the held file is unreadable");
        inner.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        return "Payment failed: " + result.ErrorMessage;
    }

    [Fact]
    public async Task R9_A4_Fresh_LedgerHeldWithNoSharing_IsPaymentRefused_BackToChallenge()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine("ln:fixture-string-another-operation"));
        _realLedger = new OperationLedger(LedgerPath);
        var refusal = await RealUnreadableLedgerRefusal(LedgerPath, SignupInvoice);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(refusal));

        string raw;
        using (new FileStream(LedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        J(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        J(raw).GetProperty("paid").GetBoolean().Should().BeFalse();
        J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        J(raw).GetProperty("ledgerFile").GetString().Should().Be(Path.GetFullPath(LedgerPath));
        J(raw).GetProperty("hint").GetString().Should().Contain("could not be read")
            .And.Contain("reuses the saved invoice while it is valid");
        raw.Should().NotContain("after the wallet was asked");
        _signup.Posts.Should().HaveCount(1, "only the challenge request; no paid retry");
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Challenge,
            "this call moved it to paying and the wallet was never asked");
    }

    [Fact]
    public async Task R9_A4_Fresh_LedgerHeldWithNoSharing_ThenReleased_TheNextCallPaysTheSameInvoice()
    {
        File.WriteAllText(LedgerPath, PythonLedgerLine("ln:fixture-string-another-operation"));
        _realLedger = new OperationLedger(LedgerPath);
        var refusal = await RealUnreadableLedgerRefusal(LedgerPath, SignupInvoice);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(refusal));
        using (new FileStream(LedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            J(await Signup()).GetProperty("error").GetString().Should().Be("payment_refused");

        _signup.Enqueue(200, AccountJson);
        SetupPay();
        var second = await Signup();

        J(second).GetProperty("success").GetBoolean().Should().BeTrue(second);
        PayCount.Should().Be(2, "the refused attempt (the wallet never saw it) plus the one that paid");
    }

    [Fact]
    public async Task R9_A4_ResumedPaying_UnreadableRefusalFromTheWallet_StaysUnknown_Paying()
    {
        // The tool's own read finds no record, then the file is held before the wallet's read.
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        var refusal = await RealUnreadableLedgerRefusal(LedgerPath, SignupInvoice);
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(refusal));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerUnreadable, raw);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
        _signup.Posts.Should().BeEmpty();
    }
}
