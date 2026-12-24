using System.ComponentModel;
using System.Globalization;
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
    public static Task<string> CreateLightningEnableAccount(
        [Description("Email to register")] string email,
        [Description("Max sats for the ~100-sat fee")] int maxSats = 1000,
        [Description("Code the human reads off the server console (never returned to you). Omit to request one.")] string? confirmationNonce = null,
        McpServer? server = null,
        IL402HttpClient? l402Client = null,
        IBudgetService? budgetService = null,
        IPaymentHistoryService? paymentHistory = null,
        IBudgetConfigurationService? configService = null,
        ISignupClient? signupClient = null,
        IOperationLedger? operationLedger = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(email, maxSats, confirmationNonce, server, l402Client, budgetService, paymentHistory, configService,
            signupClient, operationLedger, SignupOptions.Default, cancellationToken);

    /// <summary>Process-wide gate per state file (the cross-process lock is <see cref="ClaimLock"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Locks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The signup, one step at a time (contract <c>signupState</c>): the 402 is saved before the
    /// wallet is asked, <c>paying</c> right before it, the preimage right after it, and the key
    /// fingerprint before the key write. A later call for the same API URL and email resumes from
    /// the file and never pays a second fee while it says paying, paid or done.
    /// </summary>
    internal static async Task<string> RunAsync(
        string email, int maxSats, string? confirmationNonce, McpServer? server, IL402HttpClient? l402Client,
        IBudgetService? budgetService, IPaymentHistoryService? paymentHistory, IBudgetConfigurationService? configService,
        ISignupClient? signupClient, IOperationLedger? operationLedger, SignupOptions? options,
        CancellationToken cancellationToken)
    {
        options ??= SignupOptions.Default;
        // Every result passes through this: the literal key value (and its JSON-escaped forms),
        // the macaroon and the preimage never reach a tool result, whatever carried them.
        var redactor = new SecretRedactor();
        Ctx? ctx = null;
        SemaphoreSlim? gate = null;
        IDisposable? fileLock = null;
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

            email = SignupState.AsciiTrim(email);
            if (!EmailRegex.IsMatch(email))
            {
                return JsonSerializer.Serialize(new
                {
                    success = false,
                    error = $"'{email}' is not a valid email address. Provide a real email — the account and API key are tied to it."
                });
            }

            // Contract signupState.order: the wallet and client checks come AFTER the saved state is
            // loaded (RunLockedAsync), so a paid state retries without a wallet and a done state
            // answers already_activated without one.
            var configPath = options.ConfigPath ?? configService?.ConfigFilePath ?? DefaultConfigPath();
            // Contract signupState.hash: the same environment-variable handling in both ports.
            var apiUrl = SignupState.ApiUrlFromEnvironment(Environment.GetEnvironmentVariable("LIGHTNING_ENABLE_API_URL"));
            var stateDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, "signup");
            ctx = new Ctx
            {
                Email = email,
                NormalizedEmail = SignupState.NormalizeEmail(email),
                ApiUrl = apiUrl,
                SignupUrl = signupClient?.SignupUrl ?? BuildSignupUrl(),
                ConfigPath = configPath,
                StateDirectory = stateDir,
                MaxSats = maxSats,
                ConfirmationNonce = confirmationNonce,
                Server = server,
                L402Client = l402Client,
                BudgetService = budgetService,
                SignupClient = signupClient,
                Ledger = operationLedger,
                Options = options,
                Redactor = redactor,
            };

            // The cross-process signup lock (contract signupState.lock = claimLock), held for the
            // whole call, so two server processes never pay or replay one signup at once.
            var statePath = Path.GetFullPath(Path.Combine(stateDir, SignupState.FileNameFor(apiUrl, ctx.NormalizedEmail)));
            var processLock = (options.ProcessLocks ?? Locks).GetOrAdd(statePath, _ => new SemaphoreSlim(1, 1));
            await processLock.WaitAsync(cancellationToken);
            gate = processLock;
            try
            {
                fileLock = await ClaimLock.AcquireAsync(statePath, options.LockTimeout, cancellationToken);
            }
            catch (ConfigLockTimeoutException)
            {
                return Finish(redactor, SignupBusy());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Finish(redactor, SignupLockFailed(ctx, ex));
            }

            using (TokenDeadline.UseClock(options.UtcNow))
                return Finish(redactor, await RunLockedAsync(ctx, cancellationToken));
        }
        catch (Exception ex)
        {
            // Whatever escaped, the saved state says whether money may have moved.
            var safe = Scrub(ex.Message, 200, redactor);
            var saved = ctx == null ? null : SignupState.Load(ctx.StateDirectory, ctx.ApiUrl, ctx.NormalizedEmail, out _);
            if (saved != null)
            {
                redactor.Add(saved.Macaroon);
                redactor.Add(saved.Preimage);
            }
            using var clock = TokenDeadline.UseClock(options.UtcNow);
            if (ctx != null && saved?.Phase == SignupState.Paid)
                return Finish(redactor, PaidRetryable(saved, ctx, "signup_failed", 0, null,
                    $"create_lightning_enable_account stopped after the activation fee was paid: {safe}"));
            if (ctx != null && saved?.Phase == SignupState.Paying)
                return Finish(redactor, Unknown(saved, ctx, StoppedAtPaymentStep));
            if (ctx != null && saved?.Phase == SignupState.Done)
                return Finish(redactor, AlreadyActivated(saved, ctx));
            // receipt_written: null = nothing was paid; true/false = a payment was observed.
            return redactor.Redact(FirstPartyPaymentGate.ExceptionResult(
                $"Error creating Lightning Enable account: {safe}",
                ctx?.ReceiptScope,
                $"this email ({email}) and the time of this call"));
        }
        finally
        {
            ctx?.ReceiptScope?.Dispose();
            fileLock?.Dispose();
            gate?.Release();
        }
    }

    private static async Task<JsonObject> RunLockedAsync(Ctx ctx, CancellationToken ct)
    {
        // ── Resume: the saved state for this API URL and email decides. ─────────────────
        var saved = SignupState.Load(ctx.StateDirectory, ctx.ApiUrl, ctx.NormalizedEmail, out var unreadable);
        if (unreadable)
            return StateUnreadable(ctx);
        if (saved != null)
        {
            // Contract signupState.secrets: registered as soon as they are loaded.
            ctx.Redactor.Add(saved.Macaroon);
            ctx.Redactor.Add(saved.Preimage);
            switch (saved.Phase)
            {
                case SignupState.Done:
                    return AlreadyActivated(saved, ctx);
                case SignupState.Paid:
                    // Contract phases.paid: before the saved token is sent, a key this signup recorded
                    // (keySha256 or pendingKeySha256) that is on disk finishes the signup locally.
                    if (FindStoredKey(saved, ctx) is { } onDisk)
                        return FinishWithStoredKey(saved, ctx, onDisk);
                    if (ctx.SignupClient == null)
                        return NoSignupClient(paid: true);
                    if (PaidStateNotWritable(saved, ctx) is { } notWritable)
                        return notWritable;
                    return await RedeemAsync(saved, ctx, resumed: true, ct);
                case SignupState.Paying:
                    // Contract phases.paying: a wallet that can report on the payment hash is asked first.
                    var looked = await PaymentLookup.AskAsync(ctx.L402Client, saved.PaymentHash, ct);
                    if (looked.Status == PaymentLookupStatus.Settled)
                        return await PaidFromWalletAsync(saved, ctx, looked.Preimage!, ct);
                    if (looked.Status == PaymentLookupStatus.Unknown)
                        return Unknown(saved, ctx, WalletLookupUnclear);
                    // Never deleted, replaced, expired or stepped back, and never a new invoice. Only a
                    // ledger read from disk that never saw the saved invoice, with that invoice
                    // unexpired, lets this call pay THAT SAME invoice (the state stays paying).
                    var ledgerSays = ReadLedger(ctx.Ledger, saved.Invoice);
                    if (ledgerSays == LedgerVerdict.NeverSubmitted && !saved.InvoiceExpired(ctx.Options.UtcNow()))
                        return await GateThenPayAsync(saved, ctx, ct);
                    return Unknown(saved, ctx, LedgerDetail(ledgerSays));
                default:
                    if (!saved.IsExpired(ctx.Options.UtcNow()))
                        return await GateThenPayAsync(saved, ctx, ct);
                    saved.Delete(); // a challenge the wallet never saw, and expired: worth nothing
                    break;
            }
        }

        // ── Fresh: refusals before anything is requested or paid. ────────────────────────
        if (ctx.L402Client == null)
            return NoWallet();
        if (ctx.SignupClient == null)
            return NoSignupClient(paid: false);
        if (Preflight(ctx) is { } refusal)
            return refusal;
        if (await Gate(ctx, ct) is { } blocked)
            return blocked;

        // ── The 402. ───────────────────────────────────────────────────────────────────
        ClaimHttpResponse response;
        try
        {
            response = await ctx.SignupClient!.PostAsync(Body(ctx), null, ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            // No answer to the first request: nothing was invoiced, nothing paid.
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = "network_error",
                ["stage"] = "signup_request",
                ["message"] = Scrub($"Request failed: {ex.Message}", 200, ctx.Redactor),
                ["statusCode"] = 0,
                ["paid"] = false,
                ["paidThisCall"] = false,
                ["activation"] = new JsonObject { ["paid"] = false, ["amountSats"] = 0 },
                // Contract firstRequestFailure: no 402 arrived, so nothing was invoiced.
                ["hint"] = "The signup endpoint could not be reached, so nothing was requested or paid. Check the "
                           + "network connection and LIGHTNING_ENABLE_API_URL, then call create_lightning_enable_account "
                           + "again.",
            };
        }
        ctx.Redactor.RegisterSensitive(response.Body);
        if (response.Status == 402)
        {
            var challenge = ParseObject(response.Body);
            var invoice = GetString(challenge?["invoice"]);
            var macaroon = GetString(challenge?["macaroon"]);
            if (string.IsNullOrEmpty(invoice) || string.IsNullOrEmpty(macaroon))
                return UnpaidFailure(ctx, response, "The signup answered 402 without an invoice and macaroon.");

            var invoiceSats = Bolt11Parser.ExtractAmountSats(invoice) ?? 0;
            var state = new SignupState(ctx.StateDirectory, ctx.ApiUrl, ctx.NormalizedEmail)
            {
                PaymentHash = GetString(challenge!["paymentHash"]),
                ExpiresAt = GetString(challenge["expiresAt"]) ?? challenge["expiresAt"]?.ToString(),
                // The paid token's own deadline when the server states it; never derived from expiresAt.
                TokenExpiresAt = TokenDeadline.Normalize(GetString(challenge["tokenExpiresAt"])),
                PriceSats = invoiceSats > 0 ? invoiceSats : GetLong(challenge["priceSats"]),
                Phase = SignupState.Challenge,
                Invoice = invoice,
                Macaroon = macaroon,
                ChallengedAt = ctx.Options.UtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            };
            state.Save(); // before paying: a crash from here on is recoverable
            return await PayAsync(state, ctx, ct);
        }

        if (response.Status is >= 200 and < 300)
        {
            // Nothing was paid: the server answered without asking for the fee.
            var account = ParseObject(response.Body);
            var apiKey = GetString(account?["apiKey"]);
            if (account == null || string.IsNullOrEmpty(apiKey))
            {
                // Contract keyNotReturned: with nothing paid this is an ordinary error, no phase.
                return new JsonObject
                {
                    ["success"] = false,
                    ["error"] = "signup_no_key",
                    ["stage"] = "signup_request",
                    ["message"] = "The signup endpoint answered without an API key and without asking for the "
                                  + "activation fee. Nothing was paid.",
                    ["statusCode"] = response.Status,
                    ["paid"] = false,
                    ["paidThisCall"] = false,
                    ["activation"] = new JsonObject { ["paid"] = false, ["amountSats"] = 0 },
                };
            }
            return StoreKey(null, account, apiKey, ctx, paidThisCall: false);
        }

        return UnpaidFailure(ctx, response, null);
    }

    /// <summary>
    /// Contract signupState.resultParity.paidStateStorage: a paid state is resumed in a
    /// non-durable deployment, but not into a directory that cannot be written (the token is not
    /// sent: the key it would issue could not be stored).
    /// </summary>
    private static JsonObject? PaidStateNotWritable(SignupState state, Ctx ctx)
    {
        var refusal = CredentialPreflight.CheckWritable(
            Path.GetDirectoryName(Path.GetFullPath(ctx.ConfigPath))!, ctx.StateDirectory);
        if (refusal == null) return null;
        var result = CredentialPreflight.ToJson(refusal, action: null);
        result["paid"] = true;
        result["paidThisCall"] = false;
        result["retryable"] = true;
        result["message"] = $"The activation fee is already paid, but the MCP server cannot write to {refusal.Directory}, "
                            + "so the paid token was not sent: the API key it would issue could not be stored. Do not "
                            + "pay again. A person can fix that directory's permissions on the machine running the MCP "
                            + "server; then call create_lightning_enable_account again with the same email promptly "
                            + "(see recovery.retryDeadlineNote).";
        result["recovery"] = RecoveryBlock(state, ctx);
        return result;
    }

    /// <summary>
    /// A resumed challenge (or a paying state the ledger proves unsubmitted): the same refusals
    /// and approval as a fresh call, then the payment of the SAVED invoice.
    /// </summary>
    private static async Task<JsonObject> GateThenPayAsync(SignupState state, Ctx ctx, CancellationToken ct)
    {
        if (ctx.L402Client == null)
            return NoWallet();
        if (ctx.SignupClient == null)
            return NoSignupClient(paid: false);
        if (Preflight(ctx, paying: state.Phase == SignupState.Paying) is { } refusal)
            return refusal;
        if (await Gate(ctx, ct) is { } blocked)
        {
            // Contract phases.paying: a resumed paying state refused by the budget before the wallet
            // is asked answers payment_refused (paid false, retryable true, same saved invoice next time).
            if (state.Phase == SignupState.Paying && blocked.ContainsKey("budget"))
                return PaymentRefused(GetString(blocked["error"]) ?? "Denied by budget policy.", ctx,
                    budget: blocked["budget"]?.DeepClone());
            return blocked;
        }
        // An approval can take long: a paying state whose invoice expired meanwhile pays nothing.
        if (state.Phase == SignupState.Paying && state.InvoiceExpired(ctx.Options.UtcNow()))
            return Unknown(state, ctx, SavedInvoiceExpired);
        return await PayAsync(state, ctx, ct);
    }

    /// <summary>No spending wallet: nothing requested or paid (a saved paying state is kept).</summary>
    private static JsonObject NoWallet() => new()
    {
        ["success"] = false,
        ["error"] = "No wallet configured. Account activation pays a tiny Lightning fee (~100 sats), so a "
                    + "preimage-capable wallet (LND, NWC, or Strike) is required. Set LND_REST_HOST+LND_MACAROON_HEX, "
                    + "NWC_CONNECTION_STRING, or STRIKE_API_KEY.",
    };

    private static JsonObject NoSignupClient(bool paid) => new()
    {
        ["success"] = false,
        ["error"] = paid
            ? "The signup client is not available on this server, so the paid signup could not be retried. Nothing "
              + "was paid again; call create_lightning_enable_account again with the same email once it is."
            : "The signup client is not available on this server. Nothing was sent or paid.",
    };

    /// <summary>The maxSats ceiling, checked before the state becomes paying.</summary>
    private static JsonObject? AmountRefusal(SignupState state, Ctx ctx)
    {
        // Only a readable amount above the ceiling; anything else is left to the wallet client.
        var sats = Bolt11Parser.ExtractAmountSats(state.Invoice ?? string.Empty);
        if (sats is not > 0 || sats <= ctx.MaxSats) return null;
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = "payment_refused",
            ["stage"] = "payment",
            ["message"] = $"The activation invoice asks for {sats:N0} sats, more than maxSats ({ctx.MaxSats:N0}). Nothing was paid.",
            ["statusCode"] = 402,
            ["paid"] = false,
            ["paidThisCall"] = false,
            ["activation"] = new JsonObject { ["paid"] = false, ["amountSats"] = 0 },
            ["hint"] = "Call create_lightning_enable_account again with the same email and a maxSats at least the "
                       + "invoice amount: it reuses the saved challenge while it is valid.",
        };
    }

    private static async Task<JsonObject> PayAsync(SignupState state, Ctx ctx, CancellationToken ct)
    {
        // Refusals the wallet client would raise before paying, checked while the state can still
        // be a challenge (a paying state is never stepped back).
        if (state.Phase == SignupState.Challenge && AmountRefusal(state, ctx) is { } amountRefusal)
            return amountRefusal;
        var movedFromChallenge = state.Phase == SignupState.Challenge;
        state.Phase = SignupState.Paying;
        state.Save(); // immediately before the wallet is asked
        ctx.Options.CrashPoint?.Invoke("paying_saved");

        // Ambient payment intent: the durable receipt is written at the wallet seam
        // (ReceiptRecordingWalletService). The client reserves against the budget, pays, commits
        // the spend and records the history entry, exactly once.
        ctx.ReceiptScope ??= PaymentReceiptScope.Begin("l402", context: "l402_fastlane_signup", policy: ctx.Policy);
        string token;
        try
        {
            ctx.WalletAsked = true;
            token = await ctx.L402Client!.PayChallengeAsync(state.Macaroon, state.Invoice!, ctx.MaxSats, ct);
        }
        catch (Exception ex)
        {
            var detail = Scrub(ex.Message, 300, ctx.Redactor);
            // Money left the wallet (or is in flight) without a proof: the wallet seam wrote a receipt.
            if (ctx.ReceiptScope.ReceiptWritten != null)
                return PaymentUnproven(state, ctx, detail);
            var preWallet = IsKnownPreWalletRefusal(ex);
            // Round 9 (smoke 7, A4): the idempotent wallet could not read the ledger, so it refused
            // before asking the wallet. Nothing before this call could have paid an invoice that was
            // still in challenge, so for a state THIS call moved that refusal is pre-wallet too. A
            // resumed paying state keeps the read rule (operationLedger.read): payment_state_unknown.
            var ledgerUnreadable = IsLedgerUnreadableRefusal(ex);
            // Round 8 H2: a state THIS call moved from challenge, refused before the wallet was asked,
            // goes back to challenge (the wallet never saw the invoice, so it may expire and be
            // replaced), without consulting the ledger: payment_refused, never payment_state_unknown.
            if ((preWallet || ledgerUnreadable) && movedFromChallenge)
            {
                state.Phase = SignupState.Challenge;
                try
                {
                    state.Save(allowDowngradeFromPaying: true);
                }
                catch (Exception saveEx) when (saveEx is IOException or UnauthorizedAccessException
                                                   or InvalidOperationException)
                {
                    // Left paying: the next call follows the paying rule (the ledger has no record).
                    state.Phase = SignupState.Paying;
                }
                return PaymentRefused(detail, ctx, ledgerWriteFailed: IsLedgerWriteRefusal(ex.Message),
                    steppedBack: state.Phase == SignupState.Challenge, ledgerUnreadable: ledgerUnreadable);
            }
            // Anything not provably refused before the wallet is ambiguous: keep 'paying'.
            if (!preWallet || ProducerSellUrl.LedgerKnows(ctx.Ledger, state.Invoice))
                return Unknown(state, ctx, AfterPayDetail(ex.Message, preWallet));

            // A RESUMED paying state refused before the wallet was asked stays paying (contract
            // phases.paying): the next call pays this same invoice once the ledger shows it was never submitted.
            return PaymentRefused(detail, ctx, ledgerWriteFailed: IsLedgerWriteRefusal(ex.Message));
        }

        var prefix = state.Macaroon + ":";
        state.Preimage = token.StartsWith(prefix, StringComparison.Ordinal)
            ? token[prefix.Length..]
            : token[(token.LastIndexOf(':') + 1)..];
        state.Phase = SignupState.Paid;
        ctx.PaidThisCall = true;
        ctx.Redactor.Add(state.Preimage);
        try
        {
            state.Save(); // the preimage first, before the retry can fail
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Contract resultParity.paidSaveFailed: the retry is still sent with the in-memory token.
            ctx.ProofNotSaved = Scrub(ex.Message, 200, ctx.Redactor);
        }
        ctx.Options.CrashPoint?.Invoke("paid_saved");
        return await RedeemAsync(state, ctx, resumed: false, ct);
    }

    // ── payment_state_unknown `detail`: one fixed sentence per verdict (smoke 6 ruling), never text
    // the wallet or an exception supplied. Shared with sell_url and copied by the Python server. ──

    /// <summary>The wallet lookup answered neither settled nor failed.</summary>
    internal const string WalletLookupUnclear =
        "The wallet was asked about this payment hash and reported it as neither settled nor failed (it may still be "
        + "in flight).";

    /// <summary>This call asked the wallet to pay and got no clear outcome.</summary>
    internal const string WalletOutcomeUnclear =
        "The wallet was asked to pay the saved invoice and did not report a clear outcome (the payment may have been "
        + "made or may still be in flight).";

    /// <summary>The ledger, read from disk, records the saved invoice as submitted.</summary>
    internal const string LedgerRecordsSubmission =
        "The operation ledger records that the saved invoice was submitted to the wallet.";

    /// <summary>The ledger could not be read (contract operationLedger.read).</summary>
    internal const string LedgerUnreadable =
        "The operation ledger could not be read, so whether the saved invoice was submitted to the wallet is unknown.";

    /// <summary>No ledger is available to this call.</summary>
    internal const string NoLedger =
        "No operation ledger is available to show that the saved invoice never reached the wallet.";

    /// <summary>The ledger shows no submission, but the saved invoice has expired.</summary>
    internal const string SavedInvoiceExpired =
        "The saved invoice has expired, and no new invoice is requested while a payment may be in flight.";

    /// <summary>Something escaped after the state reached the payment step.</summary>
    internal const string StoppedAtPaymentStep =
        "The call stopped unexpectedly after the state reached the payment step.";

    /// <summary>
    /// The fixed detail after this call's pay attempt did not succeed and was not provably refused
    /// before the wallet: an unreadable ledger, a ledger that records the invoice, or the wallet.
    /// </summary>
    internal static string AfterPayDetail(string? error, bool knownPreWalletRefusal) =>
        error != null && error.Contains(IdempotentWalletService.LedgerUnreadableRefusalPrefix, StringComparison.Ordinal)
            ? LedgerUnreadable
            : knownPreWalletRefusal ? LedgerRecordsSubmission : WalletOutcomeUnclear;

    internal enum LedgerVerdict { NoLedger, Unreadable, Submitted, NeverSubmitted }

    /// <summary>The ledger rule's reading, from disk (contract phases.paying and operationLedger.read).</summary>
    internal static LedgerVerdict ReadLedger(IOperationLedger? ledger, string? invoice)
    {
        if (ledger == null || string.IsNullOrEmpty(invoice)) return LedgerVerdict.NoLedger;
        try
        {
            return ledger.LookupDurable(IdempotentWalletService.DeriveOperationId(invoice)) != null
                ? LedgerVerdict.Submitted
                : LedgerVerdict.NeverSubmitted;
        }
        catch (OperationLedgerUnreadableException)
        {
            return LedgerVerdict.Unreadable;
        }
    }

    /// <summary>The fixed detail for a ledger reading that does not allow paying.</summary>
    internal static string LedgerDetail(LedgerVerdict verdict) => verdict switch
    {
        LedgerVerdict.NoLedger => NoLedger,
        LedgerVerdict.Unreadable => LedgerUnreadable,
        LedgerVerdict.Submitted => LedgerRecordsSubmission,
        _ => SavedInvoiceExpired,
    };

    /// <summary>
    /// Contract phases.paying: the wallet reports the saved payment settled, with a preimage that
    /// hashes to the payment hash. The state becomes paid (preimage saved first) and the saved token
    /// is retried; nothing is paid. The payment was made by an earlier call (paidThisCall false).
    /// </summary>
    private static async Task<JsonObject> PaidFromWalletAsync(SignupState state, Ctx ctx, string preimage,
        CancellationToken ct)
    {
        state.Preimage = preimage;
        state.Phase = SignupState.Paid;
        ctx.Redactor.Add(preimage);
        try
        {
            state.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ctx.ProofNotSaved = Scrub(ex.Message, 200, ctx.Redactor);
        }
        if (ctx.SignupClient == null)
            return NoSignupClient(paid: true);
        // Contract phases.paying ORDER (3) + resultParity.paidStateStorage: about to redeem, so the
        // directory must be writable (durability is not required).
        if (PaidStateNotWritable(state, ctx) is { } notWritable)
            return notWritable;
        return await RedeemAsync(state, ctx, resumed: true, ct);
    }

    /// <summary>
    /// Refused before the wallet was asked (contract phases.paying and operationLedger.write):
    /// paid false, retryable true, and the next call pays the SAME saved invoice while it is valid.
    /// A ledger-write refusal names the ledger file.
    /// </summary>
    private static JsonObject PaymentRefused(string message, Ctx ctx, bool ledgerWriteFailed = false,
        JsonNode? budget = null, bool steppedBack = false, bool ledgerUnreadable = false)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["error"] = "payment_refused",
            ["stage"] = "payment",
            ["message"] = message,
            ["statusCode"] = 402,
            ["paid"] = false,
            ["paidThisCall"] = false,
            ["retryable"] = true,
            ["activation"] = new JsonObject { ["paid"] = false, ["amountSats"] = 0 },
        };
        if ((ledgerWriteFailed || ledgerUnreadable) && (ctx.Ledger as OperationLedger)?.Path is { } ledgerFile)
            result["ledgerFile"] = Path.GetFullPath(ledgerFile);
        if (budget != null) result["budget"] = budget;
        result["hint"] = (ledgerUnreadable
                             ? "The operation ledger could not be read, so the wallet was not asked and nothing was "
                               + "paid. Fix the file's access (another program may hold it open), then call "
                             : ledgerWriteFailed
                             ? "The record that guards against a double payment could not be saved, so the wallet was "
                               + "not asked and nothing was paid. Fix that file's permissions (or free disk space) on the "
                               + "machine running the MCP server, then call "
                             : "The L402 activation challenge could not be completed and no payment was made. Check "
                               + "wallet balance, budget and configuration, then call ")
                         + "create_lightning_enable_account again with the same email: "
                         + (steppedBack
                             ? "it reuses the saved invoice while it is valid; the wallet never saw it, so once it "
                               + "expires the tool requests a new one."
                             : "it pays the same saved invoice while it is valid and never requests a new one. If that "
                               + "invoice expires first, the tool does not start over on its own.");
        return result;
    }

    /// <summary>
    /// The idempotent wallet refused because the ledger could not be read (it asked no wallet).
    /// Pre-wallet only for a state this call moved from challenge (round 9); see <see cref="PayAsync"/>.
    /// </summary>
    internal static bool IsLedgerUnreadableRefusal(string? error) =>
        error != null && error.StartsWith("Payment failed: " + IdempotentWalletService.LedgerUnreadableRefusalPrefix,
            StringComparison.Ordinal);

    private static bool IsLedgerUnreadableRefusal(Exception ex) =>
        ex is InvalidOperationException && IsLedgerUnreadableRefusal(ex.Message);

    /// <summary>The idempotent wallet refused because the 'submitted' record could not be written.</summary>
    internal static bool IsLedgerWriteRefusal(string? error) =>
        error != null && error.Contains(IdempotentWalletService.LedgerWriteRefusalPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The pay errors <see cref="IL402HttpClient.PayChallengeAsync"/> raises only BEFORE the
    /// wallet is asked: no wallet, an amountless or invalid invoice, the maxSats ceiling, the
    /// budget reservation, and the idempotent wallet's ledger-write refusal (contract
    /// operationLedger.write). An unreadable-ledger refusal is not listed: it counts as pre-wallet
    /// only for a state this call moved from challenge (round 9); for a resumed paying state it is
    /// unknown (operationLedger.read). Everything else may have reached the wallet.
    /// </summary>
    private static bool IsKnownPreWalletRefusal(Exception ex)
    {
        if (ex is not InvalidOperationException) return false;
        var error = ex.Message;
        return error.StartsWith("Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix, StringComparison.Ordinal)
               || error.StartsWith("NWC wallet not configured", StringComparison.Ordinal)
               || error.StartsWith("Invoice has no amount", StringComparison.Ordinal)
               || error.StartsWith("Budget check failed:", StringComparison.Ordinal)
               || (error.StartsWith("Invoice amount ", StringComparison.Ordinal)
                   && error.Contains(" exceeds maximum ", StringComparison.Ordinal));
    }

    // ── The paid retry ────────────────────────────────────────────────────────────────

    private static async Task<JsonObject> RedeemAsync(SignupState state, Ctx ctx, bool resumed, CancellationToken ct)
    {
        var result = await RedeemOnceAsync(state, ctx, resumed, ct);
        return ctx.ProofNotSaved == null ? result : WithProofNotSaved(result, state, ctx);
    }

    /// <summary>
    /// Contract resultParity.paidSaveFailed: the answer keeps its stable code plus a note that the
    /// proof could not be saved. An answer that promises a retry from the saved token (the
    /// retryable ones) would be false, so when nothing could be learned it is
    /// payment_state_unknown.
    /// </summary>
    private static JsonObject WithProofNotSaved(JsonObject result, SignupState state, Ctx ctx)
    {
        var note = $"The wallet's proof of payment could not be saved to the signup state file ({ctx.ProofNotSaved}), "
                   + "so this call sent the paid token from memory. A later call finds this signup at the payment step: "
                   + "it finishes only if the wallet can confirm the payment (an LND node can), and otherwise answers "
                   + "payment_state_unknown. It does not submit the saved invoice again while the operation ledger "
                   + "holds this payment's record, and a settled invoice cannot be paid twice.";
        if (result["retryable"] is JsonValue r && r.TryGetValue<bool>(out var retryable) && retryable)
        {
            var unknown = new JsonObject
            {
                ["success"] = false,
                ["error"] = "payment_state_unknown",
                ["stage"] = "signup_retry",
                ["message"] = "The activation fee was paid, but the server's answer did not finish the signup and the "
                              + "proof of payment could not be saved, so this tool cannot retry it. Do NOT pay again. "
                              + "Contact support@lightningenable.com with the payment hash in recovery.paymentHash.",
                ["retryable"] = false,
                ["paid"] = true,
                ["paidThisCall"] = ctx.PaidThisCall,
                ["receipt_written"] = ReceiptWritten(ctx),
                ["activation"] = Activation(state),
                ["recovery"] = SupportRecovery(state, NeverAgain),
                ["stateNote"] = note,
                ["warning"] = DoNotPayAgain(ctx),
            };
            if (result["httpStatus"] is JsonNode status) unknown["httpStatus"] = status.DeepClone();
            if (result["detail"] is JsonNode detail) unknown["detail"] = detail.DeepClone();
            return unknown;
        }
        result["stateNote"] = result["stateNote"] is JsonValue existing && existing.TryGetValue<string>(out var text)
            ? note + " " + text
            : note;
        return result;
    }

    private static async Task<JsonObject> RedeemOnceAsync(SignupState state, Ctx ctx, bool resumed, CancellationToken ct)
    {
        ctx.Redactor.Add(state.Macaroon);
        ctx.Redactor.Add(state.Preimage);
        ClaimHttpResponse response;
        try
        {
            response = await ctx.SignupClient!.PostAsync(Body(ctx), $"L402 {state.Macaroon}:{state.Preimage}", ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return PaidRetryable(state, ctx, "network_error", 0, null,
                "The activation fee is paid, but the connection failed before the server's answer arrived.");
        }

        ctx.Redactor.RegisterSensitive(response.Body);
        var body = ParseObject(response.Body);
        if (response.Status is >= 200 and < 300)
        {
            if (body == null)
            {
                return new JsonObject
                {
                    ["success"] = false,
                    ["error"] = "invalid_response",
                    ["stage"] = "signup_retry",
                    ["httpStatus"] = response.Status,
                    ["message"] = "Account activation paid but the server response was not valid JSON. Do not pay "
                                  + "again. Call create_lightning_enable_account again with the same email promptly (see "
                                  + "recovery.retryDeadlineNote): it retries with the saved paid token and pays nothing.",
                    ["paid"] = true,
                    ["paidThisCall"] = ctx.PaidThisCall,
                    ["retryable"] = true,
                    ["receipt_written"] = ReceiptWritten(ctx),
                    ["activation"] = Activation(state),
                    ["recovery"] = RecoveryBlock(state, ctx),
                };
            }
            var apiKey = GetString(body["apiKey"]);
            if (string.IsNullOrEmpty(apiKey))
                return KeyNotReturnedResult(body, state, ctx);
            return StoreKey(state, body, apiKey, ctx, paidThisCall: ctx.PaidThisCall);
        }

        // Only a 409 whose code is merchant_exists finishes the signup (contract conflict409);
        // any other 409 falls through to signup_refused and the state stays paid.
        if (response.Status == 409 && string.Equals(GetString(body?["error"]), "merchant_exists", StringComparison.Ordinal))
            return MerchantExists(state, ctx);
        if (response.Status == 401)
            return InvalidToken(state, ctx, resumed, body);
        if (response.Status is >= 300 and < 400)
        {
            return new JsonObject
            {
                ["success"] = false,
                ["error"] = "unexpected_redirect",
                ["stage"] = "signup_retry",
                ["httpStatus"] = response.Status,
                ["paid"] = true,
                ["paidThisCall"] = ctx.PaidThisCall,
                ["retryable"] = false,
                ["receipt_written"] = ReceiptWritten(ctx),
                ["activation"] = Activation(state),
                ["recovery"] = SupportRecovery(state, NeverAgain),
                ["message"] = "The account activation was paid, but the server answered with a redirect instead of "
                              + "returning the account. Do NOT pay again; contact support@lightningenable.com with the "
                              + "payment hash in recovery.paymentHash.",
            };
        }
        if (response.Status == 429 || response.Status >= 500)
            // An HTTP answer that may pass: signup_incomplete (network_error is a transport failure).
            return PaidRetryable(state, ctx, "signup_incomplete", response.Status, body,
                "The activation fee is paid, but the server could not finish the signup right now.");

        // Any other refusal of a paid token: final for this tool, never "pay again".
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = "signup_refused",
            ["stage"] = "signup_retry",
            ["httpStatus"] = response.Status,
            ["paid"] = true,
            ["paidThisCall"] = ctx.PaidThisCall,
            ["retryable"] = false,
            ["detail"] = Detail(body, ctx),
            ["receipt_written"] = ReceiptWritten(ctx),
            ["activation"] = Activation(state),
            ["recovery"] = SupportRecovery(state, NeverAgain),
            ["message"] = "The activation fee was paid, but the server refused the signup. Do not pay again: contact "
                          + "support@lightningenable.com with the payment hash in recovery.paymentHash.",
        };
    }

    /// <summary>Stores the key (never returned), then marks the signup done.</summary>
    private static JsonObject StoreKey(SignupState? state, JsonObject account, string apiKey, Ctx ctx, bool paidThisCall)
    {
        // Self-bootstrapping payoff: store the key where the API-key-gated producer/ASA tools
        // find it. The one key-location rule shared with sell_url: the config slot when it is
        // empty or already this key, else account-<merchantId>.key beside it. Another account's
        // key is never overwritten.
        ctx.Redactor.AddIssuedKey(apiKey);
        // The API sends merchantId as a JSON number; a string is accepted too. The result carries
        // the server's value as sent; the key file name uses its text.
        var merchantIdNode = account["merchantId"];
        var merchantIdText = merchantIdNode is JsonValue mv
            ? mv.TryGetValue<string>(out var text) ? text : mv.ToJsonString()
            : null;
        var accountEmail = GetString(account["email"]) ?? ctx.Email;
        var dashboardUrl = GetString(account["dashboardUrl"]);
        var environmentKey = CredentialEnvironment.Get(CredentialEnvironment.ApiKey);
        var keyFile = MerchantKeyStore.AccountKeyFile(ctx.ConfigPath, merchantIdText);

        // Contract claimState.pending (signupState.fieldRules): the fingerprint is on disk before
        // the key write, so a crash between the two still knows the key is this signup's.
        if (state != null)
        {
            state.PendingKeySha256 = MerchantKeyStore.KeySha256(apiKey);
            TrySave(state);
        }
        var plan = MerchantKeyStore.Plan(ctx.ConfigPath, keyFile, apiKey, environmentKey);
        var stored = MerchantKeyStore.Store(plan, ctx.ConfigPath, keyFile, apiKey, environmentKey);
        ctx.Options.CrashPoint?.Invoke("key_stored");

        string? stateNote = null;
        if (state != null)
        {
            if (stored.Written)
            {
                state.KeyLocation = stored.Location;
                state.KeyPath = stored.Path;
                state.KeySha256 = MerchantKeyStore.KeySha256(apiKey);
                state.PendingKeySha256 = null;
            }
            try
            {
                state.MarkDone(ctx.Options.UtcNow());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                stateNote = "The key is handled as described, but the saved signup state could not be marked finished. "
                            + "Do not call create_lightning_enable_account again for this email unless the stored key is "
                            + "lost: it would only retry the paid token.";
            }
        }

        var receiptWritten = paidThisCall ? ReceiptWritten(ctx) : null;
        var activation = state == null
            ? new JsonObject { ["paid"] = false, ["amountSats"] = 0 }
            : Activation(state);
        var inConfig = stored.Written && stored.Location == MerchantKeyStore.LocationConfig;
        var config = new JsonObject
        {
            ["written"] = inConfig,
            ["path"] = Path.GetFullPath(ctx.ConfigPath),
            ["key"] = ConfigKey,
        };
        // Contract apiKeyStorage._nulls: the signup config block omits error when there is none.
        // "Another key" wording only when the slot (or the environment) really holds one.
        if (!inConfig)
        {
            config["error"] = !stored.Written
                ? "Not written: see apiKeyStorage.error."
                : stored.ConfigFallbackReason is { } why
                    ? $"The config file could not be updated ({why}), so it was left as it was; the key was saved "
                      + "to apiKeyStorage.path instead."
                    : AnotherKeyConfigured;
        }

        JsonObject result;
        if (!stored.Written)
        {
            // Paid, account created, key nowhere on disk. Never suggest paying again: the account
            // exists, and its key can be regenerated from the dashboard.
            var dashboard = string.IsNullOrWhiteSpace(dashboardUrl) ? Dashboard() : dashboardUrl;
            result = new JsonObject
            {
                ["success"] = false,
                ["error"] = MerchantKeyNotSaved,
                ["stage"] = MerchantKeyNotSavedStage,
                ["paid"] = state != null,
                ["paidThisCall"] = paidThisCall,
                ["accountCreated"] = true,
                ["retryable"] = false,
                ["recovery"] = new JsonObject
                {
                    ["method"] = "dashboard",
                    ["dashboardUrl"] = dashboard,
                    ["paymentHash"] = state?.PaymentHash,
                    ["instructions"] =
                        $"Sign in at {dashboard} with {accountEmail} (a sign-in link is emailed to that address), open "
                        + "Settings, and regenerate the API key. A person then sets the new key as "
                        + "LIGHTNING_ENABLE_API_KEY in the MCP server's environment (or lightningEnableApiKey in its "
                        + "config file) and restarts the server. The activation is already paid and the account "
                        + "exists: do not pay again, and do not call create_lightning_enable_account again for this email.",
                },
                ["receipt_written"] = receiptWritten,
                ["merchantId"] = merchantIdNode?.DeepClone(),
                ["email"] = accountEmail,
                ["activation"] = activation,
                ["apiKeyStorage"] = MerchantKeyStore.ToJson(stored, includeReplacedRotatedKey: false),
                ["config"] = config,
                ["message"] = "Paid, and the Lightning Enable account was created, but the API key could not be "
                              + "saved on the machine running the MCP server, and it is not shown here. Do not pay "
                              + "again and do not run this tool again: recover the key from the dashboard as "
                              + "described in recovery.instructions.",
            };
        }
        else
        {
            result = new JsonObject
            {
                ["success"] = true,
                // Top level for consistency with every other payment tool's result shape.
                ["receipt_written"] = receiptWritten,
                ["paidThisCall"] = paidThisCall,
                ["merchantId"] = merchantIdNode?.DeepClone(),
                ["email"] = accountEmail,
                ["planTier"] = GetString(account["planTier"]),
                ["subscriptionStatus"] = GetString(account["subscriptionStatus"]),
                ["trialEndsAt"] = GetString(account["trialEndsAt"]),
                ["dashboardUrl"] = dashboardUrl,
                ["activation"] = activation,
                ["apiKeyStorage"] = MerchantKeyStore.ToJson(stored, includeReplacedRotatedKey: false),
                ["config"] = config,
                ["apiKeyNote"] = KeyNote(stored),
                ["message"] = "Lightning Enable account activated. "
                              + (stored.Location == MerchantKeyStore.LocationKeyFile
                                  ? stored.ConfigFallbackReason != null
                                      ? "The config file could not be updated, so the new account's key is stored in a "
                                        + "separate file (see apiKeyNote)."
                                      : "This server keeps using the key it already has; the new account's key is stored "
                                        + "separately (see apiKeyNote)."
                                  : stored.Active
                                      ? "Restart the MCP server to unlock the producer and agent-marketplace tools "
                                        + "(l402_producer and agent-to-agent commerce tools). After the restart, l402_producer "
                                        + "action=configure_receive points payouts at your own wallet, and action=status shows "
                                        + "what is still missing."
                                      : "The new key is saved but not active; see apiKeyNote."),
            };
        }
        if (stateNote != null) result["stateNote"] = stateNote;
        return result;
    }

    // ── Gate, preflight, body ─────────────────────────────────────────────────────────

    private static JsonObject? Preflight(Ctx ctx, bool paying = false)
    {
        // Refuse before anything is paid when a new key could not be stored durably
        // (shared/credential-boundary.json "preflight"): after payment, a key that cannot be
        // saved means a dashboard recovery.
        var refusal = CredentialPreflight.Check(
            CredentialEnvironment.Get, Path.GetDirectoryName(Path.GetFullPath(ctx.ConfigPath))!, ctx.StateDirectory);
        if (refusal == null) return null;
        var json = NotPaid(CredentialPreflight.ToJson(refusal, action: null));
        if (paying)
        {
            // The saved invoice may have reached the wallet: paid is unknown, not false.
            json["paid"] = "unknown";
            json["message"] = CredentialPreflight.PayingStateMessage(refusal, "signup",
                $"call {ToolName} again with the same email");
        }
        return json;
    }

    /// <summary>resultParity: a refusal before the wallet is asked says paidThisCall false.</summary>
    private static JsonObject NotPaid(JsonObject refusal)
    {
        refusal["paidThisCall"] = false;
        return refusal;
    }

    /// <summary>
    /// Budget gating BEFORE payment (mirrors pay_l402_challenge / settle_agent_service). The gate
    /// is on maxSats (the ceiling) because the exact fee is known only from the 402; the
    /// confirmation is bound to maxSats, this tool, and the signup URL, so a code cannot be
    /// redirected or reused.
    /// </summary>
    private static async Task<JsonObject?> Gate(Ctx ctx, CancellationToken ct)
    {
        var email = ctx.Email;
        var maxSats = ctx.MaxSats;
        var (blocked, activationPolicy) = await FirstPartyPaymentGate.CheckAsync(
            new FirstPartyPaymentGateOptions
            {
                ToolName = ToolName,
                Destination = ctx.SignupUrl,
                MaxSats = maxSats,
                Label = "Account activation",
                Noun = "activation",
                ConfirmationTitle = "ACCOUNT ACTIVATION CONFIRMATION REQUIRED",
                ConfirmationDescription = $"activation for {email}",
                ConfirmationSummary = approval =>
                    $"{ToolName} — {ConfirmationText.UpToUsdText(approval.AmountUsd)} ({maxSats:N0} sats), email {email}",
                HowToConfirm = "Ask the human operator for the confirmation code shown in the server console, then call " +
                               "create_lightning_enable_account(email=\"...\", confirmationNonce=\"<code-from-human>\").",
                ElicitationMessage = approval =>
                    "Lightning Enable Account Activation\n\n" +
                    $"Email: {email}\n" +
                    $"Fee: up to {approval.AmountUsd:C} ({approval.AmountSats:N0} sats)\n\n" +
                    "Authorize this activation payment?",
                AutoApproveLogSuffix = $" for {email}"
            },
            ctx.ConfirmationNonce, ctx.Server, ctx.BudgetService, ct);
        if (blocked != null)
            return ParseObject(blocked) ?? new JsonObject { ["success"] = false, ["error"] = blocked };
        ctx.Policy = activationPolicy;
        return null;
    }

    private static string Body(Ctx ctx) => JsonSerializer.Serialize(new { email = ctx.Email });

    /// <summary>A refusal of the first request: nothing was paid.</summary>
    private static JsonObject UnpaidFailure(Ctx ctx, ClaimHttpResponse response, string? why)
    {
        // Contract redaction: the sensitive members of the server body are registered and dropped,
        // the copy of it in the error is redacted string by string, and only then cut.
        var fetch = L402FetchResult.Failed(ctx.SignupUrl, why ?? $"HTTP {response.Status}: {response.Body}",
            response.Status, failureBody: response.Body);
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = "signup_rejected",
            ["stage"] = "signup_request",
            ["message"] = ScrubServerText(SanitizedErrorText(fetch, ctx.Redactor), 200, ctx.Redactor),
            ["statusCode"] = response.Status,
            ["paid"] = false,
            ["paidThisCall"] = false,
            ["activation"] = new JsonObject { ["paid"] = false, ["amountSats"] = 0 },
            ["hint"] = response.Status switch
            {
                402 => "The L402 activation challenge could not be completed and no payment was made. Check wallet "
                       + "balance and configuration.",
                _ => "The signup endpoint returned an error before any payment was made. The email may already have "
                     + "an account, or the service is unavailable."
            },
        };
    }

    // ── Results ─────────────────────────────────────────────────────────────────────────

    private const string NeverAgain =
        " The activation is already paid: do not pay again, and do not start the signup over for this email.";

    private static string DoNotPayAgain(Ctx ctx) =>
        $"Do NOT pay again. Calling create_lightning_enable_account again for {ctx.Email} answers from the saved signup. "
        + CredentialPreflight.PayingRule("It", "signup")
        + " If the payment cannot be confirmed, contact support@lightningenable.com with the payment hash in "
        + "recovery.paymentHash.";

    private static string Dashboard() => $"{FirstPartyOrigin.ResolveApiBaseUrl()}/dashboard";

    private static bool? ReceiptWritten(Ctx ctx) => ctx.PaidThisCall ? ctx.ReceiptScope?.ReceiptWritten ?? false : null;

    private static JsonObject Activation(SignupState state) =>
        new() { ["paid"] = true, ["amountSats"] = state.PriceSats };

    private static string? Detail(JsonObject? body, Ctx ctx)
    {
        // The server's own words: its message, else its detail, else its error code.
        var detail = GetString(body?["message"]) ?? GetString(body?["detail"]) ?? GetString(body?["error"]);
        return string.IsNullOrEmpty(detail) ? null : ScrubServerText(detail, 300, ctx.Redactor);
    }

    /// <summary>When a call-again stops working: the TOKEN's expiry, never the invoice's.</summary>
    internal static string RetryDeadlineNote(SignupState state) =>
        (TokenDeadline.IsExpired(state.TokenExpiresAt)
            ? $"This signup's paid token {TokenDeadline.Window(state.TokenExpiresAt)}, so the server will most likely "
              + "refuse a retry (invalid_l402_token). A call to create_lightning_enable_account with the same email "
              + "still tries once and pays nothing. When the token is refused"
            : $"The server accepts this signup's paid token {TokenDeadline.Window(state.TokenExpiresAt)}. Call "
              + "create_lightning_enable_account again with the same email promptly. After that the server refuses the "
              + "retry (invalid_l402_token):")
        + " the payment is not lost and the account may already exist, but the API key can no longer be issued "
        + "through this tool. Recovery is then the dashboard, signing in with this email and regenerating the API "
        + "key, or support@lightningenable.com with the payment hash. Never pay again for this signup.";

    private static JsonObject RecoveryBlock(SignupState state, Ctx ctx) => new()
    {
        ["paymentSpent"] = state.Preimage != null ? true : "unknown",
        ["paymentHash"] = state.PaymentHash,
        ["stateFile"] = state.FilePath,
        ["tokenExpiresAt"] = TokenDeadline.Iso(state.TokenExpiresAt),
        ["retryDeadlineNote"] = RetryDeadlineNote(state),
        ["instructions"] = state.Preimage != null
            ? "The activation fee is spent; do not pay again. The saved signup state lets this tool finish the signup "
              + "without paying: do not open, edit or share it. To retry, call create_lightning_enable_account again "
              + "with the same email promptly (see retryDeadlineNote); the tool skips the payment and retries with the "
              + "paid token. If it keeps failing, contact support@lightningenable.com with the payment hash only."
            : "No proof of payment was saved, and the wallet may have paid. Do not pay again; calling "
              + "create_lightning_enable_account again with the same email answers from the saved file. "
              + CredentialPreflight.PayingRule("It", "signup")
              + " Check the wallet's payment history for the payment hash, then contact "
              + "support@lightningenable.com with the payment hash only. Keep the saved signup state: do not open, "
              + "edit or share it.",
    };

    private static JsonObject DashboardRecovery(SignupState state, string never) => new()
    {
        ["method"] = "dashboard",
        ["dashboardUrl"] = Dashboard(),
        ["paymentHash"] = state.PaymentHash,
        ["instructions"] =
            $"Sign in at {Dashboard()} with {state.Email} (a sign-in link is emailed to that address), open Settings, "
            + "and regenerate the API key. A person then sets the new key as LIGHTNING_ENABLE_API_KEY in the MCP "
            + "server's environment (or lightningEnableApiKey in its config file) and restarts the server. If no "
            + $"account exists for that email, write to support@lightningenable.com with the payment hash {state.PaymentHash}."
            + never,
    };

    /// <summary>
    /// The final recovery shape for a payment whose outcome this tool cannot learn (retryable
    /// false): support, with the payment hash; a later call answers from the saved file.
    /// </summary>
    private static JsonObject PaymentCheckRecovery(SignupState state) => new()
    {
        ["method"] = "support",
        ["paymentHash"] = state.PaymentHash,
        ["instructions"] = $"Check the wallet's payment history for the payment hash {state.PaymentHash}, then write to "
                           + "support@lightningenable.com with it and this email (never the saved state file's "
                           + "contents). Do not pay again. Calling create_lightning_enable_account again with the same "
                           + "email answers from the saved signup and asks the wallet about the payment (an LND node can "
                           + "report it settled). " + CredentialPreflight.PayingRule("It", "signup")
                           + " Keep the saved signup state.",
    };

    private static JsonObject SupportRecovery(SignupState state, string never) => new()
    {
        ["method"] = "support",
        ["paymentHash"] = state.PaymentHash,
        ["instructions"] = $"Write to support@lightningenable.com with the payment hash {state.PaymentHash} and this "
                           + "email (never the saved state file's contents)." + never,
    };

    /// <summary>Contract signupState.lock: another call holds the lock; this one did nothing.</summary>
    private static JsonObject SignupBusy() => new()
    {
        ["success"] = false,
        ["stage"] = "signup_lock",
        ["error"] = "signup_busy",
        ["message"] = "Another create_lightning_enable_account call for this email is still running (in this or another "
                      + "MCP server process on this machine), so this call did nothing: it requested and paid nothing. "
                      + "Whether the activation is paid is up to that other call. Wait for it to finish, then call again "
                      + "with the same email: it answers from the saved signup and never requests a new invoice while a "
                      + "payment for it may be in flight. A lock left by a "
                      + "stopped process expires after ten minutes.",
        ["retryable"] = true,
        ["paid"] = "unknown",
        ["paidThisCall"] = false,
    };

    /// <summary>
    /// The lock file cannot be created at all (contract claimLock / claimLockFailed): the saved
    /// state decides. Done: the already-activated answer. No saved state: the preflight refusal or
    /// <c>storage_not_writable</c>. Otherwise <c>signup_lock_failed</c>, paid from the saved state.
    /// </summary>
    private static JsonObject SignupLockFailed(Ctx ctx, Exception error)
    {
        var reason = Scrub(error.Message, 300, ctx.Redactor);
        var saved = SignupState.Load(ctx.StateDirectory, ctx.ApiUrl, ctx.NormalizedEmail, out var unreadable);
        if (saved?.Phase == SignupState.Done)
            return AlreadyActivated(saved, ctx);
        if (saved == null && !unreadable)
        {
            if (Preflight(ctx) is { } refusal) return refusal;
            var directory = Path.GetFullPath(ctx.StateDirectory);
            return NotPaid(CredentialPreflight.ToJson(new PreflightRefusal(CredentialPreflight.NotWritable,
                $"The MCP server cannot create the signup's lock file in {directory} ({reason}), so a new signup could "
                + "not be tracked safely. Nothing was paid or requested. A person can fix that directory on the machine "
                + "running the MCP server, then call again.", directory), action: null));
        }

        JsonNode paid = saved?.Phase switch
        {
            SignupState.Paid => true,
            SignupState.Challenge => false,
            _ => "unknown",
        };
        var result = new JsonObject
        {
            ["success"] = false,
            ["stage"] = "signup_lock",
            ["error"] = "signup_lock_failed",
            ["retryable"] = true,
            ["paid"] = paid,
            ["paidThisCall"] = false,
            ["detail"] = reason,
            ["message"] = "The signup's lock file could not be created, so this call requested and paid nothing. "
                          + (saved?.Phase == SignupState.Paid
                              ? "The activation is paid; do not pay again. Make the directory writable, then call "
                                + "create_lightning_enable_account again with the same email promptly (see "
                                + "recovery.retryDeadlineNote)."
                              : saved?.Phase == SignupState.Challenge
                                  ? "Make the directory writable, then call create_lightning_enable_account again with "
                                    + "the same email."
                                  : "The activation payment may have been made; do not pay again. Make the directory "
                                    + "writable, then call create_lightning_enable_account again with the same email: it "
                                    + "answers from the saved signup."),
        };
        if (saved?.Phase == SignupState.Paid) result["recovery"] = RecoveryBlock(saved, ctx);
        return result;
    }

    private static JsonObject StateUnreadable(Ctx ctx) => new()
    {
        ["success"] = false,
        ["stage"] = "signup_state",
        ["error"] = "signup_state_unreadable",
        ["retryable"] = false,
        ["paid"] = "unknown",
        ["paidThisCall"] = false,
        ["stateFile"] = Path.GetFullPath(Path.Combine(ctx.StateDirectory,
            SignupState.FileNameFor(ctx.ApiUrl, ctx.NormalizedEmail))),
        ["message"] = "A saved signup state for this email exists but could not be read, so this call requested and "
                      + "paid nothing: an earlier call may already have paid the activation fee. Do not pay again. "
                      + "Check the wallet's payment history, then contact support@lightningenable.com with the payment "
                      + "hash if a payment was made.",
    };

    /// <summary>Contract signupState.phases.done: nothing requested, nothing paid.</summary>
    private static JsonObject AlreadyActivated(SignupState s, Ctx ctx)
    {
        var storage = StoredKeyStorage(s, ctx);
        var result = new JsonObject
        {
            ["success"] = storage.Written,
            ["stage"] = "already_activated",
            ["alreadyActivated"] = true,
            ["paid"] = true,
            ["paidThisCall"] = false,
            ["email"] = s.Email,
            ["paymentHash"] = s.PaymentHash,
            ["completedAt"] = s.CompletedAt,
            ["apiKeyStorage"] = MerchantKeyStore.ToJson(storage, includeReplacedRotatedKey: false),
            ["message"] = $"The signup for this email was already completed at {s.CompletedAt}. Nothing was paid again. "
                          + (storage.Written
                              ? $"The API key was stored in {storage.Path} on the machine running the MCP server; it is "
                                + "not shown in this conversation."
                              : "No API key was stored by this tool for it (the server answered that the account exists, "
                                + "or no key came back); recover the key from the dashboard as described in "
                                + "recovery.instructions."),
        };
        if (!storage.Written)
        {
            result["error"] = "already_activated";
            result["retryable"] = false; // final: calling again answers the same
            result["recovery"] = DashboardRecovery(s, NeverAgain);
        }
        return result;
    }

    /// <summary>
    /// The <c>apiKeyStorage</c> of the key this signup stored (same rule as the claim's): written
    /// when a key location is recorded; active when the server will use it.
    /// </summary>
    private static KeyStorage StoredKeyStorage(SignupState s, Ctx ctx)
    {
        // Contract phases.done: a key counts as stored only when the recorded fingerprint is
        // found at keyPath NOW (a deleted or replaced file is the no-key form).
        var written = RecordedKeyIsOnDisk(s);
        var location = written ? s.KeyLocation! : MerchantKeyStore.LocationNone;
        var environmentKey = CredentialEnvironment.UsableValue(CredentialEnvironment.Get(CredentialEnvironment.ApiKey));
        var active = location switch
        {
            MerchantKeyStore.LocationConfig =>
                MerchantKeyStore.KeySha256(MerchantKeyStore.ReadConfigKey(ctx.ConfigPath)) == s.KeySha256
                && (environmentKey == null || MerchantKeyStore.KeySha256(environmentKey) == s.KeySha256),
            MerchantKeyStore.LocationKeyFile => environmentKey != null
                                                && MerchantKeyStore.KeySha256(environmentKey) == s.KeySha256,
            _ => false,
        };
        return new KeyStorage(written, location, written ? s.KeyPath : null, active,
            written ? null : "This tool stored no API key for this signup.");
    }

    /// <summary>The key at a recorded location (config slot or key file), or null.</summary>
    private static string? KeyAt(string? location, string path)
    {
        if (location == MerchantKeyStore.LocationConfig)
            return MerchantKeyStore.ReadConfigKey(path);
        if (location != MerchantKeyStore.LocationKeyFile)
            return null;
        try
        {
            return File.Exists(path) ? MerchantKeyStore.ReadKeyFileText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool RecordedKeyIsOnDisk(SignupState s) =>
        s.KeyPath != null && s.KeySha256 != null
        && (s.KeyLocation == MerchantKeyStore.LocationConfig || s.KeyLocation == MerchantKeyStore.LocationKeyFile)
        && string.Equals(MerchantKeyStore.KeySha256(KeyAt(s.KeyLocation, s.KeyPath)), s.KeySha256, StringComparison.Ordinal);

    /// <summary>
    /// Contract phases.done (409 on a retry): the key this signup recorded (keySha256 or
    /// pendingKeySha256), found on disk now: at its recorded path, in the config slot, or in an
    /// account key file beside the config. Null when it is nowhere.
    /// </summary>
    private static (string Location, string Path, string Sha)? FindStoredKey(SignupState s, Ctx ctx)
    {
        if (RecordedKeyIsOnDisk(s))
            return (s.KeyLocation!, s.KeyPath!, s.KeySha256!);
        var configPath = Path.GetFullPath(ctx.ConfigPath);
        foreach (var sha in new[] { s.KeySha256, s.PendingKeySha256 })
        {
            if (sha == null) continue;
            if (string.Equals(MerchantKeyStore.KeySha256(MerchantKeyStore.ReadConfigKey(configPath)), sha, StringComparison.Ordinal))
                return (MerchantKeyStore.LocationConfig, configPath, sha);
            string[] keyFiles;
            try
            {
                keyFiles = Directory.GetFiles(Path.GetDirectoryName(configPath)!, "account*.key");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                keyFiles = Array.Empty<string>();
            }
            foreach (var file in keyFiles.OrderBy(f => f, StringComparer.Ordinal))
            {
                if (string.Equals(MerchantKeyStore.KeySha256(KeyAt(MerchantKeyStore.LocationKeyFile, file)), sha,
                        StringComparison.Ordinal))
                    return (MerchantKeyStore.LocationKeyFile, file, sha);
            }
        }
        return null;
    }

    /// <summary>
    /// Contract phases.done / phases.paid: this signup's own key is on disk, so the signup is
    /// finished locally: done, key* recorded, pendingKeySha256 cleared, already_activated with that
    /// storage. Sends nothing.
    /// </summary>
    private static JsonObject FinishWithStoredKey(SignupState state, Ctx ctx,
        (string Location, string Path, string Sha) found)
    {
        state.KeyLocation = found.Location;
        state.KeyPath = found.Path;
        state.KeySha256 = found.Sha;
        state.PendingKeySha256 = null;
        string? note = null;
        try
        {
            state.MarkDone(ctx.Options.UtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            note = "The saved signup state could not be marked finished; a later call finds the same stored key "
                   + "and pays nothing (the activation is already paid).";
            state.CompletedAt ??= ctx.Options.UtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }
        var activated = AlreadyActivated(state, ctx);
        activated["paidThisCall"] = ctx.PaidThisCall;
        if (note != null) activated["stateNote"] = note;
        return activated;
    }

    /// <summary>Contract signupState.paidRetryAnswers 409: the account exists. Phase done.</summary>
    private static JsonObject MerchantExists(SignupState state, Ctx ctx)
    {
        // Contract phases.done: this signup's own key is already on disk, so the account exists
        // AND its key is stored: already_activated with that storage, not "regenerate the key".
        if (FindStoredKey(state, ctx) is { } found)
            return FinishWithStoredKey(state, ctx, found);

        var result = new JsonObject
        {
            ["success"] = false,
            ["error"] = "merchant_exists",
            ["stage"] = "signup_retry",
            ["httpStatus"] = 409,
            ["paid"] = true,
            ["paidThisCall"] = ctx.PaidThisCall,
            ["retryable"] = false,
            ["accountCreated"] = true,
            ["receipt_written"] = ReceiptWritten(ctx),
            ["activation"] = Activation(state),
            ["recovery"] = DashboardRecovery(state, NeverAgain),
            ["message"] = "A Lightning Enable account already exists for this email: an earlier request with this paid "
                          + "token got through, or the email already had an account. The activation fee was paid. Do not "
                          + "pay again. The API key is not shown here and this tool cannot re-issue it; recover it from "
                          + "the dashboard as described in recovery.instructions.",
            ["warning"] = "Do NOT pay again. Do NOT re-run this tool for this email.",
        };
        try
        {
            state.MarkDone(ctx.Options.UtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            result["stateNote"] = "The saved signup state could not be marked finished; a later call retries the paid "
                                  + "token and pays nothing (the activation is already paid).";
        }
        return result;
    }

    /// <summary>Contract signupState.paidRetryAnswers 401: the paid token is refused. State stays paid.</summary>
    private static JsonObject InvalidToken(SignupState state, Ctx ctx, bool resumed, JsonObject? body) => new()
    {
        ["success"] = false,
        ["error"] = "invalid_l402_token",
        ["stage"] = "signup_retry",
        ["httpStatus"] = 401,
        ["paid"] = true,
        ["paidThisCall"] = ctx.PaidThisCall,
        ["retryable"] = false,
        ["detail"] = Detail(body, ctx),
        ["receipt_written"] = ReceiptWritten(ctx),
        ["activation"] = Activation(state),
        // An earlier call may have got its retry through (the account may exist): the dashboard.
        // A refusal of the first retry right after paying: the account was not created, support.
        ["recovery"] = resumed ? DashboardRecovery(state, NeverAgain) : SupportRecovery(state, NeverAgain),
        ["message"] = "The activation fee was paid, but the server no longer accepts the paid token, so this tool cannot "
                      + "finish the signup. Do not pay again. Recover as described in recovery.instructions.",
    };

    /// <summary>Paid, the retry failed for a reason that may pass (5xx, 429, network). State stays paid.</summary>
    private static JsonObject PaidRetryable(SignupState state, Ctx ctx, string code, int status, JsonObject? body,
        string lead)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["error"] = code,
            ["stage"] = "signup_retry",
            ["paid"] = true,
            ["paidThisCall"] = ctx.PaidThisCall,
            ["retryable"] = true,
        };
        if (status > 0) result["httpStatus"] = status;
        if (Detail(body, ctx) is { } detail) result["detail"] = detail;
        result["receipt_written"] = ReceiptWritten(ctx);
        result["activation"] = Activation(state);
        result["recovery"] = RecoveryBlock(state, ctx);
        result["message"] = lead + " Do not pay again. Call create_lightning_enable_account again with the same email "
                            + "promptly (see recovery.retryDeadlineNote): it retries with the saved paid token and pays "
                            + "nothing.";
        return result;
    }

    private static JsonObject Unknown(SignupState state, Ctx ctx, string detail)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["error"] = "payment_state_unknown",
            ["stage"] = "payment",
            ["message"] = (ctx.WalletAsked
                    ? "The activation payment may have been made: the attempt did not finish cleanly after the wallet "
                      + "was asked. "
                    : "The activation payment may have been made: an earlier call asked the wallet and did not finish "
                      + "cleanly, and this call did not pay. ")
                + "Do NOT pay again. Check the wallet's payment history for the payment hash, then contact "
                + "support@lightningenable.com with it.",
            ["retryable"] = false,
            ["paid"] = "unknown",
            // resultParity: 'unknown' only on the call that asked the wallet; false on every other call.
            ["paidThisCall"] = ctx.WalletAsked ? "unknown" : false,
            // Final answer (retryable false): the final recovery shape, never the retry block.
            ["recovery"] = PaymentCheckRecovery(state),
            ["warning"] = DoNotPayAgain(ctx),
            // A fixed sentence per verdict (smoke 6 ruling), never text the wallet or an exception supplied.
            ["detail"] = detail,
        };
        return result;
    }

    private static JsonObject PaymentUnproven(SignupState state, Ctx ctx, string? detail)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["error"] = "payment_unproven",
            ["stage"] = "payment",
            ["message"] = "The activation payment left the wallet (or is in flight), but the wallet returned no proof of "
                          + "payment, so the signup cannot be finished yet. Do NOT pay again.",
            ["retryable"] = false,
            ["paid"] = true,
            ["paidThisCall"] = "unknown", // resultParity: asked the wallet, outcome not proven
            ["receipt_written"] = ctx.ReceiptScope?.ReceiptWritten,
            // The invoice's amount: what left the wallet, if anything did.
            ["activation"] = Activation(state),
            ["recovery"] = PaymentCheckRecovery(state),
            ["warning"] = DoNotPayAgain(ctx),
        };
        if (!string.IsNullOrEmpty(detail)) result["detail"] = detail;
        return result;
    }

    /// <summary>Contract keyNotReturned for the signup: paid, account created, no key. Phase stays paid.</summary>
    private static JsonObject KeyNotReturnedResult(JsonObject account, SignupState state, Ctx ctx)
    {
        var accountEmail = GetString(account["email"]) ?? ctx.Email;
        var dashboardUrl = GetString(account["dashboardUrl"]);
        var dashboard = string.IsNullOrWhiteSpace(dashboardUrl) ? Dashboard() : dashboardUrl;
        const string never = " The activation is already paid and the account exists: do not pay again, and do not "
                             + "call create_lightning_enable_account again for this email.";
        return new JsonObject
        {
            ["success"] = false,
            ["error"] = "api_key_not_returned",
            ["stage"] = MerchantKeyNotSavedStage,
            ["paid"] = true,
            ["paidThisCall"] = ctx.PaidThisCall,
            ["accountCreated"] = true,
            ["retryable"] = false,
            ["phase"] = SignupState.Paid,
            ["recovery"] = new JsonObject
            {
                ["method"] = "dashboard",
                ["dashboardUrl"] = dashboard,
                ["paymentHash"] = state.PaymentHash,
                ["instructions"] =
                    $"Sign in at {dashboard} with {accountEmail} (a sign-in link is emailed to that address), open "
                    + "Settings, and regenerate the API key. A person then sets the new key as LIGHTNING_ENABLE_API_KEY "
                    + "in the MCP server's environment (or lightningEnableApiKey in its config file) and restarts the "
                    + "server." + never,
            },
            ["receipt_written"] = ReceiptWritten(ctx),
            ["email"] = accountEmail,
            ["activation"] = Activation(state),
            ["apiKeyStorage"] = MerchantKeyStore.ToJson(
                new KeyStorage(false, MerchantKeyStore.LocationNone, null, false,
                    "The server's answer carried no API key, so none was stored."), includeReplacedRotatedKey: false),
            ["message"] = "Paid, and the server reports the Lightning Enable account as created, but its answer carried "
                          + "no API key, so none could be stored. Recover the key from the dashboard as described in "
                          + "recovery.instructions." + never,
            ["warning"] = "Do NOT re-run this tool for this email: the activation fee was already paid.",
        };
    }

    private static void TrySave(SignupState state)
    {
        try
        {
            state.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The key write that follows does not depend on this note.
        }
    }

    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long GetLong(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    private sealed class Ctx
    {
        public required string Email { get; init; }
        public required string NormalizedEmail { get; init; }
        public required string ApiUrl { get; init; }
        public required string SignupUrl { get; init; }
        public required string ConfigPath { get; init; }
        public required string StateDirectory { get; init; }
        public required int MaxSats { get; init; }
        public string? ConfirmationNonce { get; init; }
        public McpServer? Server { get; init; }
        public IL402HttpClient? L402Client { get; init; }
        public IBudgetService? BudgetService { get; init; }
        public ISignupClient? SignupClient { get; init; }
        public IOperationLedger? Ledger { get; init; }
        public required SignupOptions Options { get; init; }
        public required SecretRedactor Redactor { get; init; }
        public string? Policy { get; set; }
        public PaymentReceiptScope? ReceiptScope { get; set; }
        public bool PaidThisCall { get; set; }

        /// <summary>This call asked the wallet to pay (contract resultParity.paidThisCall).</summary>
        public bool WalletAsked { get; set; }

        /// <summary>The paid phase could not be saved (contract resultParity.paidSaveFailed): why, scrubbed.</summary>
        public string? ProofNotSaved { get; set; }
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
    /// <summary>
    /// <see cref="Scrub(string?, int, SecretRedactor?)"/> for free text copied from a server error,
    /// plus the unanchored key-shape pass (contract <c>redaction.scope.serverDetailText</c>).
    /// </summary>
    internal static string ScrubServerText(string? message, int maxLen, SecretRedactor? redactor)
    {
        if (string.IsNullOrEmpty(message))
            return string.Empty;
        var text = redactor?.Redact(message) ?? message;
        return Scrub(CredentialRedaction.ScrubGluedKeys(text), maxLen, redactor);
    }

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

    private static string DefaultConfigPath() => HomePaths.ConfigFilePath();

    internal const string AnotherKeyConfigured =
        "another account's API key is configured on this server; it was left in place";

    internal const string MerchantKeyNotSaved = "api_key_not_saved";
    internal const string MerchantKeyNotSavedStage = "key_storage";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Redacts every string of the result on its decoded text (registered literals, then the key
    /// patterns), then serializes, then runs the same pass over the serialized text.
    /// </summary>
    private static string Finish(SecretRedactor redactor, JsonObject result) =>
        redactor.Redact(CredentialRedaction.RedactStrings(result, redactor.Redact)!.ToJsonString(Indented));

    /// <summary>
    /// The client's error text with the server body it embeds replaced by a decoded copy whose
    /// sensitive members are dropped and whose strings are redacted one by one (rule 5).
    /// </summary>
    internal static string SanitizedErrorText(L402FetchResult fetch, SecretRedactor redactor)
    {
        var message = fetch.ErrorMessage ?? "Account activation failed.";
        var body = fetch.FailureBody;
        if (string.IsNullOrEmpty(body)) return message;
        string sanitized;
        try
        {
            var parsed = JsonNode.Parse(body);
            var stripped = CredentialRedaction.WithoutSensitiveMembers(parsed);
            sanitized = CredentialRedaction.RedactStrings(stripped, redactor.Redact)?.ToJsonString(RelaxedJson) ?? "";
        }
        catch (JsonException)
        {
            sanitized = redactor.Redact(body);
        }
        return message.Contains(body, StringComparison.Ordinal)
            ? message.Replace(body, sanitized, StringComparison.Ordinal)
            : redactor.Redact(message);
    }

    private static readonly JsonSerializerOptions RelaxedJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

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
        if (stored.ConfigFallbackReason is { } why)
        {
            return lead + $"The config file could not be updated ({why}), so the key was saved separately in "
                   + $"{stored.Path} on the machine running the MCP server, readable only by the account that runs it. "
                   + (stored.Active
                       ? $"It is active: {CredentialEnvironment.ApiKey} in the server's environment is this same key. "
                       : $"It is not active yet: a person fixes the config file and sets {ConfigKey} to the file's "
                         + $"contents, or sets {CredentialEnvironment.ApiKey} to them, and restarts the server. ")
                   + PersonOpensTheFile;
        }
        return lead + "Another account's key is already configured, so this one was saved separately in "
               + $"{stored.Path} on the machine running the MCP server, readable only by the account that runs it. It is "
               + "not active: the configured key still is. To manage this account, a person opens that file on that "
               + $"machine, sets {CredentialEnvironment.ApiKey} (or {ConfigKey} in the config file) to its contents, and "
               + "restarts the server. " + PersonOpensTheFile;
    }
}

/// <summary>Test seams for the signup; the defaults are production behaviour.</summary>
internal sealed class SignupOptions
{
    public static readonly SignupOptions Default = new();

    /// <summary>The config path (state and key files go beside it); null: the configured one.</summary>
    public string? ConfigPath { get; init; }

    public Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>Called at named points ("paying_saved", "paid_saved", "key_stored"); a test throws to crash there.</summary>
    public Action<string>? CrashPoint { get; init; }

    /// <summary>Process-wide gates; a test passes its own so parallel tests never share one.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>? ProcessLocks { get; init; }

    /// <summary>How long to wait for the cross-process lock; null: the claimLock default.</summary>
    public TimeSpan? LockTimeout { get; init; }
}
