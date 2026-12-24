using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 3 (final alignment) of the credential boundary for <c>sell_url</c>: server-derived
/// strings scrubbed before serialization, the shared claim-state meaning (a claim started by
/// the Python port resumes here), key-file naming, the config-fallback wording, the keyless
/// replay after a store, and the claim lock's cannot-create and busy answers. Everything runs
/// in a temporary directory with synthetic values; real-shape keys are built at runtime.
/// </summary>
public sealed partial class ProducerSellUrlTests
{
    private const string ProxyKeyFileName = "claim-claimed-weather-api.key";

    private string ClaimBody(string? recoveryEmail = null) =>
        ProducerSellUrl.BuildBody(TargetUrl, "api.example-weather.dev", "Weather for agents", 21, Address,
            recoveryEmail, null, false, Terms);

    private string StatePathFor(string body) => Path.Combine(StateDir, ProducerSellUrl.ClaimState.FileNameFor(body));

    /// <summary>A key, its JSON-escaped spellings, and its 9-character prefixes: none may appear.</summary>
    private static void AssertKeyAbsent(string text, string key, string because)
    {
        foreach (var form in new[]
                 {
                     key,
                     JsonSerializer.Serialize(key).Trim('"'),
                     Uri.EscapeDataString(key),
                 })
        {
            text.Should().NotContain(form, because);
            text.Should().NotContain(form[..9], because + " (not even a prefix longer than 8 characters)");
        }
    }

    // ── 1b: server-derived strings on the success path ───────────────────────────────

