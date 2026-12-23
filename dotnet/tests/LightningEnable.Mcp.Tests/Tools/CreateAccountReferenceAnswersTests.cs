using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Contract signupState.resultParity: the .NET answers are the reference set the Python port
/// matches (error code, stage, member names and value types). Each scenario really runs the
/// tool against the fakes with fixed inputs (email agent@example.test, the production API URL,
/// 100 sats, payment hash 64 x 'a', tokenExpiresAt 2026-12-29T04:04:48Z on every 402 except
/// one scenario). The answers are always checked here; they are written as files only when
/// LE_TEST_SIGNUP_ANSWERS_DIR is set (and the state files, one per phase, when
/// LE_TEST_SIGNUP_DUMP_DIR is set).
/// </summary>
public partial class CreateAccountToolTests
{
    private const string RefEmail = "agent@example.test";
    private static readonly string RefHash = new('a', 64);
    private const string RefTokenExpiry = "2026-12-29T04:04:48Z";

    private static string RefChallenge(bool withTokenDeadline = true)
    {
        var o = new JsonObject
        {
            ["invoice"] = SignupInvoice,
            ["macaroon"] = SignupMacaroon,
            ["paymentHash"] = RefHash,
            ["expiresAt"] = "2026-12-22T05:00:00Z",
            ["priceSats"] = 100,
            ["instructions"] = "Pay the Lightning invoice, then retry.",
        };
        if (withTokenDeadline) o["tokenExpiresAt"] = RefTokenExpiry;
        return o.ToJsonString();
    }

    private const string RefAccount =
        "{\"status\":\"active\",\"merchantId\":123,\"apiKey\":\"le_live_abc123\"," +
        "\"email\":\"agent@example.test\",\"planTier\":\"individual\",\"subscriptionStatus\":\"trialing\"," +
        "\"trialEndsAt\":\"2026-08-05T00:00:00Z\",\"dashboardUrl\":\"https://api.lightningenable.com/dashboard\"}";

    private void SaveRefState(string phase, bool preimage = false)
    {
        new SignupState(SignupDir, SignupApiUrl, RefEmail)
        {
            PaymentHash = RefHash,
            ExpiresAt = "2026-12-22T05:00:00Z",
            TokenExpiresAt = RefTokenExpiry,
            PriceSats = 100,
            Phase = phase,
            Invoice = SignupInvoice,
            Macaroon = SignupMacaroon,
            Preimage = preimage ? SignupPreimage : null,
            ChallengedAt = "2026-12-22T04:04:48.0000000Z",
        }.Save();
    }

    private Task<string> RefSignup() => Signup(RefEmail);

    private string RefStatePath => SignupStatePath(RefEmail);

    private static void Emit(string name, string raw)
    {
        J(raw); // always valid JSON
        var dir = Environment.GetEnvironmentVariable("LE_TEST_SIGNUP_ANSWERS_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".json"),
            JsonNode.Parse(raw)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private void ThrowOnPay(Exception ex, bool receipt = false) =>
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (receipt) PaymentReceiptScope.Current!.RecordWrite(true);
                throw ex;
            });

