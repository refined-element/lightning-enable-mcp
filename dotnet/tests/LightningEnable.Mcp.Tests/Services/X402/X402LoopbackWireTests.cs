using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Services.X402;
using static LightningEnable.Mcp.Tests.Services.X402.X402TestSupport;

namespace LightningEnable.Mcp.Tests.Services.X402;

/// <summary>
/// The client's <c>http:1</c> hash against the bytes that really go on the wire. A minimal
/// HTTP/1.1 seller on a loopback <see cref="TcpListener"/> reads the raw request that
/// <see cref="SocketsHttpHandler"/> sends (so the handler-written <c>Host</c> and
/// <c>Content-Length</c> lines are real, not synthesized), binds <c>content-type</c>,
/// <c>content-length</c> and <c>host</c> plus the body, computes the request hash from what it
/// RECEIVED, and mints the invoice for it. The client must reach the same hash (or it would
/// refuse to pay), and the paid retry must hash identically on the seller's side.
/// </summary>
public class X402LoopbackWireTests
{
    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(Now);
    }

    private sealed record WireRequest(string Method, string Target, List<KeyValuePair<string, string>> Lines, byte[] Body);

    private static readonly string[] BoundHeaders = { "content-length", "content-type", "host" };

    private sealed class LoopbackSeller : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public List<string> ReceivedHashes { get; } = new();
        public List<string> Errors { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public LoopbackSeller()
        {
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!_cts.IsCancellationRequested)
                {
                    var request = await ReadRequestAsync(stream);
                    if (request == null) return;
                    byte[] response;
                    try
                    {
                        response = Handle(request);
                    }
                    catch (Exception ex)
                    {
                        lock (Errors) Errors.Add(ex.ToString());
                        return;
                    }
                    await stream.WriteAsync(response);
                }
            }
        }

        private byte[] Handle(WireRequest request)
        {
            var host = request.Lines.First(l => l.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).Value.Trim();
            var url = $"http://{host}{request.Target}";
            var lines = request.Lines.Where(l => !l.Key.Equals("PAYMENT-SIGNATURE", StringComparison.OrdinalIgnoreCase)).ToList();
            var (hash, _) = X402Lnbtc.ComputeHttpRequestHash(new HttpRequestForBinding(request.Method, url, request.Body, lines), BoundHeaders);
            lock (ReceivedHashes) ReceivedHashes.Add(hash);

            if (request.Lines.Any(l => l.Key.Equals("PAYMENT-SIGNATURE", StringComparison.OrdinalIgnoreCase)))
                return Response("200 OK", "{\"ok\":true}", null);

            var req = Requirement(EncodeInvoice(new InvoiceSpec { DescriptionHash = Convert.FromHexString(hash) }));
            req["extra"]!["requestHash"] = hash;
            req["extra"]!["requestBindingParams"] = new JsonObject { ["headers"] = new JsonArray(BoundHeaders.Select(h => (JsonNode)h).ToArray()) };
            return Response("402 Payment Required", "{}", B64Json(PaymentRequired(new[] { req }, url: url)));
        }

        private static byte[] Response(string status, string body, string? paymentRequired)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var sb = new StringBuilder($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\n");
            if (paymentRequired != null) sb.Append($"PAYMENT-REQUIRED: {paymentRequired}\r\n");
            sb.Append("\r\n");
            return Encoding.ASCII.GetBytes(sb.ToString()).Concat(bytes).ToArray();
        }

        private static async Task<WireRequest?> ReadRequestAsync(NetworkStream stream)
        {
            var head = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                if (await stream.ReadAsync(one) == 0) return null;
                head.Add(one[0]);
                if (head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n') break;
            }
            var text = Encoding.ASCII.GetString(head.ToArray());
            var rows = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var requestLine = rows[0].Split(' ');
            var lines = rows.Skip(1).Select(r =>
            {
                var colon = r.IndexOf(':');
                return new KeyValuePair<string, string>(r[..colon], r[(colon + 1)..]);
            }).ToList();
            var lengthLine = lines.FirstOrDefault(l => l.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase));
            var length = lengthLine.Key == null ? 0 : int.Parse(lengthLine.Value.Trim());
            var body = new byte[length];
            var read = 0;
            while (read < length) read += await stream.ReadAsync(body.AsMemory(read));
            return new WireRequest(requestLine[0], requestLine[1], lines, body);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { /* shutting down */ }
        }
    }

    [Fact]
    public async Task ClientHashMatchesWhatTheSellerReceivesOnTheWire()
    {
        await using var seller = new LoopbackSeller();
        var wallet = new Mock<IWalletService>();
        wallet.SetupGet(w => w.IsConfigured).Returns(true);
        wallet.SetupGet(w => w.ProviderName).Returns("NWC");
        wallet.Setup(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NwcPaymentResult.Succeeded(SpecPreimage));
        var budget = new Mock<IBudgetService>();
        budget.Setup(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long amt, CancellationToken _) => SpendReservationResult.Reserved("res", amt));
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        var client = new L402HttpClient(http, wallet.Object, budget.Object, new Mock<IPaymentHistoryService>().Object,
            receiptService: null, timeProvider: new FixedTime());

        var result = await client.FetchWithL402Async(
            $"http://127.0.0.1:{seller.Port}/article/A?x=%2F",
            headers: "{\"Content-Type\":\"text/plain\"}",
            body: "hello wire",
            maxSats: 100);

        seller.Errors.Should().BeEmpty();
        result.Success.Should().BeTrue(result.ErrorMessage);
        result.Protocol.Should().Be("x402");
        wallet.Verify(w => w.PayInvoiceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        seller.ReceivedHashes.Should().HaveCount(2);
        seller.ReceivedHashes[1].Should().Be(seller.ReceivedHashes[0], "the paid retry must carry the same bound values");
    }
}
