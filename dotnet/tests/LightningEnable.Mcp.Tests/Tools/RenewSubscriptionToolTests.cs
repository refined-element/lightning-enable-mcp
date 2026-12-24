using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;
using FluentAssertions;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Tests for renew_lightning_enable_subscription. Mirrors CreateAccountToolTests one-for-one
/// (budget gate, out-of-band confirmation, paid-but-failed signalling, scrubbing) plus the
/// two things this tool adds: it needs the merchant API key, and that key must never reach
/// a model-visible result.
/// </summary>
public class RenewSubscriptionToolTests : IDisposable
{
    private readonly Mock<IL402HttpClient> _l402ClientMock = new();
    private readonly Mock<IBudgetService> _budgetServiceMock = new();
    private readonly Mock<ILightningEnableApiService> _apiServiceMock = new();

    // Every test gets its own pending-credential directory, so nothing reads or writes the
    // real ~/.lightning-enable on the machine running the suite.
    private readonly string _pendingDir = Path.Combine(Path.GetTempPath(), "le-renew-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_pendingDir)) Directory.Delete(_pendingDir, recursive: true); } catch { /* best effort */ }
    }

    // Neutral fixture names (gitleaks generic-api-key): not shaped like a real credential,
    // which also means CreateAccountTool.Scrub's le_live_ pattern can NOT catch it — the
    // tool has to redact the configured key itself.
    private const string FixtureApiKey = "fixture-string-merchant-key-renew";
    private const string FixturePreimage = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";
    private const string FixtureMacaroon = "fixture-string-macaroon";
    private const string ServerPaymentHash = "fixture-string-payment-hash";
    private const string DefaultRenewUrl = "https://api.lightningenable.com/api/merchant/subscription/renew";
    private const string WireRenewUrl = "https://api.example.test/api/merchant/subscription/renew";

    private const string RenewedJson =
        "{\"success\":true,\"alreadyCredited\":false,\"planTier\":\"individual\"," +
        "\"currentPeriodEnd\":\"2026-11-10T00:00:00Z\",\"paidSats\":25000," +
        "\"paymentHash\":\"" + ServerPaymentHash + "\"}";

    public RenewSubscriptionToolTests()
    {
        _apiServiceMock.Setup(a => a.IsConfigured).Returns(true);
        _apiServiceMock.Setup(a => a.ApiKey).Returns(FixtureApiKey);
    }