    public static IEnumerable<object[]> RefScenarios() => new[]
    {
        "success_fresh", "success_resumed_from_paid", "already_activated", "already_activated_no_key",
        "merchant_exists_after_paid_retry", "paying_resume_unknown", "paying_wallet_outcome_unknown",
        "signup_busy", "signup_lock_failed_paid", "signup_lock_failed_no_state", "signup_state_unreadable",
        "invalid_l402_token_on_paying_call", "invalid_l402_token_resumed", "paid_retry_5xx",
        "paid_retry_5xx_no_token_deadline", "paid_retry_network", "api_key_not_returned", "api_key_not_saved",
        "payment_unproven", "unexpected_redirect", "key_missing_unpaid_2xx", "storage_refusal_with_paid_state",
        "first_request_transport_failure", "paid_state_not_writable", "conflict_409_not_merchant_exists",
        // Round 6.
        "paid_save_failed_then_5xx", "already_activated_key_gone", "merchant_exists_with_key_on_disk",
        "paid_retry_5xx_token_expired", "paying_state_storage_refused",
        // Round 7 (smoke 6): one fixed payment_state_unknown detail per verdict, and payment_refused.
        "paying_lookup_unclear", "paying_ledger_records_submission", "paying_ledger_unreadable",
        "paying_invoice_expired", "paying_ledger_write_refused", "paying_budget_refused",
    }.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(RefScenarios))]
    public async Task R5b_ReferenceAnswer(string scenario)
    {
        _lockTimeout = TimeSpan.FromMilliseconds(200);
        // A fixed clock (round 6): the token deadline is before or after "now" on purpose, never by the date the
        // suite happens to run, and every timestamp in the answers is the same on every run.
        _now = new DateTimeOffset(2026, 12, 22, 4, 30, 0, TimeSpan.Zero);
        string raw;
        switch (scenario)
        {
            case "success_fresh":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(200, RefAccount); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
                PayCount.Should().Be(1);
                break;
            case "success_resumed_from_paid":
                SaveRefState(SignupState.Paid, preimage: true); _signup.Enqueue(200, RefAccount);
                raw = await RefSignup();
                J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
                J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
                PayCount.Should().Be(0);
                break;
            case "already_activated":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(200, RefAccount); SetupPay();
                await RefSignup();
                raw = await RefSignup();
                J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
                PayCount.Should().Be(1);
                break;
            case "already_activated_no_key":
                SaveRefState(SignupState.Paid, preimage: true); _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");
                await RefSignup();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("already_activated", raw);
                PayCount.Should().Be(0);
                break;
            case "merchant_exists_after_paid_retry":
                SaveRefState(SignupState.Paid, preimage: true);
                _signup.Enqueue(409, "{\"error\":\"merchant_exists\",\"message\":\"email already registered\"}");
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("merchant_exists", raw);
                PayCount.Should().Be(0);
                break;
            case "paying_resume_unknown":
                SaveRefState(SignupState.Paying); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False, raw);
                PayCount.Should().Be(0);
                break;
            case "paying_wallet_outcome_unknown":
                _signup.Enqueue(402, RefChallenge()); ThrowOnPay(new TimeoutException("fixture-string wallet did not answer"));
                raw = await RefSignup();
                J(raw).GetProperty("paidThisCall").GetString().Should().Be("unknown", raw);
                PayCount.Should().Be(1);
                break;
            case "signup_busy":
                SetupPay();
                using (await ClaimLock.AcquireAsync(RefStatePath, TimeSpan.FromSeconds(5), CancellationToken.None))
                    raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("signup_busy", raw);
                PayCount.Should().Be(0);
                break;
            case "signup_lock_failed_paid":
                SaveRefState(SignupState.Paid, preimage: true);
                Directory.CreateDirectory(ClaimLock.LockPathFor(RefStatePath));
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("signup_lock_failed", raw);
                PayCount.Should().Be(0);
                break;
            case "signup_lock_failed_no_state":
                Directory.CreateDirectory(ClaimLock.LockPathFor(RefStatePath));
                SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
                PayCount.Should().Be(0);
                _signup.Posts.Should().BeEmpty();
                break;
            case "signup_state_unreadable":
                Directory.CreateDirectory(SignupDir);
                File.WriteAllText(RefStatePath, "fixture-string-not-json {");
                SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("signup_state_unreadable", raw);
                PayCount.Should().Be(0);
                break;
            case "invalid_l402_token_on_paying_call":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(401, "{\"error\":\"invalid_l402_token\"}"); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("recovery").GetProperty("method").GetString().Should().Be("support", raw);
                break;
            case "invalid_l402_token_resumed":
                SaveRefState(SignupState.Paid, preimage: true); _signup.Enqueue(401, "{\"error\":\"invalid_l402_token\"}");
                raw = await RefSignup();
                J(raw).GetProperty("recovery").GetProperty("method").GetString().Should().Be("dashboard", raw);
                PayCount.Should().Be(0);
                break;
            case "paid_retry_5xx":
            case "paid_retry_5xx_no_token_deadline":
                var withDeadline = scenario == "paid_retry_5xx";
                _signup.Enqueue(402, RefChallenge(withDeadline));
                _signup.Enqueue(503, "{\"error\":\"unavailable\",\"message\":\"try again later\"}"); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("signup_incomplete", raw);
                var deadline = J(raw).GetProperty("recovery").GetProperty("tokenExpiresAt");
                if (withDeadline) deadline.GetString().Should().Be(RefTokenExpiry);
                else deadline.ValueKind.Should().Be(JsonValueKind.Null);
                break;
            case "paid_retry_network":
                _signup.Enqueue(402, RefChallenge()); _signup.EnqueueThrow(new HttpRequestException("fixture-string reset")); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("network_error", raw);
                break;
            case "api_key_not_returned":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(200, "{\"status\":\"active\",\"merchantId\":123}"); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("api_key_not_returned", raw);
                break;
            case "api_key_not_saved":
                File.WriteAllText(ConfigPath, "fixture-string-not-json {");
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(200, RefAccount); SetupPay();
                using (CredentialBoundary.BlockKeyFiles())
                    raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("api_key_not_saved", raw);
                break;
            case "payment_unproven":
                _signup.Enqueue(402, RefChallenge());
                ThrowOnPay(new InvalidOperationException("Payment has not settled yet (tracking ID: fixture-1)."), receipt: true);
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("payment_unproven", raw);
                break;
            case "unexpected_redirect":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(302, ""); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("unexpected_redirect", raw);
                break;
            case "key_missing_unpaid_2xx":
                _signup.Enqueue(200, "{\"status\":\"active\",\"merchantId\":123}");
                raw = await RefSignup();
                J(raw).TryGetProperty("phase", out _).Should().BeFalse(raw);
                PayCount.Should().Be(0);
                break;
            case "storage_refusal_with_paid_state":
                _env["LIGHTNING_ENABLE_CONTAINER"] = "1";
                SaveRefState(SignupState.Paid, preimage: true); _signup.Enqueue(200, RefAccount);
                raw = await RefSignup();
                // A paid signup is never refused by the storage preflight: it is finished.
                J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
                J(raw).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
                PayCount.Should().Be(0);
                break;
            case "first_request_transport_failure":
                _signup.EnqueueThrow(new HttpRequestException("fixture-string connection refused"));
                raw = await RefSignup();
                J(raw).GetProperty("paid").GetBoolean().Should().BeFalse(raw);
                break;
            case "paying_lookup_unclear":
                SaveRefState(SignupState.Paying); SetupPay();
                _l402ClientMock.Setup(c => c.LookupOutgoingPaymentAsync(RefHash, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(PaymentLookupResult.Unknown);
                raw = await RefSignup();
                J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.WalletLookupUnclear, raw);
                PayCount.Should().Be(0);
                break;
            case "paying_ledger_records_submission":
                File.WriteAllText(LedgerPath, "{\"type\":\"operation\",\"operationId\":\""
                    + IdempotentWalletService.DeriveOperationId(SignupInvoice)
                    + "\",\"state\":\"submitted\",\"amountSats\":100,\"timestamp\":\"2026-12-22T04:05:00.000Z\"}\n");
                _realLedger = new OperationLedger(LedgerPath);
                SaveRefState(SignupState.Paying); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerRecordsSubmission, raw);
                PayCount.Should().Be(0);
                break;
            case "paying_ledger_unreadable":
                File.WriteAllText(LedgerPath, "");
                _realLedger = new OperationLedger(LedgerPath);
                SaveRefState(SignupState.Paying); SetupPay();
                using (new FileStream(LedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    raw = await RefSignup();
                J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.LedgerUnreadable, raw);
                PayCount.Should().Be(0);
                break;
            case "paying_invoice_expired":
                _realLedger = new OperationLedger(LedgerPath);
                _now = new DateTimeOffset(2026, 12, 22, 5, 30, 0, TimeSpan.Zero); // past the saved invoice's expiry
                SaveRefState(SignupState.Paying); SetupPay();
                raw = await RefSignup();
                J(raw).GetProperty("detail").GetString().Should().Be(CreateAccountTool.SavedInvoiceExpired, raw);
                PayCount.Should().Be(0);
                break;
            case "paying_ledger_write_refused":
                _realLedger = new OperationLedger(LedgerPath);
                SaveRefState(SignupState.Paying);
                ThrowOnPay(new InvalidOperationException("Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix
                    + "The operation ledger " + LedgerPath + " could not be written (IOException)."));
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
                J(raw).GetProperty("retryable").GetBoolean().Should().BeTrue(raw);
                break;
            case "paying_budget_refused":
                _realLedger = new OperationLedger(LedgerPath);
                SaveRefState(SignupState.Paying);
                ThrowOnPay(new InvalidOperationException("Budget check failed: fixture-string session limit"));
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("payment_refused", raw);
                PayCount.Should().Be(1);
                break;
            case "paying_state_storage_refused":
                _realLedger = new OperationLedger(LedgerPath); // never saw the invoice: the preflight decides
                SaveRefState(SignupState.Paying);
                using (UnwritableDirectories())
                    raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
                J(raw).GetProperty("paid").GetString().Should().Be("unknown", raw);
                PayCount.Should().Be(0);
                break;
            case "paid_state_not_writable":
                SaveRefState(SignupState.Paid, preimage: true); _signup.Enqueue(200, RefAccount);
                using (UnwritableDirectories())
                    raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
                _signup.Posts.Should().BeEmpty();
                PayCount.Should().Be(0);
                break;
            case "conflict_409_not_merchant_exists":
                SaveRefState(SignupState.Paid, preimage: true);
                _signup.Enqueue(409, "{\"error\":\"fixture_other_conflict\",\"message\":\"something else\"}");
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("signup_refused", raw);
                PayCount.Should().Be(0);
                break;
            case "paid_save_failed_then_5xx":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
                using (FailSignupStateWritesAfterPaying())
                    raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
                PayCount.Should().Be(1);
                break;
            case "already_activated_key_gone":
                _signup.Enqueue(402, RefChallenge()); _signup.Enqueue(200, RefAccount); SetupPay();
                await RefSignup();
                File.WriteAllText(ConfigPath, "{}"); // the stored key is no longer there
                raw = await RefSignup();
                J(raw).GetProperty("error").GetString().Should().Be("already_activated", raw);
                PayCount.Should().Be(1);
                break;
            case "merchant_exists_with_key_on_disk":
                File.WriteAllText(ConfigPath, new JsonObject { ["lightningEnableApiKey"] = TestKey }.ToJsonString());
                new SignupState(SignupDir, SignupApiUrl, RefEmail)
                {
                    PaymentHash = RefHash, ExpiresAt = "2026-12-22T05:00:00Z", TokenExpiresAt = RefTokenExpiry,
                    PriceSats = 100, Phase = SignupState.Paid, Invoice = SignupInvoice, Macaroon = SignupMacaroon,
                    Preimage = SignupPreimage, ChallengedAt = "2026-12-22T04:04:48.0000000Z",
                    PendingKeySha256 = MerchantKeyStore.KeySha256(TestKey),
                }.Save();
                _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");
                raw = await RefSignup();
                J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
                PayCount.Should().Be(0);
                break;
            case "paid_retry_5xx_token_expired":
                _now = new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero); // after RefTokenExpiry
                SaveRefState(SignupState.Paid, preimage: true);
                _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
                raw = await RefSignup();
                J(raw).GetProperty("recovery").GetProperty("retryDeadlineNote").GetString()
                    .Should().Contain($"expired at {RefTokenExpiry}").And.NotContain("until");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        raw.Should().NotContain(SignupMacaroon).And.NotContain(SignupPreimage).And.NotContain(TestKey);
        Emit(scenario, raw);
    }

    [Fact]
    public async Task R5b_ReferenceStateFiles_OnePerPhase()
    {
        var seen = new Dictionary<string, string>();
        _now = new DateTimeOffset(2026, 12, 22, 4, 30, 0, TimeSpan.Zero);
        _crash = point => seen[point] = File.ReadAllText(RefStatePath);
        _signup.Enqueue(402, RefChallenge());
        _signup.Enqueue(200, RefAccount);
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? m, string _, long __, CancellationToken ___) =>
            {
                seen["challenge"] = File.ReadAllText(RefStatePath)
                    .Replace("\"phase\": \"paying\"", "\"phase\": \"challenge\"");
                return $"{m}:{SignupPreimage}";
            });

        var raw = await RefSignup();
        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        seen["done"] = File.ReadAllText(RefStatePath);

        foreach (var text in seen.Values)
        {
            var o = JsonNode.Parse(text)!.AsObject();
            o["email"]!.GetValue<string>().Should().Be(RefEmail);
            o["paymentHash"]!.GetValue<string>().Should().Be(RefHash);
            o["tokenExpiresAt"]!.GetValue<string>().Should().Be(RefTokenExpiry);
        }
        var dir = Environment.GetEnvironmentVariable("LE_TEST_SIGNUP_DUMP_DIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        foreach (var (name, key) in new[] { ("challenge", "challenge"), ("paying", "paying_saved"), ("paid", "paid_saved"), ("done", "done") })
            File.WriteAllText(Path.Combine(dir, $"dotnet-{name}.json"), seen[key]);
    }
}
