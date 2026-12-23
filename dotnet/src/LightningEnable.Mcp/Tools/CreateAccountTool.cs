using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// MCP tool for self-bootstrapping Lightning Enable signup.
///
/// An agent with a connected wallet calls this with an email; it activates a
/// Lightning Enable account via the L402 "Fast Lane" and stores the merchant API
/// key on the machine running the server (never in the tool result). It is an OUT-OF-THE-BOX tool: it requires NO Lightning Enable API key (it
/// CREATES one) — only a wallet that can pay the tiny activation fee (~100 sats).
///
/// The activation POST is routed through the existing <see cref="IL402HttpClient"/>
/// (which handles the 402 → pay → retry-with-Authorization flow) and gated through
/// <see cref="IBudgetService"/> exactly like pay_l402_challenge: above the
/// auto-approve threshold the tool returns requiresConfirmation and prints an
/// out-of-band code to the server console (stderr) that the human — not the model —
/// must relay back. On success the key is stored through <see cref="MerchantKeyStore"/>
/// (shared/credential-boundary.json): the config slot when free, else account-&lt;id&gt;.key
/// beside it; the result reports where (apiKeyStorage), never the key itself.
/// </summary>
[McpServerToolType]
public static class CreateAccountTool
{
    private const string SignupPath = "/api/signup/l402";
    private const string ConfigKey = "lightningEnableApiKey";
    private const string ToolName = "create_lightning_enable_account";

    // Reasonable email shape check (not RFC-perfect) — fail fast before minting an invoice.
    private static readonly Regex EmailRegex = new(
        @"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

    /// <summary>
    /// Activates a Lightning Enable account with a Lightning micropayment and stores the merchant API key.
    /// </summary>
    [McpServerTool(
        Name = ToolName,
        Title = "Create Lightning Enable account",
        ReadOnly = false,
        Destructive = true)]
    [Description(
        "Self-bootstrapping signup: pay a ~100-sat activation fee for a Lightning Enable "
        + "merchant API key. Needs only a wallet; the key is saved on the server, never shown.")]
    public static async Task<string> CreateLightningEnableAccount(
        [Description("Email to register")] string email,
        [Description("Max sats for the ~100-sat fee")] int maxSats = 1000,
        [Description("Code the human reads off the server console (never returned to you). Omit to request one.")] string? confirmationNonce = null,
        McpServer? server = null,
        IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null,
        IPaymentHistoryService? paymentHistory = null,
        IBudgetConfigurationService? configService = null,
        CancellationToken cancellationToken = default)
    {
        // Declared outside the try so the catch can report whether a durable receipt
        // landed when the client throws AFTER the activation fee settled.
        PaymentReceiptScope? receiptScope = null;
        // Every result built after the key exists passes through this: the literal key value
        // (and its JSON-escaped forms) never reaches a tool result, whatever carried it.
        var redactor = new SecretRedactor();
        try
        {
            // Validate email BEFORE minting any invoice.
            if (string.IsNullOrWhiteSpace(email))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Email is required to create a Lightning Enable account."
                });
            }

