using System.ComponentModel;
using System.Text.Json;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// MCP tool for manually paying an L402 or MPP (Machine Payments Protocol) invoice.
/// Use this when you have received a 402 response and want to pay it manually
/// to get the authorization token for subsequent requests.
/// Supports both L402 (macaroon + preimage) and MPP (preimage only) protocols.
/// </summary>
[McpServerToolType]
public static class PayL402ChallengeTool
{
    /// <summary>
    /// Manually pays an L402 or MPP invoice and returns the authorization token.
    /// </summary>
    [McpServerTool(
        Name = "pay_l402_challenge",
        Title = "Pay L402 challenge",
        ReadOnly = false,
        Destructive = true)]
    [Description(
        "Pay an L402 or MPP invoice yourself and get the authorization token. Omit macaroon "
        + "for MPP; pass challengeHeader for a draft-00 Payment challenge.")]
    public static async Task<string> PayL402Challenge(
        [Description("BOLT11 invoice. Optional if challengeHeader carries one.")] string? invoice = null,
        [Description("Base64 macaroon from the challenge. Omit for MPP.")] string? macaroon = null,
        [Description("Max sats to pay")] int maxSats = 1000,
        [Description("Code the human reads off the server console (never returned to you). Omit to request one.")] string? confirmationNonce = null,
        [Description("Raw WWW-Authenticate value of a Payment-scheme challenge; draft-00 yields a single-use credential.")] string? challengeHeader = null,
        McpServer? server = null,
        IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null,
        IPriceService? priceService = null,
        IPaymentHistoryService? paymentHistory = null,
        CancellationToken cancellationToken = default)
    {
        if (l402Client == null)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "L402 HTTP client not available"
            });
        }

        // Modern draft-00 / Payment-scheme challenge handed in raw: parse it, take the
        // invoice from inside it, and (for modern) return a single-use Payment credential.
        MppClientChallenge? paymentChallenge = null;
        if (!string.IsNullOrWhiteSpace(challengeHeader))
        {
            paymentChallenge = MppClientChallenge.Parse(challengeHeader);
            if (paymentChallenge == null)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Could not parse challengeHeader as a Payment challenge. Expected the WWW-Authenticate value of a 'Payment' scheme challenge (method=\"lightning\")."
                });
            }

            if (!string.IsNullOrWhiteSpace(macaroon))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "challengeHeader is for Payment-scheme (MPP) challenges — a macaroon does not apply. For L402, pass invoice + macaroon instead."
                });
            }

            if (!string.IsNullOrWhiteSpace(invoice) &&
                !string.Equals(invoice.Trim(), paymentChallenge.Invoice, StringComparison.OrdinalIgnoreCase))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "The invoice argument does not match the invoice inside challengeHeader — refusing to pay. Omit invoice or pass the one from the challenge."
                });
            }

            if (paymentChallenge.IsModern && paymentChallenge.IsExpired())
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = $"Payment challenge expired at {paymentChallenge.Expires} — refusing to pay. Request a fresh challenge from the endpoint."
                });
            }

            invoice = paymentChallenge.Invoice;
        }

        if (string.IsNullOrWhiteSpace(invoice))
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "Invoice is required (pass invoice, or challengeHeader for a Payment-scheme challenge)"
            });
        }

        // Ambient payment intent for the wallet-seam receipt writer. "manual_payment"
        // matches what this flow has always recorded in payment history — the challenge
        // was handed to the tool directly, so no endpoint URL exists to record.
        using var receiptScope = PaymentReceiptScope.Begin("l402", context: "manual_payment");

        try
        {
            // Extract amount from invoice for budget checking
            var normalizedInvoice = invoice.Trim().ToLowerInvariant();
            var amountSats = Bolt11Parser.ExtractAmountSats(normalizedInvoice);

            // Refuse up front: an amountless or undecodable invoice has no amount to budget,
            // approve or confirm against. Checking a stand-in amount would mint a confirmation
            // code for a payment that L402HttpClient refuses anyway.
            if (amountSats == null || amountSats.Value <= 0)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Invoice has no amount specified, or is not a valid BOLT11 invoice (malformed or bad checksum). For security, only valid invoices with explicit amounts are supported."
                });
            }

            // Modern draft-00 sanity check: the declared amount must agree with the invoice.
            if (paymentChallenge?.IsModern == true &&
                long.TryParse(paymentChallenge.Amount, out var declaredSats) &&
                declaredSats != amountSats.Value)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = $"Payment challenge declares {declaredSats} sats but the invoice is for {amountSats.Value} sats — refusing to pay an inconsistent challenge."
                });
            }

            var budgetCheckAmount = amountSats.Value;

            // Check budget approval
            if (budgetService != null)
            {
                var approvalResult = await budgetService.CheckApprovalLevelAsync(budgetCheckAmount, cancellationToken);
                receiptScope.Policy = PaymentPolicy.Label(approvalResult.Level);

                if (approvalResult.Level == ApprovalLevel.Deny)
                {
                    paymentHistory?.RecordFailedPayment(
                        "l402-challenge",
                        "L402",
                        budgetCheckAmount,
                        approvalResult.DenialReason ?? "Budget limit exceeded",
                        normalizedInvoice);

                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        error = approvalResult.DenialReason,
                        budget = new
                        {
                            amountSats = budgetCheckAmount,
                            amountUsd = approvalResult.AmountUsd,
                            remainingSessionUsd = approvalResult.RemainingSessionBudgetUsd
                        }
                    });
                }

                // Handle confirmation requirements
                if (approvalResult.RequiresConfirmation)
                {
                    // Check if a confirmed nonce was provided
                    if (!string.IsNullOrWhiteSpace(confirmationNonce))
                    {
                        var confirmation = budgetService.ValidateAndConsumeConfirmation(confirmationNonce.Trim().ToUpperInvariant(), approvalResult.AmountSats, "pay_l402_challenge", normalizedInvoice);
                        if (confirmation == null)
                        {
                            return JsonSerializer.Serialize(new
                            {
                                success = false,
                                error = "Confirmation code is invalid, expired, already used, or does not match THIS " +
                                        "payment's amount, tool, and invoice. Codes are bound to the exact amount, tool, and " +
                                        "destination approved — a code cannot be redirected to a different invoice.",
                                message = "The code may have expired (codes are short-lived), been used already, or been issued for a " +
                                          "different amount/tool/invoice. Request a new confirmation by calling pay_l402_challenge without a confirmationNonce."
                            });
                        }

                        Console.Error.WriteLine($"[Lightning Enable] L402 challenge payment of {approvalResult.AmountUsd:C} confirmed by the operator's code");
                    }
                    else
                    {
                        // Try MCP elicitation first (most clients don't support this yet)
                        var elicitationConfirmed = await RequestL402ChallengeConfirmationAsync(
                            server,
                            approvalResult,
                            normalizedInvoice,
                            cancellationToken);

                        if (!elicitationConfirmed)
                        {
                            // Always fall back to nonce-based confirmation.
                            // MCP elicitation is unreliable — many clients (including Claude Code)
                            // report Elicitation capability but don't handle it correctly.
                            var invoicePrefix = normalizedInvoice.Substring(0, Math.Min(30, normalizedInvoice.Length)) + "...";

                            // OUT-OF-BAND CONFIRMATION: the code goes to the human on the CONFIGURED
                            // approval channel (stderr locally; webhook/file/refuse when hosted) and
                            // never into this result, so an injected agent can't self-approve.
                            var dispatch = await budgetService.RequestConfirmationAsync(new ConfirmationRequest
                            {
                                AmountSats = budgetCheckAmount,
                                AmountUsd = approvalResult.AmountUsd,
                                ToolName = "pay_l402_challenge",
                                Description = invoicePrefix,
                                Destination = normalizedInvoice,
                                Title = "L402 CHALLENGE PAYMENT CONFIRMATION REQUIRED",
                                Summary = $"pay_l402_challenge — {ConfirmationText.UsdText(approvalResult.AmountUsd)} ({budgetCheckAmount:N0} sats), " +
                                          $"invoice {invoicePrefix} — {ConfirmationText.ConsoleReason(ConfirmationText.Reason(approvalResult))}"
                            }, cancellationToken);

                            if (!dispatch.Delivered)
                            {
                                return JsonSerializer.Serialize(new
                                {
                                    success = false,
                                    requiresConfirmation = false,
                                    confirmationChannel = dispatch.ChannelName,
                                    error = dispatch.RefusalReason,
                                    message = "The payment was REFUSED, not queued for approval — no human can be asked for a " +
                                              "code on this server. Retrying will not help until the operator changes the configuration.",
                                    amount = new
                                    {
                                        sats = budgetCheckAmount,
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
                                error = "L402 challenge payment requires human confirmation",
                                message = $"This payment of {ConfirmationText.UsdText(approvalResult.AmountUsd)} ({budgetCheckAmount:N0} sats) " +
                                          $"{ConfirmationText.ReasonClause(ConfirmationText.Reason(approvalResult))}. " +
                                          $"A confirmation code was {dispatch.OperatorHint} — visible to the human operator, NOT to you. " +
                                          "Ask the human to read that code and give it to you.",
                                howToConfirm = "Ask the human operator for the confirmation code shown in the server console, then call " +
                                               "pay_l402_challenge(invoice=\"...\", macaroon=\"...\", confirmationNonce=\"<code-from-human>\").",
                                expiresInSeconds = dispatch.ExpiresInSeconds,
                                amount = new
                                {
                                    sats = budgetCheckAmount,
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
                    Console.Error.WriteLine($"[Lightning Enable] Auto-approved L402 challenge payment: {approvalResult.AmountUsd:C} ({budgetCheckAmount} sats)");
                }
            }

            var token = await l402Client.PayChallengeAsync(macaroon, normalizedInvoice, maxSats, cancellationToken);

            var isMpp = string.IsNullOrWhiteSpace(macaroon);
            var protocolName = isMpp ? "MPP" : "L402";

            // Budget recording and payment history are handled by L402HttpClient.PayChallengeAsync()

            // Best-effort: the challenge is paid; a price outage must not turn it into an error.
            var amountUsd = await PaidUsd.TryConvertAsync(priceService, budgetCheckAmount, cancellationToken);

            if (paymentChallenge?.IsModern == true)
            {
                // Modern draft-00: build the single-use Payment credential (byte-exact
                // challenge echo + lowercase preimage). Never cache or replay it.
                var credential = paymentChallenge.BuildModernCredential(token);

                return JsonSerializer.Serialize(new
                {
                    success = true,
                    l402Token = credential,
                    protocol = protocolName,
                    singleUse = true,
                    receipt_written = receiptScope.ReceiptWritten ?? false,
                    payment = new
                    {
                        amountSats = budgetCheckAmount,
                        amountUsd
                    },
                    usage = new
                    {
                        headerName = "Authorization",
                        headerValue = $"Payment {credential}",
                        protocol = protocolName,
                        description = "Single-use Payment credential — use it once on the retry to the same endpoint, then request a fresh challenge for any further calls"
                    }
                });
            }

            var headerValue = isMpp
                ? $"Payment method=\"lightning\", preimage=\"{token}\""
                : $"L402 {token}";

            return JsonSerializer.Serialize(new
            {
                success = true,
                l402Token = token,
                protocol = protocolName,
                receipt_written = receiptScope.ReceiptWritten ?? false,
                payment = new
                {
                    amountSats = budgetCheckAmount,
                    amountUsd
                },
                usage = new
                {
                    headerName = "Authorization",
                    headerValue,
                    protocol = protocolName,
                    description = "Include this header in subsequent requests to the same endpoint"
                }
            });
        }
        catch (Exception ex)
        {
            paymentHistory?.RecordFailedPayment(
                "l402-challenge",
                "L402",
                0,
                ex.Message,
                invoice);

            // PayChallengeAsync throws AFTER money moved on the pending and
            // settled-without-preimage paths — the seam has already written the
            // receipt there, so surface its outcome: null = nothing was paid,
            // true/false = money moved and the receipt did/didn't land.
            return JsonSerializer.Serialize(new
            {
                success = false,
                receipt_written = receiptScope.ReceiptWritten,
                error = ex.Message
            });
        }
    }

    /// <summary>
    /// Requests user confirmation for L402 challenge payments via MCP elicitation.
    /// </summary>
    private static async Task<bool> RequestL402ChallengeConfirmationAsync(
        McpServer? server,
        ApprovalCheckResult approvalResult,
        string invoice,
        CancellationToken cancellationToken)
    {
        if (server?.ClientCapabilities?.Elicitation == null)
        {
            Console.Error.WriteLine($"[Lightning Enable] L402 challenge payment of {approvalResult.AmountUsd:C} requires confirmation but elicitation not supported by client");
            return false;
        }

        try
        {
            var invoiceDisplay = invoice.Length > 40 ? invoice.Substring(0, 40) + "..." : invoice;

            if (approvalResult.Level == ApprovalLevel.FormConfirm)
            {
                var schema = new ElicitRequestParams.RequestSchema
                {
                    Properties =
                    {
                        ["approved"] = new ElicitRequestParams.BooleanSchema
                        {
                            Description = "Set to true to approve this L402 challenge payment"
                        }
                    }
                };

                var response = await server.ElicitAsync(new ElicitRequestParams
                {
                    Message = $"L402 Challenge Payment Confirmation\n\n" +
                              $"Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n" +
                              $"Invoice: {invoiceDisplay}\n\n" +
                              $"Authorize this L402 payment?",
                    RequestedSchema = schema
                }, cancellationToken);

                if (response.Action == "accept" &&
                    response.Content?.TryGetValue("approved", out var approvedElement) == true)
                {
                    return approvedElement.ValueKind == System.Text.Json.JsonValueKind.True;
                }

                return false;
            }
            else if (approvalResult.Level == ApprovalLevel.UrlConfirm)
            {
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
                              $"Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n" +
                              $"Invoice: {invoiceDisplay}\n\n" +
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
            Console.Error.WriteLine($"[Lightning Enable] L402 challenge elicitation failed: {ex.Message}");
            return false;
        }

        return false;
    }
}
