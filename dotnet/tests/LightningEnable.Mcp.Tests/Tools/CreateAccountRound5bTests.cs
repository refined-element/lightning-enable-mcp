using System.Text.Json;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 5b: contract signupState.resultParity. paidThisCall is true only when this call's
/// payment succeeded, 'unknown' only on the call that asked the wallet and could not learn the
/// outcome, false on every call that did not ask the wallet. Stable error codes for a paid retry
/// that may pass: signup_incomplete (an HTTP 429/5xx answer), network_error (no answer).
/// </summary>
public partial class CreateAccountToolTests
{
    [Fact]
    public async Task R5b_APayingResume_DidNotAskTheWallet_SoPaidThisCallIsFalse()
    {
        SaveSignupState(SignupState.Paying);
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        json.GetProperty("paid").GetString().Should().Be("unknown");
        json.GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5b_TheCallThatAskedTheWallet_AndCouldNotLearnTheOutcome_SaysUnknown()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("fixture-string wallet did not answer"));

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        json.GetProperty("paidThisCall").GetString().Should().Be("unknown");
        PayCount.Should().Be(1);

        // The next call did not ask the wallet.
        var again = await Signup();
        J(again).GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False, again);
        PayCount.Should().Be(1);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task R5b_AnHttpAnswerThatMayPass_IsSignupIncomplete_NotNetworkError(int status)
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(status, "{\"error\":\"unavailable\",\"message\":\"try later\"}");
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("signup_incomplete", raw);
        json.GetProperty("httpStatus").GetInt32().Should().Be(status);
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeTrue();
        json.GetProperty("detail").GetString().Should().Be("try later");
    }

    [Fact]
    public async Task R5b_APaymentThatLeftTheWalletWithoutProof_IsPaidThisCallUnknown()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new InvalidOperationException("Payment has not settled yet."));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_unproven", raw);
        J(raw).GetProperty("paidThisCall").GetString().Should().Be("unknown");
    }

    [Fact]
    public async Task R5b_ATransportFailureOnTheRetry_IsNetworkError()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.EnqueueThrow(new HttpRequestException("fixture-string connection reset"));
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("network_error", raw);
        J(raw).TryGetProperty("httpStatus", out _).Should().BeFalse();
    }

    [Fact]
    public async Task R5b_UnpaidAnswers_CarryPaidThisCallFalse()
    {
        _signup.Enqueue(500, "{\"error\":\"down\"}");
        var http = J(await Signup());
        http.GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False);

        _signup.Enqueue(200, "{\"status\":\"active\"}");
        var noKey = J(await Signup());
        noKey.GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False);

        _signup.EnqueueThrow(new HttpRequestException("fixture-string refused"));
        var transport = J(await Signup());
        transport.GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False);

        // Stable codes (resultParity); the explanation is in the message.
        http.GetProperty("error").GetString().Should().Be("signup_rejected");
        noKey.GetProperty("error").GetString().Should().Be("signup_no_key");
        transport.GetProperty("error").GetString().Should().Be("network_error");
        transport.GetProperty("paid").GetBoolean().Should().BeFalse();
        PayCount.Should().Be(0);
    }
}
