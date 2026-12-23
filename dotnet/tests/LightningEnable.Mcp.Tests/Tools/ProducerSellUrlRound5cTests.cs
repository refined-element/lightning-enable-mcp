using System.Text.Json;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>Round 5c for sell_url: paid resume into an unwritable directory; glued keys in server detail.</summary>
public partial class ProducerSellUrlTests
{
    [Fact]
    public async Task R5c_APaidClaim_InADirectoryThatCannotBeWritten_SendsNoToken()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        string raw;
        using (CredentialFile.Inject(new CredentialFile.Faults
               {
                   WriteException = new IOException("fixture-string-read-only-volume"),
                   AppliesTo = path => Path.GetFileName(path).StartsWith(".le-write-probe", StringComparison.Ordinal),
               }))
            raw = await SellAsync();

        var result = Parse(raw);
        result.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        result.GetProperty("paid").GetBoolean().Should().BeTrue();
        result.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        result.GetProperty("retryable").GetBoolean().Should().BeTrue();
        result.GetProperty("recovery").GetProperty("paymentSpent").GetBoolean().Should().BeTrue();
        result.GetProperty("message").GetString().Should().NotContain("Nothing was paid");
        _claim.Posts.Should().BeEmpty();
        VerifyNeverPaid();
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paid");
        AssertNoSecrets(raw);
    }

    [Fact]
    public async Task R5c_AKeyGluedToOtherBase64_InAClaimProblemDetail_IsRemoved()
    {
        var key = CredentialBoundary.RealShapeKey(19);
        QueueQuoteAndChallenge();
        for (var i = 0; i < ProducerSellUrl.MaxRedeemAttempts; i++)
            _claim.Responses.Enqueue(new ClaimHttpResponse(503,
                Problem(503, "upstream_unavailable", "upstream said Zq9" + key + "Xy7 end")));

        var raw = await SellAsync();

        raw.Should().NotContain(key).And.NotContain(key.TrimEnd('='));
        Parse(raw).GetProperty("detail").GetString().Should().Contain("upstream said").And.Contain(SecretRedactor.Marker);
    }
}
