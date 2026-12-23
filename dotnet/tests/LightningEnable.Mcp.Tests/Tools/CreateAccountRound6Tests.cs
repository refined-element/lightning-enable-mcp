using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 6 (fifth review): a signup in phase <c>paying</c> is never stepped back, deleted or
/// given a new invoice; the ledger decision is read from disk; the paid-save failure keeps the
/// stable codes; the state is loaded before the wallet check; already_activated reports a key
/// only when it is on disk now; the hash is ASCII-only. Every test counts wallet payments.
/// </summary>
public partial class CreateAccountToolTests
{
    /// <summary>A real ledger (file-backed) for the C1 tests; wins over the mock when set.</summary>
    private IOperationLedger? _realLedger;

    private string LedgerPath => Path.Combine(Path.GetDirectoryName(ConfigPath)!, "operations.jsonl");

    private static string SignupOperationId => IdempotentWalletService.DeriveOperationId(SignupInvoice);

    private void ApproveEverything() =>
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.AutoApprove));

    private Task<string> SignupWithBudget(string? nonce = null) =>
        CreateAccount(email: TestEmail, confirmationNonce: nonce, l402Client: _l402ClientMock.Object,
            budgetService: _budgetServiceMock.Object, configService: _configServiceMock.Object);

    // ── C1: a paying state never gets a new invoice ────────────────────────────────

    [Fact]
    public async Task R6_C1_Paying_StaleInProcessLedger_LineWrittenByAnotherInstance_IsUnknown_PaysNothing()
    {
        var mine = new OperationLedger(LedgerPath);
        mine.Lookup("fixture-string-warm-the-cache").Should().BeNull(); // this instance has read the file once
        new OperationLedger(LedgerPath).RecordSubmitted(SignupOperationId, 100, "nwc"); // another process
        _realLedger = mine;
        SaveSignupState(SignupState.Paying);
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0, "the other instance's line on disk proves the wallet may have been asked");
        _signup.Posts.Should().BeEmpty();
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying");
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R6_C1_Paying_LedgerNeverSawIt_ButTheInvoiceExpired_IsUnknown_NeverANewInvoice()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(-1));
        SetupPay();
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        PayCount.Should().Be(0);
        _signup.Posts.Should().BeEmpty("a paying state is never replaced by a new invoice");
        File.Exists(SignupStatePath()).Should().BeTrue("a paying state is never deleted");
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R6_C1_Paying_ConfirmationWait_ThenExpiry_NeverRequestsOrPaysANewInvoice()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        _budgetServiceMock.Setup(b => b.CheckApprovalLevelAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Approval(ApprovalLevel.FormConfirm, usd: 5.00m));
        ConfirmationTestSetup.SetupDelivered(
            _budgetServiceMock, ConfirmationChannelKind.Stderr, "ABC123", 1000, 5.00m, "create_lightning_enable_account");
        SetupPay();

        var first = await SignupWithBudget();

        J(first).GetProperty("requiresConfirmation").GetBoolean().Should().BeTrue(first);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying", "never stepped back to challenge");
        PayCount.Should().Be(0);

        // The human takes longer than the invoice lives; the next call is approved outright.
        _now = _now.AddMinutes(30);
        ApproveEverything();
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson);

        var second = await SignupWithBudget();

        J(second).GetProperty("error").GetString().Should().Be("payment_state_unknown", second);
        PayCount.Should().Be(0, "no second fee: the saved invoice expired and a new one is never requested");
        _signup.Posts.Should().BeEmpty();
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R6_C1_FailedLedgerAppend_InThisProcess_StillCountsAsSubmitted()
    {
        // The ledger path is a directory: every append fails; the in-process record stays.
        var blocked = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "ledger-is-a-directory");
        Directory.CreateDirectory(blocked);
        var ledger = new OperationLedger(blocked);
        ledger.RecordSubmitted(SignupOperationId, 100, "nwc");
        _realLedger = ledger;
        SaveSignupState(SignupState.Paying);
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0);
        _signup.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R6_C1_Paying_LedgerFileWithoutTheInvoice_Unexpired_PaysThatSameInvoiceOnce()
    {
        new OperationLedger(LedgerPath).RecordSubmitted("ln:fixture-string-another-operation", 5, "nwc");
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        var invoices = new List<string>();
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback((string? _, string invoice, long _, CancellationToken _) =>
            {
                invoices.Add(invoice);
                SignupFile()["phase"]!.GetValue<string>().Should().Be("paying", "the state stays paying until the wallet answers");
            })
            .ReturnsAsync((string? macaroon, string _, long __, CancellationToken ___) => $"{macaroon}:{SignupPreimage}");
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        invoices.Should().Equal(new[] { SignupInvoice }, "the SAME saved invoice, once");
        _signup.Posts.Should().ContainSingle("no new 402: only the paid retry");
    }

    [Fact]
    public async Task R6_C1_PreWalletRefusal_KeepsPaying_ThenTheSameInvoiceIsPaid_NeverASecond402()
    {
        _realLedger = new OperationLedger(LedgerPath);
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Budget check failed: fixture-string session limit"));

        var first = await Signup();

        J(first).GetProperty("error").GetString().Should().Be("payment_refused", first);
        J(first).GetProperty("paid").GetBoolean().Should().BeFalse();
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying", "never stepped back, even after a refusal");

        SetupPay();
        _signup.Enqueue(200, AccountJson);
        var second = await Signup();

        J(second).GetProperty("success").GetBoolean().Should().BeTrue(second);
        _signup.Posts.Should().HaveCount(2, "the first 402, then the paid retry: no second invoice");
        _signup.Posts[1].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
    }

    [Fact]
    public async Task R6_C1_InvoiceAboveMaxSats_IsRefusedBeforePaying_AndTheChallengeIsKept()
    {
        _realLedger = new OperationLedger(LedgerPath);
        var invoice = TestInvoices.Build("lnbc1000n"); // a readable 100-sat invoice
        var challenge = JsonNode.Parse(ChallengeBody())!.AsObject();
        challenge["invoice"] = invoice;
        _signup.Enqueue(402, challenge.ToJsonString());
        SetupPay();

        var raw = await CreateAccount(email: TestEmail, maxSats: 50, l402Client: _l402ClientMock.Object,
            configService: _configServiceMock.Object);

        J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
        J(raw).GetProperty("paid").GetBoolean().Should().BeFalse();
        PayCount.Should().Be(0);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("challenge", "the wallet was never involved");
    }

    // ── M1: the saved macaroon and preimage never reach a result ───────────────────

    [Fact]
    public async Task R6_M1_A401EchoingTheToken_NeverPutsTheMacaroonOrPreimageInTheResult()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(401, new JsonObject
        {
            ["error"] = "invalid_token",
            ["detail"] = $"L402 {SignupMacaroon}:{SignupPreimage} was refused",
            ["message"] = $"refused L402 {SignupMacaroon}:{SignupPreimage}",
        }.ToJsonString());

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("invalid_l402_token", raw);
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R6_M1_AnExceptionEchoingThePreimage_OnAResumedState_IsRedacted()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        _signup.EnqueueThrow(new InvalidOperationException($"fixture-string failure {SignupMacaroon} {SignupPreimage}"));

        var raw = await Signup();

        J(raw).GetProperty("paid").GetBoolean().Should().BeTrue(raw);
        AssertNoSignupSecrets(raw);
    }

    // ── M2: already_activated reports a key only when it is on disk now ────────────

    private void SaveDoneState(string? keyPath, string? keySha, string location = MerchantKeyStore.LocationKeyFile,
        string? pendingSha = null, string phase = SignupState.Done, string? preimage = null)
    {
        new SignupState(SignupDir, SignupApiUrl, SignupState.NormalizeEmail(TestEmail))
        {
            PaymentHash = SignupPaymentHash,
            ExpiresAt = _now.AddMinutes(10).UtcDateTime.ToString("O"),
            PriceSats = 100,
            Phase = phase,
            Invoice = phase == SignupState.Done ? null : SignupInvoice,
            Macaroon = phase == SignupState.Done ? null : SignupMacaroon,
            Preimage = preimage,
            KeyLocation = keyPath == null ? null : location,
            KeyPath = keyPath,
            KeySha256 = keySha,
            PendingKeySha256 = pendingSha,
            ChallengedAt = _now.UtcDateTime.ToString("O"),
            CompletedAt = phase == SignupState.Done ? _now.UtcDateTime.ToString("O") : null,
        }.Save();
    }

    [Fact]
    public async Task R6_M2_Done_TheRecordedKeyFileIsGone_IsTheNoKeyForm_WithDashboardRecovery()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey));

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("stage").GetString().Should().Be("already_activated", raw);
        json.GetProperty("success").GetBoolean().Should().BeFalse();
        json.GetProperty("error").GetString().Should().Be("already_activated");
        json.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeFalse();
        json.GetProperty("recovery").GetProperty("method").GetString().Should().Be("dashboard");
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R6_M2_Done_TheFileHoldsADifferentKeyNow_IsTheNoKeyForm()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        File.WriteAllText(keyPath, "fixture-string-some-other-key-0003");
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("already_activated", raw);
        J(raw).GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task R6_M2_Done_TheKeyIsStillThere_ReportsItsStorage()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        File.WriteAllText(keyPath, TestKey);
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey));

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        J(raw).GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
        J(raw).GetProperty("apiKeyStorage").GetProperty("path").GetString().Should().Be(Path.GetFullPath(keyPath));
        raw.Should().NotContain(TestKey);
    }

    // ── M4: the paid phase could not be saved ──────────────────────────────────────

    /// <summary>The wallet pays, and from that moment every write to the signup state fails.</summary>
    private IDisposable FailSignupStateWritesAfterPaying()
    {
        var failing = false;
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Callback(() => failing = true)
            .ReturnsAsync((string? macaroon, string _, long __, CancellationToken ___) => $"{macaroon}:{SignupPreimage}");
        return CredentialFile.Inject(new CredentialFile.Faults
        {
            WriteException = new IOException("fixture-string disk full"),
            AppliesTo = path => failing && Path.GetFileName(path).StartsWith("signup-", StringComparison.Ordinal),
        });
    }

    [Fact]
    public async Task R6_M4_PaidSaveFailed_Then5xx_IsPaymentStateUnknown_WithTheProofNote_NeverFreeText()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        string raw;
        using (FailSignupStateWritesAfterPaying())
            raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        json.GetProperty("stage").GetString().Should().Be("signup_retry");
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeTrue();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("stateNote").GetString().Should().Contain("proof of payment could not be saved");
        json.GetProperty("recovery").GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        _signup.Posts.Should().HaveCount(2, "the retry is still sent with the in-memory token");
        _signup.Posts[1].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
        PayCount.Should().Be(1);
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R6_M4_PaidSaveFailed_Then200_StoresTheKey_WithTheProofNote()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson);
        string raw;
        using (FailSignupStateWritesAfterPaying())
            raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeTrue();
        J(raw).GetProperty("stateNote").GetString().Should().Contain("proof of payment could not be saved");
        PayCount.Should().Be(1);
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R6_M4_PaidSaveFailed_Then409MerchantExists_KeepsTheStableCode()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");
        string raw;
        using (FailSignupStateWritesAfterPaying())
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("merchant_exists", raw);
        J(raw).GetProperty("stateNote").GetString().Should().Contain("proof of payment could not be saved");
    }

    [Fact]
    public async Task R6_M4_PaidSaveFailed_Then401_KeepsTheStableCode()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(401, "{\"error\":\"invalid_token\"}");
        string raw;
        using (FailSignupStateWritesAfterPaying())
            raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("invalid_l402_token", raw);
        J(raw).GetProperty("stateNote").GetString().Should().Contain("proof of payment could not be saved");
    }

    // ── M5: the state is loaded before the wallet and client checks ────────────────

    [Fact]
    public async Task R6_M5_Paid_WithoutAWallet_StillRetries_AndPaysNothing()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(200, AccountJson);

        var raw = await CreateAccount(email: TestEmail, l402Client: null, configService: _configServiceMock.Object);

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _signup.Posts.Should().ContainSingle();
        _signup.Posts[0].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
    }

    [Fact]
    public async Task R6_M5_Done_WithoutAWallet_AnswersAlreadyActivated()
    {
        SaveDoneState(null, null);

        var raw = await CreateAccount(email: TestEmail, l402Client: null, configService: _configServiceMock.Object);

        J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
        _signup.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R6_M5_Fresh_WithoutAWallet_IsStillTheNoWalletAnswer()
    {
        var raw = await CreateAccount(email: TestEmail, l402Client: null, configService: _configServiceMock.Object);

        J(raw).GetProperty("error").GetString().Should().Contain("No wallet configured", raw);
        _signup.Posts.Should().BeEmpty();
    }

    // ── L6: a past token deadline is worded as expired ─────────────────────────────

    [Fact]
    public async Task R6_L6_APastTokenDeadline_IsWordedAsExpired_NeverUntil()
    {
        var expired = _now.AddMinutes(-5).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        new SignupState(SignupDir, SignupApiUrl, SignupState.NormalizeEmail(TestEmail))
        {
            PaymentHash = SignupPaymentHash,
            ExpiresAt = _now.AddMinutes(-30).UtcDateTime.ToString("O"),
            TokenExpiresAt = expired,
            PriceSats = 100,
            Phase = SignupState.Paid,
            Invoice = SignupInvoice,
            Macaroon = SignupMacaroon,
            Preimage = SignupPreimage,
        }.Save();
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");

        var raw = await Signup();

        var note = J(raw).GetProperty("recovery").GetProperty("retryDeadlineNote").GetString()!;
        note.Should().Contain($"expired at {expired}").And.NotContain("until");
        J(raw).GetProperty("recovery").GetProperty("tokenExpiresAt").GetString().Should().Be(expired);
    }

    [Fact]
    public void R6_L6_TokenDeadlineWindow_FutureIsUntil_PastIsExpired()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        using (TokenDeadline.UseClock(() => now))
        {
            TokenDeadline.IsExpired("2026-12-23T11:59:59Z").Should().BeTrue();
            TokenDeadline.IsExpired("2026-12-23T12:00:01Z").Should().BeFalse();
            TokenDeadline.IsExpired(null).Should().BeFalse();
            TokenDeadline.Window("2026-12-23T12:00:01Z").Should().StartWith("until 2026-12-23T12:00:01Z");
            TokenDeadline.Window("2026-12-23T11:00:00Z").Should().StartWith("expired at 2026-12-23T11:00:00Z")
                .And.NotContain("until");
        }
    }

    // ── L7: 409 on a retry whose recorded key is on disk ───────────────────────────

    [Fact]
    public async Task R6_L7_409OnARetry_WithThePendingKeyInTheConfigSlot_IsAlreadyActivatedWithThatStorage()
    {
        File.WriteAllText(ConfigPath, new JsonObject { ["lightningEnableApiKey"] = TestKey }.ToJsonString());
        SaveDoneState(null, null, pendingSha: MerchantKeyStore.KeySha256(TestKey), phase: SignupState.Paid,
            preimage: SignupPreimage);
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("stage").GetString().Should().Be("already_activated", raw);
        json.GetProperty("success").GetBoolean().Should().BeTrue();
        json.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
        json.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("config");
        SignupFile()["phase"]!.GetValue<string>().Should().Be("done");
        SignupFile()["keySha256"]!.GetValue<string>().Should().Be(MerchantKeyStore.KeySha256(TestKey));
        raw.Should().NotContain(TestKey);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R6_L7_409OnARetry_WithTheRecordedKeyFile_IsAlreadyActivatedWithThatStorage()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        File.WriteAllText(keyPath, TestKey);
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey), phase: SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");

        var raw = await Signup();

        J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
        J(raw).GetProperty("apiKeyStorage").GetProperty("path").GetString().Should().Be(Path.GetFullPath(keyPath));
    }

    [Fact]
    public async Task R6_L7_409OnARetry_TheRecordedKeyIsNotOnDisk_IsStillMerchantExists()
    {
        SaveDoneState(null, null, pendingSha: MerchantKeyStore.KeySha256(TestKey), phase: SignupState.Paid,
            preimage: SignupPreimage);
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("merchant_exists", raw);
    }

    // ── L1: the hash is ASCII-only ─────────────────────────────────────────────────

    private static string Hex16(string material) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant()[..16];

    public static IEnumerable<object[]> AsciiOnlyEmails() => new[]
    {
        // The reviewer's five mismatching inputs: nothing but A-Z is lowercased, nothing but
        // space, tab, CR and LF is trimmed.
        new object[] { "ΟΔΟΣ@example.test", "ΟΔΟΣ@example.test" },
        new object[] { "İnci@example.test", "İnci@example.test" },
        new object[] { "\u001Cagent@example.test", "\u001Cagent@example.test" },
        new object[] { "agent@example.test ", "agent@example.test " },
        new object[] { "straße@example.test", "straße@example.test" },
        // And more.
        new object[] { "agent@example.test", "agent@example.test" },
        new object[] { "Agent@Example.TEST", "agent@example.test" },
        new object[] { " agent@example.test ", "agent@example.test" },
        new object[] { "\tagent@example.test\r\n", "agent@example.test" },
        new object[] { "A.B@EXAMPLE.test", "a.b@example.test" },
        new object[] { "agent+TAG@example.test", "agent+tag@example.test" },
        new object[] { "ÉMILE@example.test", "Émile@example.test" },
        new object[] { "Kelvin@example.test", "Kelvin@example.test" },
        new object[] { "Istanbul@example.test", "istanbul@example.test" },
        new object[] { " agent@example.test", " agent@example.test" },
        new object[] { "\u000Bagent@example.test", "\u000Bagent@example.test" },
        new object[] { "\u000Cagent@example.test", "\u000Cagent@example.test" },
        new object[] { "agent@example.test\u0085", "agent@example.test\u0085" },
        new object[] { "agent@example.test　", "agent@example.test　" },
        new object[] { "Z@Z.Z", "z@z.z" },
        new object[] { "@[\\]^_`{|}~@X", "@[\\]^_`{|}~@x" },
    };

    [Theory]
    [MemberData(nameof(AsciiOnlyEmails))]
    public void R6_L1_NormalizeEmail_IsAsciiOnly(string input, string expected)
    {
        SignupState.NormalizeEmail(input).Should().Be(expected);
        SignupState.HashFor(SignupState.NormalizeApiUrl("https://api.lightningenable.com"), SignupState.NormalizeEmail(input))
            .Should().Be(Hex16("https://api.lightningenable.com|" + expected));
    }

    public static IEnumerable<object[]> AsciiOnlyApiUrls() => new[]
    {
        new object[] { "https://api.lightningenable.com", "https://api.lightningenable.com" },
        new object[] { "https://API.LightningEnable.com/", "https://api.lightningenable.com" },
        new object[] { "  https://api.lightningenable.com  ", "https://api.lightningenable.com" },
        new object[] { "https://api.lightningenable.com:443", "https://api.lightningenable.com:443" },
        new object[] { "https://api.lightningenable.com/v1/", "https://api.lightningenable.com/v1" },
        new object[] { "HTTPS://Api.Example.com/Path/", "https://api.example.com/Path" },
        new object[] { "http://localhost:5096", "http://localhost:5096" },
        new object[] { "https://İstanbul.example", "https://İstanbul.example" },
        new object[] { "https://bücher.example/", "https://bücher.example" },
        new object[] { "https://BÜCHER.example/", "https://bÜcher.example" },
        new object[] { "https://api.lightningenable.com///", "https://api.lightningenable.com" },
        new object[] { "\thttps://api.lightningenable.com\r\n", "https://api.lightningenable.com" },
        new object[] { " https://api.lightningenable.com", " https://api.lightningenable.com" },
        new object[] { "https://User@Host.Example/Mixed/Case/", "https://user@host.example/Mixed/Case" },
    };

    [Theory]
    [MemberData(nameof(AsciiOnlyApiUrls))]
    public void R6_L1_NormalizeApiUrl_IsAsciiOnly(string input, string expected) =>
        SignupState.NormalizeApiUrl(input).Should().Be(expected);

    [Theory]
    [InlineData(null, "https://api.lightningenable.com")]
    [InlineData("", "https://api.lightningenable.com")]
    [InlineData("   ", "https://api.lightningenable.com")]
    [InlineData(" ${LIGHTNING_ENABLE_API_URL} ", "https://api.lightningenable.com")]
    [InlineData("${X}/", "https://api.lightningenable.com")]
    [InlineData(" https://API.example.test/ ", "https://api.example.test")]
    [InlineData(" https://api.example.test", " https://api.example.test")]
    public void R6_L1_TheEnvironmentValue_IsTrimmedBeforeThePlaceholderCheck(string? raw, string expected) =>
        SignupState.ApiUrlFromEnvironment(raw).Should().Be(expected);

    /// <summary>
    /// Writes the hashes of the coordinator's input pairs, when asked (cross-port diff):
    /// LE_TEST_HASH_INPUTS (a JSON list of [apiUrl, email]) and LE_TEST_HASH_OUTPUT.
    /// </summary>
    [Fact]
    public void R6_L1_HashInputs_WriteTheOutputWhenAsked()
    {
        var input = Environment.GetEnvironmentVariable("LE_TEST_HASH_INPUTS");
        var output = Environment.GetEnvironmentVariable("LE_TEST_HASH_OUTPUT");
        if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output)) return;
        var pairs = JsonNode.Parse(File.ReadAllText(input))!.AsArray();
        var hashes = new JsonArray();
        foreach (var pair in pairs)
        {
            var apiUrl = SignupState.ApiUrlFromEnvironment(pair![0]!.GetValue<string>());
            hashes.Add(SignupState.HashFor(apiUrl, SignupState.NormalizeEmail(pair[1]!.GetValue<string>())));
        }
        File.WriteAllText(output, hashes.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    // ── L3: the timestamp test, exactly ────────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-29T04:04:48Z", true)]
    [InlineData("2026-12-29T04:04:48.123Z", true)]
    [InlineData("2026-12-29T04:04:48.1234567+00:00", true)]
    [InlineData("2026-12-29T04:04:48-05:30", true)]
    [InlineData("2026-12-29T04:04Z", false)]                 // seconds are required
    [InlineData("2026-12-29T04:04:48Z\n", false)]            // no trailing newline
    [InlineData(" 2026-12-29T04:04:48Z", false)]             // no surrounding whitespace
    [InlineData("2026-12-29T04:04:48", false)]               // a zone is required
    [InlineData("2026-12-29 04:04:48Z", false)]
    [InlineData("2026-12-29T04:04:48.Z", false)]
    [InlineData("٢٠٢٦-12-29T04:04:48Z", false)] // ASCII digits only
    [InlineData("2026-12-29T04:04:4８Z", false)]
    public void R6_L3_IsIsoTimestamp_IsExactlyTheContractsDefinition(string value, bool expected) =>
        CredentialRedaction.IsIsoTimestamp(value).Should().Be(expected);

    // ── retryable matches the recovery shape, on every paid answer ─────────────────

    [Fact]
    public async Task R6_EveryPaidAnswer_RetryableMatchesTheRecoveryShape()
    {
        var answers = new List<string>();
        var n = 0;

        async Task PaidRetry(Action enqueue)
        {
            var email = $"walk{++n}@example.test";
            SaveSignupState(SignupState.Paid, preimage: SignupPreimage, email: email);
            enqueue();
            answers.Add(await Signup(email));
        }

        await PaidRetry(() => _signup.Enqueue(503, "{\"error\":\"unavailable\"}"));
        await PaidRetry(() => _signup.Enqueue(429, "{\"error\":\"rate_limited\"}"));
        await PaidRetry(() => _signup.EnqueueThrow(new HttpRequestException("fixture-string reset")));
        await PaidRetry(() => _signup.Enqueue(401, "{\"error\":\"invalid_token\"}"));
        await PaidRetry(() => _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}"));
        await PaidRetry(() => _signup.Enqueue(409, "{\"error\":\"conflict\"}"));
        await PaidRetry(() => _signup.Enqueue(302, ""));
        await PaidRetry(() => _signup.Enqueue(400, "{\"error\":\"bad_request\"}"));
        await PaidRetry(() => _signup.Enqueue(200, "not json"));
        await PaidRetry(() => _signup.Enqueue(200, "{\"status\":\"active\"}"));
        await PaidRetry(() => _signup.EnqueueThrow(new InvalidOperationException("fixture-string escaped")));

        // Paying, no ledger: payment_state_unknown.
        SaveSignupState(SignupState.Paying, email: "walk-paying@example.test");
        answers.Add(await Signup("walk-paying@example.test"));

        // Fresh: the wallet call fails after it may have been asked.
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("fixture-string timeout"));
        answers.Add(await Signup("walk-fresh@example.test"));

        // The wallet saw money move but returned no proof: payment_unproven.
        _signup.Enqueue(402, ChallengeBody());
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                PaymentReceiptScope.Current!.RecordWrite(true);
                throw new InvalidOperationException("Payment has not settled yet.");
            });
        answers.Add(await Signup("walk-unproven@example.test"));
        J(answers[^1]).GetProperty("error").GetString().Should().Be("payment_unproven", answers[^1]);

        // The paid phase could not be saved, then a 5xx.
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        using (FailSignupStateWritesAfterPaying())
            answers.Add(await Signup("walk-unsaved@example.test"));

        // A done state whose key is gone.
        SaveDoneState(Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-9.key"), MerchantKeyStore.KeySha256(TestKey));
        answers.Add(await Signup());

        answers.Should().HaveCountGreaterThan(13);
        foreach (var raw in answers)
        {
            ProducerSellUrlTests.AssertPaidAnswerConsistent(raw);
            AssertNoSignupSecrets(raw);
        }
    }

    // ── Smoke item 1 (signup side): only detail is copied from an error body, scrubbed ──

    [Fact]
    public async Task R6_Smoke1_Paid5xx_BodyWithGluedKeys_NothingUnredactedReachesTheAnswer()
    {
        var key = string.Concat(Enumerable.Repeat("Ab3+", 11))[..43] + "=";
        var glued = "7" + key + "x";
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(500, new JsonObject
        {
            ["error"] = glued,
            ["message"] = "failed " + glued,
            ["hint"] = glued,
            ["context"] = new JsonObject { ["note"] = glued },
        }.ToJsonString());

        var raw = await Signup();

        var decoded = JsonNode.Parse(raw)!.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        decoded.Should().NotContain(key, raw);
        J(raw).GetProperty("detail").GetString().Should().Contain("[REDACTED]");
    }

    // ── Smoke item 2 (phases.paid): a paid state whose key is already on disk finishes locally ──

    [Fact]
    public async Task R6_Smoke2_Paid_PendingKeyInConfig_FinishesLocally_NoRequest()
    {
        // The kill point: the key reached config.json, the state still says paid + pendingKeySha256.
        File.WriteAllText(ConfigPath, new JsonObject { ["lightningEnableApiKey"] = TestKey }.ToJsonString());
        SaveDoneState(keyPath: null, keySha: null, pendingSha: MerchantKeyStore.KeySha256(TestKey),
            phase: SignupState.Paid, preimage: SignupPreimage);

        var raw = await Signup();

        _signup.Posts.Should().BeEmpty("the key is on disk: no request is sent");
        PayCount.Should().Be(0);
        var json = J(raw);
        json.GetProperty("stage").GetString().Should().Be("already_activated", raw);
        json.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        json.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be(MerchantKeyStore.LocationConfig);
        var state = SignupFile();
        state["phase"]!.GetValue<string>().Should().Be(SignupState.Done);
        state["keySha256"]!.GetValue<string>().Should().Be(MerchantKeyStore.KeySha256(TestKey));
        state["keyLocation"]!.GetValue<string>().Should().Be(MerchantKeyStore.LocationConfig);
        state.ContainsKey("pendingKeySha256").Should().BeFalse();
        state.ContainsKey("preimage").Should().BeFalse();
        state.ContainsKey("macaroon").Should().BeFalse();
        raw.Should().NotContain(TestKey);
    }

    [Fact]
    public async Task R6_Smoke2_Paid_RecordedKeyFileOnDisk_FinishesLocally_NoRequest()
    {
        var keyPath = Path.Combine(Path.GetDirectoryName(ConfigPath)!, "account-123.key");
        File.WriteAllText(keyPath, TestKey);
        SaveDoneState(keyPath, MerchantKeyStore.KeySha256(TestKey), phase: SignupState.Paid, preimage: SignupPreimage);

        var raw = await Signup();

        _signup.Posts.Should().BeEmpty();
        J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
        J(raw).GetProperty("apiKeyStorage").GetProperty("path").GetString().Should().Be(keyPath);
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Done);
    }

    [Fact]
    public async Task R6_Smoke2_Paid_PendingKeyNotOnDisk_RetriesTheSavedToken()
    {
        SaveDoneState(keyPath: null, keySha: null, pendingSha: MerchantKeyStore.KeySha256("fixture-string-other-key"),
            phase: SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        _signup.Posts.Should().ContainSingle("the recorded key is nowhere: the saved token is retried");
        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        SignupFile().ContainsKey("pendingKeySha256").Should().BeFalse();
    }

    [Fact]
    public void R6_Smoke2_TheDoneState_NeverKeepsPendingKeySha256()
    {
        var state = new SignupState(SignupDir, SignupApiUrl, SignupState.NormalizeEmail(TestEmail))
        {
            PaymentHash = SignupPaymentHash,
            ExpiresAt = _now.AddMinutes(10).UtcDateTime.ToString("O"),
            PriceSats = 100,
            Phase = SignupState.Paid,
            Invoice = SignupInvoice,
            Macaroon = SignupMacaroon,
            Preimage = SignupPreimage,
            PendingKeySha256 = MerchantKeyStore.KeySha256("fixture-string-not-written"),
        };
        state.Save();

        state.MarkDone(_now);

        SignupFile().ContainsKey("pendingKeySha256").Should().BeFalse();
        state.PendingKeySha256.Should().BeNull();
    }

    // ── Smoke item 3 (phases.paying): ask the wallet about the payment hash first ──

    private void WalletLookup(PaymentLookupResult answer) =>
        _l402ClientMock.Setup(c => c.LookupOutgoingPaymentAsync(SignupPaymentHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(answer);

    [Fact]
    public async Task R6_Smoke3_Paying_WalletSaysSettled_BecomesPaid_RetriesWithThatProof_PaysNothing()
    {
        SaveSignupState(SignupState.Paying);
        WalletLookup(PaymentLookupResult.Settled(SignupPreimage));
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        PayCount.Should().Be(0);
        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _signup.Posts.Should().ContainSingle();
        _signup.Posts[0].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Done);
        raw.Should().NotContain(SignupPreimage);
    }

    [Fact]
    public async Task R6_Smoke3_Paying_WalletAnswerUnclear_IsUnknown_EvenWhenTheLedgerWouldPay()
    {
        _realLedger = new OperationLedger(LedgerPath); // never saw the invoice
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        WalletLookup(PaymentLookupResult.Unknown);
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        PayCount.Should().Be(0);
        _signup.Posts.Should().BeEmpty();
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }

    [Fact]
    public async Task R6_Smoke3_Paying_WalletSaysSettled_WithAWrongPreimage_IsUnknown()
    {
        SaveSignupState(SignupState.Paying);
        WalletLookup(PaymentLookupResult.Settled(string.Concat(Enumerable.Repeat("b2", 32))));

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        _signup.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R6_Smoke3_Paying_WalletSaysNotFound_TheLedgerRuleStillDecides()
    {
        _realLedger = new OperationLedger(LedgerPath);
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        WalletLookup(PaymentLookupResult.NotFound);
        SetupPay();
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        PayCount.Should().Be(1, "never submitted, unexpired: the SAME saved invoice, once");
    }

    [Fact]
    public async Task R6_Smoke3_PaymentStateUnknown_NeverPromisesAFreeRetry()
    {
        SaveSignupState(SignupState.Paying);

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        var recovery = json.GetProperty("recovery");
        recovery.TryGetProperty("retryDeadlineNote", out _).Should().BeFalse();
        recovery.GetProperty("method").GetString().Should().Be("support");
        var instructions = recovery.GetProperty("instructions").GetString()!;
        instructions.Should().Contain("payment history").And.Contain("support@lightningenable.com")
            .And.Contain("never pays again");
        raw.Should().NotContain("retries with the saved payment").And.NotContain("pays nothing");
    }

    // ── Round 6c: a PAYING state refused by the storage check never promises a free retry ──

    [Fact]
    public async Task R6c_Paying_RefusedByTheStorageCheck_SaysTheNextCallAsksTheWalletOrLedger()
    {
        _realLedger = new OperationLedger(LedgerPath); // never saw the invoice: the call reaches the preflight
        SaveSignupState(SignupState.Paying, expiresAt: _now.AddMinutes(5));
        SetupPay();

        string raw;
        using (UnwritableDirectories())
            raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        json.GetProperty("paid").GetString().Should().Be("unknown", raw);
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        PayCount.Should().Be(0);
        var message = json.GetProperty("message").GetString()!;
        message.Should().Contain("asks the wallet").And.Contain("ledger")
            .And.Contain("never pays this signup a second time")
            .And.Contain("finishes only if the payment can be confirmed");
        message.Should().NotContain("Nothing was paid or requested");
        json.TryGetProperty("recovery", out var recovery).Should().BeFalse("the member shape is unchanged: " + recovery);
        raw.Should().NotContain("pays nothing").And.NotContain("saved payment");
        SignupFile()["phase"]!.GetValue<string>().Should().Be(SignupState.Paying);
    }
}
