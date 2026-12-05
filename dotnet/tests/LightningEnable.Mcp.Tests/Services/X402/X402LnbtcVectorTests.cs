using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Services.X402;
using static LightningEnable.Mcp.Tests.Services.X402.X402TestSupport;

namespace LightningEnable.Mcp.Tests.Services.X402;

/// <summary>
/// x402 <c>exact</c>/<c>lnbtc</c> buyer-side checks (pre-payment validation, request binding,
/// JCS, strict BOLT11). Driven by the spec's shared vectors
/// (<c>shared/x402-exact-lnbtc-vectors.json</c>, x402-foundation/x402 PR #3727, fixture_version 1)
/// and <c>shared/x402-lnbtc-client-hostile-cases.json</c>; the Python port runs the same files
/// (<c>tests/test_x402_lnbtc.py</c>). No network, no wallet.
/// </summary>
public class X402LnbtcVectorTests
{
    private const string VectorsFile = "x402-exact-lnbtc-vectors.json";
    private static readonly HttpRequestForBinding ArticleA = new("GET", ArticleAUrl);

    private static string Reason(Action action)
    {
        var ex = Assert.Throws<X402LnbtcException>(action);
        return ex.Reason;
    }

    private static string Reason<T>(Func<T> func) => Reason(() => { func(); });

    private static X402LnbtcOffer Select(JsonNode document, HttpRequestForBinding? request = null, long now = Now, long skew = 60) =>
        X402Lnbtc.SelectOffer(B64Json(document), request ?? ArticleA, now, skew);

    private static JsonObject Doc(JsonObject requirement) => PaymentRequired(new[] { requirement });

    private static JsonObject WithInvoice(InvoiceSpec spec)
    {
        var req = Requirement(EncodeInvoice(spec));
        return Doc(req);
    }

    // -------------------------------------------------------------------- JCS
    [Fact]
    public void Jcs_SortsByUtf16CodeUnits()
    {
        X402Json.Canonicalize(JsonDocument.Parse("{\"\\uffff\":1,\"\\ud800\\udc00\":2,\"a\":3}").RootElement)
            .Should().Be("{\"a\":3,\"\U00010000\":2,\"\uffff\":1}");
    }

    [Fact]
    public void Jcs_StringEscaping()
    {
        X402Json.Canonicalize(JsonDocument.Parse("\"\\\"\\\\\\b\\f\\n\\r\\t\\u0001\\u001f\\u007f\\u00e9\"").RootElement)
            .Should().Be("\"\\\"\\\\\\b\\f\\n\\r\\t\\u0001\\u001f\u007f\u00e9\"");
    }

