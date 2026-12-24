using System.ComponentModel;
using System.Text.Json;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// MCP tool for fetching a URL with automatic L402 payment handling.
/// When a 402 Payment Required response is received, the tool automatically
/// pays the Lightning invoice and retries the request.
/// </summary>
[McpServerToolType]
public static class AccessL402ResourceTool
{
    /// <summary>
    /// Fetches a URL, automatically paying any L402, MPP or x402 (exact/lnbtc) challenge.
    /// </summary>
    /// <param name="url">The URL to fetch.</param>
    /// <param name="method">HTTP method: GET or HEAD only. Defaults to GET. Any other method is refused before any request or payment.</param>
    /// <param name="headers">Optional headers as JSON object (e.g., {"Authorization": "Bearer token"}).</param>
    /// <param name="body">Optional request body. Rarely useful because only GET/HEAD are allowed.</param>
    /// <param name="maxSats">Maximum satoshis to pay for L402 challenge. Defaults to 1000.</param>
    /// <param name="server">MCP server for elicitation.</param>
    /// <param name="l402Client">Injected L402 HTTP client.</param>
    /// <param name="budgetService">Injected budget service.</param>
    /// <param name="priceService">Injected price service.</param>
    /// <param name="paymentHistory">Injected payment history service.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Response body or error message.</returns>
    [McpServerTool(
        Name = "access_l402_resource",
        Title = "Fetch paid resource",
        ReadOnly = false,
        Destructive = true)]
    [Description("Fetch a URL with GET or HEAD, automatically paying any L402 challenge and retrying. " +
                 "Read-only: POST, PUT, PATCH and DELETE are refused before any request or payment.")]
    public static async Task<string> AccessL402Resource(
        [Description("The URL to fetch")] string url,
        [Description("HTTP method: GET or HEAD only (default GET)")] string method = "GET",
        [Description("Extra headers as a JSON object")] string? headers = null,
        [Description("Optional request body (GET/HEAD only; usually omit)")] string? body = null,
        [Description("Max sats to pay")] int maxSats = 1000,
        [Description("Code the human reads off the server console (never returned to you). Omit to request one.")] string? confirmationNonce = null,
        McpServer? server = null,
        IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null,
        IPriceService? priceService = null,
        IPaymentHistoryService? paymentHistory = null,
        IRateLimiter? rateLimiter = null,
        CancellationToken cancellationToken = default)
    {
        // Captured for the durable receipt (success path); set from the budget check below.
        var paymentPolicy = "auto (no budget check)";

        // Rate limiting check
        if (rateLimiter != null && !rateLimiter.IsAllowed("access_l402_resource"))
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "Rate limit exceeded",
                message = "Too many requests. Please wait before trying again.",
                remaining = rateLimiter.GetRemainingRequests("access_l402_resource")
            });
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "URL is required"
            });
        }

        // SSRF Protection: Validate URL to prevent access to internal resources
        var urlValidationError = ValidateUrl(url);
        if (urlValidationError != null)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = urlValidationError
            });
        }

        // A3: generic paid fetch => GET/HEAD only. Refused BEFORE the budget/approval check,
        // BEFORE any request and BEFORE any payment. The client re-checks (defence in depth).
        if (!PaidHttpMethodGuard.TryNormalize(method, "access_l402_resource", out var safeMethod, out var methodError))
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = methodError,
                allowedMethods = PaidHttpMethodGuard.AllowedMethods
            });
        }
        method = safeMethod;

        if (l402Client == null)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "L402 HTTP client not available"
            });
        }

        // Check budget approval for maximum possible payment amount
        if (budgetService != null)
        {
            var approvalResult = await budgetService.CheckApprovalLevelAsync(maxSats, cancellationToken);
            paymentPolicy = PaymentPolicy.Label(approvalResult.Level);

            if (approvalResult.Level == ApprovalLevel.Deny)
            {
                // PASSIVE: no payment was attempted, so the tool records nothing. The client
                // (L402HttpClient) is the single source of truth for payment/failed-payment
                // recording — the tool must not call RecordFailedPayment (a budget denial is
                // a clean not-paid refusal, and double-recording would fragment the ledger).
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = approvalResult.DenialReason,
                    budget = new
                    {
                        maxSats,
                        amountUsd = approvalResult.AmountUsd,
                        remainingSessionUsd = approvalResult.RemainingSessionBudgetUsd
                    }
                });
            }

            // Handle confirmation requirements for L402 payments
            if (approvalResult.RequiresConfirmation)
            {
                // Check if a confirmed nonce was provided
                if (!string.IsNullOrWhiteSpace(confirmationNonce))
                {
                    var confirmation = budgetService.ValidateAndConsumeConfirmation(confirmationNonce.Trim().ToUpperInvariant(), approvalResult.AmountSats, "access_l402_resource", url);
                    if (confirmation == null)
                    {
                        return JsonSerializer.Serialize(new
                        {
                            success = false,
                            error = "Confirmation code is invalid, expired, already used, or does not match THIS " +
                                    "request's amount, tool, and URL. Codes are bound to the exact amount, tool, and " +
                                    "destination approved — a code cannot be redirected to a different URL.",
                            message = "The code may have expired (codes are short-lived), been used already, or been issued for a " +
                                      "different amount/tool/URL. Request a new confirmation by calling access_l402_resource without a confirmationNonce."
                        });
                    }

                    Console.Error.WriteLine($"[Lightning Enable] L402 payment of up to {approvalResult.AmountUsd:C} confirmed by the operator's code for {RedactUrl(url)}");
                }
                else
                {
                    // Try MCP elicitation first (most clients don't support this yet)
                    var elicitationConfirmed = await RequestL402ConfirmationAsync(
                        server,
                        approvalResult,
                        url,
                        cancellationToken);

                    if (!elicitationConfirmed)
                    {
                        // Always fall back to nonce-based confirmation.
                        // MCP elicitation is unreliable — many clients (including Claude Code)
                        // report Elicitation capability but don't handle it correctly.
                        var urlDisplay = RedactUrl(url);

                        // OUT-OF-BAND CONFIRMATION: the code goes to the human on the CONFIGURED
                        // approval channel (stderr locally; webhook/file/refuse when hosted) and
                        // never into this result, so an injected agent can't self-approve.
                        var dispatch = await budgetService.RequestConfirmationAsync(new ConfirmationRequest
                        {
                            AmountSats = maxSats,
                            AmountUsd = approvalResult.AmountUsd,
                            ToolName = "access_l402_resource",
                            Description = urlDisplay,
                            Destination = url,
                            Title = "L402 PAYMENT CONFIRMATION REQUIRED",
                            Summary = $"access_l402_resource — {ConfirmationText.UpToUsdText(approvalResult.AmountUsd)} ({maxSats:N0} sats), " +
                                      $"{urlDisplay} — {ConfirmationText.ConsoleReason(ConfirmationText.Reason(approvalResult))}"
                        }, cancellationToken);

                        if (!dispatch.Delivered)
                        {
                            return JsonSerializer.Serialize(new
                            {
                                success = false,
                                requiresConfirmation = false,
                                confirmationChannel = dispatch.ChannelName,
                                error = dispatch.RefusalReason,
                                message = "The request was REFUSED, not queued for approval — no human can be asked for a " +
                                          "code on this server. Retrying will not help until the operator changes the configuration.",
                                amount = new
                                {
                                    maxSats,
                                    usd = Math.Round(approvalResult.AmountUsd, 2)
                                }
                            });
                        }

                        return JsonSerializer.Serialize(new
                        {
                            success = false,
                            requiresConfirmation = true,
                            confirmationChannel = dispatch.ChannelName,
                            confirmationReason = ConfirmationText.Reason(approvalResult),
                            error = "L402 payment requires human confirmation",
                            message = $"This L402 request may cost {ConfirmationText.UpToUsdText(approvalResult.AmountUsd)} ({maxSats:N0} sats); " +
                                      $"this {ConfirmationText.ReasonClause(ConfirmationText.Reason(approvalResult))}. " +
                                      $"A confirmation code was {dispatch.OperatorHint} — visible to the human operator, NOT to you. " +
                                      "Ask the human to read that code and give it to you.",
                            howToConfirm = "Ask the human operator for the confirmation code shown in the server console, then call " +
                                           "access_l402_resource(url=\"...\", confirmationNonce=\"<code-from-human>\").",
                            expiresInSeconds = dispatch.ExpiresInSeconds,
                            amount = new
                            {
                                maxSats,
                                usd = Math.Round(approvalResult.AmountUsd, 2)
                            },
                            thresholds = new
                            {
                                autoApprove = budgetService.GetUserConfiguration().Tiers.AutoApprove,
                                note = "Payments above this require a human-supplied confirmation code"
                            }
                        });
                    }
                }
            }

            // Log if needed
            if (approvalResult.Level == ApprovalLevel.LogAndApprove)
            {
                Console.Error.WriteLine($"[Lightning Enable] Auto-approved L402 payment up to: {approvalResult.AmountUsd:C} ({maxSats} sats) for {RedactUrl(url)}");
            }
        }

        // Ambient payment intent: the durable receipt is written by the wallet-seam
        // decorator (ReceiptRecordingWalletService) the moment the invoice is paid —
        // this scope only enriches it (redacted endpoint + policy) and carries back
        // the honest receipt_written signal. The tool itself writes nothing, so an
        // L402 payment produces exactly ONE receipt line.
        using var receiptScope = PaymentReceiptScope.Begin("l402", context: RedactUrl(url), policy: paymentPolicy);

        try
        {
            var result = await l402Client.FetchWithL402Async(
                url,
                method,
                headers,
                body,
                maxSats,
                cancellationToken);

            // Unfollowed 3xx redirect (AllowAutoRedirect = false): return a clear,
            // actionable result naming the redirect target instead of a cryptic HTTP
            // failure. We do NOT follow it here — following would leak the agent's custom
            // headers to a cross-origin host and, on the L402 path, risk paying a provider
            // that then drops the L402 header on the host change. If a payment already
            // settled before the redirect (paid retry), the token is surfaced too.
            if (!string.IsNullOrEmpty(result.RedirectLocation))
            {
                decimal? redirectAmountUsd = null;
                if (result.PaidAmountSats > 0 && priceService != null)
                {
                    try { redirectAmountUsd = Math.Round(await priceService.SatsToUsdAsync(result.PaidAmountSats, cancellationToken), 2); }
                    catch { /* USD conversion is best-effort */ }
                }

                if (result.X402 != null && result.PaidAmountSats > 0)
                {
                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        url = result.Url,
                        statusCode = result.StatusCode,
                        error = result.ErrorMessage,
                        redirect_location = result.RedirectLocation,
                        receipt_written = (bool?)(receiptScope.ReceiptWritten ?? false),
                        payment = X402Payment(result, redirectAmountUsd, note: null),
                        paymentResponse = X402PaymentResponse(result.X402)
                    });
                }

                return JsonSerializer.Serialize(new
                {
                    success = false,
                    url = result.Url,
                    statusCode = result.StatusCode,
                    error = result.ErrorMessage,
                    redirect_location = result.RedirectLocation,
                    receipt_written = result.PaidAmountSats > 0 ? (bool?)(receiptScope.ReceiptWritten ?? false) : null,
                    payment = result.PaidAmountSats > 0
                        ? new
                        {
                            paid = true,
                            amountSats = result.PaidAmountSats,
                            amountUsd = redirectAmountUsd,
                            l402Token = result.L402Token,
                            protocol = result.Protocol ?? "L402"
                        }
                        : null
                });
            }

            if (result.Success)
            {
                if (result.PaidAmountSats > 0)
                {
                    // Budget recording and payment history are handled by L402HttpClient.FetchWithL402Async()

                    // Best-effort: a price outage must never turn this paid result into an error.
                    var amountUsd = await PaidUsd.TryConvertAsync(priceService, result.PaidAmountSats, cancellationToken);

                    if (result.X402 != null)
                    {
                        // x402 over Lightning: same shape plus which scheme/network paid and the
                        // seller's settlement response. L402/MPP output below is unchanged.
                        return JsonSerializer.Serialize(new
                        {
                            success = true,
                            url = result.Url,
                            statusCode = result.StatusCode,
                            contentType = result.ContentType,
                            content = result.Content,
                            receipt_written = receiptScope.ReceiptWritten ?? false,
                            payment = X402Payment(result, amountUsd, note: null),
                            paymentResponse = X402PaymentResponse(result.X402)
                        });
                    }

                    return JsonSerializer.Serialize(new
                    {
                        success = true,
                        url = result.Url,
                        statusCode = result.StatusCode,
                        contentType = result.ContentType,
                        content = result.Content,
                        receipt_written = receiptScope.ReceiptWritten ?? false,
                        payment = new
                        {
                            paid = true,
                            amountSats = result.PaidAmountSats,
                            amountUsd,
                            l402Token = result.L402Token,
                            protocol = result.Protocol ?? "L402"
                        },
                        // Draft-00 Payment-Receipt from the server, when present (payment
                        // hash only — never the preimage). Null for legacy/L402 endpoints.
                        paymentReceipt = result.PaymentReceipt == null ? null : (object)new
                        {
                            challengeId = result.PaymentReceipt.ChallengeId,
                            method = result.PaymentReceipt.Method,
                            reference = result.PaymentReceipt.Reference,
                            status = result.PaymentReceipt.Status,
                            timestamp = result.PaymentReceipt.Timestamp
                        }
                    });
                }
                else
                {
                    return JsonSerializer.Serialize(new
                    {
                        success = true,
                        url = result.Url,
                        statusCode = result.StatusCode,
                        contentType = result.ContentType,
                        content = result.Content,
                        payment = new { paid = false }
                    });
                }
            }
            else
            {
                // If payment was made but the retry failed (e.g., store split-flow),
                // surface the L402 token so it can be used with the correct endpoint
                if (result.PaidAmountSats > 0 && !string.IsNullOrEmpty(result.L402Token))
                {
                    decimal? amountUsd = null;
                    try
                    {
                        if (priceService != null)
                            amountUsd = Math.Round(await priceService.SatsToUsdAsync(result.PaidAmountSats, cancellationToken), 2);
                    }
                    catch { /* USD conversion is best-effort — never lose the token */ }

                    if (result.X402 != null)
                    {
                        return JsonSerializer.Serialize(new
                        {
                            success = false,
                            alreadyPaid = true,
                            url = result.Url,
                            statusCode = result.StatusCode,
                            error = result.ErrorMessage,
                            receipt_written = receiptScope.ReceiptWritten ?? false,
                            payment = X402Payment(result, amountUsd,
                                note: "Payment succeeded over x402 but the paid request did not complete. You have ALREADY " +
                                      "PAID — do NOT pay again. Retry the same request (same method, URL, headers and body) " +
                                      "adding the header PAYMENT-SIGNATURE set to the l402Token value above."),
                            paymentResponse = X402PaymentResponse(result.X402)
                        });
                    }

                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        alreadyPaid = true,
                        url = result.Url,
                        statusCode = result.StatusCode,
                        error = result.ErrorMessage,
                        receipt_written = receiptScope.ReceiptWritten ?? false,
                        payment = new
                        {
                            paid = true,
                            amountSats = result.PaidAmountSats,
                            amountUsd,
                            l402Token = result.L402Token,
                            protocol = result.Protocol ?? "L402",
                            note = "Payment succeeded but the server returned a non-success status on the authorized " +
                                   "retry. You have ALREADY PAID — do NOT pay again. The payment token above is valid; " +
                                   "retry the target with it instead of re-paying."
                        }
                    });
                }

                // Money may still have moved here WITHOUT a usable token (payment
                // pending, or settled without a preimage) — the alreadyPaid branch
                // above requires a token. Surface paid + receipt_written so the
                // committed sats are never invisible in the tool result.
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    url = result.Url,
                    statusCode = result.StatusCode,
                    error = result.ErrorMessage,
                    receipt_written = result.PaidAmountSats > 0 ? (bool?)(receiptScope.ReceiptWritten ?? false) : null,
                    payment = result.PaidAmountSats > 0
                        ? new { paid = true, amountSats = result.PaidAmountSats }
                        : null
                });
            }
        }
        catch (Exception ex)
        {
            // The client can throw AFTER the invoice settled (e.g. a transient error on
            // the authorized retry). null = nothing was paid; true/false = money moved
            // and the durable receipt did/didn't land.
            return JsonSerializer.Serialize(new
            {
                success = false,
                url,
                receipt_written = receiptScope.ReceiptWritten,
                error = ex.Message
            });
        }
    }

    /// <summary>
    /// Returns a display-safe URL with credentials stripped. The query string, fragment,
    /// and userinfo can carry secrets (e.g. <c>?token=...</c>); this keeps only
    /// scheme://host[:port]/path, marks when anything was dropped, and length-caps the
    /// result. Use it anywhere the URL is printed to stderr or logged so credentials never
    /// reach console/log history (engineering standard #5). The full URL is still returned
    /// in tool results — the caller already supplied it.
    /// </summary>
    internal static string RedactUrl(string url) => UrlRedaction.RedactUrl(url);

    /// <summary>
    /// The <c>payment</c> object for an x402 payment: the L402 fields (the credential in
    /// <c>l402Token</c> is the base64 <c>PAYMENT-SIGNATURE</c> value) plus scheme, network and
    /// the header the credential belongs in.
    /// </summary>
    private static object X402Payment(L402FetchResult result, decimal? amountUsd, string? note) => note == null
        ? new
        {
            paid = true,
            amountSats = result.PaidAmountSats,
            amountUsd,
            l402Token = result.L402Token,
            protocol = result.Protocol ?? "x402",
            scheme = result.X402!.Scheme,
            network = result.X402.Network,
            paymentHeader = result.X402.PaymentHeader
        }
        : new
        {
            paid = true,
            amountSats = result.PaidAmountSats,
            amountUsd,
            l402Token = result.L402Token,
            protocol = result.Protocol ?? "x402",
            scheme = result.X402!.Scheme,
            network = result.X402.Network,
            paymentHeader = result.X402.PaymentHeader,
            note
        };

    /// <summary>The seller's parsed PAYMENT-RESPONSE (payment hash, never a preimage), or null.</summary>
    private static object? X402PaymentResponse(X402PaymentDetails details) => details.PaymentResponse == null
        ? null
        : new
        {
            success = details.PaymentResponse.Success,
            transaction = details.PaymentResponse.Transaction,
            network = details.PaymentResponse.Network,
            errorReason = details.PaymentResponse.ErrorReason,
            errorMessage = details.PaymentResponse.ErrorMessage,
            payer = details.PaymentResponse.Payer,
            amount = details.PaymentResponse.Amount
        };

    /// <summary>
    /// Validates URL to prevent SSRF attacks.
    /// Blocks access to private IPs, localhost, and internal networks.
    /// <para/>
    /// This is the INITIAL-URL check (belt-and-suspenders) and delegates to the
    /// shared <see cref="SsrfUrlGuard"/> — a cheap, synchronous, never-throwing
    /// pre-check (scheme + IP-literal classification + blocked-hostname match). It
    /// deliberately does NOT resolve DNS: the definitive guard is the connect-time
    /// <see cref="SsrfConnectValidator"/> wired onto the L402 HTTP client in
    /// Program.cs, which validates the actual IP the socket connects to (closing the
    /// DNS-rebind window) and re-validates every auto-redirect hop. Removing the old
    /// blocking <c>Dns.GetHostAddresses</c> here also fixes the double-resolution
    /// and the unhandled <see cref="ArgumentOutOfRangeException"/> an overlong host
    /// used to throw. Error messages are generic — they never echo the internal host/IP.
    /// </summary>
    internal static string? ValidateUrl(string url) => SsrfUrlGuard.Validate(url);

    /// <summary>
    /// Requests user confirmation for L402 payments based on the approval level.
    /// </summary>
    private static async Task<bool> RequestL402ConfirmationAsync(
        McpServer? server,
        ApprovalCheckResult approvalResult,
        string url,
        CancellationToken cancellationToken)
    {
        // If no server or elicitation not supported, auto-deny for safety
        if (server?.ClientCapabilities?.Elicitation == null)
        {
            Console.Error.WriteLine($"[Lightning Enable] L402 payment up to {approvalResult.AmountUsd:C} requires confirmation but elicitation not supported by client");
            Console.Error.WriteLine("[Lightning Enable] For payments requiring confirmation, use a client that supports MCP elicitation");
            return false;
        }

        try
        {
            var urlDisplay = RedactUrl(url);

            if (approvalResult.Level == ApprovalLevel.FormConfirm)
            {
                // Form-based confirmation (in-band)
                var schema = new ElicitRequestParams.RequestSchema
                {
                    Properties =
                    {
                        ["approved"] = new ElicitRequestParams.BooleanSchema
                        {
                            Description = "Set to true to approve this L402 payment"
                        }
                    }
                };

                var response = await server.ElicitAsync(new ElicitRequestParams
                {
                    Message = $"L402 Payment Authorization\n\n" +
                              $"URL: {urlDisplay}\n" +
                              $"Max Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n\n" +
                              $"Authorize this L402 API payment?",
                    RequestedSchema = schema
                }, cancellationToken);

                if (response.Action == "accept" &&
                    response.Content?.TryGetValue("approved", out var approvedElement) == true)
                {
                    return approvedElement.ValueKind == JsonValueKind.True;
                }

                return false;
            }
            else if (approvalResult.Level == ApprovalLevel.UrlConfirm)
            {
                // URL-based confirmation (out-of-band) with amount verification
                var schema = new ElicitRequestParams.RequestSchema
                {
                    Properties =
                    {
                        ["confirmAmount"] = new ElicitRequestParams.StringSchema
                        {
                            Description = $"Enter '{approvalResult.AmountUsd:F2}' to confirm this payment"
                        }
                    }
                };

                var response = await server.ElicitAsync(new ElicitRequestParams
                {
                    Message = $"LARGE L402 PAYMENT - Verification Required\n\n" +
                              $"URL: {urlDisplay}\n" +
                              $"Max Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n\n" +
                              $"This is a significant API payment. Please verify:\n" +
                              $"- You initiated this API call\n" +
                              $"- You trust this endpoint\n" +
                              $"- The amount is acceptable\n\n" +
                              $"Type the payment amount in USD to confirm (e.g., {approvalResult.AmountUsd:F2}):",
                    RequestedSchema = schema
                }, cancellationToken);

                if (response.Action == "accept" &&
                    response.Content?.TryGetValue("confirmAmount", out var amountElement) == true)
                {
                    var enteredAmount = amountElement.GetString();
                    if (decimal.TryParse(enteredAmount?.Replace("$", "").Trim(), out var amount))
                    {
                        return Math.Abs(amount - approvalResult.AmountUsd) < 0.01m;
                    }
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] L402 elicitation failed: {ex.Message}");
            return false;
        }

        return false;
    }
}
