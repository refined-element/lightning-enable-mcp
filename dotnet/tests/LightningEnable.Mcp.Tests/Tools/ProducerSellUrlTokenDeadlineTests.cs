using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 5: the claim 402 may state the paid token's own deadline (<c>tokenExpiresAt</c>,
/// newer servers). When it does, sell_url saves it in the claim state and every retry promise
/// names that deadline. When it does not (older servers), the limited-time wording is used and
/// no timestamp is derived from the invoice's <c>expiresAt</c>. No lifetime is ever assumed.
/// </summary>
public partial class ProducerSellUrlTests
{
    private const string StatedTokenExpiry = "2026-12-29T04:04:48Z";

    private void QueueQuoteAndChallengeWithTokenExpiry(string? tokenExpiresAt)
    {
        var challenge = JsonNode.Parse(ChallengeJson())!.AsObject();
        if (tokenExpiresAt != null) challenge["tokenExpiresAt"] = tokenExpiresAt;
        _claim.Quotes.Enqueue(new ClaimHttpResponse(200, QuoteJson()));
        _claim.Responses.Enqueue(new ClaimHttpResponse(402, challenge.ToJsonString()));
    }

    private async Task<JsonElement> PaidThenServerDown()
    {
        for (var i = 0; i < ProducerSellUrl.MaxRedeemAttempts; i++)
            _claim.Responses.Enqueue(new ClaimHttpResponse(503, Problem(503, "upstream_unavailable", "down")));
        var raw = await SellAsync();
        AssertNoSecrets(raw);
        return Parse(raw);
    }

    [Fact]
    public async Task R5_TokenDeadline_A402WithTokenExpiresAt_IsSaved_AndIsTheDeadlineEverywhere()
    {
        QueueQuoteAndChallengeWithTokenExpiry(StatedTokenExpiry);

        var result = await PaidThenServerDown();

        result.GetProperty("paid").GetBoolean().Should().BeTrue();
        var recovery = result.GetProperty("recovery");
        recovery.GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry);
        var note = recovery.GetProperty("retryDeadlineNote").GetString()!;
        note.Should().Contain(StatedTokenExpiry).And.Contain("invalid_l402_token");
        note.Should().NotContain("about an hour", "the server stated the deadline");
        result.ToString().Should().NotContain("about an hour");
        OnlyState()["tokenExpiresAt"]!.GetValue<string>().Should().Be(StatedTokenExpiry);
        VerifyPaid(Times.Once());
    }

    [Fact]
    public async Task R5_TokenDeadline_A402WithoutTokenExpiresAt_UsesTheLimitedTimeWording_AndNoInvoiceTimestamp()
    {
        QueueQuoteAndChallengeWithTokenExpiry(null);

        var result = await PaidThenServerDown();

        var recovery = result.GetProperty("recovery");
        recovery.GetProperty("tokenExpiresAt").ValueKind.Should().Be(JsonValueKind.Null,
            "the fixture macaroon carries no expires caveat and the invoice expiry is not the token's");
        var note = recovery.GetProperty("retryDeadlineNote").GetString()!;
        note.Should().Contain("about an hour on current servers").And.Contain("set by the server");
        var invoiceExpiry = OnlyState()["expiresAt"]!.GetValue<string>();
        result.ToString().Should().NotContain(invoiceExpiry).And.NotContain(invoiceExpiry[..16]);
        OnlyState().AsObject().ContainsKey("tokenExpiresAt").Should().BeFalse();
        VerifyPaid(Times.Once());
    }

    [Fact]
    public async Task R5_TokenDeadline_AnUnparseableTokenExpiresAt_IsIgnored()
    {
        QueueQuoteAndChallengeWithTokenExpiry("fixture-string-not-a-date");

        var result = await PaidThenServerDown();

        result.GetProperty("recovery").GetProperty("tokenExpiresAt").ValueKind.Should().Be(JsonValueKind.Null);
        result.ToString().Should().NotContain("fixture-string-not-a-date");
        OnlyState().AsObject().ContainsKey("tokenExpiresAt").Should().BeFalse();
    }

    [Fact]
    public async Task R5_TokenDeadline_TheSavedDeadline_SurvivesAResume()
    {
        QueueQuoteAndChallengeWithTokenExpiry(StatedTokenExpiry);
        await PaidThenServerDown();

        var again = await PaidThenServerDown();

        again.GetProperty("recovery").GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry);
        VerifyPaid(Times.Once());
    }
}

