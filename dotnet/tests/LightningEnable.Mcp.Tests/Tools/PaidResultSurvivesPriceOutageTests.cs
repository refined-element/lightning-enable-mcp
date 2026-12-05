using System.Text.Json.Nodes;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Services.X402;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// The USD figure on a paid result is decoration. When every price source fails
/// (<see cref="PriceUnavailableException"/>) AFTER money moved, the tool must still return the
/// paid result — content, token/preimage, amount — with the USD figure null, never fall into its
/// generic catch and report a paid fetch as a failure.
/// </summary>
public class PaidResultSurvivesPriceOutageTests
{
    private const string Preimage = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string Invoice = TestInvoices.Build("lnbc100n"); // 10 sats

    private static Mock<IPriceService> BrokenPrice()
    {
        var price = new Mock<IPriceService>();
        price.Setup(p => p.SatsToUsdAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PriceUnavailableException("all price sources failed"));
        return price;
    }

    private static Mock<IL402HttpClient> FetchClient(L402FetchResult result)
    {
        var client = new Mock<IL402HttpClient>();
        client.Setup(c => c.FetchWithL402Async(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return client;
    }

    [Fact]
    public async Task AccessResource_PaidL402Success_IsReturnedWithoutUsd()
    {
        var client = FetchClient(L402FetchResult.Succeeded("https://api.example.com/a", "body", 200, "text/plain", 10, "mac:pre", "L402"));
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource("https://api.example.com/a",
            l402Client: client.Object, priceService: BrokenPrice().Object))!;

        output["success"]!.GetValue<bool>().Should().BeTrue();
        output["content"]!.GetValue<string>().Should().Be("body");
        output["payment"]!["paid"]!.GetValue<bool>().Should().BeTrue();
        output["payment"]!["amountSats"]!.GetValue<long>().Should().Be(10);
        output["payment"]!["l402Token"]!.GetValue<string>().Should().Be("mac:pre");
        output["payment"]!["amountUsd"].Should().BeNull();
    }

    [Fact]
    public async Task AccessResource_PaidX402Success_IsReturnedWithoutUsd()
    {
        var result = L402FetchResult.Succeeded("https://api.example.com/a", "body", 200, "text/plain", 10, "sig", "x402")
            with { X402 = new X402PaymentDetails("exact", X402Lnbtc.LnbtcMainnet, "PAYMENT-SIGNATURE", null) };
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource("https://api.example.com/a",
            l402Client: FetchClient(result).Object, priceService: BrokenPrice().Object))!;

        output["success"]!.GetValue<bool>().Should().BeTrue();
        output["content"]!.GetValue<string>().Should().Be("body");
        output["payment"]!["protocol"]!.GetValue<string>().Should().Be("x402");
        output["payment"]!["amountUsd"].Should().BeNull();
    }

    [Fact]
    public async Task AccessResource_PriceAvailable_KeepsTheRoundedUsd()
    {
        var price = new Mock<IPriceService>();
        price.Setup(p => p.SatsToUsdAsync(10, It.IsAny<CancellationToken>())).ReturnsAsync(0.012345m);
        var client = FetchClient(L402FetchResult.Succeeded("https://api.example.com/a", "body", 200, "text/plain", 10, "mac:pre", "L402"));
        var output = JsonNode.Parse(await AccessL402ResourceTool.AccessL402Resource("https://api.example.com/a",
            l402Client: client.Object, priceService: price.Object))!;
        output["payment"]!["amountUsd"]!.GetValue<decimal>().Should().Be(0.01m);
    }

    [Fact]
    public async Task PayInvoice_Settled_IsReturnedWithoutUsd()
    {
        var wallet = new Mock<IWalletService>();
        wallet.SetupGet(w => w.IsConfigured).Returns(true);
        wallet.Setup(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NwcPaymentResult.Succeeded(Preimage));
        var history = new Mock<IPaymentHistoryService>();

        var output = JsonNode.Parse(await PayInvoiceTool.PayInvoice(Invoice, walletService: wallet.Object,
            priceService: BrokenPrice().Object, paymentHistory: history.Object))!;

        output["success"]!.GetValue<bool>().Should().BeTrue();
        output["preimage"]!.GetValue<string>().Should().Be(Preimage);
        output["payment"]!["amountSats"]!.GetValue<long>().Should().Be(10);
        output["payment"]!["amountUsd"].Should().BeNull();
        history.Verify(h => h.RecordFailedPayment(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<string>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task PayInvoice_Pending_StaysPending()
    {
        var wallet = new Mock<IWalletService>();
        wallet.SetupGet(w => w.IsConfigured).Returns(true);
        wallet.Setup(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NwcPaymentResult.Pending("t-1", "in flight"));

        var output = JsonNode.Parse(await PayInvoiceTool.PayInvoice(Invoice, walletService: wallet.Object,
            priceService: BrokenPrice().Object))!;

        output["status"]!.GetValue<string>().Should().Be("pending");
        output["trackingId"]!.GetValue<string>().Should().Be("t-1");
    }

    [Fact]
    public async Task PayL402Challenge_Paid_IsReturnedWithoutUsd()
    {
        var client = new Mock<IL402HttpClient>();
        client.Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"mac:{Preimage}");

        var output = JsonNode.Parse(await PayL402ChallengeTool.PayL402Challenge(invoice: Invoice, macaroon: "mac",
            l402Client: client.Object, priceService: BrokenPrice().Object))!;

        output["success"]!.GetValue<bool>().Should().BeTrue();
        output.ToJsonString().Should().Contain(Preimage);
    }
}
