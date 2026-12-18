using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// <see cref="LightningEnableApiService.RedeemSubscriptionRenewalAsync"/>: the wallet-less resend
/// of an already-paid renewal credential. Pins the wire shape the API's
/// <c>SubscriptionRenewalController</c> expects, and that a 503 <c>renewal_unavailable</c>
/// comes back with its code and <c>Retry-After</c> instead of being paid or thrown.
/// Mirrors <c>python/lightning-enable-mcp/tests/test_renew_subscription.py</c> (TestRedeemWire).
/// </summary>
public class RedeemSubscriptionRenewalTests
{
    private const string ApiBase = "https://api.example.test";
    private const string FixtureApiKey = "fixture-string-redeem-key";
    private const string FixtureMacaroon = "fixture-string-macaroon";
    private const string FixturePreimage = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    private sealed class Stub(HttpStatusCode status, string body, int? retryAfter = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is int s) response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(s));
            return response;
        }
    }

    private sealed class StubConfig : IBudgetConfigurationService
    {
        public UserBudgetConfiguration Configuration { get; } = new();
        public string ConfigFilePath => "/tmp/fixture-config.json";
        public bool ConfigFileExists => false;
        public void Reload() { }
    }

    private static LightningEnableApiService Make(Stub stub)
    {
        var previousKey = Environment.GetEnvironmentVariable("LIGHTNING_ENABLE_API_KEY");
        var previousUrl = Environment.GetEnvironmentVariable("LIGHTNING_ENABLE_API_URL");
        try
        {
            Environment.SetEnvironmentVariable("LIGHTNING_ENABLE_API_KEY", FixtureApiKey);
            Environment.SetEnvironmentVariable("LIGHTNING_ENABLE_API_URL", ApiBase);
            return new LightningEnableApiService(new HttpClient(stub), new StubConfig());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIGHTNING_ENABLE_API_KEY", previousKey);
            Environment.SetEnvironmentVariable("LIGHTNING_ENABLE_API_URL", previousUrl);
        }
    }

    [Fact]
    public async Task Redeem_PostsTheL402Credential_AndTheApiKey_ToTheRenewRoute()
    {
        var stub = new Stub(HttpStatusCode.OK, "{\"success\":true,\"currentPeriodEnd\":\"2026-11-10T00:00:00Z\"}");

        var result = await Make(stub).RedeemSubscriptionRenewalAsync(FixtureMacaroon, FixturePreimage, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Data!["currentPeriodEnd"]!.GetValue<string>().Should().Be("2026-11-10T00:00:00Z");
        var request = stub.Requests.Single();
        request.Method.Should().Be(HttpMethod.Post);
        request.RequestUri!.ToString().Should().Be($"{ApiBase}/api/merchant/subscription/renew");
        request.Headers.GetValues("Authorization").Single().Should().Be($"L402 {FixtureMacaroon}:{FixturePreimage}");
        stub.Bodies.Single().Should().Be("{}");
    }

    [Fact]
    public async Task Redeem_503RenewalUnavailable_ReturnsTheCodeAndRetryAfter()
    {
        var stub = new Stub(HttpStatusCode.ServiceUnavailable,
            "{\"error\":\"renewal_unavailable\",\"message\":\"Could not check this renewal right now; nothing was credited.\"}",
            retryAfter: 5);

        var result = await Make(stub).RedeemSubscriptionRenewalAsync(FixtureMacaroon, FixturePreimage, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.HttpStatus.Should().Be(503);
        result.ErrorCode.Should().Be("renewal_unavailable");
        result.RetryAfterSeconds.Should().Be(5);
        result.ErrorMessage.Should().NotContain(FixturePreimage).And.NotContain(FixtureMacaroon);
        stub.Requests.Should().ContainSingle("one request per call: no retry loop");
    }

    [Fact]
    public async Task Redeem_402_IsAFailure_NeverAPayment()
    {
        var stub = new Stub(HttpStatusCode.PaymentRequired, "{\"invoice\":\"lnbc1fixture\",\"macaroon\":\"fixture-string-other\"}");

        var result = await Make(stub).RedeemSubscriptionRenewalAsync(FixtureMacaroon, FixturePreimage, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.HttpStatus.Should().Be(402);
        stub.Requests.Should().ContainSingle();
    }
}