/// <summary>Round 5b: contract redaction.scope.timestampsAreNotSecrets.</summary>
public partial class ProducerSellUrlTests
{
    [Fact]
    public async Task R5b_AClaim200CarryingTokenExpiresAt_DoesNotRedactTheDeadline_InApiKeyNotSaved()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        using var blocked = CredentialBoundary.BlockKeyFiles();
        QueueQuoteAndChallengeWithTokenExpiry(StatedTokenExpiry);
        var claimed = JsonNode.Parse(ClaimedJson())!.AsObject();
        claimed["tokenExpiresAt"] = StatedTokenExpiry;
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, claimed.ToJsonString()));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("error").GetString().Should().Be("api_key_not_saved", raw);
        var keyRecovery = result.GetProperty("keyRecovery");
        keyRecovery.GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry);
        keyRecovery.GetProperty("retryDeadlineNote").GetString().Should().Contain(StatedTokenExpiry);
        result.GetProperty("apiKeyNote").GetString().Should().Contain(StatedTokenExpiry);
        raw.Should().NotContain(SecretRedactor.Marker + " (the paid token");
        AssertNoSecrets(raw);
    }

    [Fact]
    public async Task R5b_AReplayCarryingTokenExpiresAt_DoesNotRedactTheDeadline()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        using var blocked = CredentialBoundary.BlockKeyFiles();
        QueueQuoteAndChallengeWithTokenExpiry(StatedTokenExpiry);
        var replay = JsonNode.Parse(ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true))!.AsObject();
        replay["tokenExpiresAt"] = StatedTokenExpiry;
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, replay.ToJsonString()));

        var raw = await SellAsync();

        Parse(raw).GetProperty("keyRecovery").GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry, raw);
        raw.Should().NotContain(RotatedKey);
    }

    [Theory]
    [InlineData("2026-12-29T04:04:48Z")]
    [InlineData("2026-12-29T04:04:48.123456+00:00")]
    [InlineData("2026-12-29T04:04:48.1234567Z")]
    public void R5b_ATimestampUnderASensitiveName_IsNeitherRegisteredNorDropped(string timestamp)
    {
        var redactor = new SecretRedactor();
        var body = new JsonObject { ["tokenExpiresAt"] = timestamp, ["note"] = "fine" }.ToJsonString();
        redactor.RegisterSensitive(body);

        redactor.Redact($"valid until {timestamp}").Should().Be($"valid until {timestamp}");
        var copy = CredentialRedaction.WithoutSensitiveMembers(JsonNode.Parse(body))!.AsObject();
        copy["tokenExpiresAt"]!.GetValue<string>().Should().Be(timestamp);
    }

    [Fact]
    public void R5b_ANonTimestampUnderASensitiveName_IsStillRegisteredAndDropped()
    {
        var redactor = new SecretRedactor();
        const string value = "fixture-string-opaque-token-value";
        var body = new JsonObject { ["accessToken"] = value, ["tokenExpiresAt"] = "soon-ish-fixture-string" }.ToJsonString();
        redactor.RegisterSensitive(body);

        redactor.Redact($"x {value} y").Should().NotContain(value);
        redactor.Redact("soon-ish-fixture-string").Should().NotContain("soon-ish-fixture-string");
        var copy = CredentialRedaction.WithoutSensitiveMembers(JsonNode.Parse(body))!.AsObject();
        copy.ContainsKey("accessToken").Should().BeFalse();
        copy.ContainsKey("tokenExpiresAt").Should().BeFalse("not a timestamp, so still sensitive");
    }
}
