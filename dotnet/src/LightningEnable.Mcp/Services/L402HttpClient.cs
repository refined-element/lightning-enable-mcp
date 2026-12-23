using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services.X402;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// HTTP client with L402 (Lightning 402) payment support.
/// Automatically handles 402 Payment Required responses by paying via NWC.
/// </summary>
public class L402HttpClient : IL402HttpClient
{
    private readonly HttpClient _httpClient;
    private readonly IWalletService _walletService;
    private readonly IBudgetService _budgetService;
    private readonly IPaymentHistoryService _historyService;
    private readonly IReceiptService? _receiptService;
    private readonly TimeProvider _timeProvider;

    /// <param name="receiptService">
    /// Optional. After a paid retry returns a body, the client appends the exchange's
    /// request/response SHA-256 (hashes only, never bodies) so a later attestation can
    /// reference them.
    /// </param>
    /// <param name="timeProvider">
    /// Optional clock for the x402 invoice expiry/creation checks. Defaults to the system clock.
    /// </param>
    public L402HttpClient(
        HttpClient httpClient,
        IWalletService walletService,
        IBudgetService budgetService,
        IPaymentHistoryService historyService,
        IReceiptService? receiptService = null,
        TimeProvider? timeProvider = null)
    {
        _receiptService = receiptService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpClient = httpClient;
        // Prevent servers from sending compressed responses that may not decompress correctly
        // across all environments (Docker, bridge CLI, etc.)
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Encoding", "identity");
        // Identify the server on every paid fetch: both the initial request and the paid retry
        // go through this client, so a default header covers both. HttpClient only applies a
        // default when the request has no header of that name, so a caller-supplied
        // User-Agent in the custom headers still wins.
        if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent.Value);
        }
        _walletService = walletService;
        _budgetService = budgetService;
        _historyService = historyService;
    }

    public Task<L402FetchResult> FetchWithL402Async(
        string url,
        string method = "GET",
        string? headers = null,
        string? body = null,
        long maxSats = 1000,
        CancellationToken cancellationToken = default)
    {
        // SHARED BOUNDARY (A3): every generic paid fetch goes through here, so the
        // GET/HEAD restriction is enforced at the client too — a tool that forgets (or
        // skips) its own check still cannot send a model-chosen POST/PUT/PATCH/DELETE.
        // Refused BEFORE any request and BEFORE any payment.
        if (!PaidHttpMethodGuard.TryNormalize(method, "the paid HTTP client", out var safeMethod, out var methodError))
        {
            return Task.FromResult(L402FetchResult.Failed(url, methodError));
        }

        return FetchCoreAsync(url, safeMethod, headers, body, maxSats, cancellationToken);
    }

    public Task<L402FetchResult> PostFirstPartyAsync(
        string url,
        string jsonBody,
        long maxSats = 1000,
        CancellationToken cancellationToken = default)
    {
        // Explicit, internal-only POST path. The origin check is the whole point: the
        // generic rule above is NOT widened — only the operator-configured first-party API
        // origin may receive a POST, and nothing about that origin comes from a tool argument.
        if (!FirstPartyOrigin.IsFirstParty(url))
        {
            return Task.FromResult(NotFirstPartyRefusal(url));
        }

        return FetchCoreAsync(url, "POST", null, jsonBody, maxSats, cancellationToken);
    }

    public Task<L402FetchResult> PostFirstPartyAuthenticatedAsync(
        string url,
        string jsonBody,
        string apiKey,
        long maxSats = 1000,
        CancellationToken cancellationToken = default)
    {
        // A blank key would go out as an empty X-Api-Key and the server would mint (and the
        // wallet could pay) a challenge for an unauthenticated caller. Refuse before anything
        // is sent — ahead of the origin check, since there is nothing to protect yet.
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return Task.FromResult(L402FetchResult.Failed(url,
                "No merchant API key configured; nothing was sent."));
        }

        // Same origin gate as PostFirstPartyAsync, checked BEFORE the key is touched: the
        // merchant API key must never leave for any origin other than the operator-configured
        // Lightning Enable API. The refusal text names the origin, never the key.
        if (!FirstPartyOrigin.IsFirstParty(url))
        {
            return Task.FromResult(NotFirstPartyRefusal(url));
        }

        // CreateRequest applies this headers JSON to the initial request AND the paid retry,
        // so the merchant-authed endpoint sees X-Api-Key on both. The headers string is never
        // logged or folded into any L402FetchResult message.
        var headers = JsonSerializer.Serialize(new Dictionary<string, string> { ["X-Api-Key"] = apiKey });
        return FetchCoreAsync(url, "POST", headers, jsonBody, maxSats, cancellationToken);
    }

    /// <summary>Shared refusal for a first-party POST aimed at any other origin.</summary>
    private static L402FetchResult NotFirstPartyRefusal(string url) =>
        L402FetchResult.Failed(url,
            "Refused: POST is only permitted to the configured Lightning Enable API origin " +
            $"({FirstPartyOrigin.ResolveApiBaseUrl()}). No request was sent and nothing was paid.");

    private async Task<L402FetchResult> FetchCoreAsync(
        string url,
        string method,
        string? headers,
        string? body,
        long maxSats,
        CancellationToken cancellationToken)
    {
        try
        {
            // Create initial request
            using var request = CreateRequest(url, method, headers, body);

            // Send request
            var response = await _httpClient.SendAsync(request, cancellationToken);

            // 3xx redirect: the handler is configured with AllowAutoRedirect = false, so
            // it does NOT follow. Surface the target as an actionable result instead of a
            // cryptic "HTTP 301". Crucially this happens BEFORE any 402/payment handling,
            // so a provider that host-redirects before its 402 is never paid, and no
            // agent-supplied custom header is ever sent to the redirect host.
            if (RedirectResolver.TryResolve(response, url, out var redirectLocation))
            {
                return L402FetchResult.Redirected(url, (int)response.StatusCode, redirectLocation);
            }

            // Check for 402 Payment Required
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                return await HandleL402ChallengeAsync(url, method, headers, body, maxSats, response, cancellationToken);
            }

            // Return result for non-402 responses
            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var contentType = response.Content.Headers.ContentType?.MediaType;

            if (response.IsSuccessStatusCode)
            {
                return L402FetchResult.Succeeded(url, content, (int)response.StatusCode, contentType);
            }

            return L402FetchResult.Failed(url, $"HTTP {(int)response.StatusCode}: {content}", (int)response.StatusCode, failureBody: content);
        }
        catch (HttpRequestException ex)
        {
            return L402FetchResult.Failed(url, $"Request failed: {ex.Message}");
        }
        catch (TaskCanceledException)
        {
            return L402FetchResult.Failed(url, "Request timed out");
        }
        catch (Exception ex)
        {
            return L402FetchResult.Failed(url, $"Unexpected error: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public Task<PaymentLookupResult> LookupOutgoingPaymentAsync(string paymentHashHex, CancellationToken cancellationToken = default)
        => _walletService is IPaymentLookup lookup
            ? lookup.LookupOutgoingPaymentAsync(paymentHashHex, cancellationToken)
            : Task.FromResult(PaymentLookupResult.Unsupported);

    public async Task<string> PayChallengeAsync(
        string? macaroonBase64,
        string invoice,
        long maxSats = 1000,
        CancellationToken cancellationToken = default)
    {
        if (!_walletService.IsConfigured)
        {
            throw new InvalidOperationException("NWC wallet not configured. Set NWC_CONNECTION_STRING environment variable.");
        }

        // Normalize inputs: trim whitespace to prevent invalid tokens/payment failures
        invoice = invoice.Trim();
        macaroonBase64 = macaroonBase64?.Trim();
        var isMpp = string.IsNullOrWhiteSpace(macaroonBase64);

        // Extract amount from invoice
        var amountSats = Bolt11Parser.ExtractAmountSats(invoice);

        // Reject no-amount invoices (security: could bypass budget checks)
        if (amountSats == null || amountSats.Value <= 0)
        {
            throw new InvalidOperationException("Invoice has no amount specified, or is not a valid BOLT11 invoice (malformed or bad checksum). For security, only valid invoices with explicit amounts are supported.");
        }

        if (amountSats.Value > maxSats)
        {
            throw new InvalidOperationException($"Invoice amount {amountSats.Value} sats exceeds maximum {maxSats} sats");
        }

        // Atomically reserve against the session cap BEFORE paying — closes the
        // check-then-pay race. Committed on settle/pending, released on a proven failure.
        var reservation = await _budgetService.TryReserveAsync(amountSats.Value, cancellationToken);
        if (!reservation.Success)
        {
            throw new InvalidOperationException($"Budget check failed: {reservation.DenialReason}");
        }
        var reservationId = reservation.ReservationId!;

        // Pay invoice. If the wallet call throws, no funds provably moved here — release.
        NwcPaymentResult paymentResult;
        try
        {
            paymentResult = await _walletService.PayInvoiceAsync(invoice, cancellationToken);
        }
        catch
        {
            _budgetService.ReleaseReservation(reservationId);
            throw;
        }

        // IN FLIGHT: not settled, may still fail — so no preimage exists to authenticate
        // with. The funds are committed, so record the spend rather than losing it, but
        // do not call this a failure (the caller must not retry and pay twice).
        if (paymentResult.IsPending)
        {
            // Funds committed but not settled — commit the reservation (do NOT release).
            _budgetService.CommitReservation(reservationId, amountSats.Value);
            var pendingTracking = !string.IsNullOrEmpty(paymentResult.TrackingId)
                ? $" (tracking ID: {paymentResult.TrackingId})"
                : "";
            throw new InvalidOperationException(
                $"Payment has not settled yet{pendingTracking} — it may still succeed or fail. " +
                "Do not retry it; check its status with the provider.");
        }

        if (!paymentResult.Success)
        {
            // Hard failure — the wallet proves no funds moved, so release the reservation.
            _budgetService.ReleaseReservation(reservationId);
            throw new InvalidOperationException($"Payment failed: {paymentResult.ErrorMessage}");
        }

        // Check if preimage is available - both L402 and MPP require it
        if (!paymentResult.HasPreimage)
        {
            // The payment SETTLED — the money left the wallet — there is simply no proof
            // of it. Commit the reservation before bailing out, or the budget silently
            // under-counts a payment that actually happened.
            _budgetService.CommitReservation(reservationId, amountSats.Value);

            var trackingInfo = !string.IsNullOrEmpty(paymentResult.TrackingId)
                ? $" (tracking ID: {paymentResult.TrackingId})"
                : "";
            var protocol = isMpp ? "MPP" : "L402";
            throw new InvalidOperationException(
                $"Payment succeeded{trackingInfo} but wallet did not return a usable preimage. " +
                $"{protocol} requires a preimage for verification. Use NWC or LND wallet for L402/MPP support.");
        }

        // Settled with preimage — commit the reservation as spend.
        _budgetService.CommitReservation(reservationId, amountSats.Value);

        if (isMpp)
        {
            // MPP mode: return just the preimage
            _historyService.RecordPayment(
                url: "manual_payment",
                method: "MANUAL",
                amountSats: amountSats.Value,
                invoice: invoice,
                preimageHex: paymentResult.PreimageHex,
                l402Token: paymentResult.PreimageHex);

            return paymentResult.PreimageHex;
        }

        // L402 mode: return macaroon:preimage
        var l402Token = $"{macaroonBase64}:{paymentResult.PreimageHex}";
        _historyService.RecordPayment(
            url: "manual_payment",
            method: "MANUAL",
            amountSats: amountSats.Value,
            invoice: invoice,
            preimageHex: paymentResult.PreimageHex,
            l402Token: l402Token);

        return l402Token;
    }

    private async Task<L402FetchResult> HandleL402ChallengeAsync(
        string url,
        string method,
        string? headers,
        string? body,
        long maxSats,
        HttpResponseMessage initialResponse,
        CancellationToken cancellationToken)
    {
        // Parse WWW-Authenticate headers (may contain both L402 and MPP challenges)
        var wwwAuthHeaders = initialResponse.Headers.WwwAuthenticate.Select(h => h.ToString()).ToList();
        var parsed = PaymentChallengeParser.ParseBest(wwwAuthHeaders);

        if (!parsed.HasChallenge)
        {
            // x402 (PAYMENT-REQUIRED) is the THIRD option: chosen only when the 402 carries no
            // usable L402/MPP challenge, so an endpoint that speaks L402 or MPP is paid exactly
            // as before even when it also advertises x402.
            if (initialResponse.Headers.TryGetValues(X402Lnbtc.PaymentRequiredHeader, out var x402Values))
            {
                return await HandleX402ChallengeAsync(url, method, headers, body, maxSats,
                    x402Values.First(), cancellationToken);
            }

            return L402FetchResult.Failed(url, "Invalid payment challenge: Could not parse WWW-Authenticate header (expected L402 or Payment scheme)", 402);
        }

        // Check wallet configuration
        if (!_walletService.IsConfigured)
        {
            return L402FetchResult.Failed(url, "402 Payment Required but NWC wallet not configured. Set NWC_CONNECTION_STRING environment variable.", 402);
        }

        // Modern draft-00 sanity check: an expired challenge must never be paid.
        if (parsed.IsMpp && parsed.Mpp!.IsModern && parsed.Mpp.IsExpired())
        {
            return L402FetchResult.Failed(url,
                $"Payment challenge expired at {parsed.Mpp.Expires} — refusing to pay. Request a fresh challenge from the endpoint.", 402);
        }

        // Extract amount from invoice
        var amountSats = Bolt11Parser.ExtractAmountSats(parsed.Invoice!);

        // Reject no-amount invoices (security: could bypass budget checks)
        if (amountSats == null || amountSats.Value <= 0)
        {
            return L402FetchResult.Failed(url, "Payment invoice has no amount specified, or is not a valid BOLT11 invoice (malformed or bad checksum). For security, only valid invoices with explicit amounts are supported.", 402);
        }

        if (amountSats.Value > maxSats)
        {
            return L402FetchResult.Failed(url, $"Invoice amount {amountSats.Value} sats exceeds maximum {maxSats} sats", 402);
        }

        // Modern draft-00 sanity check: the declared amount must agree with the invoice.
        // A mismatch means the challenge is inconsistent — refuse before any payment.
        if (parsed.IsMpp && parsed.Mpp!.IsModern &&
            long.TryParse(parsed.Mpp.Amount, out var declaredSats) &&
            declaredSats != amountSats.Value)
        {
            return L402FetchResult.Failed(url,
                $"Payment challenge declares {declaredSats} sats but the invoice is for {amountSats.Value} sats — refusing to pay an inconsistent challenge.", 402);
        }

        // Atomically reserve the amount against the session cap BEFORE paying — this closes
        // the check-then-pay race so two concurrent L402 fetches can't both pass against the
        // same balance. Committed on settle/pending, released on a proven hard failure.
        var reservation = await _budgetService.TryReserveAsync(amountSats.Value, cancellationToken);
        if (!reservation.Success)
        {
            return L402FetchResult.Failed(url, $"Budget check failed: {reservation.DenialReason}", 402);
        }
        var reservationId = reservation.ReservationId!;

        // Pay invoice via wallet. If the wallet call itself throws, no funds provably moved
        // on this path — release the reservation and rethrow.
        NwcPaymentResult paymentResult;
        try
        {
            paymentResult = await _walletService.PayInvoiceAsync(parsed.Invoice!, cancellationToken);
        }
        catch
        {
            _budgetService.ReleaseReservation(reservationId);
            throw;
        }

        // IN FLIGHT: not settled, may still fail — no preimage exists to authenticate
        // with. The funds are committed, so record the spend rather than losing it, but
        // do not call this a failure (the caller must not retry and pay twice).
        if (paymentResult.IsPending)
        {
            // Funds committed but not settled — commit the reservation (do NOT release).
            _budgetService.CommitReservation(reservationId, amountSats.Value);
            var pendingTracking = !string.IsNullOrEmpty(paymentResult.TrackingId)
                ? $" (tracking ID: {paymentResult.TrackingId})"
                : "";
            // PENDING, not success: this payment may still fail, so the audit trail must
            // not claim it settled. The sats still count toward the session total (the
            // funds are committed) — see PaymentHistoryService.GetSummary.
            _historyService.RecordPayment(url, method, amountSats.Value, parsed.Invoice!, null, null, null,
                PaymentStatus.Pending,
                $"Payment has not settled yet{pendingTracking} — it may still succeed or fail.");
            // Report the committed amount: callers use PaidAmountSats to tell the agent
            // money moved and it must not retry. Defaulting to 0 here would discard that.
            return L402FetchResult.Failed(url,
                $"Payment has not settled yet{pendingTracking} — it may still succeed or fail. " +
                "Do not retry it; check its status with the provider.", 402, amountSats.Value);
        }

        if (!paymentResult.Success)
        {
            // Hard failure — the wallet proves no funds moved, so release the reservation.
            _budgetService.ReleaseReservation(reservationId);
            _historyService.RecordFailedPayment(url, method, amountSats.Value, paymentResult.ErrorMessage ?? "Unknown error", parsed.Invoice!);
            return L402FetchResult.Failed(url, $"Payment failed: {paymentResult.ErrorMessage}", 402);
        }

        // Check if preimage is available - both L402 and MPP require it for verification
        if (!paymentResult.HasPreimage)
        {
            // The payment SETTLED — the money left the wallet — there is simply no proof
            // of it. Commit the reservation before bailing out, or the budget silently
            // under-counts a payment that actually happened.
            _budgetService.CommitReservation(reservationId, amountSats.Value);

            var trackingInfo = !string.IsNullOrEmpty(paymentResult.TrackingId)
                ? $" (tracking ID: {paymentResult.TrackingId})"
                : "";
            var protocolName = parsed.IsMpp ? "MPP" : "L402";
            _historyService.RecordFailedPayment(url, method, amountSats.Value,
                $"Payment succeeded but no usable preimage returned{trackingInfo}. {protocolName} requires a preimage.", parsed.Invoice!);
            // The spend above is real and already recorded — report it so callers can warn
            // the agent off a retry. Defaulting to 0 would hide a payment that happened.
            return L402FetchResult.Failed(url,
                $"Payment succeeded{trackingInfo} but wallet did not return a usable preimage. " +
                $"{protocolName} requires a preimage for verification. Use NWC or LND wallet for L402/MPP support.", 402, amountSats.Value);
        }

        // SINGLE SOURCE OF TRUTH for recording a real payment. The invoice is paid (the
        // preimage is in hand), so the client records the spend and arms the cooldown here,
        // EXACTLY ONCE, before the retry — and the history entry once after it (below).
        // This holds regardless of whether the authorized retry returns 2xx / 3xx-redirect /
        // 4xx / 5xx. The consuming tools (access_l402_resource, settle_agent_service) are
        // passive: they MUST NOT record spend / payment / payment-time / failed-payment
        // themselves. RecordPaymentTime arms the cross-payment cooldown on EVERY real
        // payment — success, redirect, or post-payment error — matching the Python port.
        // Settled with preimage — commit the reservation as spend, exactly once, before
        // the authorized retry (which may 2xx / 3xx / 4xx / 5xx — the money already moved).
        _budgetService.CommitReservation(reservationId, amountSats.Value);
        _budgetService.RecordPaymentTime();

        string authToken;
        string protocol;

        if (parsed.IsMpp && parsed.Mpp!.IsModern)
        {
            // Modern draft-00: single-use credential echoing the challenge byte-exact.
            // Never cache or replay it — each fetch mints a fresh one.
            authToken = parsed.Mpp.BuildModernCredential(paymentResult.PreimageHex);
            protocol = "MPP";
        }
        else if (parsed.IsMpp)
        {
            // Legacy MPP: preimage-only authentication
            authToken = paymentResult.PreimageHex;
            protocol = "MPP";
        }
        else
        {
            // L402: macaroon:preimage authentication
            authToken = $"{parsed.L402!.MacaroonBase64}:{paymentResult.PreimageHex}";
            protocol = "L402";
        }

        // Retry request with payment proof
        using var retryRequest = CreateRequest(url, method, headers, body);
        if (parsed.IsMpp)
        {
            // Ensure we do not send multiple Authorization headers: remove any existing one first.
            retryRequest.Headers.Remove("Authorization");
            retryRequest.Headers.TryAddWithoutValidation("Authorization",
                parsed.Mpp!.IsModern
                    ? $"Payment {authToken}"
                    : $"Payment method=\"lightning\", preimage=\"{paymentResult.PreimageHex}\"");
        }
        else
        {
            retryRequest.Headers.Authorization = new AuthenticationHeaderValue(parsed.L402!.Scheme, authToken);
        }

        // PAID, THEN THE RETRY FAILED. The invoice settled above, so an exception from here
        // on (timeout, connection reset, caller cancellation) must NOT fall through to
        // FetchCoreAsync's generic catch — that returns PaidAmountSats = 0 and no token, and
        // every caller would tell the agent nothing was charged and invite a second payment.
        // A payment that may have settled is never reported as retryable.
        HttpResponseMessage retryResponse;
        try
        {
            retryResponse = await _httpClient.SendAsync(retryRequest, cancellationToken);
        }
        catch (Exception ex)
        {
            // The money moved: the history entry is recorded here (no status code — no
            // response arrived) exactly as the normal path below records it.
            _historyService.RecordPayment(
                url: url,
                method: method,
                amountSats: amountSats.Value,
                invoice: parsed.Invoice!,
                preimageHex: paymentResult.PreimageHex,
                l402Token: authToken,
                statusCode: null);
            return PaidRetryFailed(url, amountSats.Value, authToken, protocol,
                DescribeRetryFailure(ex, cancellationToken), statusCode: 0);
        }

        // Payment-Receipt (draft-00): parsed tolerantly — a missing or malformed receipt
        // must never fail the successful payment. Safe to surface: it carries only the
        // payment hash, never the preimage.
        MppPaymentReceipt? paymentReceipt = null;
        if (retryResponse.Headers.TryGetValues("Payment-Receipt", out var receiptValues))
        {
            paymentReceipt = MppPaymentReceipt.Parse(receiptValues.FirstOrDefault());
        }

        // Record the settled payment in session history EXACTLY ONCE, here, regardless of
        // the retry outcome (2xx / 3xx-redirect / 4xx / 5xx). The invoice was paid, so this
        // is always a settled RecordPayment and NEVER a RecordFailedPayment. Deduped from
        // the two identical calls the redirect branch and the normal branch used to each
        // make (the review flagged the duplicated block).
        _historyService.RecordPayment(
            url: url,
            method: method,
            amountSats: amountSats.Value,
            invoice: parsed.Invoice!,
            preimageHex: paymentResult.PreimageHex,
            l402Token: authToken,
            statusCode: (int)retryResponse.StatusCode);

        // Consistency with the initial-fetch path: a 3xx on the paid retry is not
        // auto-followed (AllowAutoRedirect = false). The payment already settled, so
        // surface the redirect target as actionable AND report the paid amount + token
        // so the caller warns the agent off a double-pay and can reuse the token.
        //
        // KNOWN LIMITATION (same-host paid redirect): a redirect whose target is the SAME
        // host is deliberately still NOT followed here — auto-follow on the paid retry is
        // too risky in the money path (a re-issued 402 could trigger a second payment).
        // L402 providers SHOULD serve the resource directly on the paid retry rather than
        // redirecting; if one redirects after payment, we hand the paid token back so a
        // well-behaved agent retries the redirect target WITH the token instead of paying
        // again. See the "ALREADY PAID" message below.
        if (RedirectResolver.TryResolve(retryResponse, url, out var retryRedirect))
        {
            return new L402FetchResult
            {
                Success = false,
                Url = url,
                StatusCode = (int)retryResponse.StatusCode,
                RedirectLocation = retryRedirect,
                PaidAmountSats = amountSats.Value,
                L402Token = authToken,
                Protocol = protocol,
                // TryResolve == true guarantees a non-null, absolute http(s) Location, so
                // the redirect message is unconditional. (The old ternary's "redirect with
                // no Location header" branch was unreachable and has been removed.) Explicit
                // "already paid, do NOT pay again" wording so the agent reuses the token
                // against the redirect target instead of re-paying. Surfaced verbatim by
                // both access_l402_resource and settle_agent_service.
                ErrorMessage =
                    $"Payment succeeded ({amountSats.Value} sats). The resource redirected to {retryRedirect}. " +
                    "You have ALREADY PAID — do NOT pay again. Retry the redirect target with the returned L402 token."
            };
        }

        // Same rule for the body read: the payment is recorded above, so a read failure
        // keeps the paid amount and token rather than escaping to the generic catch.
        string content;
        try
        {
            content = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            return PaidRetryFailed(url, amountSats.Value, authToken, protocol,
                DescribeRetryFailure(ex, cancellationToken), (int)retryResponse.StatusCode);
        }
        var contentType = retryResponse.Content.Headers.ContentType?.MediaType;

        // The paid exchange produced a body (2xx or an error page): keep its request/response
        // SHA-256 for a later attestation. Redirects (above) are skipped (parity with Python).
        await RecordExchangeDigestAsync(paymentResult.PreimageHex, method, url, body, retryResponse, cancellationToken);

        if (retryResponse.IsSuccessStatusCode)
        {
            return L402FetchResult.Succeeded(url, content, (int)retryResponse.StatusCode, contentType, amountSats.Value, authToken, protocol, paymentReceipt);
        }

        return L402FetchResult.Failed(url, $"Request failed after payment: HTTP {(int)retryResponse.StatusCode}: {content}", (int)retryResponse.StatusCode, amountSats.Value, authToken, protocol, failureBody: content);
    }

    /// <summary>
    /// Pays an x402 <c>exact</c>/<c>lnbtc</c> challenge and replays the request with
    /// <c>PAYMENT-SIGNATURE</c>. Every spec check runs before the wallet is touched
    /// (<see cref="X402Lnbtc.SelectOffer"/>), and the payment goes through the same reservation,
    /// wallet seam (receipt + idempotency decorators), cooldown and history as an L402 payment
    /// of the same size. Mirror of the Python port's <c>L402Client._fetch_x402</c>.
    /// </summary>
    private async Task<L402FetchResult> HandleX402ChallengeAsync(
        string url,
        string method,
        string? headers,
        string? body,
        long maxSats,
        string paymentRequired,
        CancellationToken cancellationToken)
    {
        X402LnbtcOffer offer;
        try
        {
            var bindingRequest = BuildBindingRequest(url, method, headers, body);
            offer = X402Lnbtc.SelectOffer(paymentRequired, bindingRequest, _timeProvider.GetUtcNow().ToUnixTimeSeconds());
        }
        catch (X402LnbtcException ex)
        {
            return L402FetchResult.Failed(url, $"x402 payment refused ({ex.Reason}): {ex.Message}. Nothing was paid.", 402);
        }

        if (!_walletService.IsConfigured)
        {
            return L402FetchResult.Failed(url, "402 Payment Required but NWC wallet not configured. Set NWC_CONNECTION_STRING environment variable.", 402);
        }

        // The spec forbids choosing this scheme with a wallet that cannot return the preimage.
        // OpenNode never returns one, so refuse BEFORE any money moves.
        if (string.Equals(_walletService.ProviderName, "OpenNode", StringComparison.OrdinalIgnoreCase))
        {
            return L402FetchResult.Failed(url,
                "x402 payment refused (invalid_exact_lnbtc_payer_preimage_required): the configured wallet (OpenNode) " +
                "does not return a payment preimage, which an x402 Lightning payment needs as its proof. Nothing was paid. " +
                "Use an NWC, LND or Strike wallet.", 402);
        }

        // Budget amount: msat rounded UP. Cross-checked against the shared decoder every other
        // money guard (receipts, idempotency ledger) uses, so they can never disagree.
        var amountSats = offer.AmountSats;
        if (Bolt11Parser.ExtractAmountSats(offer.Invoice) != amountSats)
        {
            return L402FetchResult.Failed(url,
                "x402 payment refused (invalid_exact_lnbtc_invoice_decode_failed): the invoice amount could not be decoded consistently. Nothing was paid.", 402);
        }
        if (amountSats > maxSats)
        {
            return L402FetchResult.Failed(url, $"Invoice amount {amountSats} sats exceeds maximum {maxSats} sats", 402);
        }

        var details = new X402PaymentDetails(offer.Scheme, offer.Network, X402Lnbtc.PaymentSignatureHeader, null);

        // Same reservation discipline as the L402 path: reserve BEFORE paying, release on a
        // proven failure, commit once money has moved.
        var reservation = await _budgetService.TryReserveAsync(amountSats, cancellationToken);
        if (!reservation.Success)
        {
            return L402FetchResult.Failed(url, $"Budget check failed: {reservation.DenialReason}", 402);
        }
        var reservationId = reservation.ReservationId!;

        NwcPaymentResult paymentResult;
        try
        {
            paymentResult = await _walletService.PayInvoiceAsync(offer.Invoice, cancellationToken);
        }
        catch
        {
            _budgetService.ReleaseReservation(reservationId);
            throw;
        }

        if (paymentResult.IsPending)
        {
            _budgetService.CommitReservation(reservationId, amountSats);
            var pendingTracking = !string.IsNullOrEmpty(paymentResult.TrackingId) ? $" (tracking ID: {paymentResult.TrackingId})" : "";
            _historyService.RecordPayment(url, method, amountSats, offer.Invoice, null, null, null,
                PaymentStatus.Pending, $"Payment has not settled yet{pendingTracking} — it may still succeed or fail.");
            return L402FetchResult.Failed(url,
                $"Payment has not settled yet{pendingTracking} — it may still succeed or fail. " +
                "Do not retry it; check its status with the provider.", 402, amountSats) with { Protocol = "x402", X402 = details };
        }

        if (!paymentResult.Success)
        {
            _budgetService.ReleaseReservation(reservationId);
            _historyService.RecordFailedPayment(url, method, amountSats, paymentResult.ErrorMessage ?? "Unknown error", offer.Invoice);
            return L402FetchResult.Failed(url, $"Payment failed: {paymentResult.ErrorMessage}", 402);
        }

        // ONCE THE WALLET REPORTS SUCCESS, NO PATH MAY READ AS UNPAID. Everything below runs in
        // this guard: any exception (hostile input, a recorder failure, a bug) becomes the
        // paid-retry-failed result with the settled amount, the protocol and, once it exists,
        // the credential; the spend is committed if it was not yet.
        var committed = false;
        string? signature = null;
        const string protocol = "x402";
        try
        {
            // The proof must be a preimage that opens THIS invoice; without one no payment
            // payload is ever built (the money moved, so the spend is committed and reported).
            string preimageHex;
            try
            {
                if (!paymentResult.HasPreimage)
                    throw new X402LnbtcException("invalid_exact_lnbtc_payer_preimage_required", "the wallet did not return a usable preimage");
                preimageHex = X402Lnbtc.VerifyPreimage(paymentResult.PreimageHex, offer.PaymentHash);
            }
            catch (X402LnbtcException ex)
            {
                _budgetService.CommitReservation(reservationId, amountSats);
                committed = true;
                var trackingInfo = !string.IsNullOrEmpty(paymentResult.TrackingId) ? $" (tracking ID: {paymentResult.TrackingId})" : "";
                TryRecordHistory(() => _historyService.RecordFailedPayment(url, method, amountSats,
                    $"Payment succeeded but the proof is unusable{trackingInfo} ({ex.Reason}). x402 requires a matching preimage.", offer.Invoice));
                return L402FetchResult.Failed(url,
                    $"Payment succeeded{trackingInfo} ({amountSats} sats) but the wallet's proof is unusable ({ex.Reason}): {ex.Message}. " +
                    "No payment header was sent. Do NOT pay again; check the payment with your wallet provider.",
                    402, amountSats) with { Protocol = protocol, X402 = details };
            }

            // SINGLE SOURCE OF TRUTH, exactly as on the L402 path: commit + cooldown once, before the retry.
            _budgetService.CommitReservation(reservationId, amountSats);
            committed = true;
            signature = X402Lnbtc.BuildPaymentSignature(offer, preimageHex);
            _budgetService.RecordPaymentTime();

            // Replay the SAME request (method, URL, headers, body) plus the payment header.
            using var retryRequest = CreateRequest(url, method, headers, body);
            retryRequest.Headers.Remove(X402Lnbtc.PaymentSignatureHeader);
            retryRequest.Headers.TryAddWithoutValidation(X402Lnbtc.PaymentSignatureHeader, signature);

            HttpResponseMessage retryResponse;
            try
            {
                retryResponse = await _httpClient.SendAsync(retryRequest, cancellationToken);
            }
            catch (Exception ex)
            {
                var paid = signature;
                TryRecordHistory(() => _historyService.RecordPayment(url: url, method: method, amountSats: amountSats, invoice: offer.Invoice,
                    preimageHex: preimageHex, l402Token: paid, statusCode: null));
                return PaidRetryFailed(url, amountSats, signature, protocol,
                    DescribeRetryFailure(ex, cancellationToken) + "; retry the same request with the PAYMENT-SIGNATURE header set to the returned token",
                    statusCode: 0) with { X402 = details };
            }

            // Recorded BEFORE the settlement header is looked at, so history never depends on it.
            var sent = signature;
            TryRecordHistory(() => _historyService.RecordPayment(url: url, method: method, amountSats: amountSats, invoice: offer.Invoice,
                preimageHex: preimageHex, l402Token: sent, statusCode: (int)retryResponse.StatusCode));

            string? paymentResponseHeader = retryResponse.Headers.TryGetValues(X402Lnbtc.PaymentResponseHeader, out var responseValues)
                ? responseValues.FirstOrDefault()
                : null;
            details = details with { PaymentResponse = X402Lnbtc.ParsePaymentResponse(paymentResponseHeader) };

            if (RedirectResolver.TryResolve(retryResponse, url, out var retryRedirect))
            {
                return new L402FetchResult
                {
                    Success = false,
                    Url = url,
                    StatusCode = (int)retryResponse.StatusCode,
                    RedirectLocation = retryRedirect,
                    PaidAmountSats = amountSats,
                    L402Token = signature,
                    Protocol = protocol,
                    X402 = details,
                    // Never point the credential at the redirect target: it is bound to the
                    // original request.
                    ErrorMessage =
                        $"Payment succeeded ({amountSats} sats) but the resource redirected to {retryRedirect} after payment. " +
                        "You have ALREADY PAID — do NOT pay again. The PAYMENT-SIGNATURE credential is valid only for the original URL, " +
                        "not for the redirect target."
                };
            }

            string content;
            try
            {
                content = await retryResponse.Content.ReadAsStringAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                return PaidRetryFailed(url, amountSats, signature, protocol,
                    DescribeRetryFailure(ex, cancellationToken), (int)retryResponse.StatusCode) with { X402 = details };
            }
            var contentType = retryResponse.Content.Headers.ContentType?.MediaType;

            await RecordExchangeDigestAsync(preimageHex, method, url, body, retryResponse, cancellationToken);

            if (retryResponse.IsSuccessStatusCode)
            {
                return L402FetchResult.Succeeded(url, content, (int)retryResponse.StatusCode, contentType, amountSats, signature, protocol) with { X402 = details };
            }

            return L402FetchResult.Failed(url, $"Request failed after payment: HTTP {(int)retryResponse.StatusCode}: {content}",
                (int)retryResponse.StatusCode, amountSats, signature, protocol, failureBody: content) with { X402 = details };
        }
        catch (Exception ex)
        {
            if (!committed)
            {
                try { _budgetService.CommitReservation(reservationId, amountSats); }
                catch (Exception commitEx) { Console.Error.WriteLine($"[Lightning Enable] Could not commit the x402 spend: {commitEx.GetType().Name}"); }
            }
            return PaidRetryFailed(url, amountSats, signature, protocol,
                DescribeRetryFailure(ex, cancellationToken), statusCode: 0) with { X402 = details };
        }
    }

    /// <summary>A history-recorder failure is logged (type only) and never stops a paid request.</summary>
    private static void TryRecordHistory(Action record)
    {
        try
        {
            record();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] Could not record the x402 payment in session history: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The request exactly as it goes on the wire, for the x402 <c>http:1</c> request binding:
    /// the URL as sent (scheme, host, port, escaped path and query), the method, the body bytes,
    /// and every header line — the caller's, this client's defaults (applied only when the
    /// request has no header of that name, as <see cref="HttpClient"/> does), the content
    /// headers, and the Host and Content-Length lines the handler writes. The retry is built by
    /// the same <see cref="CreateRequest"/>, so it carries the same bound values.
    /// </summary>
    private HttpRequestForBinding BuildBindingRequest(string url, string method, string? headers, string? body)
    {
        if (url.Any(c => c < 0x21 || c > 0x7e))
        {
            // Non-ASCII (IDN host or raw Unicode path): the two ports' HTTP stacks do not
            // normalize these identically, so neither port binds them. Same refusal in Python.
            throw new X402LnbtcException("invalid_exact_lnbtc_request_binding",
                "the request URL must be ASCII (use the punycode host and percent-encoded path)");
        }
        using var request = CreateRequest(url, method, headers, body);
        var uri = request.RequestUri!;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new X402LnbtcException("invalid_exact_lnbtc_request_binding",
                "the request URL must not carry user information or a fragment");
        }

        var lines = new List<KeyValuePair<string, string>>();
        var host = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
        lines.Add(new("Host", uri.IsDefaultPort ? host : $"{host}:{uri.Port}"));

        void AddLines(string name, IEnumerable<string> values)
        {
            var list = values.ToList();
            if (list.Count > 1 && (name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                                   name.Equals("Server", StringComparison.OrdinalIgnoreCase)))
            {
                lines.Add(new(name, string.Join(' ', list))); // product tokens are space-separated
                return;
            }
            foreach (var value in list) lines.Add(new(name, value));
        }

        foreach (var header in request.Headers.NonValidated) AddLines(header.Key, header.Value);
        foreach (var header in _httpClient.DefaultRequestHeaders.NonValidated)
        {
            if (!request.Headers.NonValidated.Contains(header.Key)) AddLines(header.Key, header.Value);
        }

        byte[] bodyBytes = Array.Empty<byte>();
        if (request.Content != null)
        {
            bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
            _ = request.Content.Headers.ContentLength; // materializes Content-Length
            foreach (var header in request.Content.Headers.NonValidated) AddLines(header.Key, header.Value);
        }

        return new HttpRequestForBinding(
            method,
            uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped),
            bodyBytes,
            lines);
    }

    /// <summary>
    /// Appends the paid exchange's salted request/response digests to the receipt log, keyed by
    /// SHA-256(preimage) — the payment hash the receipt seam's line carries. The response
    /// digest covers the body with any Content-Encoding removed (parity with Python). The body is
    /// already buffered by the string read, so this does no further network I/O. Best-effort:
    /// never affects the paid result the caller is waiting for.
    /// </summary>
    private async Task RecordExchangeDigestAsync(
        string? preimageHex, string method, string url, string? body,
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (_receiptService == null || string.IsNullOrEmpty(preimageHex)) return;
        try
        {
            var paymentHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(preimageHex.Trim()))).ToLowerInvariant();
            var requestBody = string.IsNullOrEmpty(body) ? null : Encoding.UTF8.GetBytes(body);
            var responseBytes = ExchangeDigest.DecodeContent(
                await response.Content.ReadAsByteArrayAsync(cancellationToken),
                response.Content.Headers.ContentEncoding);
            _receiptService.LogExchangeDigest(paymentHash, method, url, requestBody, responseBytes);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] Could not record the exchange digest: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The paid retry threw after the invoice settled. Carries the paid amount and the
    /// credential so every caller reports the payment and warns the agent off a re-pay.
    /// </summary>
    private static L402FetchResult PaidRetryFailed(
        string url, long amountSats, string? authToken, string protocol, string reason, int statusCode) =>
        L402FetchResult.Failed(url,
            $"Payment succeeded ({amountSats} sats) but the request failed after payment: {reason}. Do NOT pay again.",
            statusCode: statusCode,
            paidAmountSats: amountSats,
            l402Token: authToken,
            protocol: protocol);

    private static string DescribeRetryFailure(Exception ex, CancellationToken cancellationToken) => ex switch
    {
        OperationCanceledException when cancellationToken.IsCancellationRequested => "the request was cancelled",
        OperationCanceledException => "the request timed out",
        HttpRequestException http => $"request failed ({http.Message})",
        _ => $"unexpected error ({ex.Message})"
    };

    private static HttpRequestMessage CreateRequest(string url, string method, string? headers, string? body)
    {
        // method is already canonical here (GET/HEAD via PaidHttpMethodGuard, or the
        // fixed first-party POST) — never a raw caller string.
        var request = new HttpRequestMessage(new HttpMethod(method), url);

        // Add custom headers
        if (!string.IsNullOrEmpty(headers))
        {
            try
            {
                var headerDict = JsonSerializer.Deserialize<Dictionary<string, string>>(headers);
                if (headerDict != null)
                {
                    foreach (var (key, value) in headerDict)
                    {
                        // Skip certain headers that shouldn't be set manually
                        if (!key.Equals("Host", StringComparison.OrdinalIgnoreCase) &&
                            !key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            request.Headers.TryAddWithoutValidation(key, value);
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore invalid JSON headers
            }
        }

        // Add body
        if (!string.IsNullOrEmpty(body))
        {
            // Determine content type from headers or default to application/json
            var contentType = "application/json";
            if (!string.IsNullOrEmpty(headers))
            {
                try
                {
                    var headerDict = JsonSerializer.Deserialize<Dictionary<string, string>>(headers);
                    if (headerDict?.TryGetValue("Content-Type", out var ct) == true)
                    {
                        contentType = ct;
                    }
                }
                catch
                {
                    // Use default
                }
            }

            request.Content = new StringContent(body, Encoding.UTF8, contentType);
        }

        return request;
    }
}