    [Theory]
    [InlineData("0.0", "0")]
    [InlineData("-0.0", "0")]
    [InlineData("1.0", "1")]
    [InlineData("1e21", "1e+21")]
    [InlineData("1e20", "100000000000000000000")]
    [InlineData("1.5e-7", "1.5e-7")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("123.456", "123.456")]
    [InlineData("-5e-324", "-5e-324")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157e+308")]
    [InlineData("9007199254740991", "9007199254740991")]
    [InlineData("333333333.3333333", "333333333.3333333")]
    [InlineData("1e-7", "1e-7")]
    public void Jcs_NumbersFollowEcmaScript(string literal, string expected)
    {
        X402Json.Canonicalize(JsonDocument.Parse(literal).RootElement).Should().Be(expected);
    }

    [Theory]
    [InlineData("9007199254740992")]
    [InlineData("\"\\ud800\"")]
    [InlineData("{\"a\":1,\"a\":2}")]
    public void Jcs_RejectsOutsideDataModel(string json)
    {
        Assert.ThrowsAny<FormatException>(() => X402Json.Canonicalize(X402Json.ParseStrict(json).RootElement));
    }

    [Fact]
    public void Jcs_McpBindingVectors()
    {
        foreach (var testCase in LoadShared(VectorsFile)["mcp_binding"]!.AsArray())
        {
            var input = testCase!["input"]!;
            Dictionary<string, string?> outcome;
            try
            {
                var paramsJson = input["params_json"]?.GetValue<string>() ?? input["params"]!.ToJsonString();
                var (hash, canonical) = McpHash(input["server"]!.GetValue<string>(),
                    X402Json.ParseStrict(paramsJson).RootElement,
                    input["bound_metadata"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
                outcome = new() { ["request_hash"] = hash, ["canonical_description"] = canonical };
            }
            catch (Exception ex) when (ex is FormatException or X402LnbtcException or JsonException or InvalidOperationException)
            {
                outcome = new() { ["error"] = "invalid_exact_lnbtc_request_binding" };
            }
            AssertOutcome(testCase, outcome);
        }
    }

    /// <summary>Test-side mcp:1 binding (spec § MCP Profile) built on the production JCS.</summary>
    private static (string Hash, string Canonical) McpHash(string server, JsonElement parameters, List<string> boundMetadata)
    {
        if (parameters.ValueKind != JsonValueKind.Object) throw new FormatException("params");
        if (!parameters.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String || name.GetString()!.Length == 0)
            throw new FormatException("name");
        var arguments = parameters.TryGetProperty("arguments", out var a) ? a : JsonDocument.Parse("{}").RootElement;
        if (arguments.ValueKind != JsonValueKind.Object) throw new FormatException("arguments");
        JsonElement? meta = null;
        if (parameters.TryGetProperty("_meta", out var m))
        {
            if (m.ValueKind != JsonValueKind.Object) throw new FormatException("_meta");
            meta = m;
        }
        if (server.Contains('#') || server.Contains('@')) throw new FormatException("server");

        var sb = new StringBuilder();
        sb.Append("{\"arguments\":").Append(X402Json.Canonicalize(arguments));
        sb.Append(",\"domain\":\"x402:exact:lnbtc:bolt11:mcp:1\",\"metadata\":[");
        string? previous = null;
        for (var i = 0; i < boundMetadata.Count; i++)
        {
            var item = boundMetadata[i];
            if (item.Length == 0 || item is "x402/payment" or "progressToken") throw new FormatException("metadata name");
            if (previous != null && string.CompareOrdinal(item, previous) <= 0) throw new FormatException("metadata order");
            previous = item;
            string valueHash;
            if (meta is { } metaObj && metaObj.TryGetProperty(item, out var value))
                valueHash = Hex(SHA256.HashData(new byte[] { 1 }.Concat(Encoding.UTF8.GetBytes(X402Json.Canonicalize(value))).ToArray()));
            else
                valueHash = Hex(SHA256.HashData(new byte[] { 0 }));
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":").Append(X402Json.Canonicalize(JsonSerializer.SerializeToElement(item)))
              .Append(",\"valueHash\":\"").Append(valueHash).Append("\"}");
        }
        sb.Append("],\"method\":\"tools/call\",\"name\":").Append(X402Json.Canonicalize(name));
        sb.Append(",\"server\":").Append(X402Json.Canonicalize(JsonSerializer.SerializeToElement(server))).Append('}');
        var canonical = sb.ToString();
        // The hand-assembled object must itself be canonical: re-canonicalizing is a no-op.
        X402Json.Canonicalize(JsonDocument.Parse(canonical).RootElement).Should().Be(canonical);
        return (Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), canonical);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static void AssertOutcome(JsonNode testCase, Dictionary<string, string?> outcome)
    {
        var id = testCase["id"]!.GetValue<string>();
        var expect = testCase["expect"]!.AsObject();
        if (expect.ContainsKey("open"))
        {
            var matched = expect["outcomes"]!.AsObject().Any(option =>
                option.Value!.AsObject().Where(kv => kv.Key is "request_hash" or "error")
                    .All(kv => outcome.GetValueOrDefault(kv.Key) == kv.Value!.GetValue<string>()));
            matched.Should().BeTrue(id);
            if (expect.ContainsKey("forbidden_request_hash"))
                outcome.GetValueOrDefault("request_hash").Should().NotBe(expect["forbidden_request_hash"]!.GetValue<string>(), id);
            return;
        }
        if (expect.ContainsKey("error"))
        {
            outcome.GetValueOrDefault("error").Should().Be(expect["error"]!.GetValue<string>(), id);
            return;
        }
        outcome.GetValueOrDefault("request_hash").Should().Be(expect["request_hash"]!.GetValue<string>(), id);
        if (expect.ContainsKey("canonical_description"))
            outcome.GetValueOrDefault("canonical_description").Should().Be(expect["canonical_description"]!.GetValue<string>(), id);
    }

    // ----------------------------------------------------------------- http:1
    [Fact]
    public void HttpBinding_SpecDigestForArticleA()
    {
        var (hash, canonical) = X402Lnbtc.ComputeHttpRequestHash(ArticleA, Array.Empty<string>());
        hash.Should().Be(ArticleAHash);
        canonical.Should().Be(
            "{\"bodyHash\":\"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\"," +
            "\"domain\":\"x402:exact:lnbtc:bolt11:http:1\",\"headers\":[],\"method\":\"GET\"," +
            "\"url\":\"https://api.example.com/article/A\"}");
    }

    [Fact]
    public void HttpBinding_SharedVectors()
    {
        foreach (var testCase in LoadShared(VectorsFile)["http_binding"]!.AsArray())
        {
            var input = testCase!["input"]!;
            var request = new HttpRequestForBinding(
                input["method"]!.GetValue<string>(),
                input["url"]!.GetValue<string>(),
                Convert.FromHexString(input["body_hex"]!.GetValue<string>()),
                input["header_lines"]!.AsArray()
                    .Select(l => new KeyValuePair<string, string>(l![0]!.GetValue<string>(), l[1]!.GetValue<string>())).ToList());
            Dictionary<string, string?> outcome;
            try
            {
                var (hash, canonical) = X402Lnbtc.ComputeHttpRequestHash(request,
                    input["bound_headers"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
                outcome = new() { ["request_hash"] = hash, ["canonical_description"] = canonical };
            }
            catch (X402LnbtcException ex)
            {
                outcome = new() { ["error"] = ex.Reason };
            }
            AssertOutcome(testCase, outcome);
        }
    }

    [Fact]
    public void HttpBinding_PortZeroIsRefused()
    {
        Reason(() => X402Lnbtc.ComputeHttpRequestHash(new HttpRequestForBinding("GET", "https://api.example.com:0/a"), Array.Empty<string>()))
            .Should().Be("invalid_exact_lnbtc_request_binding");
    }

    // ----------------------------------------------------------------- BOLT11
    [Fact]
    public void TestSigner_ReproducesSpecInvoice()
    {
        var spec = LoadShared(VectorsFile)["client"]!["base"]!["payment_required"]!["accepts"]![0]!["extra"]!["invoice"]!.GetValue<string>();
        EncodeInvoice().Should().Be(spec);
    }

    [Fact]
    public void Bolt11_DecodesSpecInvoiceAndRecoversSigner()
    {
        var decoded = Bolt11Strict.Decode(EncodeInvoice());
        decoded.Currency.Should().Be("bc");
        decoded.AmountMsat.Should().Be(25000);
        decoded.Timestamp.Should().Be(Now);
        decoded.Expiry.Should().Be(300);
        Hex(decoded.PaymentHash).Should().Be(SpecPaymentHash);
        decoded.DescriptionHashes.Select(Hex).Should().Equal(ArticleAHash);
        Hex(decoded.Signer).Should().Be(PayTo1);
    }

    [Fact]
    public void Bolt11_PayeeFieldMustMatchSignature()
    {
        var forged = EncodeInvoice(new InvoiceSpec { Payee = Convert.FromHexString(PayTo1), Key = TestKey2 });
        Reason(() => Bolt11Strict.Decode(forged)).Should().Be("invalid_exact_lnbtc_invoice_decode_failed");
    }

    [Fact]
    public void Bolt11_AmountlessIsRefused_DefaultExpiryIs3600()
    {
        Reason(() => Bolt11Strict.Decode(EncodeInvoice(new InvoiceSpec { Hrp = "lnbc" }))).Should().Be("invalid_exact_lnbtc_invoice_decode_failed");
        Bolt11Strict.Decode(EncodeInvoice(new InvoiceSpec { Expiry = null })).Expiry.Should().Be(3600);
    }

    // ----------------------------------------------------------------- client
    [Fact]
    public void Client_SharedCases()
    {
        var client = LoadShared(VectorsFile)["client"]!;
        foreach (var testCase in client["cases"]!.AsArray())
        {
            var id = testCase!["id"]!.GetValue<string>();
            var doc = ApplyPatch(client["base"]!, testCase["patch"]);
            var intended = doc["intended_request"]!;
            if (intended["profile"]!.GetValue<string>() != "http:1") continue; // this client only makes HTTP requests
            var http = intended["http"]!;
            var request = new HttpRequestForBinding(http["method"]!.GetValue<string>(), http["url"]!.GetValue<string>(),
                Convert.FromHexString(http["body_hex"]!.GetValue<string>()),
                http["header_lines"]!.AsArray().Select(l => new KeyValuePair<string, string>(l![0]!.GetValue<string>(), l[1]!.GetValue<string>())).ToList());
            var expect = testCase["expect"]!.AsObject();
            string? error = null, preimage = null;
            bool payerCalled = false;
            try
            {
                var offer = X402Lnbtc.SelectOffer(B64Json(doc["payment_required"]!), request,
                    testCase["now"]!.GetValue<long>(), testCase["skew"]!.GetValue<long>());
                var payer = doc["payer_result"]!;
                if (payer["invoice"]!.GetValue<string>() != offer.Invoice ||
                    payer["payment_hash"]!.GetValue<string>() != offer.PaymentHash ||
                    payer["amount_msat"]!.GetValue<string>() != offer.AmountMsat.ToString())
                    continue; // adapter-echo checks: this client's wallet returns only a preimage
                if (payer["status"]!.GetValue<string>() != "paid")
                    continue; // pending / failed outcomes are covered by L402HttpClientX402Tests
                payerCalled = true;
                preimage = X402Lnbtc.VerifyPreimage(payer["preimage"]?.GetValue<string>(), offer.PaymentHash);
            }
            catch (X402LnbtcException ex)
            {
                error = ex.Reason;
            }

            if (expect.ContainsKey("open"))
            {
                // This client's choice for client-expiry-boundary is "reject".
                expect["open"]!.GetValue<string>().Should().Be("client-expiry-boundary", id);
                error.Should().Be("invalid_exact_lnbtc_invoice_expired", id);
                payerCalled.Should().BeFalse(id);
            }
            else if (id == "payer-preimage-uppercase")
            {
                // Deliberate deviation (same as Python): uppercase hex is normalized before the
                // hash check; this vector's value is also the wrong preimage, so it is still refused.
                error.Should().Be("invalid_exact_lnbtc_payer_preimage_hash_mismatch", id);
            }
            else if (expect.ContainsKey("error"))
            {
                error.Should().Be(expect["error"]!.GetValue<string>(), id);
                payerCalled.Should().Be(expect["payer_called"]!.GetValue<bool>(), id);
            }
            else
            {
                error.Should().BeNull(id);
                preimage.Should().Be(expect["preimage"]!.GetValue<string>(), id);
            }
        }
    }

    [Fact]
    public void Client_HostileSellerTable()
    {
        var vectors = LoadShared(VectorsFile)["facilitator_settle"]!;
        var table = LoadShared("x402-lnbtc-client-hostile-cases.json")["cases"]!.AsObject();
        var byId = vectors["cases"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<string>(), c => c!);
        table.Select(kv => kv.Key).Should().BeSubsetOf(byId.Keys);
        foreach (var (caseId, expectedNode) in table)
        {
            var step = byId[caseId]["steps"]![0]!;
            var doc = ApplyPatch(vectors["base"]!, step["patch"]);
            var offered = doc["requirements"]!.DeepClone().AsObject();
            if (step["patch"]!.AsArray().Any(p => p!["path"]!.GetValue<string>() == "/payload/accepted/extra/invoice"))
                offered["extra"]!["invoice"] = doc["payload"]!["accepted"]!["extra"]!["invoice"]!.DeepClone();
            string outcome;
            try
            {
                Select(Doc(offered), now: step["now"]!.GetValue<long>(), skew: step["skew"]!.GetValue<long>());
                outcome = "valid";
            }
            catch (X402LnbtcException ex)
            {
                outcome = ex.Reason;
            }
            outcome.Should().Be(expectedNode!.GetValue<string>(), caseId);
        }
    }

    [Fact]
    public void Hostile_SpecExampleIsAccepted()
    {
        var offer = Select(Doc(Requirement()));
        offer.AmountMsat.Should().Be(25000);
        offer.AmountSats.Should().Be(25);
        offer.Network.Should().Be(LnbtcMainnet);
        offer.Scheme.Should().Be("exact");
        offer.PaymentHash.Should().Be(SpecPaymentHash);
    }

    [Fact]
    public void Hostile_InvoiceForMoreThanQuoted() =>
        Reason(() => Select(WithInvoice(new InvoiceSpec { Hrp = "lnbc2500n" }))).Should().Be("invalid_exact_lnbtc_invoice_amount_mismatch");

    [Fact]
    public void Hostile_SignedBySomeoneElse() =>
        Reason(() => Select(WithInvoice(new InvoiceSpec { Key = TestKey2 }))).Should().Be("invalid_exact_lnbtc_invoice_payee_mismatch");

    [Fact]
    public void Hostile_DescriptionHashForAnotherRequest() =>
        Reason(() => Select(WithInvoice(new InvoiceSpec { DescriptionHash = SHA256.HashData("other"u8.ToArray()) })))
            .Should().Be("invalid_exact_lnbtc_invoice_request_mismatch");

    [Fact]
    public void Hostile_ReplayedInvoiceWithEchoedHashIsCaughtByOwnHash()
    {
        var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(ArticleBHash) }));
        req["extra"]!["requestHash"] = ArticleBHash;
        Reason(() => Select(Doc(req))).Should().Be("invalid_exact_lnbtc_request_mismatch");
    }

    [Fact]
    public void Hostile_ExpiryAndClock()
    {
        Reason(() => Select(WithInvoice(new InvoiceSpec { Expiry = 600 }))).Should().Be("invalid_exact_lnbtc_invoice_expiry_mismatch");
        Reason(() => Select(Doc(Requirement()), now: Now + 300)).Should().Be("invalid_exact_lnbtc_invoice_expired");
        Reason(() => Select(Doc(Requirement()), now: Now - 61)).Should().Be("invalid_exact_lnbtc_invoice_created_in_future");
        Select(Doc(Requirement()), now: Now - 60);
    }

    [Fact]
    public void Hostile_InlineDescription() =>
        Reason(() => Select(WithInvoice(new InvoiceSpec { OmitDescriptionHash = true, Description = "article A" })))
            .Should().Be("invalid_exact_lnbtc_invoice_description");

    [Fact]
    public void Hostile_CoreFieldRules()
    {
        JsonObject With(Action<JsonObject> mutate) { var r = Requirement(); mutate(r); return Doc(r); }
        Reason(() => Select(With(r => r["network"] = "lnbtc:000000000933ea01ad0ee984209779ba"))).Should().Be("unsupported_network");
        Reason(() => Select(With(r => r["scheme"] = "upto"))).Should().Be("unsupported_scheme");
        Reason(() => Select(With(r => r["asset"] = "SAT"))).Should().Be("invalid_exact_lnbtc_asset");
        Reason(() => Select(With(r => r["extra"]!.AsObject().Remove("paymentFlow")))).Should().Be("invalid_exact_lnbtc_payment_flow");
        Reason(() => Select(With(r => r["extra"]!["paymentFlow"] = "authorization"))).Should().Be("invalid_exact_lnbtc_payment_flow");
        Reason(() => Select(With(r => r["extra"]!["assetTransferMethod"] = "keysend"))).Should().Be("invalid_exact_lnbtc_asset_transfer_method");
        Select(With(r => r["extra"]!.AsObject().Remove("assetTransferMethod"))); // omitted = bolt11
        Reason(() => Select(With(r => r["maxTimeoutSeconds"] = 300.5))).Should().Be("invalid_exact_lnbtc_max_timeout");
        Reason(() => Select(With(r => r["amount"] = 25000))).Should().Be("invalid_exact_lnbtc_amount");
    }

    [Fact]
    public void Hostile_BindingProfilesNeverFallBack()
    {
        JsonObject With(Action<JsonObject> mutate) { var r = Requirement(); mutate(r); return Doc(r); }
        Reason(() => Select(With(r => r["extra"]!.AsObject().Remove("requestBindingProfile")))).Should().Be("invalid_exact_lnbtc_request_binding");
        Reason(() => Select(With(r => r["extra"]!["requestBindingProfile"] = "http:2"))).Should().Be("invalid_exact_lnbtc_request_binding");
        Reason(() => Select(With(r => r["extra"]!["requestBindingProfile"] = "HTTP:1"))).Should().Be("invalid_exact_lnbtc_request_binding");
        Reason(() => Select(With(r =>
        {
            r["extra"]!["requestBindingProfile"] = "mcp:1";
            r["extra"]!["requestBindingParams"] = new JsonObject { ["server"] = "https://api.example.com/mcp", ["metadata"] = new JsonArray() };
        }))).Should().Be("invalid_exact_lnbtc_request_mismatch");
        Reason(() => Select(With(r => r["extra"]!["requestBindingParams"]!["extra"] = 1))).Should().Be("invalid_exact_lnbtc_request_binding");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("3")]
    [InlineData("\"2\"")]
    [InlineData("2.0")]
    public void Hostile_UnknownX402Version(string version)
    {
        var doc = PaymentRequired(new[] { Requirement() }, version: JsonNode.Parse(version));
        Reason(() => Select(doc)).Should().Be("unsupported_x402_version");
    }

    [Fact]
    public void Hostile_NonLightningOnly_AndNonLightningIgnored()
    {
        var evm = new JsonObject { ["scheme"] = "exact", ["network"] = "eip155:8453", ["amount"] = "1000", ["asset"] = "0xabc", ["payTo"] = "0xdef", ["maxTimeoutSeconds"] = 60 };
        Assert.Throws<X402NoLightningOptionException>(() => Select(PaymentRequired(new JsonNode[] { evm })));
        Select(PaymentRequired(new JsonNode[] { evm, Requirement() })).AmountMsat.Should().Be(25000);
    }

    [Fact]
    public void Hostile_BoundHeaderValueMustMatchWhatIsSent()
    {
        var sent = new HttpRequestForBinding("GET", ArticleAUrl, Array.Empty<byte>(),
            new[] { new KeyValuePair<string, string>("Accept", "application/json") });
        var (digest, _) = X402Lnbtc.ComputeHttpRequestHash(sent, new[] { "accept" });
        var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(digest) }));
        req["extra"]!["requestBindingParams"] = new JsonObject { ["headers"] = new JsonArray("accept") };
        req["extra"]!["requestHash"] = digest;
        Select(Doc(req), sent).RequestHash.Should().Be(digest);
        var other = sent with { HeaderLines = new[] { new KeyValuePair<string, string>("Accept", "text/html") } };
        Reason(() => Select(Doc(req), other)).Should().Be("invalid_exact_lnbtc_request_mismatch");
    }

    [Fact]
    public void Hostile_GarbageHeader()
    {
        Reason(() => X402Lnbtc.SelectOffer("not base64!!", ArticleA, Now)).Should().Be("invalid_payment_required");
        Reason(() => X402Lnbtc.SelectOffer(B64Json(new JsonArray(1)), ArticleA, Now)).Should().Be("invalid_payment_required");
    }

    // ----------------------------------------------------------------- after payment
    [Fact]
    public void AfterPayment_PreimageChecks()
    {
        var offer = Select(Doc(Requirement()));
        X402Lnbtc.VerifyPreimage(SpecPreimage.ToUpperInvariant(), offer.PaymentHash).Should().Be(SpecPreimage);
        Reason(() => X402Lnbtc.VerifyPreimage(null, offer.PaymentHash)).Should().Be("invalid_exact_lnbtc_payer_preimage_required");
        Reason(() => X402Lnbtc.VerifyPreimage(new string('z', 64), offer.PaymentHash)).Should().Be("invalid_exact_lnbtc_payer_preimage_malformed");
        Reason(() => X402Lnbtc.VerifyPreimage(string.Concat(Enumerable.Repeat("42", 32)), offer.PaymentHash)).Should().Be("invalid_exact_lnbtc_payer_preimage_hash_mismatch");
    }

    [Fact]
    public void AfterPayment_PaymentSignatureEchoesRequirementUnmodified()
    {
        var req = Requirement();
        req["extra"]!["merchantNote"] = new JsonObject { ["z"] = 1, ["a"] = new JsonArray(true, null) };
        var offer = Select(Doc(req));
        var header = X402Lnbtc.BuildPaymentSignature(offer, SpecPreimage);
        var decoded = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(header)))!;
        decoded["x402Version"]!.GetValue<int>().Should().Be(2);
        JsonNode.DeepEquals(decoded["accepted"], req).Should().BeTrue();
        decoded["payload"]!.ToJsonString().Should().Be($"{{\"preimage\":\"{SpecPreimage}\"}}");
        decoded.AsObject().Select(kv => kv.Key).Should().Equal("x402Version", "accepted", "payload");
    }

    [Fact]
    public void AfterPayment_PaymentResponseParsingIsTolerant()
    {
        var ok = B64Json(new JsonObject { ["success"] = true, ["transaction"] = new string('a', 64), ["network"] = LnbtcMainnet });
        var parsed = X402Lnbtc.ParsePaymentResponse(ok)!;
        parsed.Success.Should().BeTrue();
        parsed.Transaction.Should().Be(new string('a', 64));
        parsed.Network.Should().Be(LnbtcMainnet);
        X402Lnbtc.ParsePaymentResponse("%%%").Should().BeNull();
        X402Lnbtc.ParsePaymentResponse(null).Should().BeNull();
        X402Lnbtc.ParsePaymentResponse(B64Json(new JsonArray(1))).Should().BeNull();
    }

    // ----------------------------------------------------------------- live fixture
    [Fact]
    public void LiveFixture_BitrefillChallengeValidatesAtCaptureTime()
    {
        var fixture = LoadShared("x402-bitrefill-challenge.json");
        var request = new HttpRequestForBinding(fixture["method"]!.GetValue<string>(), fixture["url"]!.GetValue<string>());
        var header = fixture["payment_required"]!.GetValue<string>();
        var at = fixture["captured_at_unix"]!.GetValue<long>();
        var offer = X402Lnbtc.SelectOffer(header, request, at);
        offer.Network.Should().Be(fixture["expect"]!["network"]!.GetValue<string>());
        offer.AmountMsat.Should().Be(fixture["expect"]!["amount_msat"]!.GetValue<long>());
        offer.AmountSats.Should().Be(fixture["expect"]!["amount_sats"]!.GetValue<long>());
        Reason(() => X402Lnbtc.SelectOffer(header, request, at + 3600)).Should().Be("invalid_exact_lnbtc_invoice_expired");
    }

    // ----------------------------------------------------------------- strictness / parity
    // Shared with the Python port (shared/x402-lnbtc-strictness-cases.json) plus generated
    // cases. Nothing is paid in any of them; the ports must agree on every refusal.

    [Fact]
    public void Strictness_SharedCases()
    {
        // System.Text.Json cannot hold a lone surrogate in a JsonNode string, so the file's
        // \ud800 escape travels through the patch as a placeholder and is restored as the same
        // JSON escape in the header text the seller would send.
        const string Placeholder = "__LONE_SURROGATE_D800__";
        const string Escape = "\\ud800";
        var raw = File.ReadAllText(FindShared("x402-lnbtc-strictness-cases.json")!).Replace(Escape, Placeholder);
        foreach (var testCase in JsonNode.Parse(raw)!["cases"]!.AsArray())
        {
            var id = testCase!["id"]!.GetValue<string>();
            var req = ApplyPatch(Requirement(), testCase["patch"]);
            var headerJson = PaymentRequired(new[] { req }).ToJsonString().Replace(Placeholder, Escape);
            var header = Convert.ToBase64String(Encoding.UTF8.GetBytes(headerJson));
            string outcome;
            try
            {
                X402Lnbtc.SelectOffer(header, ArticleA, Now);
                outcome = "valid";
            }
            catch (X402LnbtcException ex)
            {
                outcome = ex.Reason;
            }
            outcome.Should().Be(testCase["expect"]!.GetValue<string>(), id);
        }
    }

    [Fact]
    public void Strictness_DeeplyNestedPaymentRequiredIsANormalRefusal()
    {
        var header = Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('[', 5000) + new string(']', 5000)));
        Reason(() => X402Lnbtc.SelectOffer(header, ArticleA, Now)).Should().Be("invalid_payment_required");
    }

    [Fact]
    public void Strictness_NestingJustInsideTheCapIsParsed()
    {
        var doc = PaymentRequired(new[] { Requirement() });
        doc["deep"] = JsonNode.Parse(new string('[', 60) + new string(']', 60));
        Select(doc);
    }

    [Fact]
    public void Strictness_OversizedPaymentRequiredIsRefused()
    {
        var doc = PaymentRequired(new[] { Requirement() });
        doc["padding"] = new string('a', 70_000);
        Reason(() => Select(doc)).Should().Be("invalid_payment_required");
    }

    [Fact]
    public void Strictness_InvalidUtf8PaymentRequiredIsRefused()
    {
        var bytes = Encoding.ASCII.GetBytes("{\"x402Version\":2,\"accepts\":[1],\"r\":\"X\"}");
        bytes[^3] = 0xff;
        Reason(() => X402Lnbtc.SelectOffer(Convert.ToBase64String(bytes), ArticleA, Now)).Should().Be("invalid_payment_required");
    }

    [Fact]
    public void Strictness_Base64WithEmbeddedWhitespaceIsRefused()
    {
        var header = B64Json(PaymentRequired(new[] { Requirement() }));
        // Insert whitespace in multiples of 4 data chars so a whitespace-skipping decoder would
        // otherwise accept it.
        var spaced = header[..40] + " " + header[40..80] + "\n" + header[80..];
        Reason(() => X402Lnbtc.SelectOffer(spaced, ArticleA, Now)).Should().Be("invalid_payment_required");
        var tabbed = header[..40] + "\t" + header[40..];
        Reason(() => X402Lnbtc.SelectOffer(tabbed, ArticleA, Now)).Should().Be("invalid_payment_required");
        // Four spaces keep the length a multiple of 4: Convert.FromBase64String alone accepts this.
        var aligned = header[..40] + "    " + header[40..];
        Reason(() => X402Lnbtc.SelectOffer(aligned, ArticleA, Now)).Should().Be("invalid_payment_required");
    }

    /// <summary>
    /// shared/x402-lnbtc-echo-cases.json: PaymentPayload.accepted is the chosen element's ORIGINAL
    /// text, byte for byte, in both ports; a number that overflows a double is refused before paying.
    /// </summary>
    [Fact]
    public void Echo_SharedCases()
    {
        foreach (var testCase in LoadShared("x402-lnbtc-echo-cases.json")["cases"]!.AsArray())
        {
            var id = testCase!["id"]!.GetValue<string>();
            var header = Convert.ToBase64String(Encoding.UTF8.GetBytes(testCase["payment_required_text"]!.GetValue<string>()));
            var expect = testCase["expect"]!.GetValue<string>();
            if (expect != "echo")
            {
                Reason(() => X402Lnbtc.SelectOffer(header, ArticleA, Now)).Should().Be(expect, id);
                continue;
            }
            var offer = X402Lnbtc.SelectOffer(header, ArticleA, Now);
            var sent = Encoding.UTF8.GetString(Convert.FromBase64String(X402Lnbtc.BuildPaymentSignature(offer, SpecPreimage)));
            sent.Should().Be("{\"x402Version\":2,\"accepted\":" + testCase["expect_accepted_text"]!.GetValue<string>() +
                             ",\"payload\":{\"preimage\":\"" + SpecPreimage + "\"}}", id);
        }
    }

    [Fact]
    public void Strictness_PaymentResponseNeverThrows()
    {
        var hostile = new[]
        {
            Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('[', 5000))),
            Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('[', 5000) + new string(']', 5000))),
            Convert.ToBase64String(Encoding.ASCII.GetBytes("{\"transaction\":\"" + new string('a', 1_000_000) + "\"}")),
            Convert.ToBase64String(new byte[] { 0x7b, 0x22, 0x74, 0x22, 0x3a, 0x22, 0xff, 0xfe, 0x22, 0x7d }),
            Convert.ToBase64String(Encoding.ASCII.GetBytes("{\"transaction\":\"\\ud800\"}")),
            "!!!not base64!!!",
        };
        foreach (var value in hostile)
            X402Lnbtc.ParsePaymentResponse(value); // must not throw
    }
}
