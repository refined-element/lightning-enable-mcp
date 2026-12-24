using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 4: the final, narrow redaction scope (<c>shared/credential-boundary.json</c>
/// <c>redaction.scope</c>), pendingKeySha256 as this claim's own key, the keyless-replay rule, and
/// the claim-body normalization shared with the Python port. All values are synthetic and built at
/// runtime; nothing is sent anywhere.
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    private static string RandomVerificationToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string RandomUnpaddedRealShape()
    {
        // 43 characters from the standard alphabet with no padding: a verification token, a file
        // name or an id that happens to look like an unpadded key.
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=');
    }

    private static string Alnum(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return new string(Enumerable.Range(0, length).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
    }

    private string ClaimedWithVerification(string token, IEnumerable<string>? warnings = null)
    {
        var claimed = JsonNode.Parse(ClaimedJson())!.AsObject();
        claimed["verification"] = new JsonObject
        {
            ["token"] = token,
            ["instructions"] = new JsonObject { ["tokenPlaceholder"] = "<token>", ["dnsTxt"] = "_lightning-enable.example" },
        };
        if (warnings != null)
            claimed["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray());
        return claimed.ToJsonString();
    }

    private string StoredVerificationToken()
    {
        var file = Directory.GetFiles(_dir, ProducerVerification.TokenFilePrefix + "*", SearchOption.AllDirectories).Single();
        return JsonNode.Parse(File.ReadAllText(file))!["token"]!.GetValue<string>();
    }

    // ── 1: nothing outside the scope is redacted ─────────────────────────────────────

    [Fact]
    public async Task R4_1_TwoThousandVerificationShapedValues_SurviveInTheResult()
    {
        var tokens = Enumerable.Range(0, 1000).Select(_ => RandomVerificationToken())
            .Concat(Enumerable.Range(0, 1000).Select(_ => RandomUnpaddedRealShape())).ToList();
        var verification = RandomVerificationToken();
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedWithVerification(verification, tokens)));

        var raw = await SellAsync();

        var result = Parse(raw);
        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        result.GetProperty("verification").GetProperty("token").GetString().Should().Be(verification);
        StoredVerificationToken().Should().Be(verification);
        result.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()).Should().Equal(tokens,
            "a 43-character value without '=' padding is never redacted (contract redaction.scope)");
        raw.Should().NotContain(SecretRedactor.Marker);
    }

    [Fact]
    public async Task R4_1_TwoThousandVerificationTokens_EachSurvivesInTheResultAndTheVerificationFile()
    {
        // The verification token itself, through the full claim, many times; the remainder of the
        // 2,000 are checked through the same per-string pass the result uses (the test above).
        for (var i = 0; i < 40; i++)
        {
            var token = RandomVerificationToken();
            foreach (var f in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories)) File.Delete(f);
            QueueQuoteAndChallenge();
            _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedWithVerification(token)));

            var raw = await SellAsync();

            Parse(raw).GetProperty("verification").GetProperty("token").GetString().Should().Be(token, raw);
            StoredVerificationToken().Should().Be(token);
        }

        var redactor = new SecretRedactor();
        redactor.Add(CredentialBoundary.RealShapeKey(1));
        for (var i = 0; i < 2000; i++)
        {
            var token = RandomVerificationToken();
            var text = $"{{\"verification\":{{\"token\":\"{token}\"}},\"url\":\"https://x.test/v?token={token}\"}}";
            redactor.Redact(text).Should().Be(text);
            CreateAccountTool.Scrub(text, 10_000).Should().Be(text);
        }
    }

    [Fact]
    public void R4_1_PathsUrlsIdsHashesInvoicesAndLongBase64_AreNeverRedacted()
    {
        var redactor = new SecretRedactor();
        redactor.Add(CredentialBoundary.RealShapeKey(1));
        for (var i = 0; i < 500; i++)
        {
            var segment = Alnum(43);
            foreach (var keep in new[]
                     {
                         $@"C:\Users\agent\.lightning-enable\{segment}\claim-{segment}.key",
                         $"https://api.example.test/l402/proxy/{segment}/.well-known/l402-manifest.json",
                         $"\"{segment}\"",
                         $"id {segment} not found",
                         Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                         "lnbc1500n1pjqxyzpp5" + new string('q', 200),
                         Convert.ToBase64String(RandomNumberGenerator.GetBytes(90)),
                     })
            {
                redactor.Redact(keep).Should().Be(keep);
                CreateAccountTool.Scrub(keep, 10_000).Should().Be(keep);
            }
        }
    }

    // ── 1: what the scope removes ────────────────────────────────────────────────────

    public static IEnumerable<object[]> LiteralForms()
    {
        static string Escaped(string v, bool lower, bool slashAsBackslash) => v
            .Replace("+", lower ? "\\u002b" : "\\u002B")
            .Replace("/", slashAsBackslash ? "\\/" : "\\u002F")
            .Replace("=", "\\u003D");
        foreach (var make in new Func<string, string>[]
                 {
                     v => v,
                     v => Escaped(v, lower: false, slashAsBackslash: false),
                     v => Escaped(v, lower: true, slashAsBackslash: true),
                     Uri.EscapeDataString,
                 })
        {
            yield return new object[] { make };
        }
    }

    [Theory]
    [MemberData(nameof(LiteralForms))]
    public void R4_1_TheIssuedKey_AndARegisteredMemberValue_AreRemovedInEverySpelling(Func<string, string> spell)
    {
        var issued = CredentialBoundary.RealShapeKey(1);
        const string registered = "fixture-string+member/value-0001";
        var redactor = new SecretRedactor();
        redactor.Add(issued);
        redactor.RegisterSensitive(JsonNode.Parse("{\"refreshToken\":\"" + registered + "\"}"));

        foreach (var value in new[] { issued, registered })
        {
            var text = $"before {spell(value)} after";
            var redacted = redactor.Redact(text);
            redacted.Should().Be($"before {SecretRedactor.Marker} after", spell(value));
        }
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("json-escaped")]
    [InlineData("json-escaped, between escaped quotes")]
    [InlineData("url-encoded")]
    public void R4_1_AnUnissuedPaddedRealShapeKey_IsRemovedRawJsonEscapedAndUrlEncoded(string form)
    {
        var key = CredentialBoundary.RealShapeKey(5);
        var text = form switch
        {
            "raw" => $"error: {key} is revoked",
            "json-escaped" => "{\"note\":" + JsonSerializer.Serialize(key) + "}",
            // Every character escaped the way System.Text.Json's default encoder writes '"', so the
            // key sits between \u0022 escapes (whose last character is a digit).
            "json-escaped, between escaped quotes" =>
                "{\\u0022note\\u0022:\\u0022" + JsonSerializer.Serialize(key).Trim('"') + "\\u0022}",
            _ => $"https://x.test/?k={Uri.EscapeDataString(key)}&a=1",
        };

        var scrubbed = CreateAccountTool.Scrub(text, 10_000);

        scrubbed.Should().Contain(SecretRedactor.Marker, text);
        scrubbed.Should().NotContain(key.TrimEnd('=')[..20]);
    }

    [Theory]
    [InlineData("without its padding")]
    [InlineData("directly after a slash")]
    [InlineData("glued to a preceding letter")]
    [InlineData("followed by more base64")]
    public void R4_KnownLimit_AnUnissuedKeyIsRecognisedOnlyInThePaddedForms(string form)
    {
        // Contract redaction.scope.knownLimit: a key-shaped value that is not the issued key and not
        // under a sensitive member name is recognised only in the padded forms. These are NOT removed.
        var key = CredentialBoundary.RealShapeKey(5);
        var text = form switch
        {
            "without its padding" => $"key {key.TrimEnd('=')} expired",
            "directly after a slash" => $"GET /keys/{key} failed",
            "glued to a preceding letter" => "abc" + key,
            _ => key.TrimEnd('=') + "AAAA",
        };

        CreateAccountTool.Scrub(text, 10_000).Should().Be(text);
    }

    // ── 2: pendingKeySha256 is this claim's own key ──────────────────────────────────

    private void SaveStateWithPending(string pendingKey)
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["pendingKeySha256"] = MerchantKeyStore.KeySha256(pendingKey);
        File.WriteAllText(statePath, node.ToJsonString());
    }

    [Fact]
    public async Task R4_2_PendingOnly_KeyInTheConfigSlot_IsReplacedByTheRotatedKey()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + FreshKey + "\"}");
        SaveStateWithPending(FreshKey);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();

        var storage = Parse(raw).GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("config", raw);
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeTrue();
        storage.GetProperty("active").GetBoolean().Should().BeTrue();
        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be(RotatedKey);
        Directory.GetFiles(_dir, "*.key").Should().BeEmpty();
        VerifyNeverPaid();
    }

    [Fact]
    public async Task R4_2_PendingOnly_KeyInTheClaimsKeyFile_IsReplacedInPlace()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"fixture-string-someone-else\"}");
        var keyFile = Path.Combine(_dir, ProxyKeyFileName);
        File.WriteAllText(keyFile, FreshKey + "\n");
        SaveStateWithPending(FreshKey);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();

        var storage = Parse(raw).GetProperty("apiKeyStorage");
        storage.GetProperty("path").GetString().Should().Be(keyFile, raw);
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeTrue();
        File.ReadAllText(keyFile).Trim().Should().Be(RotatedKey);
        Directory.GetFiles(_dir, "*.key").Should().ContainSingle();
        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be("fixture-string-someone-else");
    }

    [Fact]
    public async Task R4_2_AConfigKeyMatchingNeitherFingerprint_IsNeverReplaced()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"fixture-string-someone-else\"}");
        SaveStateWithPending(FreshKey);
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();

        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be("fixture-string-someone-else");
        var storage = Parse(raw).GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("key_file", raw);
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeFalse();
    }

    // ── 3: keyless replay needs keySha256 matching disk and no pending key ───────────

    [Fact]
    public async Task R4_3_KeylessReplay_WithAPendingKey_IsKeyNotReturned_EvenWhenTheStoredKeyMatches()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + FreshKey + "\"}");
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["keyLocation"] = "config";
        node["keyPath"] = _configPath;
        node["keySha256"] = MerchantKeyStore.KeySha256(FreshKey);
        node["pendingKeySha256"] = MerchantKeyStore.KeySha256(RotatedKey);
        File.WriteAllText(statePath, node.ToJsonString());
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: null)));

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("api_key_not_returned", raw);
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paid");
    }

    [Fact]
    public async Task R4_3_KeylessReplay_WithoutAFingerprint_IsKeyNotReturned_WhateverIsAtTheLocation()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + FreshKey + "\"}");
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["keyLocation"] = "config";
        node["keyPath"] = _configPath;
        File.WriteAllText(statePath, node.ToJsonString());
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson(replayed: true, apiKey: null)));

        var raw = await SellAsync();

        Parse(raw).GetProperty("error").GetString().Should().Be("api_key_not_returned", raw);
    }

    // ── 5f: the claim body is the same in both ports ─────────────────────────────────
    // The Python port aligns to this port's normalization (string.Trim(), Uri.Host); these pin it.

    [Fact]
    public async Task R4_5f_AnIPv6HostWithNoName_IsNamedAsUriHostGivesIt_InBrackets()
    {
        QueueQuoteAndChallenge();
        var raw = await ProducerSellUrl.SellUrlAsync(
            "https://[2001:db8::1]/v1", Address, defaultPriceSats: 21, name: null, description: "Weather for agents",
            recoveryEmail: null, recoveryNostrPubkey: null, listPublicly: false, acceptTerms: Terms,
            confirmationNonce: null, claimClient: _claim, l402Client: _l402.Object, walletService: _wallet.Object,
            ledger: _ledger, budgetService: _budget.Object, priceService: null, paymentHistory: null,
            configService: null, server: null,
            options: new SellUrlOptions
            {
                ConfigPath = _configPath, EnvironmentApiKey = () => _envKey,
                Environment = n => _envVars.TryGetValue(n, out var v) ? v : null,
                Delay = (_, _) => Task.CompletedTask, UtcNow = () => _now,
            },
            cancellationToken: CancellationToken.None);

        var body = JsonNode.Parse(OnlyState()["body"]!.GetValue<string>())!;
        body["name"]!.GetValue<string>().Should().Be("[2001:db8::1]", raw);
    }

    [Fact]
    public void R4_5f_TheBodyKeepsInformationSeparators_LikeStringTrim()
    {
        var body = ProducerSellUrl.BuildBody(TargetUrl, "\u001cWeather\u001f", " Weather for agents\n", 21, Address,
            null, null, false, Terms);
        JsonNode.Parse(body)!["name"]!.GetValue<string>().Should().Be("\u001cWeather\u001f");
        JsonNode.Parse(body)!["description"]!.GetValue<string>().Should().Be("Weather for agents");
    }
}