            email = email.Trim();
            if (!EmailRegex.IsMatch(email))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = $"'{email}' is not a valid email address. Provide a real email — the account and API key are tied to it."
                });
            }

            if (l402Client == null)
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "No wallet configured. Account activation pays a tiny Lightning fee (~100 sats), so a " +
                            "preimage-capable wallet (LND, NWC, or Strike) is required. Set LND_REST_HOST+LND_MACAROON_HEX, " +
                            "NWC_CONNECTION_STRING, or STRIKE_API_KEY."
                });
            }

            // Refuse before anything is paid when a new key could not be stored durably
            // (shared/credential-boundary.json "preflight"): after payment, a key that cannot be
            // saved means a dashboard recovery.
            var configPath = configService?.ConfigFilePath ?? DefaultConfigPath();
            var refusal = CredentialPreflight.Check(
                CredentialEnvironment.Get, Path.GetDirectoryName(Path.GetFullPath(configPath))!);
            if (refusal != null)
            {
                return JsonSerializer.Serialize(CredentialPreflight.ToJson(refusal, action: null), Indented);
            }

            var signupUrl = BuildSignupUrl();

            // Budget gating BEFORE payment (mirrors pay_l402_challenge / settle_agent_service).
            // We gate on maxSats (the ceiling) because the exact fee isn't known until the 402
            // challenge is minted inside FetchWithL402Async; the confirmation is bound to maxSats,
            // this tool, and the signup URL, so a code can't be redirected or reused.
            var (blocked, activationPolicy) = await FirstPartyPaymentGate.CheckAsync(
                new FirstPartyPaymentGateOptions
                {
                    ToolName = ToolName,
                    Destination = signupUrl,
                    MaxSats = maxSats,
                    Label = "Account activation",
                    Noun = "activation",
                    ConfirmationTitle = "ACCOUNT ACTIVATION CONFIRMATION REQUIRED",
                    ConfirmationDescription = $"activation for {email}",
                    ConfirmationSummary = approval =>
                        $"{ToolName} — {approval.AmountUsd:C} ({maxSats:N0} sats), email {email}",
                    HowToConfirm = "Ask the human operator for the confirmation code shown in the server console, then call " +
                                   "create_lightning_enable_account(email=\"...\", confirmationNonce=\"<code-from-human>\").",
                    ElicitationMessage = approval =>
                        "Lightning Enable Account Activation\n\n" +
                        $"Email: {email}\n" +
                        $"Fee: up to {approval.AmountUsd:C} ({approval.AmountSats:N0} sats)\n\n" +
                        "Authorize this activation payment?",
                    AutoApproveLogSuffix = $" for {email}"
                },
                confirmationNonce, server, budgetService, cancellationToken);
            if (blocked != null)
            {
                return blocked;
            }

            // Ambient payment intent: the durable receipt is written at the wallet seam
            // (ReceiptRecordingWalletService) when the activation fee is paid.
            receiptScope = PaymentReceiptScope.Begin(
                "l402", context: "l402_fastlane_signup", policy: activationPolicy);

            // Execute the L402 signup flow: POST {email} -> 402 -> pay -> retry POST.
            // Spend + payment history are recorded inside FetchWithL402Async (the client),
            // so the tool does NOT record again (avoids double-counting — same delegation
            // pattern as pay_l402_challenge).
            // This is the ONE POST in the paid-HTTP surface. It goes through the explicit,
            // internal first-party path (fixed operator-configured origin, never a tool
            // argument) — NOT the generic FetchWithL402Async, which is GET/HEAD only (A3).
            var body = JsonSerializer.Serialize(new { email });
            var fetch = await l402Client.PostFirstPartyAsync(
                signupUrl,
                body, // L402HttpClient sends it as application/json
                maxSats,
                cancellationToken);

            if (!fetch.Success)
            {
                // Scrub any credential-shaped tokens and cap the length — the L402 client's
                // error can embed the full (untruncated) server response body.
                // Contract redaction: sensitive members of any server body are redacted, then the
                // patterns (merchant-key shape included) run, and only then is the text cut.
                redactor.RegisterSensitive(fetch.Content);
                var scrubbedError = Scrub(fetch.ErrorMessage ?? "Account activation failed.", 200, redactor);

                // PAID BUT ACTIVATION FAILED — the activation fee left the wallet (or is in
                // flight) yet no account came back. Mirrors Python's paid-but-retry-failed
                // branch and this repo's own AccessL402ResourceTool.
                //
                // The spend is ALREADY recorded inside L402HttpClient, so — unlike Python,
                // where the tool records it — we must NOT record again here or the budget
                // double-counts. Budget accounting was never the gap: the AGENT-facing signal
                // was. Without `paid`/`amountSats` and an explicit do-not-retry, the agent
                // reads a retryable-sounding hint and pays the fee again on every attempt.
                //
                // This fires for EVERY failure status, not just 409: a duplicate email (409),
                // a pending payment, and a settled-without-preimage payment (both 402) all
                // spend real sats.
                //
                // Belt-and-braces: the wallet seam's receipt write is independent evidence of a
                // payment, so it counts even when the client reported no amount — then no amount
                // is claimed, only that a payment may have been taken.
                if (fetch.PaidAmountSats > 0 || receiptScope.ReceiptWritten != null)
                {
                    var amountKnown = fetch.PaidAmountSats > 0;
                    var paidRedirect = fetch.RedirectLocation != null;
                    return JsonSerializer.Serialize(new
                    {
                        success = false,
                        // The client's paid-redirect text tells the caller to retry with the
                        // returned token — this tool never returns the token, so replace it.
                        error = paidRedirect
                            ? "The account activation was paid, but the server answered with a redirect instead of " +
                              "returning the account. Do NOT pay again; contact support@lightningenable.com with the " +
                              "payment hash from your wallet's payment record."
                            : scrubbedError,
                        statusCode = fetch.StatusCode,
                        receipt_written = receiptScope.ReceiptWritten ?? false,
                        activation = amountKnown
                            ? (object)new { paid = true, amountSats = fetch.PaidAmountSats }
                            : new { paid = true },
                        warning = (amountKnown
                                      ? $"A payment of {fetch.PaidAmountSats:N0} sats was taken from your wallet"
                                      : "A payment may have been taken from your wallet") +
                                  " but account activation did not complete. Do NOT re-run this tool or you may pay the " +
                                  $"activation fee again — contact support@lightningenable.com with this email ({email}) to recover the account.",
                        hint = fetch.StatusCode switch
                        {
                            // Do NOT offer "service is unavailable" here — we know money moved and
                            // the server told us why. Suggesting an outage invites the retry loop.
                            409 => "This email already has a Lightning Enable account. The activation fee is charged before " +
                                   "the server checks for an existing account (it mints the challenge without a pre-check so " +
                                   "signup cannot be used to probe which emails are registered). Retrying with this email will " +
                                   "pay again and fail again. Sign in with the existing account, or use a different email.",
                            0 => "The payment went out, but the connection failed before the server's answer arrived, so the " +
                                 "account may or may not have been created. Do not re-pay; contact support with this email.",
                            _ when paidRedirect =>
                                "The activation fee was paid but the server redirected instead of returning the account. " +
                                "Do not re-pay; contact support with this email.",
                            // Do NOT say "check wallet balance" here — the wallet did its job and paid.
                            // That hint contradicts the client's own "do not retry it" guidance.
                            _ => "The activation fee was paid but the account did not activate — the payment may still be in " +
                                 "flight, or the wallet settled it without returning a preimage (L402 needs one to prove " +
                                 "payment). Check the payment status with your wallet provider; do not re-pay."
                        }
                    }, new JsonSerializerOptions { WriteIndented = true });
                }

                // Genuinely unpaid — the client bailed before spending anything (no wallet,
                // budget refusal, unparseable challenge). Here a retry after fixing the wallet
                // or config is the correct advice, and costs nothing.
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = scrubbedError,
                    statusCode = fetch.StatusCode,
                    activation = new
                    {
                        paid = false,
                        amountSats = 0
                    },
                    hint = fetch.StatusCode switch
                    {
                        402 => "The L402 activation challenge could not be completed and no payment was made. Check wallet " +
                               "balance and configuration.",
                        // No HTTP status: a transport or wallet error, not a server refusal. A
                        // wallet that timed out may still settle, so never say "no payment was made".
                        0 => FirstPartyPaymentGate.TransportErrorHint,
                        _ => "The signup endpoint returned an error before any payment was made. The email may already have " +
                             "an account, or the service is unavailable."
                    }
                });
            }

            // Parse the account payload the server returned after payment.
            JsonElement account;
            try
            {
                using var doc = JsonDocument.Parse(fetch.Content ?? "");
                account = doc.RootElement.Clone();
            }
            catch
            {
                // The fee was paid (fetch.Success implies the paid retry landed) — the
                // paid marker + receipt signal must survive even a garbled response body.
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Account activation paid but the server response was not valid JSON.",
                    receipt_written = fetch.PaidAmountSats > 0 ? (bool?)(receiptScope.ReceiptWritten ?? false) : null,
                    activation = new { paid = fetch.PaidAmountSats > 0, amountSats = fetch.PaidAmountSats }
                });
            }

            var apiKey = FirstPartyPaymentGate.GetString(account,"apiKey");
            if (string.IsNullOrEmpty(apiKey))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = "Account activation completed but no apiKey was returned by the server.",
                    receipt_written = fetch.PaidAmountSats > 0 ? (bool?)(receiptScope.ReceiptWritten ?? false) : null,
                    activation = new { paid = fetch.PaidAmountSats > 0, amountSats = fetch.PaidAmountSats }
                });
            }

            // Self-bootstrapping payoff: store the key (never returned) where the API-key-gated
            // producer/ASA tools find it. The one key-location rule shared with sell_url: the
            // config slot when it is empty or already this key, else account-<merchantId>.key
            // beside it. Another account's key is never overwritten.
            redactor.Add(apiKey);
            redactor.RegisterSensitive(fetch.Content);
            // The API sends merchantId as a JSON number; a string is accepted too. The result
            // carries the server's value as sent; the key file name uses its text.
            JsonNode? merchantId = null;
            string? merchantIdText = null;
            if (account.ValueKind == JsonValueKind.Object && account.TryGetProperty("merchantId", out var idElement))
            {
                if (idElement.ValueKind == JsonValueKind.String)
                {
                    merchantIdText = idElement.GetString();
                    merchantId = merchantIdText;
                }
                else if (idElement.ValueKind == JsonValueKind.Number)
                {
                    merchantIdText = idElement.GetRawText();
                    merchantId = JsonNode.Parse(merchantIdText);
                }
            }
            var accountEmail = FirstPartyPaymentGate.GetString(account, "email") ?? email;
            var dashboardUrl = FirstPartyPaymentGate.GetString(account, "dashboardUrl");
            var environmentKey = CredentialEnvironment.Get(CredentialEnvironment.ApiKey);
            var keyFile = MerchantKeyStore.AccountKeyFile(configPath, merchantIdText);
            var plan = MerchantKeyStore.Plan(configPath, keyFile, apiKey, environmentKey);
            var stored = MerchantKeyStore.Store(plan, configPath, keyFile, apiKey, environmentKey);

            var receiptWritten = fetch.PaidAmountSats > 0 ? (bool?)(receiptScope.ReceiptWritten ?? false) : null;
            var activation = new JsonObject
            {
                ["paid"] = fetch.PaidAmountSats > 0,
                ["amountSats"] = fetch.PaidAmountSats,
            };
            var inConfig = stored.Written && stored.Location == MerchantKeyStore.LocationConfig;
            var config = new JsonObject
            {
                ["written"] = inConfig,
                ["path"] = Path.GetFullPath(configPath),
                ["key"] = ConfigKey,
                ["error"] = inConfig
                    ? null
                    : plan.Location == MerchantKeyStore.LocationKeyFile
                        ? AnotherKeyConfigured
                        : stored.Written
                            ? "The config file could not be updated safely, so it was left as it was; the key was saved "
                              + "to apiKeyStorage.path instead."
                            : "Not written: see apiKeyStorage.error.",
            };

            if (!stored.Written)
            {
                // Paid, account created, key nowhere on disk. Never suggest paying again: the
                // account exists, and its key can be regenerated from the dashboard.
                var dashboard = string.IsNullOrWhiteSpace(dashboardUrl)
                    ? $"{FirstPartyOrigin.ResolveApiBaseUrl()}/dashboard"
                    : dashboardUrl;
                return Finish(redactor, new JsonObject
                {
                    ["success"] = false,
                    ["error"] = MerchantKeyNotSaved,
                    ["stage"] = MerchantKeyNotSavedStage,
                    ["paid"] = true,
                    ["accountCreated"] = true,
                    ["retryable"] = false,
                    ["recovery"] = new JsonObject
                    {
                        ["method"] = "dashboard",
                        ["dashboardUrl"] = dashboard,
                        ["instructions"] =
                            $"Sign in at {dashboard} with {accountEmail} (a sign-in link is emailed to that address), open "
                            + "Settings, and regenerate the API key. A person then sets the new key as "
                            + "LIGHTNING_ENABLE_API_KEY in the MCP server's environment (or lightningEnableApiKey in its "
                            + "config file) and restarts the server. The activation is already paid and the account "
                            + "exists: do not pay again, and do not call create_lightning_enable_account again for this email.",
                    },
                    ["receipt_written"] = receiptWritten,
                    ["merchantId"] = merchantId?.DeepClone(),
                    ["email"] = accountEmail,
                    ["activation"] = activation,
                    ["apiKeyStorage"] = MerchantKeyStore.ToJson(stored, includeReplacedRotatedKey: false),
                    ["config"] = config,
                    ["message"] = "Paid, and the Lightning Enable account was created, but the API key could not be "
                                  + "saved on the machine running the MCP server, and it is not shown here. Do not pay "
                                  + "again and do not run this tool again: recover the key from the dashboard as "
                                  + "described in recovery.instructions.",
                });
            }

            var note = KeyNote(stored);
            return Finish(redactor, new JsonObject
            {
                ["success"] = true,
                // Top level for consistency with every other payment tool's result shape.
                ["receipt_written"] = receiptWritten,
                ["merchantId"] = merchantId?.DeepClone(),
                ["email"] = accountEmail,
                ["planTier"] = FirstPartyPaymentGate.GetString(account, "planTier"),
                ["subscriptionStatus"] = FirstPartyPaymentGate.GetString(account, "subscriptionStatus"),
                ["trialEndsAt"] = FirstPartyPaymentGate.GetString(account, "trialEndsAt"),
                ["dashboardUrl"] = dashboardUrl,
                ["activation"] = activation,
                ["apiKeyStorage"] = MerchantKeyStore.ToJson(stored, includeReplacedRotatedKey: false),
                ["config"] = config,
                ["apiKeyNote"] = note,
                ["message"] = "Lightning Enable account activated. "
                              + (stored.Location == MerchantKeyStore.LocationKeyFile
                                  ? "This server keeps using the key it already has; the new account's key is stored "
                                    + "separately (see apiKeyNote)."
                                  : stored.Active
                                  ? "Restart the MCP server to unlock the producer and agent-marketplace tools "
                                    + "(l402_producer and agent-to-agent commerce tools). After the restart, l402_producer "
                                    + "action=configure_receive points payouts at your own wallet, and action=status shows "
                                    + "what is still missing."
                                  : "The new key is saved but not active; see apiKeyNote."),
            });
        }
        catch (Exception ex)
        {
            // Scrub credential-shaped tokens from the exception message before it
            // reaches the model — never let a key/secret leak into an error string.
            // receipt_written: null = nothing was paid; true/false = the activation fee
            // moved (the client can throw after settlement) and the receipt did/didn't land —
            // and then the result also carries activation.paid + a do-not-re-run warning.
            return redactor.Redact(FirstPartyPaymentGate.ExceptionResult(
                $"Error creating Lightning Enable account: {Scrub(ex.Message, 200, redactor)}",
                receiptScope,
                $"this email ({email}) and the time of this call"));
        }
        finally
        {
            receiptScope?.Dispose();
        }
    }

    // Credential-shaped token patterns to redact from model-visible error strings
    // (mirrors the Python sanitize_error set; plus the le_live_/le_test_ API key shape).
    private static readonly Regex[] CredentialPatterns =
    {
        new(@"Bearer\s+\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"shpat_\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"sk_live_\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"sk_test_\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"le_(?:live|test)_\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    /// <summary>
    /// Redacts credential-shaped tokens and caps length so a server error body /
    /// exception message can never leak a key into a model-visible error string.
    /// </summary>
    internal static string Scrub(string? message, int maxLen = 200) => Scrub(message, maxLen, null);

    /// <summary>
    /// Redacts the registered literal values (when <paramref name="redactor"/> is given), the
    /// credential-shaped tokens and anything shaped like a merchant key, THEN caps the length:
    /// truncating first could cut a key in two and leave a fragment no pattern recognises.
    /// </summary>
    internal static string Scrub(string? message, int maxLen, SecretRedactor? redactor)
    {
        if (string.IsNullOrEmpty(message))
            return string.Empty;

        var scrubbed = redactor?.Redact(message) ?? message;
        foreach (var pattern in CredentialPatterns)
            scrubbed = pattern.Replace(scrubbed, "[REDACTED]");
        scrubbed = CredentialRedaction.ScrubKeys(scrubbed);

        if (scrubbed.Length > maxLen)
            scrubbed = scrubbed.Substring(0, maxLen) + "...";

        return scrubbed;
    }

    // Same operator-configured origin the client's first-party POST path validates against.
    private static string BuildSignupUrl() => $"{FirstPartyOrigin.ResolveApiBaseUrl()}{SignupPath}";

    private static string DefaultConfigPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".lightning-enable",
        "config.json");

    internal const string AnotherKeyConfigured =
        "another account's API key is configured on this server; it was left in place";

    internal const string MerchantKeyNotSaved = "api_key_not_saved";
    internal const string MerchantKeyNotSavedStage = "key_storage";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string Finish(SecretRedactor redactor, JsonObject result) =>
        redactor.Redact(result.ToJsonString(Indented));

    /// <summary>Where the key is, said to a person; never the key, never "read the file" to an agent.</summary>
    private const string PersonOpensTheFile =
        "If a person needs the key itself, they open that file on the MCP server's machine themselves; do not read it "
        + "into this conversation.";

    private static string KeyNote(KeyStorage stored)
    {
        const string lead = "The API key is not shown in this conversation. ";
        if (stored.Location == MerchantKeyStore.LocationConfig)
        {
            return lead + $"It is saved in {stored.Path} (as {ConfigKey}) on the machine running the MCP server, "
                   + (stored.Active
                       ? "and it is the active key once the server restarts. "
                       : $"but it is not active: {CredentialEnvironment.ApiKey} in the server's environment names another "
                         + "key and wins. To use this account, a person replaces that variable's value and restarts the server. ")
                   + PersonOpensTheFile;
        }
        return lead + "Another account's key is already configured, so this one was saved separately in "
               + $"{stored.Path} on the machine running the MCP server, readable only by the account that runs it. It is "
               + "not active: the configured key still is. To manage this account, a person opens that file on that "
               + $"machine, sets {CredentialEnvironment.ApiKey} (or {ConfigKey} in the config file) to its contents, and "
               + "restarts the server. " + PersonOpensTheFile;
    }
}
