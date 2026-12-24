using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Services.X402;
using LightningEnable.Mcp.Tools;
using static LightningEnable.Mcp.Tests.Services.X402.X402TestSupport;

namespace LightningEnable.Mcp.Tests.Services.X402;

/// <summary>
/// x402 <c>exact</c>/<c>lnbtc</c> through the REAL <see cref="L402HttpClient"/> against a mock
/// seller (an <see cref="HttpMessageHandler"/>): 402 with <c>PAYMENT-REQUIRED</c>, then a check
/// of the <c>PAYMENT-SIGNATURE</c> it receives on the retry. Mirror of the Python
/// <c>tests/test_x402_client.py</c>. No network, no real wallet, no real payment.
/// </summary>
public class L402HttpClientX402Tests
{
    private sealed class FixedTime : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public FixedTime(long unix) => _now = DateTimeOffset.FromUnixTimeSeconds(unix);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed record Received(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, byte[] Body);

    private sealed class MockSeller : HttpMessageHandler
    {
        public JsonNode Document { get; set; } = PaymentRequired(new[] { Requirement() });
        public string? WwwAuthenticate { get; set; }
        public Func<HttpResponseMessage>? Paid { get; set; }
        public Exception? ThrowOnRetry { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
        public List<Received> Requests { get; } = new();
        public JsonNode? DecodedSignature { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Requests.Add(new Received(request.Method, request.RequestUri!, headers, body));

            var overridden = Override?.Invoke(request);
            if (overridden != null) return overridden;

            if (!headers.TryGetValue("PAYMENT-SIGNATURE", out var signature))
            {
                var challenge = new HttpResponseMessage(HttpStatusCode.PaymentRequired) { Content = new StringContent("{}") };
                challenge.Headers.TryAddWithoutValidation("PAYMENT-REQUIRED", B64Json(Document));
                if (WwwAuthenticate != null) challenge.Headers.TryAddWithoutValidation("WWW-Authenticate", WwwAuthenticate);
                return challenge;
            }
            if (ThrowOnRetry != null) throw ThrowOnRetry;
            DecodedSignature = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(signature)));
            if (Paid != null) return Paid();
            var ok = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"article\":\"A\"}") };
            ok.Headers.TryAddWithoutValidation("PAYMENT-RESPONSE", B64Json(new JsonObject
            {
                ["success"] = true, ["transaction"] = SpecPaymentHash, ["network"] = LnbtcMainnet,
            }));
            return ok;
        }
    }

    private sealed record Harness(L402HttpClient Client, MockSeller Seller, Mock<IWalletService> Wallet,
        Mock<IBudgetService> Budget, Mock<IPaymentHistoryService> History);

    private static Harness Build(MockSeller? seller = null, NwcPaymentResult? payResult = null, string provider = "NWC",
        Mock<IBudgetService>? budget = null, IReceiptService? receipts = null, Mock<IPaymentHistoryService>? history = null)
    {
        seller ??= new MockSeller();
        var wallet = new Mock<IWalletService>();
        wallet.SetupGet(w => w.IsConfigured).Returns(true);
        wallet.SetupGet(w => w.ProviderName).Returns(provider);
        wallet.Setup(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(payResult ?? NwcPaymentResult.Succeeded(SpecPreimage));
        if (budget == null)
        {
            budget = new Mock<IBudgetService>();
            budget.Setup(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long amt, CancellationToken _) => SpendReservationResult.Reserved("res", amt));
        }
        history ??= new Mock<IPaymentHistoryService>();
        var client = new L402HttpClient(new HttpClient(seller), wallet.Object, budget.Object, history.Object,
            receiptService: receipts, timeProvider: new FixedTime(Now));
        return new Harness(client, seller, wallet, budget, history);
    }

    [Fact]
    public async Task PaysAndRetriesWithSpecPaymentSignature()
    {
        var h = Build();
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Content.Should().Be("{\"article\":\"A\"}");
        result.PaidAmountSats.Should().Be(25);
        result.Protocol.Should().Be("x402");
        result.X402!.Scheme.Should().Be("exact");
        result.X402.Network.Should().Be(LnbtcMainnet);
        result.X402.PaymentHeader.Should().Be("PAYMENT-SIGNATURE");
        result.X402.PaymentResponse!.Transaction.Should().Be(SpecPaymentHash);
        result.X402.PaymentResponse.Success.Should().BeTrue();

        h.Wallet.Verify(w => w.PayInvoiceAsync(Requirement()["extra"]!["invoice"]!.GetValue<string>(), It.IsAny<CancellationToken>()), Times.Once);
        h.Budget.Verify(b => b.TryReserveAsync(25, It.IsAny<CancellationToken>()), Times.Once);
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.Budget.Verify(b => b.RecordPaymentTime(), Times.Once);
        h.History.Verify(x => x.RecordPayment(It.IsAny<string>(), It.IsAny<string>(), 25, It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<PaymentStatus>(), It.IsAny<string?>()), Times.Once);

        h.Seller.Requests.Should().HaveCount(2);
        h.Seller.Requests[1].Method.Should().Be(HttpMethod.Get);
        h.Seller.Requests[1].Uri.ToString().Should().Be(ArticleAUrl);
        h.Seller.Requests[1].Headers.Should().NotContainKey("Authorization");
        var decoded = h.Seller.DecodedSignature!;
        decoded.AsObject().Select(kv => kv.Key).Should().Equal("x402Version", "accepted", "payload");
        decoded["x402Version"]!.GetValue<int>().Should().Be(2);
        JsonNode.DeepEquals(decoded["accepted"], Requirement()).Should().BeTrue();
        decoded["payload"]!["preimage"]!.GetValue<string>().Should().Be(SpecPreimage);
        result.L402Token.Should().Be(Convert.ToBase64String(Encoding.UTF8.GetBytes(decoded.ToJsonString())));
    }

    [Fact]
    public async Task UppercaseWalletPreimageIsSentLowercase()
    {
        var h = Build(payResult: NwcPaymentResult.Succeeded(SpecPreimage.ToUpperInvariant()));
        (await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100)).Success.Should().BeTrue();
        h.Seller.DecodedSignature!["payload"]!["preimage"]!.GetValue<string>().Should().Be(SpecPreimage);
    }

    [Fact]
    public async Task L402StillChosenWhenBothAreOffered()
    {
        var seller = new MockSeller { WwwAuthenticate = $"L402 macaroon=\"YWJj\", invoice=\"{EncodeInvoice()}\"" };
        seller.Override = req => req.Headers.Authorization?.Scheme == "L402"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("l402 ok") }
            : null;
        var h = Build(seller);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeTrue();
        result.Content.Should().Be("l402 ok");
        result.Protocol.Should().Be("L402");
        result.X402.Should().BeNull();
        seller.Requests[1].Headers["Authorization"].Should().Be($"L402 YWJj:{SpecPreimage}");
        seller.Requests[1].Headers.Should().NotContainKey("PAYMENT-SIGNATURE");
    }

    [Fact]
    public async Task UnparseableWwwAuthenticateFallsThroughToX402()
    {
        var h = Build(new MockSeller { WwwAuthenticate = "Bearer realm=\"api\"" });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Protocol.Should().Be("x402");
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task NoChallengeAtAll_KeepsTheExistingError()
    {
        var seller = new MockSeller
        {
            Override = _ => new HttpResponseMessage(HttpStatusCode.PaymentRequired) { Content = new StringContent("pay") }
        };
        var h = Build(seller);
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.ErrorMessage.Should().Be("Invalid payment challenge: Could not parse WWW-Authenticate header (expected L402 or Payment scheme)");
    }

    public static IEnumerable<object[]> HostileCases()
    {
        yield return new object[] { "amount", "invalid_exact_lnbtc_invoice_amount_mismatch" };
        yield return new object[] { "signer", "invalid_exact_lnbtc_invoice_payee_mismatch" };
        yield return new object[] { "description", "invalid_exact_lnbtc_invoice_request_mismatch" };
        yield return new object[] { "expiry", "invalid_exact_lnbtc_invoice_expiry_mismatch" };
        yield return new object[] { "requestHash", "invalid_exact_lnbtc_request_mismatch" };
        yield return new object[] { "testnet", "unsupported_network" };
    }

    [Theory]
    [MemberData(nameof(HostileCases))]
    public async Task HostileSellerIsRefusedBeforeAnyPayment(string fault, string reason)
    {
        var req = fault switch
        {
            "amount" => Requirement(EncodeInvoice(new InvoiceSpec { Hrp = "lnbc2500n" })),
            "signer" => Requirement(EncodeInvoice(new InvoiceSpec { Key = TestKey2 })),
            "description" => Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Enumerable.Repeat((byte)1, 32).ToArray() })),
            "expiry" => Requirement(EncodeInvoice(new InvoiceSpec { Expiry = 3600 })),
            _ => Requirement(),
        };
        if (fault == "requestHash") req["extra"]!["requestHash"] = ArticleBHash;
        if (fault == "testnet") req["network"] = "lnbtc:000000000933ea01ad0ee984209779ba";
        var h = Build(new MockSeller { Document = PaymentRequired(new[] { req }) });

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100_000);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain(reason).And.Contain("Nothing was paid");
        result.PaidAmountSats.Should().Be(0);
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Budget.Verify(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Seller.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task InvoiceReplayedFromAnotherRequestIsRefused()
    {
        var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(ArticleBHash) }));
        req["extra"]!["requestHash"] = ArticleBHash;
        var h = Build(new MockSeller { Document = PaymentRequired(new[] { req }, url: "https://api.example.com/article/B") });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NonLightningOnlyChallengeIsRefused()
    {
        var evm = new JsonObject { ["scheme"] = "exact", ["network"] = "eip155:8453", ["amount"] = "1000", ["asset"] = "0xabc", ["payTo"] = "0xdef", ["maxTimeoutSeconds"] = 60 };
        var h = Build(new MockSeller { Document = PaymentRequired(new JsonNode[] { evm }) });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.ErrorMessage.Should().Contain("no Lightning");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MaxSatsAppliesWithMsatRoundedUp()
    {
        var req = Requirement(EncodeInvoice(new InvoiceSpec { Hrp = "lnbc250010p" })); // 25.001 sats
        req["amount"] = "25001";

        var refused = Build(new MockSeller { Document = PaymentRequired(new[] { req }) });
        var r1 = await refused.Client.FetchWithL402Async(ArticleAUrl, maxSats: 25);
        r1.ErrorMessage.Should().Contain("exceeds maximum 25 sats");
        refused.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        var paid = Build(new MockSeller { Document = PaymentRequired(new[] { req }) });
        var r2 = await paid.Client.FetchWithL402Async(ArticleAUrl, maxSats: 26);
        r2.PaidAmountSats.Should().Be(26);
        paid.Budget.Verify(b => b.TryReserveAsync(26, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task BudgetDenialRefusesBeforePaying()
    {
        var budget = new Mock<IBudgetService>();
        budget.Setup(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpendReservationResult.Denied("session cap reached"));
        var h = Build(budget: budget);
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.ErrorMessage.Should().Contain("Budget check failed");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WalletWithoutPreimageIsRefusedBeforePaying()
    {
        var h = Build(provider: "OpenNode");
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("preimage").And.Contain("Nothing was paid");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Budget.Verify(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SettledWithoutPreimage_RecordsSpendAndDoesNotRetry()
    {
        var h = Build(payResult: NwcPaymentResult.SucceededWithoutPreimage("t-1", "no proof"));
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.Seller.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task PendingPayment_RecordsSpendAndDoesNotRetry()
    {
        var h = Build(payResult: NwcPaymentResult.Pending("t-1", "in flight"));
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.ErrorMessage.Should().Contain("not settled");
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.Seller.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task FailedPayment_ReleasesReservation()
    {
        var h = Build(payResult: NwcPaymentResult.Failed("NO_ROUTE", "no route"));
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(0);
        h.Budget.Verify(b => b.ReleaseReservation("res"), Times.Once);
        h.Budget.Verify(b => b.CommitReservation(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    [Fact]
    public async Task WrongPreimageAfterPaymentIsNotSent()
    {
        var h = Build(payResult: NwcPaymentResult.Succeeded(string.Concat(Enumerable.Repeat("42", 32))));
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("invalid_exact_lnbtc_payer_preimage_hash_mismatch");
        result.PaidAmountSats.Should().Be(25);
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.Seller.Requests.Should().HaveCount(1, "no payment payload may be built from a bad proof");
    }

    [Fact]
    public async Task PaidRetryErrorKeepsCredentialAndNeverPaysTwice()
    {
        var seller = new MockSeller
        {
            Paid = () =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.PaymentRequired) { Content = new StringContent("{}") };
                r.Headers.TryAddWithoutValidation("PAYMENT-RESPONSE", B64Json(new JsonObject
                {
                    ["success"] = false, ["errorReason"] = "duplicate_settlement", ["transaction"] = "", ["network"] = LnbtcMainnet,
                }));
                return r;
            }
        };
        var h = Build(seller);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.Protocol.Should().Be("x402");
        result.X402!.PaymentResponse!.ErrorReason.Should().Be("duplicate_settlement");
        JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(result.L402Token!)))!["payload"]!["preimage"]!
            .GetValue<string>().Should().Be(SpecPreimage);
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        seller.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task PaidRetryNetworkErrorReportsSettledPayment()
    {
        var h = Build(new MockSeller { ThrowOnRetry = new HttpRequestException("reset") });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.L402Token.Should().NotBeNullOrEmpty();
        result.Protocol.Should().Be("x402");
        result.ErrorMessage.Should().Contain("Do NOT pay again");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PaidRetryRedirectKeepsCredential()
    {
        var h = Build(new MockSeller
        {
            Paid = () =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://api.example.com/elsewhere");
                return r;
            }
        });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.RedirectLocation.Should().Be("https://api.example.com/elsewhere");
        result.PaidAmountSats.Should().Be(25);
        result.L402Token.Should().NotBeNullOrEmpty();
        result.Protocol.Should().Be("x402");
    }

    [Fact]
    public async Task BoundHeadersAreHashedAsSentAndReplayed()
    {
        // The seller binds accept + user-agent: the client must hash the caller's Accept and its
        // own default User-Agent exactly as they go on the wire, and replay them unchanged.
        var sent = new HttpRequestForBinding("GET", ArticleAUrl, Array.Empty<byte>(), new[]
        {
            new KeyValuePair<string, string>("Accept", "application/json"),
            new KeyValuePair<string, string>("User-Agent", UserAgent.Value),
        });
        var (digest, _) = X402Lnbtc.ComputeHttpRequestHash(sent, new[] { "accept", "user-agent" });
        var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(digest) }));
        req["extra"]!["requestBindingParams"] = new JsonObject { ["headers"] = new JsonArray("accept", "user-agent") };
        req["extra"]!["requestHash"] = digest;
        var h = Build(new MockSeller { Document = PaymentRequired(new[] { req }) });

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, headers: "{\"Accept\":\"application/json\"}", maxSats: 100);

        result.Success.Should().BeTrue(result.ErrorMessage);
        h.Seller.Requests[1].Headers["Accept"].Should().Be("application/json");
        h.Seller.Requests[1].Headers["User-Agent"].Should().Be(UserAgent.Value);
    }

    [Fact]
    public async Task AccessTool_ReportsX402Protocol()
    {
        var h = Build();
        var json = await AccessL402ResourceTool.AccessL402Resource(ArticleAUrl, maxSats: 100, l402Client: h.Client);
        var output = JsonNode.Parse(json)!;
        output["success"]!.GetValue<bool>().Should().BeTrue();
        output["payment"]!["amountSats"]!.GetValue<long>().Should().Be(25);
        output["payment"]!["protocol"]!.GetValue<string>().Should().Be("x402");
        output["payment"]!["scheme"]!.GetValue<string>().Should().Be("exact");
        output["payment"]!["network"]!.GetValue<string>().Should().Be(LnbtcMainnet);
        output["payment"]!["paymentHeader"]!.GetValue<string>().Should().Be("PAYMENT-SIGNATURE");
        output["paymentResponse"]!["transaction"]!.GetValue<string>().Should().Be(SpecPaymentHash);
    }

    [Fact]
    public async Task AccessTool_PaidRetryFailureSaysAlreadyPaid()
    {
        var h = Build(new MockSeller { Paid = () => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") } });
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource(ArticleAUrl, maxSats: 100, l402Client: h.Client))!;
        output["success"]!.GetValue<bool>().Should().BeFalse();
        output["alreadyPaid"]!.GetValue<bool>().Should().BeTrue();
        output["payment"]!["amountSats"]!.GetValue<long>().Should().Be(25);
        output["payment"]!["protocol"]!.GetValue<string>().Should().Be("x402");
        output["payment"]!["paymentHeader"]!.GetValue<string>().Should().Be("PAYMENT-SIGNATURE");
        output["payment"]!["l402Token"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        output["payment"]!["note"]!.GetValue<string>().Should().Contain("PAYMENT-SIGNATURE");
    }

    [Fact]
    public async Task PaidRetryFailure_KeepsTheRawBodyForRedaction_LikeTheL402Path()
    {
        const string body = "{\"error\":\"boom\",\"detail\":\"fixture-string-server-detail\"}";
        var h = Build(new MockSeller { Paid = () => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(body) } });

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.FailureBody.Should().Be(body);
        result.Content.Should().BeNull("the raw body is never returned as content");
    }

    [Fact]
    public async Task AccessTool_L402OutputHasNoX402Fields()
    {
        var seller = new MockSeller { WwwAuthenticate = $"L402 macaroon=\"YWJj\", invoice=\"{EncodeInvoice()}\"" };
        seller.Override = req => req.Headers.Authorization?.Scheme == "L402"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("l402 ok") }
            : null;
        var h = Build(seller);
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource(ArticleAUrl, maxSats: 100, l402Client: h.Client))!.AsObject();
        output.Select(kv => kv.Key).Should().Equal("success", "url", "statusCode", "contentType", "content", "receipt_written", "payment", "paymentReceipt");
        output["payment"]!.AsObject().Select(kv => kv.Key).Should().Equal("paid", "amountSats", "amountUsd", "l402Token", "protocol");
    }

    // ---------------------------------------------------- once paid, never reads as unpaid
    public static IEnumerable<object[]> HostilePaymentResponses()
    {
        var values = new Dictionary<string, string>
        {
            ["deeply-nested"] = Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('[', 5000))),
            ["huge"] = Convert.ToBase64String(Encoding.ASCII.GetBytes("{\"transaction\":\"" + new string('a', 1_000_000) + "\"}")),
            ["non-utf8"] = Convert.ToBase64String(new byte[] { 0x7b, 0x22, 0x74, 0x22, 0x3a, 0x22, 0xff, 0xfe, 0x22, 0x7d }),
            ["lone-surrogate"] = Convert.ToBase64String(Encoding.ASCII.GetBytes("{\"transaction\":\"\\ud800\"}")),
            ["malformed"] = "!!!not base64!!!",
        };
        foreach (var status in new[] { 200, 500 })
            foreach (var (name, value) in values)
                yield return new object[] { name, value, status };
    }

    [Theory]
    [MemberData(nameof(HostilePaymentResponses))]
    public async Task HostilePaymentResponseNeverReadsAsUnpaid(string name, string headerValue, int status)
    {
        var h = Build(new MockSeller
        {
            Paid = () =>
            {
                var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("{}") };
                r.Headers.TryAddWithoutValidation("PAYMENT-RESPONSE", headerValue);
                return r;
            }
        });

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().Be(status == 200, name);
        result.PaidAmountSats.Should().Be(25, name);
        result.L402Token.Should().NotBeNullOrEmpty(name);
        result.Protocol.Should().Be("x402", name);
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.History.Verify(x => x.RecordPayment(It.IsAny<string>(), It.IsAny<string>(), 25, It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<PaymentStatus>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task LoneSurrogateInRequirementIsPaidAndEchoed()
    {
        var header = B64Json(PaymentRequired(new[] { Requirement() }));
        var text = Encoding.UTF8.GetString(Convert.FromBase64String(header))
            .Replace("\"paymentFlow\":\"upfront\"", "\"paymentFlow\":\"upfront\",\"note\":\"\\ud800\"");
        var seller = new MockSeller();
        seller.Override = req => req.Headers.Contains("PAYMENT-SIGNATURE") ? null : Challenge(text);
        var h = Build(seller);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeTrue(result.ErrorMessage);
        Encoding.UTF8.GetString(Convert.FromBase64String(result.L402Token!)).Should().Contain("\"note\":\"\\ud800\"");
    }

    private static HttpResponseMessage Challenge(string paymentRequiredJson)
    {
        var r = new HttpResponseMessage(HttpStatusCode.PaymentRequired) { Content = new StringContent("{}") };
        r.Headers.TryAddWithoutValidation("PAYMENT-REQUIRED", Convert.ToBase64String(Encoding.UTF8.GetBytes(paymentRequiredJson)));
        return r;
    }

    [Fact]
    public async Task HistoryRecorderFailureDoesNotStopDelivery()
    {
        var history = new Mock<IPaymentHistoryService>();
        history.Setup(x => x.RecordPayment(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<PaymentStatus>(), It.IsAny<string?>()))
            .Throws(new IOException("disk full"));
        var h = Build(history: history);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.PaidAmountSats.Should().Be(25);
        h.Seller.Requests.Should().HaveCount(2);
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReceiptRecorderFailureDoesNotStopDelivery()
    {
        var receipts = new Mock<IReceiptService>();
        receipts.Setup(r => r.LogExchangeDigest(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<byte[]?>(), It.IsAny<byte[]?>(), It.IsAny<byte[]?>())).Throws(new IOException("locked"));
        var h = Build(receipts: receipts.Object);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.PaidAmountSats.Should().Be(25);
    }

    [Fact]
    public async Task UnexpectedExceptionAfterPaymentReadsAsPaid()
    {
        var budget = new Mock<IBudgetService>();
        budget.Setup(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long amt, CancellationToken _) => SpendReservationResult.Reserved("res", amt));
        budget.Setup(b => b.RecordPaymentTime()).Throws(new InvalidOperationException("unexpected bug"));
        var h = Build(budget: budget);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.Protocol.Should().Be("x402");
        result.ErrorMessage.Should().Contain("Do NOT pay again");
        h.Budget.Verify(b => b.CommitReservation("res", 25), Times.Once);
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class ThrowingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            throw new IOException("connection reset mid-body");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    [Fact]
    public async Task BodyReadFailureAfterPaymentReadsAsPaid()
    {
        var h = Build(new MockSeller { Paid = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ThrowingContent() } });
        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);
        result.Success.Should().BeFalse();
        result.PaidAmountSats.Should().Be(25);
        result.L402Token.Should().NotBeNullOrEmpty();
        result.ErrorMessage.Should().Contain("Do NOT pay again");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PaidRedirectDoesNotSendCredentialToTarget()
    {
        var h = Build(new MockSeller
        {
            Paid = () =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("https://other.example.com/x");
                return r;
            }
        });
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource(ArticleAUrl, maxSats: 100, l402Client: h.Client))!;
        var error = output["error"]!.GetValue<string>();
        error.Should().Contain("valid only for the original URL");
        error.Should().NotContain("Retry the redirect target");
        output["payment"]!["paid"]!.GetValue<bool>().Should().BeTrue();
    }

    // -------------------------------------------------------------- cookies / IDN
    [Fact]
    public async Task CookieBindingIsRefusedBeforePayingEvenWhenSellerSetsOne()
    {
        var (digest, _) = X402Lnbtc.ComputeHttpRequestHash(new HttpRequestForBinding("GET", ArticleAUrl), new[] { "cookie" });
        var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(digest) }));
        req["extra"]!["requestBindingParams"] = new JsonObject { ["headers"] = new JsonArray("cookie") };
        req["extra"]!["requestHash"] = digest;
        var seller = new MockSeller { Document = PaymentRequired(new[] { req }) };
        seller.Override = r =>
        {
            if (r.Headers.Contains("PAYMENT-SIGNATURE")) return null;
            var c = Challenge(PaymentRequired(new[] { req }).ToJsonString());
            c.Headers.TryAddWithoutValidation("Set-Cookie", "session=abc");
            return c;
        };
        var h = Build(seller);

        var result = await h.Client.FetchWithL402Async(ArticleAUrl, maxSats: 100);

        result.ErrorMessage.Should().Contain("cookie").And.Contain("Nothing was paid");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NonAsciiUrlIsRefusedBeforePaying()
    {
        var h = Build(new MockSeller { Document = PaymentRequired(new[] { Requirement() }, url: "https://xn--bcher-kva.example/a") });
        var result = await h.Client.FetchWithL402Async("https://bücher.example/a", maxSats: 100);
        result.ErrorMessage.Should().Contain("invalid_exact_lnbtc_request_binding").And.Contain("Nothing was paid");
        h.Wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