    private static string ExpectedPaymentHash() =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString(FixturePreimage))).ToLowerInvariant();

    private void SetupFetch(L402FetchResult result) =>
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAuthenticatedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private void SetupSuccessfulFetch(long paidSats = 25_000, string body = RenewedJson) =>
        SetupFetch(L402FetchResult.Succeeded("https://x/api/merchant/subscription/renew", body, 200,
            "application/json", paidAmountSats: paidSats,
            l402Token: $"{FixtureMacaroon}:{FixturePreimage}", protocol: "L402"));

    private void VerifyNeverFetched()
    {
        _l402ClientMock.Verify(c => c.PostFirstPartyAuthenticatedAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ApprovalCheckResult Approval(ApprovalLevel level, long sats = 50_000, decimal usd = 25.00m, string? denial = null) =>
        new()
        {
            Level = level,
            AmountSats = sats,
            AmountUsd = usd,
            DenialReason = denial,
            RemainingSessionBudgetUsd = 50.00m
        };

    // apiUrl stands in for the raw LIGHTNING_ENABLE_API_URL value (default: production), so no
    // test depends on, or mutates, the process environment.
    private Task<string> Renew(int maxSats = 50_000, string? confirmationNonce = null, bool withBudget = false,
        string apiUrl = FirstPartyOrigin.DefaultApiBaseUrl) =>
        RenewSubscriptionTool.RenewCoreAsync(
            maxSats,
            confirmationNonce,
            server: null,
            l402Client: _l402ClientMock.Object,
            budgetService: withBudget ? _budgetServiceMock.Object : null,
            apiService: _apiServiceMock.Object,
            pendingDirectory: _pendingDir,
            cancellationToken: CancellationToken.None,
            apiUrlOverride: apiUrl);

    // ----- API key -----

    // The public entry point has no directory parameter (it is the MCP schema); the store's
    // async-local seam points it at this test's temp directory instead of the real home.
    private async Task<string> RenewThroughPublicEntryPoint(IL402HttpClient? l402Client, ILightningEnableApiService? apiService)
    {
        PendingRenewalStore.Seams.Value = new PendingRenewalSeams { DefaultDirectory = _pendingDir };
        try
        {
            return await RenewSubscriptionTool.RenewLightningEnableSubscription(l402Client: l402Client, apiService: apiService);
        }
        finally
        {
            PendingRenewalStore.Seams.Value = null;
        }
    }

    [Fact]
    public void DefaultDirectory_HonoursTheSeam()
    {
        PendingRenewalStore.Seams.Value = new PendingRenewalSeams { DefaultDirectory = _pendingDir };
        try
        {
            PendingRenewalStore.DefaultDirectory().Should().Be(_pendingDir);
        }
        finally
        {
            PendingRenewalStore.Seams.Value = null;
        }
    }

    [Fact]
    public async Task Renew_NoApiService_ReturnsKeyRequiredError_PointingAtCreateAccount_DoesNotFetch()
    {
        var result = await RenewThroughPublicEntryPoint(_l402ClientMock.Object, apiService: null);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("create_lightning_enable_account");
        VerifyNeverFetched();
    }

    [Theory]
    [InlineData(false, FixtureApiKey)]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "   ")]
    public async Task Renew_UnconfiguredOrBlankKey_ReturnsKeyRequiredError_DoesNotFetch(bool isConfigured, string? key)
    {
        _apiServiceMock.Setup(a => a.IsConfigured).Returns(isConfigured);
        _apiServiceMock.Setup(a => a.ApiKey).Returns(key);

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be(LightningEnableApiService.ProducerApiKeyRequired);
        VerifyNeverFetched();
    }

    // ----- Wallet -----

    [Fact]
    public async Task Renew_NoClient_ReturnsError()
    {
        var result = await RenewThroughPublicEntryPoint(l402Client: null, apiService: _apiServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("No wallet configured");
    }

    [Fact]
    public async Task Renew_PublicEntryPoint_ReadsTheSeamDirectory_NotTheHomeDirectory()
    {
        // A credential saved in the seam directory is found through the public entry point,
        // which proves it looked there and not under the real ~/.lightning-enable.
        SeedPending();
        SetupRedeem(RedeemOk());

        var result = await RenewThroughPublicEntryPoint(l402Client: null, apiService: _apiServiceMock.Object);

        JsonDocument.Parse(result).RootElement.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
    }

    // ----- Budget gating -----

    [Fact]
    public async Task Renew_BudgetDenied_ReturnsError_DoesNotFetch()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.Deny, denial: "over session limit"));

        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("denied by budget policy");
        _budgetServiceMock.Verify(b => b.CheckApprovalLevelAsync(50_000, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNeverFetched();
    }

    [Theory]
    [InlineData("first_payment", "0.004")]
    [InlineData("above_threshold", "25.00")]
    public async Task Renew_Confirmation_NamesWhyItIsNeeded(string reason, string usdText)
    {
        // Issue #154: the first payment of a session is not "above the auto-approve threshold".
        var usd = decimal.Parse(usdText, System.Globalization.CultureInfo.InvariantCulture);
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: usd) with { ConfirmationReason = reason });
        ConfirmationTestSetup.SetupDelivered(
            _budgetServiceMock, ConfirmationChannelKind.Stderr, "ABC123", 50_000, usd, "renew_lightning_enable_subscription");

        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("confirmationReason").GetString().Should().Be(reason);
        var message = json.GetProperty("message").GetString()!;
        var expected = reason == "first_payment"
            ? "first payment of this session, which always needs confirmation (session.requireApprovalForFirstPayment)"
            : "above the auto-approve threshold";
        message.Should().Contain(expected).And.NotContain("$0.00");
        if (reason == "first_payment") message.Should().Contain("under $0.01");
        _budgetServiceMock.Verify(b => b.RequestConfirmationAsync(
            It.Is<ConfirmationRequest>(r => r.Summary.Contains(expected) && !r.Summary.Contains("$0.00")),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifyNeverFetched();
    }

    [Theory]
    [InlineData(ConfirmationChannelKind.Stderr)]
    [InlineData(ConfirmationChannelKind.Webhook)]
    [InlineData(ConfirmationChannelKind.File)]
    public async Task Renew_RequiresConfirmation_DoesNotLeakCode_DoesNotFetch(ConfirmationChannelKind channel)
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm));
        ConfirmationTestSetup.SetupDelivered(
            _budgetServiceMock, channel, "ABC123", 50_000, 25.00m, "renew_lightning_enable_subscription");

        // No McpServer → elicitation unavailable → out-of-band approval-channel path.
        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("requiresConfirmation").GetBoolean().Should().BeTrue();
        json.GetProperty("confirmationChannel").GetString().Should().Be(channel.ToString().ToLowerInvariant());
        json.TryGetProperty("nonce", out _).Should().BeFalse("the code must never be in the result");
        result.Should().NotContain("ABC123", "the confirmation code must not leak into the model-visible result");
        result.Should().NotContain(FixtureApiKey);
        json.GetProperty("expiresInSeconds").GetInt32().Should().Be(120);

        // The request names this tool, the renewal, and the renew URL as the destination.
        _budgetServiceMock.Verify(b => b.RequestConfirmationAsync(
            It.Is<ConfirmationRequest>(r =>
                r.AmountSats == 50_000 &&
                r.ToolName == "renew_lightning_enable_subscription" &&
                r.Title == "SUBSCRIPTION RENEWAL CONFIRMATION REQUIRED" &&
                r.Description == "Lightning Enable subscription renewal" &&
                r.Destination.EndsWith("/api/merchant/subscription/renew")),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifyNeverFetched();
    }

    [Fact]
    public async Task Renew_RefuseChannel_RefusesWithoutPaying()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm));
        ConfirmationTestSetup.SetupRefused(_budgetServiceMock);

        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("requiresConfirmation").GetBoolean().Should().BeFalse();
        json.GetProperty("confirmationChannel").GetString().Should().Be("refuse");
        VerifyNeverFetched();
    }

    [Fact]
    public async Task Renew_WithConfirmationNonce_ProceedsAndConsumesBoundToToolAndDestination()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm));
        _budgetServiceMock.Setup(b => b.ValidateAndConsumeConfirmation(
                "ABC123", 30_000, "renew_lightning_enable_subscription",
                It.Is<string>(u => u.EndsWith("/api/merchant/subscription/renew"))))
            .Returns(new PendingConfirmation { Nonce = "ABC123", AmountSats = 30_000, ToolName = "renew_lightning_enable_subscription" });
        SetupSuccessfulFetch();

        var result = await Renew(maxSats: 30_000, confirmationNonce: "abc123", withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();

        // Code upcased; bound to amount + tool + renew destination.
        _budgetServiceMock.Verify(b => b.ValidateAndConsumeConfirmation(
            "ABC123", 30_000, "renew_lightning_enable_subscription",
            It.Is<string>(u => u.EndsWith("/api/merchant/subscription/renew"))), Times.Once);
        _l402ClientMock.Verify(c => c.PostFirstPartyAuthenticatedAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), 30_000L, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Renew_WithInvalidConfirmationNonce_RefusesWithoutPaying()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm));
        _budgetServiceMock.Setup(b => b.ValidateAndConsumeConfirmation(
                It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns((PendingConfirmation?)null);

        var result = await Renew(confirmationNonce: "WRONG1", withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("Confirmation code is invalid");
        VerifyNeverFetched();
    }

    // ----- Renewal flow -----

    [Fact]
    public async Task Renew_PostsToRenewEndpoint_WithTheApiKey_AndDefaultCeiling()
    {
        SetupSuccessfulFetch();

        await Renew();

        _l402ClientMock.Verify(c => c.PostFirstPartyAuthenticatedAsync(
            It.Is<string>(u => u.EndsWith("/api/merchant/subscription/renew")),
            "{}",
            FixtureApiKey,
            50_000L,
            It.IsAny<CancellationToken>()), Times.Once);

        // Never the unauthenticated POST, never the generic GET/HEAD-only path.
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _l402ClientMock.Verify(c => c.FetchWithL402Async(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Renew_Success_ReturnsPeriodAndPaymentDetails()
    {
        SetupSuccessfulFetch();

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("currentPeriodEnd").GetString().Should().Be("2026-11-10T00:00:00Z");
        json.GetProperty("paidSats").GetInt64().Should().Be(25_000);
        json.GetProperty("paymentHash").GetString().Should().Be(ServerPaymentHash);
        json.GetProperty("alreadyCredited").GetBoolean().Should().BeFalse();
        json.GetProperty("planTier").GetString().Should().Be("individual");
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(25_000);
        json.TryGetProperty("receipt_written", out _).Should().BeTrue();
        json.GetProperty("message").GetString().Should().Contain("2026-11-10T00:00:00Z");
    }

    [Fact]
    public async Task Renew_AlreadyCredited_SaysSo()
    {
        SetupSuccessfulFetch(body: RenewedJson.Replace("\"alreadyCredited\":false", "\"alreadyCredited\":true"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("alreadyCredited").GetBoolean().Should().BeTrue();
        json.GetProperty("message").GetString().Should().Contain("already credited");
    }

    [Fact]
    public async Task Renew_Success_NeverEchoesTheApiKeyOrThePreimage()
    {
        SetupSuccessfulFetch();

        var result = await Renew();

        result.Should().NotContain(FixtureApiKey, "the merchant API key must never reach a tool result");
        result.Should().NotContain(FixturePreimage, "the preimage is a bearer credential");
        result.Should().NotContain(FixtureMacaroon);
    }

    // ----- Paid-but-failed (money already left the wallet) -----

    [Fact]
    public async Task Renew_PaidButRefused409_SurfacesPaidSignal_ErrorCode_AndSaysDoNotRetry()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "Request failed after payment: HTTP 409: {\"error\":\"prepaid_cap_reached\",\"message\":\"already prepaid\"}",
            409, paidAmountSats: 25_000, l402Token: $"{FixtureMacaroon}:{FixturePreimage}", protocol: "L402"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("errorCode").GetString().Should().Be("prepaid_cap_reached");
        json.GetProperty("statusCode").GetInt32().Should().Be(409);

        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.GetProperty("amountSats").GetInt64().Should().Be(25_000);

        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run")
            .And.Contain("support@lightningenable.com");

        // The payment hash support needs is derived from the preimage; the preimage itself stays out.
        json.GetProperty("paymentHash").GetString().Should().Be(ExpectedPaymentHash());
        result.Should().NotContain(FixturePreimage);
        result.Should().NotContain(FixtureMacaroon);
        result.Should().NotContain(FixtureApiKey);
    }

    [Fact]
    public async Task Renew_PaidButPending_SurfacesPaidSignal_AndDoesNotBlameWallet()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "Payment has not settled yet (tracking ID: strike-123) — it may still succeed or fail. " +
            "Do not retry it; check its status with the provider.",
            402, paidAmountSats: 25_000));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(25_000);
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");
        json.GetProperty("hint").GetString().Should().Contain("do not re-pay");

        // Direct contradiction of the client's own "do not retry" guidance.
        result.Should().NotContain("Check wallet balance");
    }

    [Fact]
    public async Task Renew_PaidButNoPreimage_SurfacesPaidSignal()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "Payment succeeded (tracking ID: strike-456) but wallet did not return a usable preimage. " +
            "L402 requires a preimage for verification.",
            402, paidAmountSats: 25_000));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        result.Should().NotContain("Check wallet balance");
    }

    [Fact]
    public async Task Renew_UnpaidChallengeFailure_DoesNotClaimPaid()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "Invoice amount 25000 sats exceeds maximum 1000 sats",
            402, paidAmountSats: 0));

        var result = await Renew(maxSats: 1000);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.TryGetProperty("warning", out _).Should().BeFalse();
        json.GetProperty("hint").GetString().Should().Contain("no payment was made");
    }

    [Fact]
    public async Task Renew_Unpaid409_SurfacesServerErrorCodeVerbatim()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "HTTP 409: {\"error\":\"stripe_subscription_active\",\"message\":\"This account is billed by card.\"}",
            409));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("errorCode").GetString().Should().Be("stripe_subscription_active");
        json.GetProperty("error").GetString().Should().Contain("billed by card");
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.TryGetProperty("warning", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Renew_NonJsonResponse_ReturnsError_KeepsPaidSignal()
    {
        SetupSuccessfulFetch(body: "<html>gateway error</html>");

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("not valid JSON");
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Renew_NoPeriodEndInResponse_ReturnsError_KeepsPaidSignal()
    {
        SetupSuccessfulFetch(body: "{\"success\":true,\"planTier\":\"individual\"}");

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("currentPeriodEnd");
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");
    }

    // ----- Error scrubbing / key redaction -----

    [Fact]
    public async Task Renew_FetchFails_ScrubsAndTruncatesServerBody()
    {
        // Key-shaped token appears early so we prove redaction runs BEFORE truncation.
        var leaky = "le_live_leakedkey :: " + new string('y', 400);
        SetupFetch(L402FetchResult.Failed("https://x/api/merchant/subscription/renew", leaky, 500));

        var result = await Renew();

        var error = JsonDocument.Parse(result).RootElement.GetProperty("error").GetString()!;
        error.Should().NotContain("leakedkey", "the API-key-shaped token must be redacted");
        error.Length.Should().BeLessThanOrEqualTo(203, "the server body must be truncated");
    }

    [Fact]
    public async Task Renew_ServerEchoesTheConfiguredKey_KeyIsRedacted()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            $"HTTP 401: {{\"error\":\"invalid_api_key\",\"message\":\"key {FixtureApiKey} is not valid\"}}",
            401));

        var result = await Renew();

        result.Should().NotContain(FixtureApiKey, "the merchant API key must never reach a tool result");
        JsonDocument.Parse(result).RootElement.GetProperty("errorCode").GetString().Should().Be("invalid_api_key");
    }

    [Fact]
    public async Task Renew_ClientThrows_ErrorIsScrubbed_AndKeyIsRedacted()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAuthenticatedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException($"boom with {FixtureApiKey} and le_live_otherkey"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        result.Should().NotContain(FixtureApiKey);
        result.Should().NotContain("otherkey");

        // Nothing was paid (no receipt observed) — the plain error shape, no paid claim.
        json.TryGetProperty("activation", out _).Should().BeFalse();
        json.TryGetProperty("warning", out _).Should().BeFalse();
        json.GetProperty("receipt_written").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// The client throws AFTER the wallet paid. The receipt seam
    /// (ReceiptRecordingWalletService) records its write on the ambient scope during the
    /// payment — reproduced here through the same internal <c>RecordWrite</c> it calls — so
    /// the tool must report the payment and tell the agent not to pay again.
    /// </summary>
    [Fact]
    public async Task Renew_ClientThrowsAfterPayment_SurfacesPaidSignal_AndSaysDoNotRetry()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAuthenticatedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new HttpRequestException($"connection reset after paying with {FixtureApiKey}"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run")
            .And.Contain("support@lightningenable.com")
            .And.Contain("time of this call");
        result.Should().NotContain(FixtureApiKey);
    }

    // ----- Paid, then the retry failed in transport (the shape L402HttpClient now returns) -----

    [Fact]
    public async Task Renew_PaidThenRetryTransportFailure_SurfacesPaidSignal_AndSaysDoNotRetry()
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "Payment succeeded (25000 sats) but the request failed after payment: request failed (connection reset). Do NOT pay again.",
            statusCode: 0, paidAmountSats: 25_000, l402Token: $"{FixtureMacaroon}:{FixturePreimage}", protocol: "L402"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(25_000);
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");
        json.GetProperty("paymentHash").GetString().Should().Be(ExpectedPaymentHash());
        result.Should().NotContain("Nothing was charged").And.NotContain("refused");
        result.Should().NotContain(FixturePreimage);
    }

    /// <summary>
    /// The client reported no amount, but the wallet seam recorded a receipt under this call —
    /// independent evidence of a payment. The tool must flag it paid without inventing an amount.
    /// </summary>
    [Fact]
    public async Task Renew_FailedWithNoAmountButReceiptRecorded_FlagsPaid_WithoutClaimingAnAmount()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAuthenticatedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ReturnsAsync(L402FetchResult.Failed("https://x/api/merchant/subscription/renew", "Request timed out", 0, paidAmountSats: 0));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.TryGetProperty("amountSats", out _).Should().BeFalse("the amount is unknown, so none is claimed");
        json.GetProperty("warning").GetString().Should().Contain("may have been taken").And.Contain("Do NOT re-run");
        result.Should().NotContain("Nothing was charged");
    }

    [Fact]
    public async Task Renew_UnpaidTransportError_HintIsNeutral_NeverSaysNothingWasCharged()
    {
        SetupFetch(L402FetchResult.Failed("https://x/api/merchant/subscription/renew", "Request timed out"));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("hint").GetString().Should().Contain("transport or wallet error")
            .And.Contain("payment history")
            .And.NotContain("refused")
            .And.NotContain("Nothing was charged");
    }

    [Fact]
    public async Task Renew_PaidRedirect_ReplacesTheRetryWithTokenAdvice()
    {
        SetupFetch(new L402FetchResult
        {
            Success = false,
            Url = "https://x/api/merchant/subscription/renew",
            StatusCode = 302,
            RedirectLocation = "https://x/elsewhere",
            PaidAmountSats = 25_000,
            L402Token = $"{FixtureMacaroon}:{FixturePreimage}",
            Protocol = "L402",
            ErrorMessage = "Payment succeeded (25000 sats). The resource redirected to https://x/elsewhere. " +
                           "You have ALREADY PAID — do NOT pay again. Retry the redirect target with the returned L402 token."
        });

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("error").GetString().Should().Contain("redirect")
            .And.Contain("Do NOT pay again")
            .And.Contain("payment hash")
            .And.NotContain("Retry the redirect target");
        json.GetProperty("hint").GetString().Should().Contain("redirected").And.Contain("Do not re-pay");
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");
        result.Should().NotContain(FixturePreimage);
    }

    // ----- Retryable 503 after payment (renewal_unavailable / renewal_contended) -----
    //
    // The API answers these AFTER verifying a paid token when it cannot read the renewal price
    // floor (renewal_unavailable) or the account row is contended (renewal_contended). Nothing
    // was credited, and the SAME Authorization header is credited at most once on a retry. The
    // tool must keep the paid credential and resend it on the next call, never a new invoice.

    private static string Unavailable503(string code) =>
        "Request failed after payment: HTTP 503: {\"error\":\"" + code + "\",\"message\":" +
        "\"Could not check this renewal right now; nothing was credited. Your payment is safe: retry this exact " +
        "request with the same Authorization header in a moment; it is credited at most once.\"}";

    private void SetupPaidRetryable503(string code = "renewal_unavailable") =>
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew", Unavailable503(code), 503,
            paidAmountSats: 25_000, l402Token: $"{FixtureMacaroon}:{FixturePreimage}", protocol: "L402"));

    private void SetupRedeem(ApiCallResult result) =>
        _apiServiceMock
            .Setup(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static ApiCallResult RedeemOk(string body = RenewedJson) => new()
    {
        Success = true,
        HttpStatus = 200,
        Data = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(body)!
    };

    private static ApiCallResult RedeemProblem(int status, string? code, int? retryAfter = null) => new()
    {
        Success = false,
        HttpStatus = status,
        ErrorCode = code,
        ErrorMessage = $"fixture-string-server-message for {code}",
        RetryAfterSeconds = retryAfter
    };

    private void VerifyFetchedTimes(Times times) =>
        _l402ClientMock.Verify(c => c.PostFirstPartyAuthenticatedAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), times);

    private string[] PendingFiles() =>
        Directory.Exists(_pendingDir) ? Directory.GetFiles(_pendingDir) : Array.Empty<string>();

    [Theory]
    [InlineData("renewal_unavailable")]
    [InlineData("renewal_contended")]
    public async Task Renew_PaidThenRetryable503_ReportsTemporary_SafeToRetry_NotDoNotRerun(string code)
    {
        SetupPaidRetryable503(code);

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("errorCode").GetString().Should().Be(code);
        json.GetProperty("statusCode").GetInt32().Should().Be(503);
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("retryAfterSeconds").GetInt32().Should().Be(5);
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(25_000);
        json.GetProperty("paymentHash").GetString().Should().Be(ExpectedPaymentHash());
        json.GetProperty("message").GetString().Should()
            .Contain("temporary").And.Contain("Call renew_lightning_enable_subscription again")
            .And.Contain("does not pay a new invoice");

        // Not the paid-but-failed "do not re-run, contact support" shape: re-running is the fix.
        json.TryGetProperty("warning", out _).Should().BeFalse();
        result.Should().NotContain("Do NOT re-run").And.NotContain("Retrying would pay a new invoice");

        // The credential is saved for the retry, never shown.
        result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon).And.NotContain(FixtureApiKey);
        PendingFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task Renew_PaidThenRetryable503_SavedFileHoldsTheCredential_NotTheApiKey()
    {
        SetupPaidRetryable503();

        await Renew();

        var saved = File.ReadAllText(PendingFiles().Single());
        saved.Should().Contain(FixtureMacaroon).And.Contain(FixturePreimage);
        saved.Should().NotContain(FixtureApiKey, "the file is bound to the key by a hash, never the key itself");
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(PendingFiles().Single()).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task Renew_AfterRetryable503_NextCallResendsTheSameCredential_AndNeverPaysAgain()
    {
        SetupPaidRetryable503();
        await Renew();

        SetupRedeem(RedeemOk());
        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        json.GetProperty("currentPeriodEnd").GetString().Should().Be("2026-11-10T00:00:00Z");
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse("this call paid nothing");
        json.GetProperty("previousPayment").GetProperty("amountSats").GetInt64().Should().Be(25_000);
        json.GetProperty("message").GetString().Should().Contain("paid nothing");

        // Exactly one paid fetch across both calls, and the resend carried that payment's credential.
        VerifyFetchedTimes(Times.Once());
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(DefaultRenewUrl, FixtureMacaroon, FixturePreimage, It.IsAny<CancellationToken>()), Times.Once);
        // A resend spends nothing, so it is not budget-gated or confirmed.
        _budgetServiceMock.Verify(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon).And.NotContain(FixtureApiKey);
        PendingFiles().Should().BeEmpty("a credited payment's credential is removed");
    }

    [Theory]
    [InlineData(503, "renewal_unavailable")]
    [InlineData(503, "renewal_contended")]
    [InlineData(500, "internal_error")]
    public async Task Renew_ResendStillUnavailable_KeepsTheCredential_StaysRetryable_NeverPays(int status, string code)
    {
        SetupPaidRetryable503();
        await Renew();

        SetupRedeem(RedeemProblem(status, code, retryAfter: 7));
        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("retryAfterSeconds").GetInt32().Should().Be(7);
        json.GetProperty("errorCode").GetString().Should().Be(code);
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("previousPayment").GetProperty("paymentHash").GetString().Should().Be(ExpectedPaymentHash());
        result.Should().NotContain("Do NOT re-run");
        VerifyFetchedTimes(Times.Once());
        PendingFiles().Should().ContainSingle("the paid credential is kept until the server answers definitively");
    }

    [Fact]
    public async Task Renew_ResendTransportFailure_KeepsTheCredential_NeverPays()
    {
        SetupPaidRetryable503();
        await Renew();

        _apiServiceMock
            .Setup(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection reset"));
        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        VerifyFetchedTimes(Times.Once());
        PendingFiles().Should().ContainSingle();
    }

    /// <summary>
    /// 401 invalid_l402_token is not always permanent: the API also answers it when the price
    /// owed rose after the token was paid (a plan change, an operator raising the fixed price),
    /// and the same token is creditable again later. The credential is kept until it expires.
    /// </summary>
    [Fact]
    public async Task Renew_ResendRefused401InvalidToken_KeepsTheCredential_NotAutoRetryable_SaysWhy()
    {
        SetupPaidRetryable503();
        await Renew();

        SetupRedeem(RedeemProblem(401, "invalid_l402_token"));
        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.TryGetProperty("retryAfterSeconds", out _).Should().BeFalse("not auto-retryable");
        json.GetProperty("errorCode").GetString().Should().Be("invalid_l402_token");
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        json.TryGetProperty("credentialRemoved", out _).Should().BeFalse();
        var path = PendingFiles().Single();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("credentialExpiresInHours").ValueKind.Should().Be(JsonValueKind.Number);
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("message").GetString().Should()
            .Contain("refused").And.Contain("for now")
            .And.Contain("expired").And.Contain("credited already").And.Contain("price owed")
            .And.Contain(ExpectedPaymentHash()).And.Contain("support@lightningenable.com")
            .And.Contain(path).And.Contain("does not pay a new invoice").And.Contain("move");
        result.Should().NotContain("was removed");
        result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon).And.NotContain(FixtureApiKey);

        // Calling again resends the same credential; it never pays.
        var again = await Renew();
        JsonDocument.Parse(again).RootElement.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(
            DefaultRenewUrl, FixtureMacaroon, FixturePreimage, It.IsAny<CancellationToken>()), Times.Exactly(2));
        VerifyFetchedTimes(Times.Once());
        PendingFiles().Should().ContainSingle();
    }

    [Fact]
    public async Task Renew_PendingCredentialOfAnotherApiKey_IsNotResent()
    {
        SetupPaidRetryable503();
        await Renew();

        _apiServiceMock.Setup(a => a.ApiKey).Returns("fixture-string-other-merchant-key");
        SetupSuccessfulFetch();
        var result = await Renew();

        JsonDocument.Parse(result).RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyFetchedTimes(Times.Exactly(2));
    }

    [Fact]
    public async Task Renew_PaidThenRetryable503_CredentialCannotBeSaved_FallsBackToDoNotRerun()
    {
        // A FILE where the directory should be: the save fails, so a re-run could not resend
        // the credential and would pay again. The tool must then say do not re-run.
        File.WriteAllText(_pendingDir, "fixture-string-not-a-directory");
        try
        {
            SetupPaidRetryable503();

            var result = await Renew();

            var json = JsonDocument.Parse(result).RootElement;
            json.GetProperty("success").GetBoolean().Should().BeFalse();
            json.GetProperty("credentialSaved").GetBoolean().Should().BeFalse();
            json.GetProperty("retryable").GetBoolean().Should().BeFalse();
            json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
            json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run").And.Contain("support@lightningenable.com");
            result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon);
        }
        finally
        {
            File.Delete(_pendingDir);
        }
    }

    [Theory]
    [InlineData("renewal_unavailable")]
    [InlineData("challenge_persist_failed")]
    [InlineData("upstream_unavailable")]
    public async Task Renew_Unpaid503Transient_ReportsRetryable_NothingCharged(string code)
    {
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew",
            "HTTP 503: {\"error\":\"" + code + "\",\"message\":\"fixture-string-try-again\"}",
            503));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("errorCode").GetString().Should().Be(code);
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("hint").GetString().Should().Contain("temporary").And.Contain("Nothing was charged")
            .And.NotContain("same answer");
        PendingFiles().Should().BeEmpty();
    }

    // ----- Resend outcome mapping (review B1) -----
    //
    // On the resend the status alone does not decide whether the paid credential can still be
    // credited: the API sends transient 4xx on this path (429 from three limiters, 408 from the
    // front end). Only a recognised terminal error CODE removes the file; anything unrecognised
    // keeps it. Parity: python tests/test_renew_subscription.py TestResendMapping.

    private async Task<string> SavedThenResend(ApiCallResult resend)
    {
        SetupPaidRetryable503();
        await Renew();
        SetupRedeem(resend);
        return await Renew();
    }

    private string PendingFileFor(string renewUrl = DefaultRenewUrl, string apiKey = FixtureApiKey) =>
        PendingRenewalStore.FilePathFor(_pendingDir, apiKey, renewUrl);

    [Theory]
    [InlineData(429, "Too many requests", 9, 9)]
    [InlineData(429, "Too many failed authentication attempts", 120, 60)]
    [InlineData(429, "fixture_renewal_bucket", null, 5)]
    [InlineData(408, null, null, 5)]
    [InlineData(425, null, 3, 3)]
    [InlineData(502, null, null, 5)]
    [InlineData(307, null, null, 5)]
    public async Task Resend_TransientAnswer_KeepsTheFile_StaysRetryable_HonoursRetryAfter(
        int status, string? code, int? retryAfter, int expectedWait)
    {
        var result = await SavedThenResend(RedeemProblem(status, code, retryAfter));

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("retryAfterSeconds").GetInt32().Should().Be(expectedWait);
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        json.GetProperty("statusCode").GetInt32().Should().Be(status);
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        var path = PendingFiles().Single();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        var message = json.GetProperty("message").GetString();
        message.Should().Contain(path).And.Contain(ExpectedPaymentHash()).And.Contain("hours").And.Contain("move");
        json.GetProperty("credentialExpiresInHours").ValueKind.Should().Be(JsonValueKind.Number);
        VerifyFetchedTimes(Times.Once());
    }

    [Theory]
    [InlineData(409, "stripe_subscription_active", "card subscription")]
    [InlineData(403, "account_disabled", "support@lightningenable.com")]
    [InlineData(401, "Invalid API key", "LIGHTNING_ENABLE_API_KEY")]
    [InlineData(401, "API key required", "LIGHTNING_ENABLE_API_KEY")]
    public async Task Resend_ActionableRefusal_KeepsTheFile_NotAutoRetryable_SaysWhatToDo(int status, string code, string needle)
    {
        var result = await SavedThenResend(RedeemProblem(status, code));

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        json.GetProperty("statusCode").GetInt32().Should().Be(status);
        var path = PendingFiles().Single();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("message").GetString().Should()
            .Contain(path).And.Contain(ExpectedPaymentHash()).And.Contain("saved").And.Contain(needle);
        VerifyFetchedTimes(Times.Once());
        result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon).And.NotContain(FixtureApiKey);
    }

    [Theory]
    [InlineData(400, "invalid_authorization")]
    [InlineData(409, "business_plan_contact_support")]
    [InlineData(409, "not_eligible")]
    public async Task Resend_TerminalCode_RemovesTheFile_SaysContactSupport(int status, string code)
    {
        var result = await SavedThenResend(RedeemProblem(status, code));

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialRemoved").GetBoolean().Should().BeTrue();
        var file = json.GetProperty("credentialFile").GetString()!;
        file.Should().EndWith(".json");
        json.GetProperty("warning").GetString().Should()
            .Contain("support@lightningenable.com").And.Contain(ExpectedPaymentHash()).And.Contain(file)
            .And.Contain("was removed");
        VerifyFetchedTimes(Times.Once());
        PendingFiles().Should().BeEmpty();
    }

    // ----- A failed delete or move is reported as such, never as "removed" -----

    private async Task<string> WithSeams(PendingRenewalSeams seams, Func<Task<string>> call)
    {
        PendingRenewalStore.Seams.Value = seams;
        try
        {
            return await call();
        }
        finally
        {
            PendingRenewalStore.Seams.Value = null;
        }
    }

    [Fact]
    public async Task Resend_TerminalCode_DeleteFails_SaysTheFileIsStillThere_AndTheNextCallResendsIt()
    {
        SetupPaidRetryable503();
        await Renew();
        var path = PendingFiles().Single();
        SetupRedeem(RedeemProblem(400, "invalid_authorization"));

        var result = await WithSeams(new PendingRenewalSeams { Delete = _ => false }, () => Renew());

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialRemoved").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("warning").GetString().Should()
            .Contain("could not be removed").And.Contain("still").And.Contain(path)
            .And.Contain("resends").And.Contain("does not pay")
            .And.Contain(ExpectedPaymentHash()).And.Contain("support@lightningenable.com")
            .And.NotContain("was removed");
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task Resend_Credited_DeleteFails_SaysItWasCredited_AndTheFileMustBeRemovedByHand()
    {
        SetupPaidRetryable503();
        await Renew();
        var path = PendingFiles().Single();
        SetupRedeem(RedeemOk());

        var result = await WithSeams(new PendingRenewalSeams { Delete = _ => false }, () => Renew());

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("currentPeriodEnd").GetString().Should().Be("2026-11-10T00:00:00Z");
        json.GetProperty("credentialRemoved").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("warning").GetString().Should()
            .Contain("WAS credited").And.Contain(path).And.Contain("by hand");
    }

    [Fact]
    public async Task Resend_Credited_DeleteSucceeds_ReportsRemoved_NoWarning()
    {
        SetupPaidRetryable503();
        await Renew();
        SetupRedeem(RedeemOk());

        var json = JsonDocument.Parse(await Renew()).RootElement;

        json.GetProperty("credentialRemoved").GetBoolean().Should().BeTrue();
        json.TryGetProperty("warning", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ExpiredCredential_MoveFails_SaysTheFileIsStillThere_AndNamesIt()
    {
        var path = SeedPending(macaroon: PendingRenewalStoreTests.MacaroonWithExpiry(
            DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds()));

        var result = await WithSeams(new PendingRenewalSeams { MoveAsideExpired = _ => null }, () => Renew());

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("credentialExpired").GetBoolean().Should().BeTrue();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("error").GetString().Should()
            .Contain("could not be moved aside").And.Contain("still at " + path).And.Contain("pays nothing");
        File.Exists(path).Should().BeTrue();
        VerifyNeverFetched();
    }

    // ----- A renewal directory that cannot be read is never "absent" -----

    [Fact]
    public async Task PendingDirectoryCannotBeListed_RefusesToPay_NamesTheDirectory()
    {
        SetupSuccessfulFetch();

        var result = await WithSeams(
            new PendingRenewalSeams { ListDirectory = _ => throw new UnauthorizedAccessException("fixture denied") },
            () => Renew(withBudget: true));

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialDirectory").GetString().Should().Be(_pendingDir);
        json.GetProperty("error").GetString().Should()
            .Contain(_pendingDir).And.Contain("cannot be read").And.Contain("did not pay");
        VerifyNeverFetched();
        _budgetServiceMock.Verify(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PendingDirectoryWithNoPermissions_RefusesToPay_OnPosix()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX modes only; the seam test above covers Windows
        Directory.CreateDirectory(_pendingDir);
        File.SetUnixFileMode(_pendingDir, UnixFileMode.None);
        try
        {
            try { _ = Directory.EnumerateFileSystemEntries(_pendingDir).ToArray(); return; } // root: modes not enforced
            catch (UnauthorizedAccessException) { }
            SetupSuccessfulFetch();

            var json = JsonDocument.Parse(await Renew()).RootElement;

            json.GetProperty("success").GetBoolean().Should().BeFalse();
            json.GetProperty("credentialDirectory").GetString().Should().Be(_pendingDir);
            VerifyNeverFetched();
        }
        finally
        {
            File.SetUnixFileMode(_pendingDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData(409, "fixture_unknown_code")]
    [InlineData(404, null)]
    [InlineData(403, "invalid_l402_token")]
    [InlineData(409, "prepaid_cap_reached")]
    public async Task Resend_UnrecognisedFourXx_KeepsTheFile_FailSafe_AndSaysSo(int status, string? code)
    {
        var result = await SavedThenResend(RedeemProblem(status, code));

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        var path = PendingFiles().Single();
        json.GetProperty("message").GetString().Should().Contain("unrecognized").And.Contain(path);
        VerifyFetchedTimes(Times.Once());
    }

    [Fact]
    public async Task Resend_402_PaysNothing_KeepsTheFile_ReportsUnexpected()
    {
        var result = await SavedThenResend(new ApiCallResult { Success = false, HttpStatus = 402, ErrorMessage = "API returned 402" });

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("message").GetString().Should().Contain("unexpected");
        PendingFiles().Should().ContainSingle();
        VerifyFetchedTimes(Times.Once());
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ----- The resend goes to the URL the credential was paid at (review S1) -----

    [Theory]
    [InlineData("${LIGHTNING_ENABLE_API_URL}", DefaultRenewUrl)]
    [InlineData("  https://api.example.test/  ", WireRenewUrl)]
    public async Task Resend_UsesTheNormalizedRenewUrl_TheCredentialWasSavedFor(string rawApiUrl, string expected)
    {
        SetupPaidRetryable503();
        await Renew(apiUrl: rawApiUrl);
        _l402ClientMock.Verify(c => c.PostFirstPartyAuthenticatedAsync(
            expected, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);

        SetupRedeem(RedeemOk());
        var result = await Renew(apiUrl: rawApiUrl);

        JsonDocument.Parse(result).RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(
            expected, FixtureMacaroon, FixturePreimage, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RenewUrl_PaddedOrPlaceholderBase_NormalizesLikePython()
    {
        RenewSubscriptionTool.BuildRenewUrl("\t https://api.example.test// \n").Should().Be(WireRenewUrl);
        RenewSubscriptionTool.BuildRenewUrl("  ${LIGHTNING_ENABLE_API_URL}  ").Should().Be(DefaultRenewUrl);
    }

    // ----- A file that exists but cannot be used is never treated as absent (review S2) -----

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // No expiresAt = a file in the previous format (the expiry is derived on load).
    private string SeedPending(DateTimeOffset? savedAt = null, string preimage = FixturePreimage, string? path = null,
        string macaroon = FixtureMacaroon, DateTimeOffset? expiresAt = null)
    {
        Directory.CreateDirectory(_pendingDir);
        path ??= PendingFileFor();
        var o = new JsonObject
        {
            ["version"] = 1,
            ["renewUrl"] = DefaultRenewUrl,
            ["macaroon"] = macaroon,
            ["preimage"] = preimage,
            ["paymentHash"] = PendingRenewalStore.PaymentHashOf(preimage),
            ["paidSats"] = 25_000,
            ["savedAt"] = Iso(savedAt ?? DateTimeOffset.UtcNow),
        };
        if (expiresAt != null) o["expiresAt"] = Iso(expiresAt.Value);
        File.WriteAllText(path, o.ToJsonString());
        return path;
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("corrupt")]
    [InlineData("malformed")]
    public async Task PendingFilePresentButUnusable_RefusesToPay_NamesThePath(string kind)
    {
        var path = PendingFileFor();
        Directory.CreateDirectory(_pendingDir);
        switch (kind)
        {
            case "unreadable": Directory.CreateDirectory(path); break; // exists, cannot be read as a file
            case "corrupt": File.WriteAllText(path, "{fixture-string-not-json"); break;
            default:
                File.WriteAllText(path, "{\"renewUrl\":\"" + DefaultRenewUrl + "\",\"macaroon\":\"" + FixtureMacaroon +
                                        "\",\"preimage\":\"fixture-string-not-a-preimage\"}");
                break;
        }
        SetupSuccessfulFetch();
        SetupRedeem(RedeemOk());

        var result = await Renew(withBudget: true);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialFile").GetString().Should().Be(path);
        json.GetProperty("error").GetString().Should().Contain(path).And.Contain("move");
        VerifyNeverFetched();
        _budgetServiceMock.Verify(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        (File.Exists(path) || Directory.Exists(path)).Should().BeTrue();
    }

    [Fact]
    public async Task Save_KeepsAnExistingDifferentCredential_AndSaysSo()
    {
        var otherPreimage = new string('a', 64);
        var primary = PendingFileFor();
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAuthenticatedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Another server process saved its own paid credential in the meantime.
                SeedPending(preimage: otherPreimage);
                return L402FetchResult.Failed(
                    "https://x/api/merchant/subscription/renew", Unavailable503("renewal_unavailable"), 503,
                    paidAmountSats: 25_000, l402Token: $"{FixtureMacaroon}:{FixturePreimage}", protocol: "L402");
            });

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        JsonNode.Parse(File.ReadAllText(primary))!["preimage"]!.GetValue<string>().Should().Be(otherPreimage);
        var saved = json.GetProperty("credentialFile").GetString()!;
        saved.Should().NotBe(primary).And.Contain(ExpectedPaymentHash()[..16]);
        JsonNode.Parse(File.ReadAllText(saved))!["preimage"]!.GetValue<string>().Should().Be(FixturePreimage);
        json.GetProperty("otherCredentialFile").GetString().Should().Be(primary);
        json.GetProperty("message").GetString().Should().Contain(primary);
        PendingFiles().Should().HaveCount(2);
    }

    [Fact]
    public async Task CredentialSavedBesideAnother_IsResent_OnceTheFirstIsGone()
    {
        var other = new string('a', 64);
        var side = Path.Combine(_pendingDir,
            $"{Path.GetFileNameWithoutExtension(PendingFileFor())}-{PendingRenewalStore.PaymentHashOf(other)[..16]}.json");
        SeedPending(preimage: other, path: side);
        SetupRedeem(RedeemOk());

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(DefaultRenewUrl, FixtureMacaroon, other, It.IsAny<CancellationToken>()), Times.Once);
        VerifyNeverFetched();
        PendingFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Save_TempFileNameIsUniquePerWrite_AnotherWritersTempIsUntouched()
    {
        var primary = PendingFileFor();
        Directory.CreateDirectory(_pendingDir);
        var foreignTmp = primary + ".tmp";
        File.WriteAllText(foreignTmp, "fixture-string-other-writer");
        SetupPaidRetryable503();

        await Renew();

        File.ReadAllText(foreignTmp).Should().Be("fixture-string-other-writer");
        File.Exists(primary).Should().BeTrue();
        Directory.GetFiles(_pendingDir, "*.tmp").Should().BeEquivalentTo(new[] { foreignTmp });
    }

    [Fact]
    public async Task Save_TightensAnExistingDirectory_OnPosix()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX permissions only
        Directory.CreateDirectory(_pendingDir);
        File.SetUnixFileMode(_pendingDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                          | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                          | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        SetupPaidRetryable503();

        await Renew();

        File.GetUnixFileMode(_pendingDir).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task Messages_DoNotDependOnTheMachineCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            SetupPaidRetryable503();

            var result = await Renew();

            var message = JsonDocument.Parse(result).RootElement.GetProperty("message").GetString();
            message.Should().Contain("25,000 sats").And.NotContain("25.000");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // ----- Expiry and the way out (review S3) -----

    [Fact]
    public async Task ExpiredCredential_IsMovedAside_NotResent_NothingPaid_NextCallRenews()
    {
        var expired = DateTimeOffset.UtcNow.AddHours(-2);
        var path = SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-8),
            macaroon: PendingRenewalStoreTests.MacaroonWithExpiry(expired.ToUnixTimeSeconds()));
        SetupSuccessfulFetch();
        SetupRedeem(RedeemOk());

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("credentialExpired").GetBoolean().Should().BeTrue();
        json.GetProperty("paymentHash").GetString().Should().Be(ExpectedPaymentHash());
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        var moved = json.GetProperty("credentialFile").GetString()!;
        moved.Should().EndWith(".expired");
        json.GetProperty("warning").GetString().Should()
            .Contain("support@lightningenable.com").And.Contain(ExpectedPaymentHash()).And.Contain(moved);
        File.Exists(path).Should().BeFalse();
        File.Exists(path + ".expired").Should().BeTrue();
        VerifyNeverFetched();
        _apiServiceMock.Verify(a => a.RedeemSubscriptionRenewalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        result.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon).And.NotContain(FixtureApiKey);

        // The NEXT call renews normally.
        var next = await Renew();
        JsonDocument.Parse(next).RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        VerifyFetchedTimes(Times.Once());
    }

    [Fact]
    public async Task CredentialInsideItsLife_IsStillResent_WithTimeLeft()
    {
        SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-6), macaroon: PendingRenewalStoreTests.MacaroonWithExpiry(
            DateTimeOffset.UtcNow.AddHours(23).AddMinutes(30).ToUnixTimeSeconds()));
        SetupRedeem(RedeemProblem(503, "renewal_unavailable", 5));

        var result = await Renew();

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("credentialExpiresInHours").GetInt32().Should().Be(23);
        json.GetProperty("message").GetString().Should().Contain("about 23 hours").And.Contain("own risk");
        VerifyNeverFetched();
    }

    // ----- The credential's life comes from the credential (its macaroon's expires caveat) -----

    [Fact]
    public async Task Save_StoresTheExpiryReadFromTheMacaroon()
    {
        var expires = DateTimeOffset.UtcNow.AddDays(20);
        var macaroon = PendingRenewalStoreTests.MacaroonWithExpiry(expires.ToUnixTimeSeconds());
        SetupFetch(L402FetchResult.Failed(
            "https://x/api/merchant/subscription/renew", Unavailable503("renewal_unavailable"), 503,
            paidAmountSats: 25_000, l402Token: $"{macaroon}:{FixturePreimage}", protocol: "L402"));

        var result = await Renew();

        JsonDocument.Parse(result).RootElement.GetProperty("credentialSaved").GetBoolean().Should().BeTrue();
        var saved = JsonNode.Parse(File.ReadAllText(PendingFiles().Single()))!;
        saved["expiresAt"]!.GetValue<string>().Should().Be(Iso(DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds())));
        result.Should().NotContain(macaroon);
    }

    [Fact]
    public async Task Save_MacaroonWithoutExpiry_StoresTheThirtyDayFallback()
    {
        SetupPaidRetryable503();
        var before = DateTimeOffset.UtcNow;

        await Renew();

        var saved = JsonNode.Parse(File.ReadAllText(PendingFiles().Single()))!;
        var savedAt = DateTimeOffset.Parse(saved["savedAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        var expiresAt = DateTimeOffset.Parse(saved["expiresAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        (expiresAt - savedAt).Should().Be(TimeSpan.FromDays(30));
        savedAt.Should().BeCloseTo(before, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task CredentialWithALongTokenLife_PastSevenDays_IsStillResent()
    {
        // The server's token validity is configurable up to 30 days: a 25-day-old credential
        // whose macaroon is good for 30 must be resent, never moved aside beside a new payment.
        SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-25), macaroon: PendingRenewalStoreTests.MacaroonWithExpiry(
            DateTimeOffset.UtcNow.AddDays(5).ToUnixTimeSeconds()));
        SetupRedeem(RedeemOk());

        var json = JsonDocument.Parse(await Renew()).RootElement;

        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        VerifyNeverFetched();
    }

    [Fact]
    public async Task OldFormatFile_UnreadableExpiry_FallsBackToThirtyDays_NotSeven()
    {
        SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-8).AddMinutes(30));
        SetupRedeem(RedeemProblem(503, "renewal_unavailable", 5));

        var json = JsonDocument.Parse(await Renew()).RootElement;

        json.GetProperty("resubmitted").GetBoolean().Should().BeTrue();
        json.GetProperty("credentialExpiresInHours").GetInt32().Should().Be(22 * 24);
        VerifyNeverFetched();
    }

    [Fact]
    public async Task OldFormatFile_UnreadableExpiry_PastThirtyDaysAndAnHour_IsExpired()
    {
        SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-30).AddHours(-2));

        var json = JsonDocument.Parse(await Renew()).RootElement;

        json.GetProperty("credentialExpired").GetBoolean().Should().BeTrue();
        VerifyNeverFetched();
    }

    [Fact]
    public async Task StoredExpiry_IsUsed_WhenPresent()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddHours(-2);
        SeedPending(savedAt: DateTimeOffset.UtcNow.AddDays(-1), expiresAt: expiresAt);

        var json = JsonDocument.Parse(await Renew()).RootElement;

        json.GetProperty("credentialExpired").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain(Iso(expiresAt)).And.NotContain("7-day");
        VerifyNeverFetched();
    }
}
