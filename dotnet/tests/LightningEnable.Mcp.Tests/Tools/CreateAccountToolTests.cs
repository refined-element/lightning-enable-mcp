using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;
using FluentAssertions;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Tests for the self-bootstrapping create_lightning_enable_account tool.
/// Mirrors AgentSettleToolTests (L402 fetch) + PayInvoiceToolTests (out-of-band
/// confirmation): asserts it POSTs the email, honors budget/confirmation, stores the API key
/// (never overwriting another account's key), and never returns the key
/// (<c>shared/credential-boundary.json</c>).
/// </summary>
public partial class CreateAccountToolTests : IDisposable
{
    private readonly Mock<IL402HttpClient> _l402ClientMock = new();
    private readonly Mock<IBudgetService> _budgetServiceMock = new();
    private readonly Mock<IBudgetConfigurationService> _configServiceMock = new();
    private readonly List<string> _tempDirs = new();

    /// <summary>
    /// The whole environment the tool sees: empty unless a test adds to it, so a
    /// LIGHTNING_ENABLE_API_KEY (or a container flag) on the test machine never leaks in.
    /// </summary>
    private readonly Dictionary<string, string?> _env = new();

    private const string TestEmail = "agent@example.com";
    private const string TestKey = "le_live_abc123";

    private const string AccountJson =
        "{\"status\":\"active\",\"merchantId\":123,\"apiKey\":\"le_live_abc123\"," +
        "\"email\":\"agent@example.com\",\"planTier\":\"individual\",\"subscriptionStatus\":\"trialing\"," +
        "\"trialEndsAt\":\"2026-08-05T00:00:00Z\",\"dashboardUrl\":\"https://api.lightningenable.com/dashboard\"}";

    public CreateAccountToolTests()
    {
        // Point config writes at a throwaway temp directory by default.
        _configServiceMock.Setup(c => c.ConfigFilePath).Returns(NewTempPath());
    }

