using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 5, fourth review: the issued key without its '=' padding is a registered literal (B), and a
/// claim state with no key fingerprint (as 2.6.1 wrote it) authorizes replacing nothing (C).
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    // A real-shape key containing '+' and '/', built at runtime so no scanner sees a literal.
    private static readonly string IssuedRealShape = CredentialBoundary.RealShapeKey(11);

    private static string JsonEscaped(string v) => v.Replace("+", "\\u002B").Replace("/", "\\u002F").Replace("=", "\\u003D");

    public static IEnumerable<object[]> UnpaddedSpellings() => new[]
    {
        new object[] { "raw" },
        new object[] { "json-escaped" },
        new object[] { "json-escaped, slash as \\/" },
        new object[] { "url-encoded" },
    };

    private static string Spell(string value, string form) => form switch
    {
        "raw" => value,
        "json-escaped" => JsonEscaped(value),
        "json-escaped, slash as \\/" => value.Replace("+", "\\u002b").Replace("/", "\\/"),
        _ => Uri.EscapeDataString(value),
    };

    [Theory]
    [MemberData(nameof(UnpaddedSpellings))]
    public void R5_B_TheIssuedKeyWithoutItsPadding_IsRemoved_InEverySpelling(string form)
    {
        var unpadded = IssuedRealShape.TrimEnd('=');
        unpadded.Length.Should().Be(43);
        var redactor = new SecretRedactor();
        redactor.AddIssuedKey(IssuedRealShape);

        var text = $"before {Spell(unpadded, form)} after";

        redactor.Redact(text).Should().Be($"before {SecretRedactor.Marker} after", text);
        // The padded key still goes whole, with nothing of it left behind.
        redactor.Redact($"x {Spell(IssuedRealShape, form)} y").Should().Be($"x {SecretRedactor.Marker} y");
    }

    [Fact]
    public void R5_B_RegisteringTheIssuedKey_StillLeavesVerificationTokensAndOtherUnpaddedValues()
    {
        var redactor = new SecretRedactor();
        redactor.AddIssuedKey(IssuedRealShape);
        for (var i = 0; i < 2000; i++)
        {
            var token = i % 2 == 0 ? RandomVerificationToken() : RandomUnpaddedRealShape();
            var text = $"{{\"verification\":{{\"token\":\"{token}\"}},\"url\":\"https://x.test/v?token={token}\"}}";
            redactor.Redact(text).Should().Be(text);
        }
    }

    [Theory]
    [MemberData(nameof(UnpaddedSpellings))]
    public async Task R5_B_SellUrl_RemovesTheIssuedKeyWithoutItsPadding_FromTheResult(string form)
    {
        var verification = RandomVerificationToken();
        QueueQuoteAndChallenge();
        var claimed = JsonNode.Parse(ClaimedJson(apiKey: IssuedRealShape))!.AsObject();
        claimed["warnings"] = new JsonArray(JsonValue.Create($"echo {Spell(IssuedRealShape.TrimEnd('='), form)} end"));
        claimed["verification"] = new JsonObject { ["token"] = verification };
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, claimed.ToJsonString()));

        var raw = await SellAsync();

        var result = Parse(raw);
        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        result.GetProperty("warnings")[0].GetString().Should().Be($"echo {SecretRedactor.Marker} end");
        result.GetProperty("verification").GetProperty("token").GetString().Should().Be(verification);
        raw.Should().NotContain(IssuedRealShape.TrimEnd('=')[..20]);
    }

    [Fact]
    public async Task R5_C_AStateWithNoFingerprint_ReplacesNothing_OnARotatedReplay()
    {
        // As 2.6.1 wrote it: keyLocation "config" recorded from the PLAN, no keySha256, no
        // pendingKeySha256. The config slot now holds another account's key.
        const string otherAccount = "fixture-string-another-account-key";
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + otherAccount + "\"}");
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["keyLocation"] = "config";
        node["keyPath"] = _configPath;
        node.Remove("keySha256");
        node.Remove("pendingKeySha256");
        File.WriteAllText(statePath, node.ToJsonString());
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();

        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be(otherAccount, raw);
        var storage = Parse(raw).GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("key_file", raw);
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeFalse();
        File.ReadAllText(storage.GetProperty("path").GetString()!).Trim().Should().Be(RotatedKey);
        VerifyNeverPaid();
    }
}
