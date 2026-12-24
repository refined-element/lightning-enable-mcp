using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 6 for sell_url: a resumed <c>paying</c> claim is never stepped back or given a new
/// invoice (ledger read from disk); a past token deadline is worded as expired; the rotated-key
/// note; the server-text scrub; and retryable always matching the recovery block's shape.
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    private string ClaimLedgerPath => Path.Combine(_dir, "operations.jsonl");

    private static string ClaimOperationId => IdempotentWalletService.DeriveOperationId(Invoice);

    // ── C1 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R6_C1_ResumedPaying_StaleLedger_LineWrittenByAnotherInstance_IsUnknown_PaysNothing()
    {
        var mine = new OperationLedger(ClaimLedgerPath);
        mine.Lookup("fixture-string-warm-the-cache").Should().BeNull();
        new OperationLedger(ClaimLedgerPath).RecordSubmitted(ClaimOperationId, 150, "nwc");
        _ledger = mine;
        SaveState(ProducerSellUrl.ClaimState.Paying);

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        VerifyNeverPaid();
        _claim.Posts.Should().BeEmpty();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R6_C1_ResumedPaying_LedgerNeverSawIt_InvoiceExpired_IsUnknown_NeverANewInvoice()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        _now = _now.AddMinutes(10); // past the saved invoice's expiresAt
        QueueQuoteAndChallenge();

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        VerifyNeverPaid();
        _claim.QuoteCalls.Should().Be(0);
        _claim.Posts.Should().BeEmpty("a paying claim never gets a new invoice");
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }

    [Fact]
    public async Task R6_C1_ResumedPaying_ConfirmationWait_KeepsPaying_ThenExpiry_NeverANewInvoice()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        SetApproval(ApprovalLevel.FormConfirm);
        ConfirmationTestSetup.SetupDelivered(_budget, ConfirmationChannelKind.Stderr, "ZZZ999", 150, 0.10m,
            "pay_l402_challenge");

        var first = await SellAsync();

        Parse(first).GetProperty("requiresConfirmation").GetBoolean().Should().BeTrue(first);
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying", "a resumed paying claim is never stepped back");

        _now = _now.AddMinutes(30);
        SetApproval(ApprovalLevel.AutoApprove);
        QueueQuoteAndChallenge();
        var second = await SellAsync();

        Parse(second).GetProperty("error").GetString().Should().Be("payment_state_unknown", second);
        VerifyNeverPaid();
        _claim.QuoteCalls.Should().Be(0);
        _claim.Posts.Should().BeEmpty();
    }

    // ── L5 (confirm): sell_url's server detail gets the credential-prefix patterns ─

    [Fact]
    public async Task R6_L5_Phase2Detail_GetsTheCredentialPrefixPatterns()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
        var stripeShaped = "sk_" + "live_" + "fixturestringvalue0001";
        var shopifyShaped = "shp" + "at_" + "fixturestringvalue0002";
        _claim.Responses.Enqueue(new ClaimHttpResponse(400, Problem(400, "claim_body_mismatch",
            $"refused: Bearer fixture-string-bearer-0003 {stripeShaped} {shopifyShaped} le_live_fixture0004")));

        var raw = await SellAsync();

        var detail = Parse(raw).GetProperty("detail").GetString()!;
        detail.Should().NotContain("fixture-string-bearer-0003").And.NotContain(stripeShaped)
            .And.NotContain(shopifyShaped).And.NotContain("le_live_fixture0004").And.Contain("[REDACTED]");
    }

    // ── L6: a past token deadline is worded as expired ─────────────────────────────

    [Fact]
    public async Task R6_L6_APastTokenDeadline_IsWordedAsExpired_NeverUntil()
    {
        var expired = _now.AddMinutes(-5).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var body = ProducerSellUrl.BuildBody(TargetUrl, "api.example-weather.dev", "Weather for agents", 21, Address,
            null, null, false, Terms);
        new ProducerSellUrl.ClaimState(StateDir, body)
        {
            ClaimUrl = "https://api.example.test/api/producer/claim",
            Invoice = Invoice,
            Macaroon = Macaroon,
            PaymentHash = "2859e1e143bc0000",
            ExpiresAt = _now.AddMinutes(-30).UtcDateTime.ToString("O"),
            TokenExpiresAt = expired,
            PriceSats = 150,
            Phase = ProducerSellUrl.ClaimState.Paid,
            Preimage = Preimage,
        }.Save();
        for (var i = 0; i < ProducerSellUrl.MaxRedeemAttempts; i++)
            _claim.Responses.Enqueue(new ClaimHttpResponse(503, Problem(503, "upstream_unavailable", "down")));

        var raw = await SellAsync();

        var note = Parse(raw).GetProperty("recovery").GetProperty("retryDeadlineNote").GetString()!;
        note.Should().Contain($"expired at {expired}").And.NotContain("until");
    }

    // ── L8: the rotated key's note when the earlier key was not recognised ─────────

    [Fact]
    public async Task R6_L8_RotatedKey_StoredInTheClaimKeyFile_SaysTheEarlierKeyNoLongerWorks()
    {
        File.WriteAllText(_configPath,
            new JsonObject { ["lightningEnableApiKey"] = "fixture-string-unrecognised-key-0005" }.ToJsonString());
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage); // no keySha256: nothing to recognise
        _claim.Responses.Enqueue(new ClaimHttpResponse(200,
            ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();

        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        Parse(raw).GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("key_file");
        var note = Parse(raw).GetProperty("apiKeyNote").GetString()!;
        note.Should().Contain("earlier key from this claim, it no longer works").And.NotContain("Another account's key");
        raw.Should().NotContain(RotatedKey);
    }

    // ── retryable matches the recovery shape ───────────────────────────────────────

    [Fact]
    public async Task R6_SellUrlFailed_AfterASavedPreimage_IsRetryable_WithTheRetryBlock()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
        _crash = point => { if (point == "before_key_write") throw new IOException("fixture-string crash"); };
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("sell_url_failed", raw);
        json.GetProperty("retryable").GetBoolean().Should().BeTrue("the same arguments finish the paid claim");
        json.GetProperty("recovery").TryGetProperty("retryDeadlineNote", out _).Should().BeTrue();
        json.GetProperty("recovery").TryGetProperty("method", out _).Should().BeFalse();
    }

    [Fact]
    public async Task R6_MerchantExists_AfterPayment_IsFinal_WithTheFinalRecoveryShape()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage, recoveryEmail: "owner@example.test");
        _claim.Responses.Enqueue(new ClaimHttpResponse(409, Problem(409, "merchant_exists", "email in use")));

        var raw = await SellAsync(recoveryEmail: "owner@example.test");

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("merchant_exists", raw);
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        var recovery = json.GetProperty("recovery");
        recovery.GetProperty("method").GetString().Should().Be("support");
        recovery.GetProperty("paymentHash").GetString().Should().Be("2859e1e143bc0000");
        recovery.TryGetProperty("retryDeadlineNote", out _).Should().BeFalse();
        recovery.TryGetProperty("dashboardUrl", out _).Should().BeFalse();
    }

    /// <summary>
    /// The rule for every paid answer: retryable true if and only if calling again with the same
    /// arguments can make progress, and the recovery block's shape matches (retry block with
    /// retryDeadlineNote and no method; final block with method, paymentHash, instructions, and
    /// dashboardUrl only for dashboard).
    /// </summary>
    internal static void AssertPaidAnswerConsistent(string raw)
    {
        var json = JsonDocument.Parse(raw).RootElement;
        if (json.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True) return;
        if (!json.TryGetProperty("paid", out var paid) || paid.ValueKind == JsonValueKind.False) return;
        json.TryGetProperty("retryable", out var r).Should().BeTrue($"a paid answer says whether it is retryable: {raw}");
        var retryable = r.GetBoolean();
        foreach (var name in new[] { "recovery", "keyRecovery" })
        {
            if (!json.TryGetProperty(name, out var recovery)) continue;
            if (retryable)
            {
                recovery.TryGetProperty("retryDeadlineNote", out _).Should().BeTrue($"retryable carries the retry block: {raw}");
                recovery.TryGetProperty("method", out _).Should().BeFalse($"retryable never carries a final block: {raw}");
            }
            else
            {
                recovery.TryGetProperty("method", out var method).Should().BeTrue($"final carries the final block: {raw}");
                recovery.TryGetProperty("paymentHash", out _).Should().BeTrue(raw);
                recovery.TryGetProperty("instructions", out _).Should().BeTrue(raw);
                recovery.TryGetProperty("retryDeadlineNote", out _).Should().BeFalse($"final never carries the retry block: {raw}");
                recovery.TryGetProperty("dashboardUrl", out _).Should()
                    .Be(method.GetString() == "dashboard", $"dashboardUrl only for dashboard: {raw}");
            }
        }
    }

    [Fact]
    public async Task R6_EveryPaidAnswer_RetryableMatchesTheRecoveryShape()
    {
        var answers = new List<string>();

        async Task Paid2(params ClaimHttpResponse[] responses)
        {
            foreach (var f in StateFiles()) File.Delete(f);
            SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
            foreach (var response in responses) _claim.Responses.Enqueue(response);
            answers.Add(await SellAsync());
            _claim.Responses.Clear();
        }

        ClaimHttpResponse[] Times4(int status, string code) => Enumerable.Range(0, ProducerSellUrl.MaxRedeemAttempts)
            .Select(_ => new ClaimHttpResponse(status, Problem(status, code, "fixture-string detail"))).ToArray();

        await Paid2(Times4(503, "upstream_unavailable"));
        await Paid2(Times4(429, ProducerClaimErrors.RateLimited));
        await Paid2(Times4(500, "claim_failed"));
        await Paid2(Times4(400, "invalid_lightning_address"));
        await Paid2(Times4(400, "invalid_target_url"));
        await Paid2(new ClaimHttpResponse(409, Problem(409, "merchant_exists", "email in use")));
        await Paid2(new ClaimHttpResponse(409, Problem(409, "claim_body_mismatch", "different body")));
        await Paid2(new ClaimHttpResponse(403, Problem(403, "plan_limit_reached", "limit")));
        await Paid2(new ClaimHttpResponse(401, Problem(401, "invalid_l402_token", "expired")));
        await Paid2(new ClaimHttpResponse(400, Problem(400, "http_400", "odd")));
        await Paid2(new ClaimHttpResponse(200, ClaimedJson(apiKey: null)));

        // A crash after the key arrived: sell_url_failed on a saved paid token.
        _crash = point => { if (point == "before_key_write") throw new IOException("fixture-string crash"); };
        await Paid2(new ClaimHttpResponse(200, ClaimedJson()));
        _crash = null;

        // Paying, no ledger: payment_state_unknown.
        foreach (var f in StateFiles()) File.Delete(f);
        SaveState(ProducerSellUrl.ClaimState.Paying);
        answers.Add(await SellAsync());

        // The wallet returned no proof but a receipt was written: payment_unproven.
        foreach (var f in StateFiles()) File.Delete(f);
        QueueQuoteAndChallenge();
        _l402.Setup(c => c.PayChallengeAsync(Macaroon, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                PaymentReceiptScope.Current!.RecordWrite(true);
                throw new InvalidOperationException("Payment has not settled yet.");
            });
        answers.Add(await SellAsync());
        Parse(answers[^1]).GetProperty("error").GetString().Should().Be("payment_unproven");

        // The wallet call fails after it may have been asked: payment_state_unknown.
        foreach (var f in StateFiles()) File.Delete(f);
        QueueQuoteAndChallenge();
        _l402.Setup(c => c.PayChallengeAsync(Macaroon, It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Payment failed: NO_RESPONSE"));
        answers.Add(await SellAsync());

        answers.Should().HaveCountGreaterThan(12);
        foreach (var raw in answers)
        {
            AssertPaidAnswerConsistent(raw);
            AssertNoSecrets(raw);
        }
    }

    // ── Smoke item 1: every member of a copied problem object gets the server-text scrub ──

    /// <summary>A merchant-key shape (43 base64 characters + "="), built at runtime.</summary>
    private static string KeyShape() => string.Concat(Enumerable.Repeat("Ab3+", 11))[..43] + "=";

    [Fact]
    public async Task R6_Smoke1_PaidClaim500_ProblemMemberWithAGluedKey_IsRedacted_WhateverItsName()
    {
        var glued = "7" + KeyShape() + "x";
        var prefixed = "le" + "_live_" + "fixture-string-zz";
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
        for (var i = 0; i < ProducerSellUrl.MaxRedeemAttempts; i++)
            _claim.Responses.Enqueue(new ClaimHttpResponse(500, Problem(500, "claim_failed", "fixture-string detail",
                new JsonObject
                {
                    ["hint"] = glued,
                    ["context"] = new JsonObject { ["note"] = "see " + glued, ["list"] = new JsonArray(prefixed) },
                })));

        var raw = await SellAsync();

        Decoded(raw).Should().NotContain(KeyShape()).And.NotContain("fixture-string-zz");
        var problem = Parse(raw).GetProperty("problem");
        problem.GetProperty("hint").GetString().Should().Contain("[REDACTED]");
        problem.GetProperty("context").GetProperty("note").GetString().Should().Contain("[REDACTED]");
        problem.GetProperty("context").GetProperty("list")[0].GetString().Should().Contain("[REDACTED]");
    }

    [Fact]
    public async Task R6_Smoke1_ServerErrorCode_CarryingAGluedKey_IsRedacted()
    {
        var glued = "7" + KeyShape() + "x";
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
        _claim.Responses.Enqueue(new ClaimHttpResponse(409, Problem(409, glued, "fixture-string detail")));

        var raw = await SellAsync();

        Decoded(raw).Should().NotContain(KeyShape());
        Parse(raw).GetProperty("error").GetString().Should().Contain("[REDACTED]");
    }

    /// <summary>
    /// The answer with JSON escapes undone: the serializer writes "+" as \u002B, so a check on the raw
    /// text would miss a key shape that is really there.
    /// </summary>
    private static string Decoded(string raw) => JsonNode.Parse(raw)!.ToJsonString(new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    // ── Smoke item 3 (claim paying): ask the wallet about the payment hash first ──

    private static readonly string ClaimHash = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(Preimage))).ToLowerInvariant();

    [Fact]
    public async Task R6_Smoke3_ResumedPaying_WalletSaysSettled_BecomesPaid_Redeems_PaysNothing()
    {
        SaveState(ProducerSellUrl.ClaimState.Paying, paymentHash: ClaimHash);
        _l402.Setup(c => c.LookupOutgoingPaymentAsync(ClaimHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLookupResult.Settled(Preimage));
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        VerifyNeverPaid();
        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _claim.Posts.Should().ContainSingle();
        _claim.Posts[0].Authorization.Should().Be($"L402 {Macaroon}:{Preimage}");
    }

    [Fact]
    public async Task R6_Smoke3_ResumedPaying_WalletAnswerUnclear_IsUnknown_EvenWhenTheLedgerWouldPay()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying, paymentHash: ClaimHash);
        _l402.Setup(c => c.LookupOutgoingPaymentAsync(ClaimHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaymentLookupResult.Unknown);

        var raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        json.GetProperty("recovery").TryGetProperty("retryDeadlineNote", out _).Should().BeFalse();
        json.GetProperty("recovery").GetProperty("instructions").GetString().Should().Contain("never requests or pays a new invoice");
        VerifyNeverPaid();
        _claim.Posts.Should().BeEmpty();
    }

    // ── Smoke item 4: the no-token deadline prints the challenge time to whole seconds ──

    [Fact]
    public async Task R6_Smoke4_NoTokenDeadline_PrintsTheChallengeTime_WholeSecondsZ()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, preimage: Preimage);
        var file = StateFiles().Single();
        var state = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        state.Remove("tokenExpiresAt");
        state["challengedAt"] = "2026-12-22T04:30:00.1234567Z";
        File.WriteAllText(file, state.ToJsonString());
        for (var i = 0; i < ProducerSellUrl.MaxRedeemAttempts; i++)
            _claim.Responses.Enqueue(new ClaimHttpResponse(503, Problem(503, "upstream_unavailable", "fixture-string busy")));

        var raw = await SellAsync();

        var note = Parse(raw).GetProperty("recovery").GetProperty("retryDeadlineNote").GetString()!;
        // Smoke 6 (4): one clause, the issue time inside the limited-time parenthesis.
        note.Should().Contain("; the challenge was issued at 2026-12-22T04:30:00Z)", raw).And.NotContain(") (");
        note.Should().NotContain(".1234567");
    }

    // ── Round 6c: a PAYING claim refused by the storage check never promises a free retry ──

    [Fact]
    public async Task R6c_ResumedPaying_RefusedByTheStorageCheck_SaysTheNextCallAsksTheWalletOrLedger()
    {
        _ledger = new OperationLedger(ClaimLedgerPath);
        SaveState(ProducerSellUrl.ClaimState.Paying);

        string raw;
        using (CredentialFile.Inject(new CredentialFile.Faults
               {
                   WriteException = new IOException("fixture-string-read-only-volume"),
                   AppliesTo = path => Path.GetFileName(path).StartsWith(".le-write-probe", StringComparison.Ordinal),
               }))
            raw = await SellAsync();

        var json = Parse(raw);
        json.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        json.GetProperty("paid").GetString().Should().Be("unknown", raw);
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.TryGetProperty("recovery", out _).Should().BeFalse();
        VerifyNeverPaid();
        var message = json.GetProperty("message").GetString()!;
        message.Should().Contain("asks the wallet").And.Contain("ledger")
            .And.Contain("never requests or pays a new invoice for this claim")
            .And.Contain("finishes the claim only if the payment can be confirmed")
            .And.Contain("a settled invoice cannot be paid twice");
        message.Should().NotContain("Nothing was paid or requested");
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paying");
    }
}