    /// <summary>config.json in a fresh temp directory of its own (key files go beside it).</summary>
    private string NewTempPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"le-mcp-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return Path.Combine(dir, "config.json");
    }

    private string ConfigPath => _configServiceMock.Object.ConfigFilePath;

    // The signup endpoint, faked: queued answers, every request recorded. Nothing is sent anywhere.
    private readonly FakeSignupClient _signup = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private Action<string>? _crash;
    private TimeSpan _lockTimeout = TimeSpan.FromSeconds(2);
    private Mock<IOperationLedger>? _ledger;

    private const string SignupMacaroon = "fixture-string-signup-macaroon";
    private const string SignupInvoice = "lnbc1000n1fixturesignupinvoice";
    private static readonly string SignupPreimage = string.Concat(Enumerable.Repeat("a1", 32));
    private static readonly string SignupPaymentHash = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(SignupPreimage))).ToLowerInvariant();

    internal sealed class FakeSignupClient : ISignupClient
    {
        public Queue<Func<ClaimHttpResponse>> Responses { get; } = new();
        public List<(string Body, string? Authorization)> Posts { get; } = new();
        public string SignupUrl => FirstPartyOrigin.ResolveApiBaseUrl() + "/api/signup/l402";

        public void Enqueue(int status, string body) => Responses.Enqueue(() => new ClaimHttpResponse(status, body));
        public void EnqueueThrow(Exception ex) => Responses.Enqueue(() => throw ex);

        public Task<ClaimHttpResponse> PostAsync(string jsonBody, string? authorization, CancellationToken cancellationToken)
        {
            Posts.Add((jsonBody, authorization));
            if (Responses.Count == 0)
                throw new InvalidOperationException("fixture-string: no signup answer queued");
            return Task.FromResult(Responses.Dequeue()());
        }
    }

    private static string ChallengeBody(long sats = 100) => new JsonObject
    {
        ["invoice"] = SignupInvoice,
        ["macaroon"] = SignupMacaroon,
        ["paymentHash"] = SignupPaymentHash,
        ["expiresAt"] = DateTimeOffset.UtcNow.AddMinutes(10).UtcDateTime.ToString("O"),
        ["priceSats"] = sats,
        ["instructions"] = "Pay the Lightning invoice, then retry.",
    }.ToJsonString();

    /// <summary>The wallet pays and returns the preimage (counted in <see cref="PayCount"/>).</summary>
    private void SetupPay() =>
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? macaroon, string _, long __, CancellationToken ___) => $"{macaroon}:{SignupPreimage}");

    /// <summary>How many times the wallet was asked to pay.</summary>
    private int PayCount => _l402ClientMock.Invocations.Count(i => i.Method.Name == nameof(IL402HttpClient.PayChallengeAsync));

    /// <summary>The tool, run with this test's environment only.</summary>
    private async Task<string> CreateAccount(
        string email, int maxSats = 1000, string? confirmationNonce = null, IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null, IBudgetConfigurationService? configService = null)
    {
        using var _ = CredentialEnvironment.Use(_env);
        return await CreateAccountTool.RunAsync(
            email, maxSats, confirmationNonce, server: null, l402Client: l402Client, budgetService: budgetService,
            paymentHistory: null, configService: configService, signupClient: _signup, operationLedger: _realLedger ?? _ledger?.Object,
            options: new SignupOptions
            {
                // Never the real home directory, whatever the test passes.
                ConfigPath = configService?.ConfigFilePath ?? ConfigPath,
                UtcNow = () => _now,
                CrashPoint = _crash,
                ProcessLocks = _locks,
                LockTimeout = _lockTimeout,
            },
            cancellationToken: default);
    }

    private static string AccountBody(string apiKey, long merchantId = 123, string planTier = "individual",
        string dashboardUrl = "https://api.lightningenable.com/dashboard") => new JsonObject
    {
        ["status"] = "active",
        ["merchantId"] = merchantId,
        ["apiKey"] = apiKey,
        ["email"] = TestEmail,
        ["planTier"] = planTier,
        ["subscriptionStatus"] = "trialing",
        ["trialEndsAt"] = "2026-08-05T00:00:00Z",
        ["dashboardUrl"] = dashboardUrl,
    }.ToJsonString();

    private void SetupSuccessfulFetch(long paidSats = 100, string body = AccountJson)
    {
        _signup.Enqueue(402, ChallengeBody(paidSats));
        _signup.Enqueue(200, body);
        SetupPay();
    }

    private static ApprovalCheckResult Approval(ApprovalLevel level, long sats = 1000, decimal usd = 0.05m, string? denial = null) =>
        new()
        {
            Level = level,
            AmountSats = sats,
            AmountUsd = usd,
            DenialReason = denial,
            RemainingSessionBudgetUsd = 5.00m
        };

    // ----- Validation -----

    [Fact]
    public async Task CreateAccount_MissingEmail_ReturnsError_DoesNotFetch()
    {
        var result = await CreateAccount(
            email: "", l402Client: _l402ClientMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Contain("Email is required");
        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("missing@domain")]
    [InlineData("@nolocal.com")]
    public async Task CreateAccount_InvalidEmail_ReturnsError(string badEmail)
    {
        var result = await CreateAccount(
            email: badEmail, l402Client: _l402ClientMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Contain("not a valid email");
    }

    [Fact]
    public async Task CreateAccount_NoClient_ReturnsError()
    {
        var result = await CreateAccount(
            email: TestEmail, l402Client: null);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Contain("No wallet configured");
    }

    // ----- Budget gating -----

    [Fact]
    public async Task CreateAccount_BudgetDenied_ReturnsError_DoesNotFetch()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.Deny, denial: "over session limit"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object,
            budgetService: _budgetServiceMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Contain("denied by budget policy");
        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
    }

    [Theory]
    [InlineData(ConfirmationChannelKind.Stderr)]
    [InlineData(ConfirmationChannelKind.Webhook)]
    [InlineData(ConfirmationChannelKind.File)]
    public async Task CreateAccount_RequiresConfirmation_DoesNotLeakCode_DoesNotFetch(ConfirmationChannelKind channel)
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: 5.00m));
        ConfirmationTestSetup.SetupDelivered(
            _budgetServiceMock, channel, "ABC123", 1000, 5.00m, "create_lightning_enable_account");

        // No McpServer → elicitation unavailable → out-of-band approval-channel path.
        var result = await CreateAccount(
            email: TestEmail, maxSats: 500, l402Client: _l402ClientMock.Object,
            budgetService: _budgetServiceMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("requiresConfirmation").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("confirmationChannel").GetString()
            .Should().Be(channel.ToString().ToLowerInvariant());
        json.RootElement.TryGetProperty("nonce", out _).Should().BeFalse("the code must never be in the result");
        result.Should().NotContain("ABC123", "the confirmation code must not leak into the model-visible result");
        json.RootElement.GetProperty("expiresInSeconds").GetInt32().Should().Be(120);

        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
    }

    [Theory]
    [InlineData("first_payment", "0.001")]
    [InlineData("above_threshold", "5.00")]
    public async Task CreateAccount_Confirmation_NamesWhyItIsNeeded(string reason, string usdText)
    {
        // Issue #154: the first payment of a session is not "above the auto-approve threshold".
        var usd = decimal.Parse(usdText, System.Globalization.CultureInfo.InvariantCulture);
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: usd) with { ConfirmationReason = reason });
        ConfirmationTestSetup.SetupDelivered(
            _budgetServiceMock, ConfirmationChannelKind.Stderr, "ABC123", 500, usd, "create_lightning_enable_account");

        var result = await CreateAccount(
            email: TestEmail, maxSats: 500, l402Client: _l402ClientMock.Object,
            budgetService: _budgetServiceMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("confirmationReason").GetString().Should().Be(reason);
        var message = json.GetProperty("message").GetString()!;
        var expected = reason == "first_payment"
            ? "first payment of this session, which always needs confirmation (session.requireApprovalForFirstPayment)"
            : "above the auto-approve threshold";
        message.Should().Contain(expected).And.NotContain("$0.00");
        _budgetServiceMock.Verify(b => b.RequestConfirmationAsync(
            It.Is<ConfirmationRequest>(r => r.Summary.Contains(expected) && !r.Summary.Contains("$0.00")),
            It.IsAny<CancellationToken>()), Times.Once);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task CreateAccount_RefuseChannel_RefusesWithoutActivating()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: 5.00m));
        ConfirmationTestSetup.SetupRefused(_budgetServiceMock);

        var result = await CreateAccount(
            email: TestEmail, maxSats: 500, l402Client: _l402ClientMock.Object,
            budgetService: _budgetServiceMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("requiresConfirmation").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("confirmationChannel").GetString().Should().Be("refuse");
        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task CreateAccount_WithConfirmationNonce_ProceedsAndConsumesBoundToToolAndDestination()
    {
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: 5.00m));
        _budgetServiceMock.Setup(b => b.ValidateAndConsumeConfirmation(
                "ABC123", 500, "create_lightning_enable_account", It.Is<string>(u => u.EndsWith("/api/signup/l402"))))
            .Returns(new PendingConfirmation { Nonce = "ABC123", AmountSats = 500, ToolName = "create_lightning_enable_account" });
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, maxSats: 500, confirmationNonce: "abc123",
            l402Client: _l402ClientMock.Object, budgetService: _budgetServiceMock.Object,
            configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        json.RootElement.TryGetProperty("apiKey", out _).Should().BeFalse("the key is stored, never returned");
        result.Should().NotContain(TestKey);
        json.RootElement.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();

        // Code upcased; bound to amount + tool + signup destination.
        _budgetServiceMock.Verify(b => b.ValidateAndConsumeConfirmation(
            "ABC123", 500, "create_lightning_enable_account",
            It.Is<string>(u => u.EndsWith("/api/signup/l402"))), Times.Once);
        _signup.Posts.Should().HaveCount(2, "the 402, then the paid retry");
        PayCount.Should().Be(1);
    }

    // ----- Signup flow -----

    [Fact]
    public async Task CreateAccount_PostsEmailToSignupEndpoint()
    {
        SetupSuccessfulFetch();

        await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        _signup.Posts.Should().HaveCount(2);
        _signup.Posts[0].Body.Should().Contain(TestEmail);
        _signup.Posts[0].Authorization.Should().BeNull("the first request asks for the 402");
        _signup.Posts[1].Body.Should().Be(_signup.Posts[0].Body);
        _signup.Posts[1].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
        _l402ClientMock.Verify(c => c.PayChallengeAsync(SignupMacaroon, SignupInvoice, 1000L, It.IsAny<CancellationToken>()),
            Times.Once);

        // A3: bootstrap must NOT go through the generic GET/HEAD-only path, nor the self-paying POST.
        _l402ClientMock.Verify(c => c.FetchWithL402Async(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateAccount_Success_ReturnsMerchantDetailsAndStorage_NeverTheKey()
    {
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        CredentialBoundary.AssertNoRemovedFields(result);
        result.Should().NotContain(TestKey);
        json.RootElement.GetProperty("merchantId").GetInt64().Should().Be(123, "the server's number, as sent");
        json.RootElement.GetProperty("planTier").GetString().Should().Be("individual");
        json.RootElement.GetProperty("subscriptionStatus").GetString().Should().Be("trialing");
        json.RootElement.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(100);
    }

    [Fact]
    public async Task CreateAccount_Success_MergesApiKeyIntoConfig()
    {
        var configPath = NewTempPath();
        _configServiceMock.Setup(c => c.ConfigFilePath).Returns(configPath);
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("config").GetProperty("written").GetBoolean().Should().BeTrue();

        File.Exists(configPath).Should().BeTrue();
        var saved = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        saved["lightningEnableApiKey"]!.GetValue<string>().Should().Be("le_live_abc123");
    }

    [Fact]
    public async Task CreateAccount_ConfigMerge_PreservesExistingKeys()
    {
        var configPath = NewTempPath();
        File.WriteAllText(configPath,
            "{\"wallets\":{\"nwcConnectionString\":\"nostr+walletconnect://keep-me\"},\"currency\":\"USD\"}");
        _configServiceMock.Setup(c => c.ConfigFilePath).Returns(configPath);
        SetupSuccessfulFetch();

        await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var saved = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        saved["lightningEnableApiKey"]!.GetValue<string>().Should().Be("le_live_abc123");
        saved["wallets"]!["nwcConnectionString"]!.GetValue<string>().Should().Be("nostr+walletconnect://keep-me");
        saved["currency"]!.GetValue<string>().Should().Be("USD");
    }

    // ----- Paid-but-retry-failed (money already left the wallet) -----
    //
    // These mirror Python's TestCreateAccountPaidButRetryFailed. The shared invariant:
    // whenever the activation invoice SETTLED, the tool MUST surface activation.paid +
    // amountSats and tell the agent not to retry. Dropping that signal makes the agent
    // pay the ~100 sat fee again on every retry.

    /// <summary>
    /// Duplicate email — the single most likely failure. The server mints a fresh
    /// challenge with no existing-merchant pre-check (enumeration safety), so the client
    /// pays BEFORE the 409 is known. L402HttpClient passes the real amountSats on this
    /// path, so paidAmountSats: 100 is what production actually emits here.
    /// </summary>
    [Fact]
    public async Task CreateAccount_PaidButDuplicateEmail_SurfacesPaidSignal_AndSaysDoNotRetry()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\",\"message\":\"email already registered\"}");
        SetupPay();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be("merchant_exists");

        // The signal that stops the retry loop: money moved.
        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.GetProperty("amountSats").GetInt64().Should().Be(100);

        // The agent must be told, unambiguously, not to pay again.
        json.GetProperty("warning").GetString().Should().Contain("Do NOT pay again").And.Contain("Do NOT re-run");

        // ...and must NOT be told the service might just be down (that invites a retry).
        result.Should().NotContain("service is unavailable");
        PayCount.Should().Be(1);
    }

    /// <summary>
    /// Pending payment (Strike/OpenNode in flight): the client commits the spend, writes the
    /// receipt and throws. The tool's hint must not contradict "do not retry it".
    /// </summary>
    [Fact]
    public async Task CreateAccount_PaidButPending_SurfacesPaidSignal_AndDoesNotBlameWallet()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new InvalidOperationException(
                "Payment has not settled yet (tracking ID: strike-123) — it may still succeed or fail. " +
                "Do not retry it; check its status with the provider."));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be("payment_unproven");

        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.GetProperty("amountSats").GetInt64().Should().Be(100, "the invoice amount");
        json.GetProperty("warning").GetString().Should().Contain("Do NOT pay again");

        // Direct contradiction of the client's own "do not retry" guidance.
        result.Should().NotContain("Check wallet balance");
    }

    /// <summary>Settled-without-preimage: the money left the wallet but no proof exists.</summary>
    [Fact]
    public async Task CreateAccount_PaidButNoPreimage_SurfacesPaidSignal()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new InvalidOperationException(
                "Payment succeeded (tracking ID: strike-456) but wallet did not return a usable preimage. " +
                "L402 requires a preimage for verification."));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(100);
        result.Should().NotContain("Check wallet balance");
    }

    /// <summary>
    /// The inverse guard: a genuinely UNPAID failure (no wallet / budget refusal — the client bails
    /// before the wallet is asked) must NOT claim money moved; the wallet hint is correct here.
    /// </summary>
    [Fact]
    public async Task CreateAccount_UnpaidFailure_DoesNotClaimPaid()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(
                "NWC wallet not configured. Set NWC_CONNECTION_STRING environment variable."));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();

        // No money moved → no do-not-retry warning, and the wallet hint is appropriate.
        json.TryGetProperty("warning", out _).Should().BeFalse();
        json.GetProperty("hint").GetString().Should().Contain("wallet");
    }

    [Fact]
    public async Task CreateAccount_NoApiKeyInResponse_ReturnsError()
    {
        SetupSuccessfulFetch(body: "{\"status\":\"active\",\"merchantId\":\"m1\"}");

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Be("api_key_not_returned");
    }

    [Fact]
    public async Task CreateAccount_NonJsonResponse_ReturnsError()
    {
        SetupSuccessfulFetch(body: "<html>gateway error</html>");

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        // Round 5b: a stable code (resultParity); the explanation is in the message.
        json.RootElement.GetProperty("error").GetString().Should().Be("invalid_response");
        json.RootElement.GetProperty("message").GetString().Should().Contain("not valid JSON");
        json.RootElement.GetProperty("paid").GetBoolean().Should().BeTrue();
    }

    // ----- Credential boundary: storage, never output (shared/credential-boundary.json) -----

    [Fact]
    public async Task Success_StoresTheKeyInTheEmptyConfigSlot_ReportsWhere_AndNeverReturnsIt()
    {
        File.WriteAllText(ConfigPath,
            "{\"wallets\":{\"nwcConnectionString\":\"nostr+walletconnect://keep-me\"},\"currency\":\"USD\"}");
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue(result);
        CredentialBoundary.AssertNoRemovedFields(result);
        result.Should().NotContain(TestKey);

        using var contract = CredentialBoundary.Contract();
        var storage = json.GetProperty("apiKeyStorage");
        storage.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            contract.RootElement.GetProperty("apiKeyStorage").GetProperty("fields").EnumerateArray().Select(e => e.GetString()));
        storage.GetProperty("written").GetBoolean().Should().BeTrue();
        storage.GetProperty("location").GetString().Should().Be("config");
        storage.GetProperty("path").GetString().Should().Be(ConfigPath);
        storage.GetProperty("active").GetBoolean().Should().BeTrue();
        storage.GetProperty("host").GetString().Should().Be("mcp_server");
        storage.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);

        var config = json.GetProperty("config");
        config.GetProperty("written").GetBoolean().Should().BeTrue();
        config.GetProperty("path").GetString().Should().Be(ConfigPath);
        config.GetProperty("key").GetString().Should().Be("lightningEnableApiKey", "the field name, never the value");

        var note = json.GetProperty("apiKeyNote").GetString()!;
        note.Should().Contain(ConfigPath).And.Contain("machine running the MCP server").And.Contain("active");
        note.Should().Contain("they open that file").And.NotContain("read the file", "a person opens the file; the agent is never told to read it");
        note.Should().Contain("do not read it into this conversation");

        var saved = JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();
        saved["lightningEnableApiKey"]!.GetValue<string>().Should().Be(TestKey);
        saved["wallets"]!["nwcConnectionString"]!.GetValue<string>().Should().Be("nostr+walletconnect://keep-me");
        saved["currency"]!.GetValue<string>().Should().Be("USD");
    }

    [Fact]
    public async Task AnotherAccountsKeyInTheConfig_IsLeftInPlace_AndTheNewKeyIsSavedSeparately_NotActive()
    {
        const string otherKey = "fixture-string-older-account-key";
        File.WriteAllText(ConfigPath, $"{{\"lightningEnableApiKey\":\"{otherKey}\"}}");
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue(result);
        result.Should().NotContain(TestKey).And.NotContain(otherKey);
        var keyFile = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        var storage = json.GetProperty("apiKeyStorage");
        storage.GetProperty("written").GetBoolean().Should().BeTrue();
        storage.GetProperty("location").GetString().Should().Be("key_file");
        storage.GetProperty("path").GetString().Should().Be(keyFile);
        storage.GetProperty("active").GetBoolean().Should().BeFalse();
        json.GetProperty("config").GetProperty("written").GetBoolean().Should().BeFalse();
        json.GetProperty("config").GetProperty("error").GetString()
            .Should().Be("another account's API key is configured on this server; it was left in place");
        json.GetProperty("message").GetString().Should().Contain("keeps using the key it already has")
            .And.Contain("stored separately");
        json.GetProperty("apiKeyNote").GetString().Should().Contain(keyFile).And.Contain("not active");

        JsonNode.Parse(File.ReadAllText(ConfigPath))!["lightningEnableApiKey"]!.GetValue<string>()
            .Should().Be(otherKey, "another account's key is never overwritten");
        File.ReadAllText(keyFile).Trim().Should().Be(TestKey);
    }

    [Fact]
    public async Task AKeyInTheEnvironment_CountsAsAnotherAccount()
    {
        _env["LIGHTNING_ENABLE_API_KEY"] = "fixture-string-environment-key";
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var storage = JsonDocument.Parse(result).RootElement.GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("key_file");
        storage.GetProperty("active").GetBoolean().Should().BeFalse();
        File.Exists(ConfigPath).Should().BeFalse("the config slot was not touched");
        result.Should().NotContain("fixture-string-environment-key");
    }

    [Fact]
    public async Task MalformedConfig_IsNotOverwritten_AndTheKeyGoesToTheKeyFile()
    {
        var original = "{ this is not valid json wallets keep-me";
        File.WriteAllText(ConfigPath, original);
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue(result);
        result.Should().NotContain(TestKey);
        json.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("key_file");
        json.GetProperty("config").GetProperty("written").GetBoolean().Should().BeFalse();
        File.ReadAllText(ConfigPath).Should().Be(original);
    }

    [Fact]
    public async Task KeyNotSavedAfterPayment_ReportsPaidAndCreated_NamesDashboardRecovery_NeverSuggestsPayingAgain()
    {
        // Every place the key can go fails: the config is unparseable (never overwritten) and every
        // key-file write fails.
        File.WriteAllText(ConfigPath, "fixture-string-not-json {");
        using var blocked = CredentialBoundary.BlockKeyFiles();
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("keyNotSaved");
        var signup = spec.GetProperty("createAccount");
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be(spec.GetProperty("error").GetString());
        json.GetProperty("stage").GetString().Should().Be(spec.GetProperty("stage").GetString());
        json.GetProperty("paid").GetBoolean().Should().Be(spec.GetProperty("paid").GetBoolean());
        json.GetProperty("accountCreated").GetBoolean().Should().Be(spec.GetProperty("accountCreated").GetBoolean());
        json.GetProperty("retryable").GetBoolean().Should().Be(signup.GetProperty("retryable").GetBoolean());

        var recovery = json.GetProperty(signup.GetProperty("recoveryField").GetString()!);
        recovery.GetProperty("method").GetString().Should().Be(signup.GetProperty("recoveryMethod").GetString());
        recovery.GetProperty("dashboardUrl").GetString().Should().Be("https://api.lightningenable.com/dashboard");
        recovery.GetProperty("instructions").GetString().Should()
            .Contain(TestEmail).And.Contain("Settings").And.Contain("regenerate").And.Contain("do not pay again");

        json.GetProperty("merchantId").GetInt64().Should().Be(123);
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        var storage = json.GetProperty("apiKeyStorage");
        storage.GetProperty("written").GetBoolean().Should().BeFalse();
        storage.GetProperty("location").GetString().Should().Be("none");
        storage.GetProperty("path").ValueKind.Should().Be(JsonValueKind.Null);
        storage.GetProperty("error").GetString().Should().StartWith("config: ").And.Contain("; key file: ");
        json.GetProperty("config").GetProperty("written").GetBoolean().Should().BeFalse();
        json.GetProperty("message").GetString()!.ToLowerInvariant().Should()
            .Contain("do not pay again").And.Contain("do not run this tool again");

        result.Should().NotContain(TestKey);
        CredentialBoundary.AssertNoRemovedFields(result);
        var lower = result.ToLowerInvariant();
        lower.Replace("do not pay again", "").Should().NotContain("pay again");
        lower.Should().NotContain("re-run").And.NotContain("try again");
    }

    [Theory]
    [InlineData("LIGHTNING_ENABLE_CONTAINER")]
    [InlineData("LIGHTNING_ENABLE_HOSTED")]
    public async Task NotDurableStorage_RefusesBeforeAnyPaymentOrBudgetCheck(string flag)
    {
        _env[flag] = "1";
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, budgetService: _budgetServiceMock.Object,
            configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("preflight");
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be(spec.GetProperty("notDurable").GetString());
        json.GetProperty("stage").GetString().Should().Be(spec.GetProperty("stage").GetString());
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("message").GetString().Should().Contain("LIGHTNING_ENABLE_PERSISTENT_STORAGE=1");
        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
        _budgetServiceMock.Verify(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DurableStorageDeclared_Proceeds()
    {
        _env["LIGHTNING_ENABLE_CONTAINER"] = "1";
        _env["LIGHTNING_ENABLE_PERSISTENT_STORAGE"] = "1";
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        JsonDocument.Parse(result).RootElement.GetProperty("success").GetBoolean().Should().BeTrue(result);
    }

    [Fact]
    public async Task UnwritableConfigDirectory_RefusesBeforeAnyPayment()
    {
        var blocker = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "not-a-directory");
        File.WriteAllText(blocker, "fixture-string-a-file");
        _configServiceMock.Setup(c => c.ConfigFilePath).Returns(Path.Combine(blocker, "config.json"));
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("error").GetString().Should().Be("storage_not_writable");
        json.GetProperty("stage").GetString().Should().Be("preflight");
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        _signup.Posts.Should().BeEmpty("nothing was requested");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task ASyntheticKeyPlantedInUpstreamFieldsAndErrors_AppearsNowhere_InTheResultOrStderr()
    {
        // A key no pattern scrub knows, echoed by the server in fields the tool passes through,
        // and carried by the storage error the tool reports.
        var key = CredentialBoundary.SyntheticKey("signup");
        SetupSuccessfulFetch(body: AccountBody(key, planTier: "tier " + key,
            dashboardUrl: "https://api.lightningenable.com/dashboard?k=" + key));
        File.WriteAllText(ConfigPath, "fixture-string-not-json {");

        string result;
        using (var stderr = new StderrCapture())
        using (CredentialFile.Inject(new CredentialFile.Faults
               { WriteException = new IOException("disk full while writing " + key), AppliesTo = path => !Path.GetFileName(path).StartsWith(".le-write-probe")
                                    // The signup state still saves: this test is about the key write.
                                    && Path.GetFileName(Path.GetDirectoryName(path)) != "signup" }))
        {
            result = await CreateAccount(
                email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);
            stderr.Text.Should().NotContain(key);
        }

        result.Should().NotContain(key);
        result.Should().NotContain(JsonSerializer.Serialize(key).Trim('"'));
        CredentialBoundary.AssertNoRemovedFields(result);
        JsonDocument.Parse(result).RootElement.GetProperty("error").GetString().Should().Be("api_key_not_saved");
    }

    // ----- Error scrubbing / truncation -----

    [Fact]
    public void Scrub_RedactsCredentialTokens()
    {
        CreateAccountTool.Scrub("your key is le_live_supersecret ok").Should().NotContain("supersecret");
        CreateAccountTool.Scrub("auth Bearer abc.def.ghi").Should().Contain("[REDACTED]");
        CreateAccountTool.Scrub("shopify shpat_zzz123").Should().NotContain("shpat_zzz123");
        CreateAccountTool.Scrub("stripe sk_live_deadbeef").Should().NotContain("sk_live_deadbeef");
    }

    [Fact]
    public void Scrub_TruncatesLongMessages()
    {
        var scrubbed = CreateAccountTool.Scrub(new string('x', 500));
        scrubbed.Length.Should().BeLessThanOrEqualTo(203); // 200 + "..."
        scrubbed.Should().EndWith("...");
    }

    [Fact]
    public async Task CreateAccount_FetchFails_ScrubsAndTruncatesServerBody()
    {
        // Key appears early so we prove redaction runs BEFORE truncation.
        var leaky = "le_live_leakedkey :: " + new string('y', 400);
        _signup.Enqueue(500, leaky);

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("error").GetString().Should().Be("signup_rejected");
        var error = json.RootElement.GetProperty("message").GetString()!;
        error.Should().Contain("HTTP 500");
        error.Should().NotContain("leakedkey", "the API-key-shaped token must be redacted");
        error.Length.Should().BeLessThanOrEqualTo(203, "the server body must be truncated");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task A6_ANumericMerchantId_NamesTheKeyFile_AndIsReported()
    {
        File.WriteAllText(ConfigPath, "{\"lightningEnableApiKey\":\"fixture-string-another-account\"}");
        SetupSuccessfulFetch(body: AccountBody("fixture-string-new-account-key", merchantId: 42));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("merchantId").GetInt64().Should().Be(42, result);
        Path.GetFileName(json.GetProperty("apiKeyStorage").GetProperty("path").GetString())
            .Should().Be("account-42.key", "the merchant id is a JSON number in the real API");
    }

    [Fact]
    public async Task B1_ARealShapeKeyInAPaidFailure_IsRedactedBeforeTruncation()
    {
        var canary = CredentialBoundary.RealShapeKey(7);
        // The key straddles the 300-character detail cut: redacting after truncation would leave a fragment.
        var leaky = JsonSerializer.Serialize(new { message = new string('y', 280) + " " + canary + " tail" });
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(500, leaky);
        SetupPay();

        string result;
        using (var stderr = new StderrCapture())
        {
            result = await CreateAccount(
                email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);
            stderr.Text.Should().NotContain(canary);
        }

        result.Should().NotContain(canary).And.NotContain(canary[..12]);
        JsonDocument.Parse(result).RootElement.GetProperty("paid").GetBoolean().Should().BeTrue(result);
    }

    [Fact]
    public async Task B1_SensitiveMembersOfTheAccountBody_NeverReachTheResult()
    {
        var body = JsonNode.Parse(AccountBody("fixture-string-new-account-key"))!.AsObject();
        body["dashboardUrl"] = "https://api.lightningenable.com/dashboard?session=x";
        body["webhookSecret"] = "fixture-string-webhook-value-0001";
        body["planTier"] = "individual fixture-string-webhook-value-0001";
        SetupSuccessfulFetch(body: body.ToJsonString());

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        result.Should().NotContain("fixture-string-webhook-value-0001");
        JsonDocument.Parse(result).RootElement.GetProperty("success").GetBoolean().Should().BeTrue(result);
    }

    // ----- Client throws (paid vs unpaid) -----

    /// <summary>
    /// The client throws AFTER the activation fee settled. The receipt seam
    /// (ReceiptRecordingWalletService) records its write on the ambient scope during the
    /// payment — reproduced here through the same internal <c>RecordWrite</c> it calls — so
    /// the result must carry the paid signal and a do-not-re-run warning, or the agent pays again.
    /// </summary>
    [Fact]
    public async Task CreateAccount_ClientThrowsAfterPayment_SurfacesPaidSignal_AndSaysDoNotRetry()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new HttpRequestException("connection reset after paying le_live_leakedkey"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain("Do NOT pay again")
            .And.Contain("support@lightningenable.com")
            .And.Contain(TestEmail);
        json.GetProperty("detail").GetString().Should().NotContain("leakedkey");
    }

    [Fact]
    public async Task CreateAccount_ClientThrowsBeforePayment_KeepsPlainErrorShape()
    {
        _signup.EnqueueThrow(new InvalidOperationException("fixture-string unexpected failure"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("error").GetString().Should().Be("Error creating Lightning Enable account: fixture-string unexpected failure");
        json.TryGetProperty("activation", out _).Should().BeFalse("nothing was paid, so no paid claim");
        json.TryGetProperty("warning", out _).Should().BeFalse();
        PayCount.Should().Be(0);
    }

    // ----- Paid, then the retry failed in transport -----

    [Fact]
    public async Task CreateAccount_PaidThenRetryTransportFailure_SurfacesPaidSignal_AndRetriesWithTheSavedToken()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.EnqueueThrow(new HttpRequestException("connection reset"));
        SetupPay();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(100);
        json.GetProperty("message").GetString().Should().Contain("Do not pay again").And.Contain("pays nothing");
        result.Should().NotContain("before any payment was made");
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task CreateAccount_FailedWithAReceiptRecorded_FlagsPaid()
    {
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new TimeoutException("Request timed out"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain("Do NOT pay again");
    }

    [Fact]
    public async Task CreateAccount_UnpaidTransportError_HintIsNeutral()
    {
        _signup.EnqueueThrow(new TaskCanceledException("Request timed out"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        // Contract firstRequestFailure: no 402 arrived, so nothing was requested or paid, and no
        // advice about a wallet payment possibly settling.
        json.GetProperty("hint").GetString().Should().Contain("nothing was requested or paid")
            .And.NotContain("settle").And.NotContain("payment history");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task CreateAccount_PaidRedirect_SaysDoNotPayAgain_NeverRetryTheRedirectTarget()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(302, "");
        SetupPay();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("message").GetString().Should().Contain("redirect")
            .And.Contain("Do NOT pay again")
            .And.NotContain("Retry the redirect target");
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch { /* best-effort cleanup */ }
        }
    }
}
