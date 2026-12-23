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
public class CreateAccountToolTests : IDisposable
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

    /// <summary>The tool, run with this test's environment only.</summary>
    private async Task<string> CreateAccount(
        string email, int maxSats = 1000, string? confirmationNonce = null, IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null, IBudgetConfigurationService? configService = null)
    {
        using var _ = CredentialEnvironment.Use(_env);
        return await CreateAccountTool.CreateLightningEnableAccount(
            email, maxSats, confirmationNonce, server: null, l402Client: l402Client, budgetService: budgetService,
            paymentHistory: null, configService: configService);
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
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, string _, long __, CancellationToken ___) =>
                L402FetchResult.Succeeded(url, body, 200, "application/json", paidAmountSats: paidSats,
                    l402Token: "macaroon:preimage", protocol: "L402"));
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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

        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ----- Signup flow -----

    [Fact]
    public async Task CreateAccount_PostsEmailToSignupEndpoint()
    {
        SetupSuccessfulFetch();

        await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.Is<string>(u => u.EndsWith("/api/signup/l402")),
            It.Is<string>(b => b.Contains(TestEmail)),
            1000L,
            It.IsAny<CancellationToken>()), Times.Once);

        // A3: bootstrap must NOT go through the generic GET/HEAD-only path.
        _l402ClientMock.Verify(c => c.FetchWithL402Async(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed(
                "https://x/api/signup/l402",
                "Request failed after payment: HTTP 409: {\"error\":\"merchant_exists\",\"message\":\"email already registered\"}",
                409, paidAmountSats: 100, l402Token: "macaroon:preimage", protocol: "L402"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Contain("already registered");

        // The signal that stops the retry loop: money moved.
        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.GetProperty("amountSats").GetInt64().Should().Be(100);

        // The agent must be told, unambiguously, not to pay again.
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");

        // ...and must NOT be told the service might just be down (that invites a retry).
        result.Should().NotContain("service is unavailable");
    }

    /// <summary>
    /// Pending payment (Strike/OpenNode in flight). The client explicitly says
    /// "Do not retry it" — the tool's hint must not contradict that with
    /// "check wallet balance and configuration".
    /// </summary>
    [Fact]
    public async Task CreateAccount_PaidButPending_SurfacesPaidSignal_AndDoesNotBlameWallet()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed(
                "https://x/api/signup/l402",
                "Payment has not settled yet (tracking ID: strike-123) — it may still succeed or fail. " +
                "Do not retry it; check its status with the provider.",
                402, paidAmountSats: 100));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();

        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.GetProperty("amountSats").GetInt64().Should().Be(100);
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");

        // Direct contradiction of the client's own "do not retry" guidance.
        result.Should().NotContain("Check wallet balance");
    }

    /// <summary>
    /// Settled-without-preimage (Strike/OpenNode). The money left the wallet but no
    /// proof exists; the client returns 402 after RecordSpend. Same invariant.
    /// </summary>
    [Fact]
    public async Task CreateAccount_PaidButNoPreimage_SurfacesPaidSignal()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed(
                "https://x/api/signup/l402",
                "Payment succeeded (tracking ID: strike-456) but wallet did not return a usable preimage. " +
                "L402 requires a preimage for verification.",
                402, paidAmountSats: 100));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(100);
        result.Should().NotContain("Check wallet balance");
    }

    /// <summary>
    /// The inverse guard: a genuinely UNPAID failure (no wallet / budget refusal —
    /// the client bails before paying) must NOT claim money moved, and here the
    /// wallet/config hint is correct and should survive.
    /// </summary>
    [Fact]
    public async Task CreateAccount_UnpaidFailure_DoesNotClaimPaid()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed(
                "https://x/api/signup/l402",
                "402 Payment Required but NWC wallet not configured. Set NWC_CONNECTION_STRING environment variable.",
                402, paidAmountSats: 0));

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
        json.RootElement.GetProperty("error").GetString().Should().Contain("no apiKey");
    }

    [Fact]
    public async Task CreateAccount_NonJsonResponse_ReturnsError()
    {
        SetupSuccessfulFetch(body: "<html>gateway error</html>");

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("error").GetString().Should().Contain("not valid JSON");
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
        // Every place the key can go fails: the config is unparseable (never overwritten) and the
        // fallback key file's path is occupied by a directory.
        File.WriteAllText(ConfigPath, "fixture-string-not-json {");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key"));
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _l402ClientMock.Verify(c => c.PostFirstPartyAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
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
               { WriteException = new IOException("disk full while writing " + key), AppliesTo = path => !Path.GetFileName(path).StartsWith(".le-write-probe") }))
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
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed("https://x/api/signup/l402", leaky, 500));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result);
        var error = json.RootElement.GetProperty("error").GetString()!;
        error.Should().NotContain("leakedkey", "the API-key-shaped token must be redacted");
        error.Length.Should().BeLessThanOrEqualTo(203, "the server body must be truncated");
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
        // The key straddles the 200-character cut: redacting after truncation would leave a fragment.
        var leaky = new string('y', 180) + " " + canary + " tail";
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(L402FetchResult.Failed("https://x/api/signup/l402", leaky, 500, paidAmountSats: 100));

        string result;
        using (var stderr = new StderrCapture())
        {
            result = await CreateAccount(
                email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);
            stderr.Text.Should().NotContain(canary);
        }

        result.Should().NotContain(canary).And.NotContain(canary[..12]);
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
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ThrowsAsync(new HttpRequestException("connection reset after paying le_live_leakedkey"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run")
            .And.Contain("support@lightningenable.com")
            .And.Contain(TestEmail);
        json.GetProperty("error").GetString().Should().StartWith("Error creating Lightning Enable account:")
            .And.NotContain("leakedkey");
    }

    [Fact]
    public async Task CreateAccount_ClientThrowsBeforePayment_KeepsPlainErrorShape()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("name resolution failed"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").ValueKind.Should().Be(JsonValueKind.Null);
        json.GetProperty("error").GetString().Should().Be("Error creating Lightning Enable account: name resolution failed");
        json.TryGetProperty("activation", out _).Should().BeFalse("nothing was paid, so no paid claim");
        json.TryGetProperty("warning", out _).Should().BeFalse();
    }

    // ----- Paid, then the retry failed in transport (the shape L402HttpClient now returns) -----

    private void SetupPostFirstParty(L402FetchResult result) =>
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task CreateAccount_PaidThenRetryTransportFailure_SurfacesPaidSignal_AndSaysDoNotRetry()
    {
        SetupPostFirstParty(L402FetchResult.Failed(
            "https://x/api/signup/l402",
            "Payment succeeded (100 sats) but the request failed after payment: request failed (connection reset). Do NOT pay again.",
            statusCode: 0, paidAmountSats: 100, l402Token: "macaroon:preimage", protocol: "L402"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("activation").GetProperty("amountSats").GetInt64().Should().Be(100);
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run").And.Contain(TestEmail);
        result.Should().NotContain("before any payment was made");
    }

    [Fact]
    public async Task CreateAccount_FailedWithNoAmountButReceiptRecorded_FlagsPaid_WithoutClaimingAnAmount()
    {
        _l402ClientMock
            .Setup(c => c.PostFirstPartyAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => PaymentReceiptScope.Current!.RecordWrite(true))
            .ReturnsAsync(L402FetchResult.Failed("https://x/api/signup/l402", "Request timed out", 0, paidAmountSats: 0));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("receipt_written").GetBoolean().Should().BeTrue();
        var activation = json.GetProperty("activation");
        activation.GetProperty("paid").GetBoolean().Should().BeTrue();
        activation.TryGetProperty("amountSats", out _).Should().BeFalse("the amount is unknown, so none is claimed");
        json.GetProperty("warning").GetString().Should().Contain("may have been taken").And.Contain("Do NOT re-run");
    }

    [Fact]
    public async Task CreateAccount_UnpaidTransportError_HintIsNeutral()
    {
        SetupPostFirstParty(L402FetchResult.Failed("https://x/api/signup/l402", "Request timed out"));

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("hint").GetString().Should().Contain("transport or wallet error")
            .And.Contain("payment history")
            .And.NotContain("before any payment was made");
    }

    [Fact]
    public async Task CreateAccount_PaidRedirect_ReplacesTheRetryWithTokenAdvice()
    {
        SetupPostFirstParty(new L402FetchResult
        {
            Success = false,
            Url = "https://x/api/signup/l402",
            StatusCode = 302,
            RedirectLocation = "https://x/elsewhere",
            PaidAmountSats = 100,
            L402Token = "macaroon:preimage",
            Protocol = "L402",
            ErrorMessage = "Payment succeeded (100 sats). The resource redirected to https://x/elsewhere. " +
                           "You have ALREADY PAID — do NOT pay again. Retry the redirect target with the returned L402 token."
        });

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("error").GetString().Should().Contain("redirect")
            .And.Contain("Do NOT pay again")
            .And.NotContain("Retry the redirect target");
        json.GetProperty("hint").GetString().Should().Contain("redirected").And.Contain("Do not re-pay");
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
