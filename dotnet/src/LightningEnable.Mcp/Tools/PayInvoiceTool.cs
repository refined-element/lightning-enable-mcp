using System.ComponentModel;
using System.Text.Json;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// MCP tool for paying any Lightning invoice directly.
/// Includes multi-tier approval based on payment amount.
/// </summary>
[McpServerToolType]
public static class PayInvoiceTool
{
    /// <summary>
    /// Pays a Lightning invoice directly using the configured wallet.
    /// Requires user confirmation for payments above configured thresholds.
    /// </summary>
    /// <param name="invoice">BOLT11 Lightning invoice string to pay.</param>
    /// <param name="confirmed">Set to true to confirm a payment that requires approval (for clients without elicitation support).</param>
    /// <param name="server">MCP server for elicitation.</param>
    /// <param name="walletService">Injected wallet service.</param>
    /// <param name="budgetService">Injected budget service.</param>
    /// <param name="priceService">Injected price service.</param>
    /// <param name="paymentHistory">Injected payment history service.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Payment result with preimage proof.</returns>
    [McpServerTool(
        Name = "pay_invoice",
        Title = "Pay Lightning invoice",
        ReadOnly = false,
        Destructive = true)]
    [Description("Pay a BOLT11 Lightning invoice directly and get the preimage as proof.")]
    public static async Task<string> PayInvoice(
        [Description("BOLT11 invoice to pay")] string invoice,
        [Description("Code the human reads off the server console (never returned to you). Omit to request one.")] string? confirmationNonce = null,
        McpServer? server = null,
        IWalletService? walletService = null,
        IBudgetService? budgetService = null,
        IPriceService? priceService = null,
        IPaymentHistoryService? paymentHistory = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(invoice))
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "Invoice is required"
            });
        }

        if (walletService == null)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = "Wallet service not available"
            });
        }

        if (!walletService.IsConfigured)
        {
            return JsonSerializer.Serialize(new
            {
                success = false,
                error = WalletMessages.NotConfiguredForPayment
            });
        }

        // Ambient payment intent: the durable receipts.jsonl line is written by the
        // wallet-seam decorator (ReceiptRecordingWalletService) when the payment
        // settles; this scope enriches it (policy) and carries back the honest
        // receipt_written signal for the tool result.
        using var receiptScope = PaymentReceiptScope.Begin("invoice");

        // Reservation handle for the atomic spend gate (set once we're about to pay).
        // Declared out here so the catch below can release it if the wallet call throws.
        string? reservationId = null;

        try
        {
            // Normalize invoice to lowercase
            var normalizedInvoice = invoice.Trim().ToLowerInvariant();

            // Basic validation
            if (!normalizedInvoice.StartsWith("lnbc") && !normalizedInvoice.StartsWith("lntb") && !normalizedInvoice.StartsWith("lnbcrt"))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Invalid invoice format. Must be a BOLT11 invoice starting with 'lnbc' (mainnet), 'lntb' (testnet), or 'lnbcrt' (regtest)"
                });
            }

            // Extract amount from invoice
            var amountSats = Bolt11Parser.ExtractAmountSats(normalizedInvoice);
            if (amountSats == null || amountSats.Value <= 0)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Invoice has no amount specified, or is not a valid BOLT11 invoice (malformed or bad checksum). For security, only valid invoices with explicit amounts are supported."
                });
            }

            // Check approval level
            if (budgetService != null)
            {
                var approvalResult = await budgetService.CheckApprovalLevelAsync(amountSats.Value, cancellationToken);
                receiptScope.Policy = PaymentPolicy.Label(approvalResult.Level);

                if (approvalResult.Level == ApprovalLevel.Deny)
                {
                    paymentHistory?.RecordFailedPayment(
                        "direct-invoice",
                        "PAY",
                        amountSats.Value,
                        approvalResult.DenialReason ?? "Budget limit exceeded",
                        normalizedInvoice);

                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        error = approvalResult.DenialReason,
                        budget = new
                        {
                            amountSats = amountSats.Value,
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
                        var confirmation = budgetService.ValidateAndConsumeConfirmation(confirmationNonce.Trim().ToUpperInvariant(), approvalResult.AmountSats, "pay_invoice", normalizedInvoice);
                        if (confirmation == null)
                        {
                            return JsonSerializer.Serialize(new
                            {
                                success = false,
                                error = "Confirmation code is invalid, expired, already used, or does not match THIS " +
                                        "payment's amount, tool, and invoice. Codes are bound to the exact amount, tool, and " +
                                        "destination approved — a code cannot be redirected to a different invoice.",
                                message = "The code may have expired (codes are short-lived), been used already, or been issued for a " +
                                          "different amount/tool/invoice. Request a new confirmation by calling pay_invoice without a confirmationNonce."
                            });
                        }

                        Console.Error.WriteLine($"[Lightning Enable] Payment of {approvalResult.AmountUsd:C} confirmed by the operator's code");
                    }
                    else
                    {
                        // Try MCP elicitation first (most clients don't support this yet)
                        var elicitationConfirmed = await RequestConfirmationAsync(
                            server,
                            approvalResult,
                            normalizedInvoice,
                            cancellationToken);

                        if (!elicitationConfirmed)
                        {
                            // Always fall back to nonce-based confirmation.
                            // MCP elicitation is unreliable — many clients (including Claude Code)
                            // report Elicitation capability but don't handle it correctly,
                            // causing payments to fail with no recovery path.
                            var invoicePrefix = normalizedInvoice.Substring(0, Math.Min(30, normalizedInvoice.Length)) + "...";

                            // OUT-OF-BAND CONFIRMATION: the code goes to the human on the
                            // CONFIGURED approval channel — stderr locally, a webhook or file on a
                            // hosted server, or nowhere at all when the channel is "refuse". On
                            // every channel it stays out of this tool result, so a prompt-injected
                            // agent cannot read its own code and self-approve.
                            var dispatch = await budgetService.RequestConfirmationAsync(new ConfirmationRequest
                            {
                                AmountSats = amountSats.Value,
                                AmountUsd = approvalResult.AmountUsd,
                                ToolName = "pay_invoice",
                                Description = invoicePrefix,
                                Destination = normalizedInvoice,
                                Title = "PAYMENT CONFIRMATION REQUIRED",
                                Summary = $"pay_invoice — {ConfirmationText.UsdText(approvalResult.AmountUsd)} ({amountSats.Value:N0} sats), " +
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
                                        sats = amountSats.Value,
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
                                error = "Payment requires human confirmation",
                                message = $"This payment of {ConfirmationText.UsdText(approvalResult.AmountUsd)} ({amountSats.Value:N0} sats) " +
                                          $"{ConfirmationText.ReasonClause(ConfirmationText.Reason(approvalResult))}. " +
                                          $"A confirmation code was {dispatch.OperatorHint} — visible to the human operator, NOT to you. " +
                                          "Ask the human to read that code and give it to you.",
                                howToConfirm = "Ask the human operator for the confirmation code shown in the server console, then call " +
                                               "pay_invoice(invoice=\"...\", confirmationNonce=\"<code-from-human>\").",
                                expiresInSeconds = dispatch.ExpiresInSeconds,
                                amount = new
                                {
                                    sats = amountSats.Value,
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
                    Console.Error.WriteLine($"[Lightning Enable] Auto-approved payment: {approvalResult.AmountUsd:C} ({amountSats.Value} sats)");
                }

                // Atomically reserve the amount against the session cap BEFORE calling the
                // wallet. This closes the check-then-pay race: a second concurrent payment
                // sees this reservation and is denied here instead of passing its own check
                // against the same pre-payment balance. Committed on settle/pending, released
                // on a proven hard failure.
                var reservation = await budgetService.TryReserveAsync(amountSats.Value, cancellationToken);
                if (!reservation.Success)
                {
                    paymentHistory?.RecordFailedPayment(
                        "direct-invoice",
                        "PAY",
                        amountSats.Value,
                        reservation.DenialReason ?? "Budget reservation failed",
                        normalizedInvoice);

                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        error = reservation.DenialReason,
                        budget = new
                        {
                            amountSats = amountSats.Value,
                            amountUsd = approvalResult.AmountUsd,
                            remainingSessionUsd = approvalResult.RemainingSessionBudgetUsd
                        }
                    });
                }
                reservationId = reservation.ReservationId;
            }

            // Pay the invoice
            var result = await walletService.PayInvoiceAsync(normalizedInvoice, cancellationToken);

            // IN FLIGHT: accepted but not settled — it may still fail. Reporting this as
            // success would have the agent proceed believing it paid; reporting it as a
            // plain failure would invite a retry that pays twice. Report it as pending.
            // The funds are committed, so count them against the budget — not counting
            // them would let an agent retry its way past its own limit.
            if (result.IsPending)
            {
                // In flight: funds are committed, so commit the reservation (do NOT release
                // — an accepted payment that may still settle must keep consuming budget).
                if (reservationId != null) budgetService?.CommitReservation(reservationId, amountSats.Value);
                budgetService?.RecordPaymentTime();
                // Record it as PENDING, not as a success. The tool result below says
                // success:false/status:pending — the audit trail must say the same thing,
                // or get_payment_history would report a settled payment for money that
                // may never arrive.
                paymentHistory?.RecordPayment(
                    "direct-invoice",
                    "PAY",
                    amountSats.Value,
                    normalizedInvoice,
                    null,
                    null,
                    null,
                    PaymentStatus.Pending,
                    "Payment has not settled yet — it may still succeed or fail." +
                    (string.IsNullOrEmpty(result.TrackingId) ? "" : $" Tracking ID: {result.TrackingId}"));

                // Best-effort: funds are committed; a price outage must not hide that.
                var pendingUsd = await PaidUsd.TryConvertAsync(priceService, amountSats.Value, cancellationToken);

                return JsonSerializer.Serialize(new
                {
                    success = false,
                    status = "pending",
                    trackingId = result.TrackingId,
                    receipt_written = receiptScope.ReceiptWritten ?? false,
                    error = "Payment has not settled yet — it may still succeed or fail.",
                    message = result.ErrorMessage ??
                              "The payment was accepted but has not settled. Do NOT treat it as paid and do " +
                              "NOT retry it — retrying may pay twice. Check its status with the provider " +
                              "using the tracking ID.",
                    errorCode = result.ErrorCode,
                    payment = new
                    {
                        amountSats = amountSats.Value,
                        amountUsd = pendingUsd,
                        invoice = normalizedInvoice.Substring(0, Math.Min(30, normalizedInvoice.Length)) + "..."
                    }
                });
            }

            if (!result.Success)
            {
                // Hard failure — the wallet proves no funds moved, so release the
                // reservation and free the budget it was holding.
                if (reservationId != null) budgetService?.ReleaseReservation(reservationId);

                paymentHistory?.RecordFailedPayment(
                    "direct-invoice",
                    "PAY",
                    amountSats.Value,
                    result.ErrorMessage ?? "Unknown error",
                    normalizedInvoice);

                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = result.ErrorMessage,
                    errorCode = result.ErrorCode
                });
            }

            // Record the payment — the money moved, so commit the reservation as spend.
            if (reservationId != null) budgetService?.CommitReservation(reservationId, amountSats.Value);
            budgetService?.RecordPaymentTime();
            paymentHistory?.RecordPayment(
                "direct-invoice",
                "PAY",
                amountSats.Value,
                normalizedInvoice,
                result.PreimageHex,
                null,
                200);

            // Best-effort: the invoice is paid; a price outage must not turn it into an error.
            var amountUsd = await PaidUsd.TryConvertAsync(priceService, amountSats.Value, cancellationToken);

            // Check if preimage is available (some wallets like OpenNode don't return it)
            if (!result.HasPreimage)
            {
                return JsonSerializer.Serialize(new
                {
                    success = true,
                    preimage = (string?)null,
                    trackingId = result.TrackingId,
                    receipt_written = receiptScope.ReceiptWritten ?? false,
                    message = "Payment successful",
                    warning = result.ErrorMessage ?? "Preimage not available from this wallet. L402 verification will not work.",
                    payment = new
                    {
                        amountSats = amountSats.Value,
                        amountUsd,
                        invoice = normalizedInvoice.Substring(0, Math.Min(30, normalizedInvoice.Length)) + "..."
                    }
                });
            }

            return JsonSerializer.Serialize(new
            {
                success = true,
                preimage = result.PreimageHex,
                receipt_written = receiptScope.ReceiptWritten ?? false,
                message = "Payment successful",
                payment = new
                {
                    amountSats = amountSats.Value,
                    amountUsd,
                    invoice = normalizedInvoice.Substring(0, Math.Min(30, normalizedInvoice.Length)) + "..."
                }
            });
        }
        catch (Exception ex)
        {
            // Release the reservation so a failed attempt doesn't strand budget. NOTE: an
            // exception raised AFTER the wallet accepted the payment is ambiguous — funds
            // may have moved. Releasing here preserves the pre-existing behavior (the old
            // code recorded no spend on exception); the durable operation ledger (follow-up
            // PR) is what resolves that ambiguity by marking the operation pending.
            if (reservationId != null) budgetService?.ReleaseReservation(reservationId);

            paymentHistory?.RecordFailedPayment(
                "direct-invoice",
                "PAY",
                0,
                ex.Message,
                invoice);

            return JsonSerializer.Serialize(new
            {
                success = false,
                error = ex.Message
            });
        }
    }

    /// <summary>
    /// Requests user confirmation based on the approval level.
    /// </summary>
    private static async Task<bool> RequestConfirmationAsync(
        McpServer? server,
        ApprovalCheckResult approvalResult,
        string invoice,
        CancellationToken cancellationToken)
    {
        // If no server or elicitation not supported, auto-deny for safety
        if (server?.ClientCapabilities?.Elicitation == null)
        {
            Console.Error.WriteLine($"[Lightning Enable] Payment of {approvalResult.AmountUsd:C} requires confirmation but elicitation not supported by client");
            Console.Error.WriteLine("[Lightning Enable] For payments requiring confirmation, use a client that supports MCP elicitation");
            return false;
        }

        try
        {
            if (approvalResult.Level == ApprovalLevel.FormConfirm)
            {
                // Form-based confirmation (in-band)
                var schema = new ElicitRequestParams.RequestSchema
                {
                    Properties =
                    {
                        ["approved"] = new ElicitRequestParams.BooleanSchema
                        {
                            Description = "Set to true to approve this payment"
                        }
                    }
                };

                var response = await server.ElicitAsync(new ElicitRequestParams
                {
                    Message = $"Payment Confirmation Required\n\n" +
                              $"Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n" +
                              $"Invoice: {invoice.Substring(0, Math.Min(40, invoice.Length))}...\n\n" +
                              $"Do you approve this payment?",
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
                // URL-based confirmation (out-of-band)
                // For now, we'll use form confirmation with a stronger message
                // In production, this would redirect to a secure confirmation page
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
                    Message = $"LARGE PAYMENT - Verification Required\n\n" +
                              $"Amount: {approvalResult.AmountUsd:C} ({approvalResult.AmountSats:N0} sats)\n" +
                              $"Invoice: {invoice.Substring(0, Math.Min(40, invoice.Length))}...\n\n" +
                              $"This is a significant payment. Please verify:\n" +
                              $"- You initiated this purchase\n" +
                              $"- The amount is correct\n" +
                              $"- You trust the recipient\n\n" +
                              $"Type the payment amount in USD to confirm (e.g., {approvalResult.AmountUsd:F2}):",
                    RequestedSchema = schema
                }, cancellationToken);

                if (response.Action == "accept" &&
                    response.Content?.TryGetValue("confirmAmount", out var amountElement) == true)
                {
                    var enteredAmount = amountElement.GetString();
                    // Accept if they entered the correct amount (with some tolerance for formatting)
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
            Console.Error.WriteLine($"[Lightning Enable] Elicitation failed: {ex.Message}");
            return false;
        }

        return false;
    }

}
