using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 8 (seventh review) for the signup, item H2: a state THIS call moved from challenge to
/// paying, refused before the wallet was asked, goes back to challenge with payment_refused and
/// never consults the ledger. A resumed paying state is unchanged (stays paying).
/// </summary>
public partial class CreateAccountToolTests
{
    private static Mock<IOperationLedger> UnreadableLedger(string path)
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Throws(new OperationLedgerUnreadableException(path, "IOException", null));
        return ledger;
    }

    [Fact]
    public async Task R8_H2_Fresh_LedgerWriteRefusal_StepsBackToChallenge_ThenAfterExpiryANewInvoiceIsPaid()
    {
        _realLedger = new OperationLedger(LedgerPath);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(LedgerWriteRefusal(LedgerPath)));

        var first = await Signup();

        J(first).GetProperty("error").GetString().Should().Be("payment_refused", first);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Challenge,
            "this call moved it to paying and the wallet was never asked");

        // The saved invoice expires; nothing was paid, so the next call starts over and pays.
        _now = _now.AddHours(2);
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson);
        SetupPay();

        var second = await Signup();

        J(second).GetProperty("success").GetBoolean().Should().BeTrue(second);
        PayCount.Should().Be(2, "the refused attempt plus the one that paid");
    }

    [Theory]
    [InlineData("Budget check failed: fixture-string session limit")]
    [InlineData("Invoice has no amount")]
    public async Task R8_H2_Fresh_PreWalletRefusal_WithAnUnreadableLedger_IsRefused_NotUnknown(string refusal)
    {
        _ledger = UnreadableLedger(LedgerPath);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(refusal));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        J(raw).GetProperty("retryable").GetBoolean().Should().BeTrue();
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Challenge);
    }

    [Fact]
    public async Task R8_H2_ResumedPaying_LedgerWriteRefusal_StaysPaying()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(LedgerWriteRefusal(LedgerPath)));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }
}
