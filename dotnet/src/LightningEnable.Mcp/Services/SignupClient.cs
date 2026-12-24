using System.Net.Http.Headers;
using System.Text;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// The L402 Fast Lane signup endpoint (<c>POST {api}/api/signup/l402</c>) on the
/// operator-configured Lightning Enable origin (<see cref="FirstPartyOrigin"/>), never a tool
/// argument.
/// </summary>
/// <remarks>
/// Deliberately NOT <see cref="IL402HttpClient.PostFirstPartyAsync"/>: that call pays the 402 on
/// its own, and the signup needs the 402 in hand so the tool can save the invoice and macaroon
/// before paying and the preimage before the retry (contract <c>signupState</c>). Redirects are
/// not followed, so the paid <c>Authorization</c> header never leaves this origin. The same
/// answer shape as the claim client (<see cref="ClaimHttpResponse"/>).
/// </remarks>
public interface ISignupClient
{
    /// <summary>The absolute signup URL.</summary>
    string SignupUrl { get; }

    /// <summary>
    /// <c>POST /api/signup/l402</c> with <paramref name="jsonBody"/> sent byte for byte.
    /// <paramref name="authorization"/> null asks for the 402; <c>L402 mac:preimage</c> redeems it.
    /// Transport failures throw (<see cref="HttpRequestException"/>, <see cref="TaskCanceledException"/>).
    /// </summary>
    Task<ClaimHttpResponse> PostAsync(string jsonBody, string? authorization, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class SignupClient : ISignupClient
{
    private const string SignupPath = "/api/signup/l402";
    private readonly HttpClient _http;

    public SignupClient(HttpClient http)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public string SignupUrl => FirstPartyOrigin.ResolveApiBaseUrl() + SignupPath;

    public async Task<ClaimHttpResponse> PostAsync(string jsonBody, string? authorization, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SignupUrl)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(jsonBody))
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent.Value);
        if (!string.IsNullOrEmpty(authorization))
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        int? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            retryAfter = (int)Math.Ceiling(delta.TotalSeconds);
        }
        return new ClaimHttpResponse((int)response.StatusCode, body, retryAfter);
    }
}