    [Fact]
    public async Task R3_1b_ADifferentRealShapeKey_InWarningsAndReceiveNote_NeverReachesTheResult()
    {
        var issued = CredentialBoundary.RealShapeKey(1);
        var other = CredentialBoundary.RealShapeKey(9);
        other.Should().NotBe(issued).And.Contain("+");
        QueueQuoteAndChallenge();
        var claimed = JsonNode.Parse(ClaimedJson(apiKey: issued))!.AsObject();
        claimed["warnings"] = new JsonArray($"Old key {other} was revoked.", "plain warning");
        claimed["receive"]!["note"] = $"Payouts were set up with {other}";
        claimed["renew"]!["hint"] = $"key:{other}";
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, claimed.ToJsonString()));

        var raw = await SellAsync();

        Parse(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        AssertKeyAbsent(raw, issued, "the issued key is never shown");
        AssertKeyAbsent(raw, other, "a key-shaped value in a server copy is scrubbed before serialization");
        Parse(raw).GetProperty("warnings")[1].GetString().Should().Be("plain warning");
    }

    // ── 1d: other spellings of a key inside a server error string ────────────────────

    [Fact]
    public void R3_1d_UrlEncoded_AndJsonEscaped_WithTheirPadding_AreRedacted()
    {
        // Round 4 (contract redaction.scope): the round-3 "after a slash" and "no trailing ="
        // heuristics were removed; R4_KnownLimit pins that those forms are NOT redacted.
        var key = CredentialBoundary.RealShapeKey(3);
        var forms = new Dictionary<string, string>
        {
            ["url-encoded"] = $"see https://x.test/?k={Uri.EscapeDataString(key)}&a=1",
            ["json-escaped"] = "body {\"k\":" + JsonSerializer.Serialize(key) + "}",
        };
        foreach (var (name, text) in forms)
        {
            var scrubbed = CreateAccountTool.Scrub(text, 1000);
            scrubbed.Should().Contain(SecretRedactor.Marker, name);
            scrubbed.Should().NotContain(key.TrimEnd('=')[..20], name);
        }

        // Still never matched: hex payment hashes (any length), invoices, URLs and proxy ids.
        foreach (var keep in new[]
                 {
                     new string('a', 21) + new string('0', 22), // 43 hex characters, one case
                     new string('a', 32) + new string('0', 32),
                     "lnbc1500n1pjqxyzpp5" + new string('q', 200),
                     "https://api.example.test/l402/proxy/claimed-weather-api/.well-known/l402-manifest.json?x=1",
                     "claimed-weather-api",
                 })
        {
            CreateAccountTool.Scrub(keep, 1000).Should().Be(keep);
        }
    }

    [Fact]
    public void R3_1d_DocumentedLimit_AKeyGluedToALetterOrDigit_IsIndistinguishableFromALongerBase64Value()
    {
        // Not redacted by the pattern (only by literal redaction when the key is known): the text
        // is the tail of a longer base64 run, which the contract's look-behind keeps intact.
        var key = CredentialBoundary.RealShapeKey(3);
        CreateAccountTool.Scrub("abc" + key, 1000).Should().Contain(key);
    }

    // ── 2: one claim-state meaning in both ports ─────────────────────────────────────

    /// <summary>A state file exactly as the Python port writes it at 9948cdd (json.dumps(indent=2)).</summary>
    private static string PythonStateFile(IEnumerable<(string Key, object Value)> fields)
    {
        static string Encode(object v) => v switch
        {
            string s => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
            long or int => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!,
            _ => throw new ArgumentException("unsupported"),
        };
        return "{\n" + string.Join(",\n", fields.Select(f => $"  \"{f.Key}\": {Encode(f.Value)}")) + "\n}";
    }

    private IEnumerable<(string, object)> PythonHead(string body, string phase) => new (string, object)[]
    {
        ("version", 1),
        ("claimUrl", "https://api.example.test/api/producer/claim"),
        ("body", body),
        ("paymentHash", "2859e1e143bc0000"),
        ("expiresAt", _now.AddMinutes(10).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ")),
        ("priceSats", 150),
        ("phase", phase),
    };

    [Fact]
    public async Task R3_2_APythonStateStoredThenCrashed_Resumes_AndTheRotatedKeyReplacesThatStoredKey()
    {
        var body = ClaimBody();
        Directory.CreateDirectory(StateDir);
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + FreshKey + "\"}");
        File.WriteAllText(StatePathFor(body), PythonStateFile(PythonHead(body, "paid").Concat(new (string, object)[]
        {
            ("invoice", Invoice),
            ("macaroon", Macaroon),
            ("preimage", Preimage),
            ("keyLocation", "config"),
            ("keyPath", _configPath),
            ("keySha256", MerchantKeyStore.KeySha256(FreshKey)!),
            ("challengedAt", "2026-12-22T10:00:00Z"),
        })));
        _claim.Responses.Enqueue(new ClaimHttpResponse(200,
            ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        VerifyNeverPaid();
        var storage = result.GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("config");
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeTrue("the slot held this claim's own stored key");
        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be(RotatedKey);
        var state = OnlyState().AsObject();
        state["phase"]!.GetValue<string>().Should().Be("redeemed");
        state["keySha256"]!.GetValue<string>().Should().Be(MerchantKeyStore.KeySha256(RotatedKey));
        AssertOnlyContractKeyFields(state);
    }

    [Fact]
    public async Task R3_2_APythonStateReceivedNotStored_Resumes_AndNeverOverwritesAnotherAccountsKey()
    {
        var body = ClaimBody();
        Directory.CreateDirectory(StateDir);
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"fixture-string-someone-else\"}");
        // Python records nothing about a key it received but could not store.
        File.WriteAllText(StatePathFor(body), PythonStateFile(PythonHead(body, "paid").Concat(new (string, object)[]
        {
            ("invoice", Invoice),
            ("macaroon", Macaroon),
            ("preimage", Preimage),
            ("challengedAt", "2026-12-22T10:00:00Z"),
        })));
        _claim.Responses.Enqueue(new ClaimHttpResponse(200,
            ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        VerifyNeverPaid();
        MerchantKeyStore.ReadConfigKey(_configPath).Should().Be("fixture-string-someone-else");
        var storage = result.GetProperty("apiKeyStorage");
        storage.GetProperty("location").GetString().Should().Be("key_file");
        File.ReadAllText(storage.GetProperty("path").GetString()!).Trim().Should().Be(RotatedKey);
        var state = OnlyState().AsObject();
        state["keyLocation"]!.GetValue<string>().Should().Be("key_file");
        state["keyPath"]!.GetValue<string>().Should().Be(storage.GetProperty("path").GetString());
        AssertOnlyContractKeyFields(state);
    }

    [Fact]
    public async Task R3_2_APythonRedeemedState_AnswersAlreadyClaimed_WithTheStoredKey()
    {
        var body = ClaimBody();
        Directory.CreateDirectory(StateDir);
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"" + FreshKey + "\"}");
        File.WriteAllText(StatePathFor(body), PythonStateFile(PythonHead(body, "redeemed").Concat(new (string, object)[]
        {
            ("proxyId", "claimed-weather-api"),
            ("proxyUrl", "https://api.example.test/l402/proxy/claimed-weather-api/"),
            ("manifestUrl", "https://api.example.test/l402/proxy/claimed-weather-api/.well-known/l402-manifest.json"),
            ("keyLocation", "config"),
            ("keyPath", _configPath),
            ("keySha256", MerchantKeyStore.KeySha256(FreshKey)!),
            ("challengedAt", "2026-12-22T10:00:00Z"),
            ("redeemedAt", "2026-12-22T10:01:02.123456+00:00"),
        })));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("stage").GetString().Should().Be("already_claimed", raw);
        _claim.Posts.Should().BeEmpty();
        var storage = result.GetProperty("apiKeyStorage");
        storage.GetProperty("written").GetBoolean().Should().BeTrue();
        storage.GetProperty("location").GetString().Should().Be("config");
        storage.GetProperty("path").GetString().Should().Be(_configPath);
        storage.GetProperty("active").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task R3_2_AKeyThatCouldNotBeStored_IsRecordedOnlyAsPending_NeverAsTheLastStoredKey()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        using var blocked = CredentialBoundary.BlockKeyFiles();
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        Parse(await SellAsync()).GetProperty("error").GetString().Should().Be("api_key_not_saved");

        var state = OnlyState().AsObject();
        state["phase"]!.GetValue<string>().Should().Be("paid");
        state.ContainsKey("keyLocation").Should().BeFalse("keyLocation describes only a key actually written");
        state.ContainsKey("keyPath").Should().BeFalse();
        state.ContainsKey("keySha256").Should().BeFalse();
        state["pendingKeySha256"]!.GetValue<string>().Should().Be(MerchantKeyStore.KeySha256(FreshKey));
        AssertOnlyContractKeyFields(state);
    }

    /// <summary>Contract claimState: no key-tracking fields beyond the four.</summary>
    private static void AssertOnlyContractKeyFields(JsonObject state)
    {
        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("claimState");
        var allowed = spec.GetProperty("lastStored").EnumerateArray().Select(e => e.GetString()!)
            .Append(spec.GetProperty("pending").GetString()!).ToHashSet();
        state.Select(p => p.Key).Where(k => k.Contains("key", StringComparison.OrdinalIgnoreCase))
            .Should().OnlyContain(k => allowed.Contains(k));
    }

    // ── 3b: config fallback wording ──────────────────────────────────────────────────

    [Fact]
    public async Task R3_3b_ConfigCannotBeWritten_AndNoOtherKeyExists_SaysWhy_NeverAnotherKey()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        result.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("key_file");
        result.GetProperty("apiKeyStorage").GetProperty("active").GetBoolean().Should().BeFalse();
        var note = result.GetProperty("apiKeyNote").GetString()!;
        note.Should().Contain("could not be updated").And.Contain("not valid JSON");
        note.Should().NotContain("Another account").And.NotContain("already configured");
    }

    // ── 3c, 3d: key-file naming ──────────────────────────────────────────────────────

    [Fact]
    public async Task R3_3c_ADirectoryAtTheKeyFileName_GetsTheSuffixedName_NotAFailure()
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"fixture-string-someone-else\"}");
        Directory.CreateDirectory(Path.Combine(_dir, ProxyKeyFileName));
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        var path = result.GetProperty("apiKeyStorage").GetProperty("path").GetString()!;
        Path.GetFileName(path).Should().MatchRegex(@"^claim-claimed-weather-api-[0-9a-f]{16}\.key$");
        File.ReadAllText(path).Trim().Should().Be(FreshKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R3_3d_ARotatedKey_ReplacesThisClaimsOwnKeyFileInPlace(bool suffixedOwnFile)
    {
        File.WriteAllText(_configPath, "{\"lightningEnableApiKey\":\"fixture-string-someone-else\"}");
        const string earlier = "fixture-string-this-claims-earlier-key";
        var ownFile = Path.Combine(_dir, suffixedOwnFile ? "claim-claimed-weather-api-0123456789abcdef.key" : ProxyKeyFileName);
        File.WriteAllText(ownFile, earlier + "\n");
        if (suffixedOwnFile)
            File.WriteAllText(Path.Combine(_dir, ProxyKeyFileName), "fixture-string-another-accounts-key\n");
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["keyLocation"] = "key_file";
        node["keyPath"] = ownFile;
        node["keySha256"] = MerchantKeyStore.KeySha256(earlier);
        File.WriteAllText(statePath, node.ToJsonString());
        _claim.Responses.Enqueue(new ClaimHttpResponse(200,
            ClaimedJson(replayed: true, apiKey: RotatedKey, keyRotated: true)));

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        var storage = result.GetProperty("apiKeyStorage");
        storage.GetProperty("path").GetString().Should().Be(ownFile);
        storage.GetProperty("replacedRotatedKey").GetBoolean().Should().BeTrue();
        File.ReadAllText(ownFile).Trim().Should().Be(RotatedKey);
        if (suffixedOwnFile)
            File.ReadAllText(Path.Combine(_dir, ProxyKeyFileName)).Trim().Should().Be("fixture-string-another-accounts-key");
        Directory.GetFiles(_dir, "*.key").Should().HaveCount(suffixedOwnFile ? 2 : 1, "no new key file was made");
    }

    // ── finalizeFailedAfterStore ─────────────────────────────────────────────────────

    [Fact]
    public async Task R3_KeyStoredButTheStateCannotBeMarkedFinished_IsSuccess_WithAStateNote()
    {
        IDisposable? stateWritesFail = null;
        // Once the key is on disk, every later write of the claim state fails.
        _crash = point =>
        {
            if (point == "before_redeemed_marker")
                stateWritesFail = CredentialFile.Inject(new CredentialFile.Faults
                {
                    WriteException = new IOException("fixture-string-state-disk-full"),
                    AppliesTo = path => Path.GetFileName(path).StartsWith("sell-", StringComparison.Ordinal),
                });
        };
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();
        stateWritesFail?.Dispose();
        var result = Parse(raw);

        result.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        result.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
        var note = result.GetProperty("stateNote").GetString()!;
        note.Should().Contain("is stored").And.Contain("Do not call sell_url again").And.Contain("unless the stored key is lost")
            .And.Contain("rotate");
        OnlyState()["phase"]!.GetValue<string>().Should().Be("paid", "the marker could not be written");
        AssertNoSecrets(raw);
    }

    // ── 3h: the claim lock ───────────────────────────────────────────────────────────

    [Fact]
    public async Task R3_3h_ClaimBusy_SaysALeftLockExpiresAfterTenMinutes_AndNamesNoLockFile()
    {
        var lockPath = ClaimLock.LockPathFor(StatePathFor(ClaimBody()));
        Directory.CreateDirectory(StateDir);
        File.WriteAllText(lockPath, "fixture-string-held-by-another-process");

        var raw = await SellAsync(claimLockTimeout: TimeSpan.FromMilliseconds(200));
        var result = Parse(raw);

        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("claimBusy");
        result.GetProperty("error").GetString().Should().Be(spec.GetProperty("error").GetString());
        result.GetProperty("paid").GetString().Should().Be("unknown");
        result.GetProperty("message").GetString().Should().Contain("ten minutes");
        raw.Should().NotContain(".lock");
        _claim.Posts.Should().BeEmpty();
    }

    private void BlockTheClaimLock() =>
        Directory.CreateDirectory(ClaimLock.LockPathFor(StatePathFor(ClaimBody())));

    [Fact]
    public async Task R3_3h_LockCannotBeCreated_RedeemedClaim_IsTheAlreadyClaimedAnswer()
    {
        SaveState(ProducerSellUrl.ClaimState.Paid, Preimage);
        var statePath = StateFiles().Single();
        var node = JsonNode.Parse(File.ReadAllText(statePath))!.AsObject();
        node["phase"] = "redeemed";
        node.Remove("macaroon");
        node.Remove("preimage");
        node.Remove("invoice");
        node["proxyId"] = "claimed-weather-api";
        node["redeemedAt"] = "2026-12-22T10:01:02Z";
        File.WriteAllText(statePath, node.ToJsonString());
        BlockTheClaimLock();

        var raw = await SellAsync();

        Parse(raw).GetProperty("stage").GetString().Should().Be("already_claimed", raw);
        _claim.Posts.Should().BeEmpty();
    }

    [Fact]
    public async Task R3_3h_LockCannotBeCreated_NoSavedState_IsTheStorageNotWritableRefusal()
    {
        BlockTheClaimLock();

        var raw = await SellAsync();
        var result = Parse(raw);

        result.GetProperty("error").GetString().Should().Be(CredentialPreflight.NotWritable, raw);
        result.GetProperty("stage").GetString().Should().Be(CredentialPreflight.Stage);
        result.GetProperty("paid").GetBoolean().Should().BeFalse();
        _claim.Posts.Should().BeEmpty();
        _claim.Quotes.Should().BeEmpty("nothing was requested");
    }

    [Theory]
    [InlineData(ProducerSellUrl.ClaimState.Paid, "true")]
    [InlineData(ProducerSellUrl.ClaimState.Paying, "unknown")]
    [InlineData(ProducerSellUrl.ClaimState.Challenge, "false")]
    public async Task R3_3h_LockCannotBeCreated_SavedClaim_IsClaimLockFailed_PaidFromTheSavedState(string phase, string paid)
    {
        SaveState(phase, phase == ProducerSellUrl.ClaimState.Paid ? Preimage : null);
        BlockTheClaimLock();

        var raw = await SellAsync();
        var result = Parse(raw);

        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("claimLockFailed");
        result.GetProperty("error").GetString().Should().Be(spec.GetProperty("error").GetString(), raw);
        result.GetProperty("stage").GetString().Should().Be(spec.GetProperty("stage").GetString());
        result.GetProperty("retryable").GetBoolean().Should().BeTrue();
        result.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        result.GetProperty("paid").ToString().ToLowerInvariant().Should().Be(paid);
        result.TryGetProperty("recovery", out _).Should().Be(paid == "true", "the paid-claim recovery block only when paid");
        _claim.Posts.Should().BeEmpty();
        VerifyNeverPaid();
        AssertNoSecrets(raw);
    }

    // ── 3j: recovery wording does not advertise where the token is ───────────────────

    [Fact]
    public async Task R3_3j_RecoveryInstructions_DoNotSayTheFileHoldsThePaidToken()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        using var blocked = CredentialBoundary.BlockKeyFiles();
        QueueQuoteAndChallenge();
        _claim.Responses.Enqueue(new ClaimHttpResponse(200, ClaimedJson()));

        var raw = await SellAsync();

        var instructions = Parse(raw).GetProperty("keyRecovery").GetProperty("instructions").GetString()!;
        instructions.Should().Contain("do not open, edit or share it");
        instructions.Should().NotContain("macaroon").And.NotContain("preimage").And.NotContain("paid token (");
    }
}
