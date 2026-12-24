using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>One claim error code: what to tell the operator, and whether a retry can help.</summary>
internal sealed record ClaimErrorInfo(string Message, bool Retryable);

/// <summary>
/// The claim error vocabulary (claim-endpoint spec §3.2 plus the codes the endpoint really
/// answers with). Pinned against <c>shared/l402-producer-sell-url.json</c> so both ports agree.
/// </summary>
internal static class ProducerClaimErrors
{
    public const string FeatureNotEnabled = "feature_not_enabled";
    public const string RateLimited = "rate_limited";
    public const string NetworkError = "network_error";

    public static readonly IReadOnlyDictionary<string, ClaimErrorInfo> Table = new Dictionary<string, ClaimErrorInfo>
    {
        ["invalid_target_url"] = new(
            "The target URL must be https on a public hostname, at most 500 characters, with no IP address, "
            + "credentials, or #fragment. A private or internal address is refused on purpose.", false),
        ["invalid_price"] = new(
            "The price per call is outside the allowed range: see minProxyPriceSats and maxProxyPriceSats.", false),
        ["invalid_lightning_address"] = new(
            "The Lightning Address did not resolve, or the price per call is outside what it accepts "
            + "(minSendableSats to maxSendableSats). Check the spelling and that the wallet provider supports "
            + "Lightning Addresses.", false),
        ["invalid_recovery"] = new(
            "Recovery must be an email or a 64-hex-character Nostr public key, not both. Disposable email, and a "
            + "Nostr key already bound to another account, are refused.", false),
        ["terms_required"] = new(
            "acceptTerms must equal the quote's terms.version exactly. Show the operator the terms and ask again.", false),
        ["invalid_name"] = new("The name is required, 1 to 100 characters.", false),
        ["invalid_description"] = new("The description can be at most 500 characters.", false),
        ["invalid_receive"] = new("Only a Lightning Address receive lane is accepted here.", false),
        ["connect_not_available"] = new(
            "The wallet-connect hand-off for Strike, OpenNode, and NWC is not available on this server. Use a "
            + "Lightning Address, or l402_producer configure_receive on an existing account.", false),
        ["claim_body_mismatch"] = new(
            "The payment was made for a different claim body. This tool always resends the saved body, so contact "
            + "support with the payment hash.", false),
        ["invalid_l402_token"] = new(
            "The payment token is invalid, expired, or not for a claim. A new claim is a new payment.", false),
        ["invalid_authorization"] = new("The Authorization header was malformed.", false),
        ["plan_limit_reached"] = new(
            "That account's plan is at its proxy limit. Claim without an API key, or upgrade the plan.", false),
        ["receive_lane_already_configured"] = new(
            "That account already has a different receive wallet, and a claim never replaces it.", false),
        ["merchant_exists"] = new(
            "An account already uses that recovery email. Sign in to the dashboard, then claim with that "
            + "account's API key, or use a different recovery.", false),
        ["payment_provider_busy"] = new(
            "The platform's payment provider did not return an invoice in time. Nothing was invoiced or charged.", true),
        ["payment_provider_rejected"] = new(
            "The platform's payment provider refused to create the invoice. Nothing was charged; a retry repeats "
            + "the refusal until the provider side changes.", false),
        ["upstream_unavailable"] = new("A transient upstream failure. Nothing was invoiced.", true),
        ["challenge_persist_failed"] = new("The challenge could not be recorded. Nothing was invoiced.", true),
        ["claim_contended"] = new("A unique proxy id could not be allocated. Nothing was created.", true),
        ["claim_unavailable"] = new(
            "Claims are not available on this deployment right now. Check the quote again later.", false),
        ["claim_failed"] = new("The server hit an unexpected claim state.", true),
        [FeatureNotEnabled] = new("Claims are not enabled on this Lightning Enable server.", false),
        [RateLimited] = new("Too many claim requests from this address. Wait, then try again.", true),
        [NetworkError] = new("The Lightning Enable API could not be reached.", true),
    };

    /// <summary>
    /// <c>merchant_exists</c> after payment: the server checks the recovery email only in phase 2
    /// (spec §17.3). Changing the arguments would be a new claim and a new payment.
    /// </summary>
    public const string MerchantExistsAfterPayment =
        "The claim payment is spent, and an account already uses that recovery email. Do not change the "
        + "arguments or claim again: a different body is a new claim and a new payment. Contact "
        + "support@lightningenable.com with the payment hash.";

    /// <summary>
    /// Refusals that are permanent before payment but can clear on a phase-2 retry: phase 2
    /// re-runs the DNS check and the Lightning Address lookup, so a provider or resolver that
    /// was briefly down recovers.
    /// </summary>
    public static readonly IReadOnlySet<string> RetryAfterPaymentAlso = new HashSet<string>
    {
        "invalid_lightning_address", "invalid_target_url",
    };

    public static ClaimErrorInfo Describe(string code, int status) =>
        Table.TryGetValue(code, out var info)
            ? info
            : new ClaimErrorInfo($"The claim endpoint answered HTTP {status}.", status >= 500);
}

/// <summary>Seams for tests; production uses the defaults.</summary>
internal sealed class SellUrlOptions
{
    public static readonly SellUrlOptions Default = new();

    /// <summary>Waits between phase-2 attempts.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The merchant key in the environment, which outranks the config file.</summary>
    public Func<string?> EnvironmentApiKey { get; init; } =
        () => CredentialEnvironment.Get(CredentialEnvironment.ApiKey);

    /// <summary>Overrides the config file path (and so the scratch and key directory).</summary>
    public string? ConfigPath { get; init; }

    /// <summary>The clock, for the saved challenge's expiry.</summary>
    public Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>The environment the storage preflight reads (container, hosted, persistent storage).</summary>
    public Func<string, string?> Environment { get; init; } = CredentialEnvironment.Get;

    /// <summary>
    /// Test seam: called at <c>before_key_write</c> and <c>before_redeemed_marker</c>; a test throws
    /// here to simulate the process dying at that point.
    /// </summary>
    public Action<string>? CrashPoint { get; init; }

    /// <summary>Test seam: the in-process gate per claim (a separate dictionary acts like another process).</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>? ProcessLocks { get; init; }

    /// <summary>Test seam: how long to wait for the cross-process claim lock.</summary>
    public TimeSpan? ClaimLockTimeout { get; init; }
}

/// <summary>
/// <c>l402_producer(action="sell_url")</c>: a URL plus a Lightning Address becomes a paid L402
/// endpoint in one call, through <c>POST /api/producer/claim</c>.
///
/// <para><b>Flow.</b> Quote (free) → phase 1 (402 with invoice and macaroon) → pay through
/// <see cref="PayL402ChallengeTool"/>, the same budget and out-of-band confirmation path every
/// paying tool uses → phase 2 with the byte-identical body and <c>Authorization: L402</c>.</para>
///
/// <para><b>State.</b> One file per exact body, <c>&lt;config dir&gt;/claim/sell-&lt;hash&gt;.json</c>
/// (0600), whose phase only moves forward: <c>challenge</c> (saved before paying) →
/// <c>paying</c> (the wallet may be asked) → <c>paid</c> (preimage saved) → <c>redeemed</c>
/// (a secret-free marker, written only once the returned API key is stored; if storing it fails
/// the claim stays <c>paid</c> with its token, and the next call replays it without paying and
/// stores the rotated key). The only step back is <c>paying</c> → <c>challenge</c>, and only
/// when, in the SAME call that moved it from <c>challenge</c>, the pay path refused before the
/// wallet was asked and the operation ledger has no record of the invoice. A claim that was
/// already <c>paying</c> when a call began is never stepped back or given a new invoice. Only a <c>challenge</c> file may expire. Calls for the same body are
/// serialized by a per-file lock, and every save re-reads the file and refuses to move it
/// backwards.</para>
///
/// <para><b>Money safety.</b> "Nothing was charged" is said only for refusals known to happen
/// before the wallet. Any other failure after the wallet may have been asked is
/// <c>payment_state_unknown</c> with <c>paid: "unknown"</c>, never paid again by this tool.</para>
///
/// <para><b>Secrets.</b> The macaroon, preimage and API key never enter a tool result
/// (shared/credential-boundary.json): the key is stored through <see cref="MerchantKeyStore"/>
/// and the result says where (<c>apiKeyStorage</c>). Every result passes a literal-value
/// redactor once the key exists.</para>
/// </summary>
internal static class ProducerSellUrl
{
    internal const int MaxRedeemAttempts = 4;
    private const string ConfigKey = "lightningEnableApiKey";
    private const int MaxRetryDelaySeconds = 10;

    /// <summary>Used only when the server's quote carries no <c>bodyRule</c> of its own.</summary>
    private const string FallbackBodyRule =
        "The claim body is written once and sent twice: the payment is bound to the target URL, the Lightning "
        + "Address, and the recovery binding. Changing any of them after paying makes the payment unusable, so "
        + "call sell_url again with exactly the same arguments.";

    internal const string RecoveryEmailWarning =
        "An email that already belongs to a Lightning Enable account is refused only after payment "
        + "(merchant_exists), and the paid claim cannot be reused for a different body. Use an email that is "
        + "not registered yet, a Nostr public key, or no recovery.";

    internal const string ReplayRotatedNote =
        "This claim was replayed, so the server rotated the account's API key: the key stored by this call is now "
        + "the only valid one, and any earlier key for this account no longer works.";

    /// <summary>On the quote and on success when the claim has no recovery email and no Nostr key.</summary>
    internal const string RecoveryWarning =
        "No recovery binding (recoveryEmail or recoveryNostrPubkey) is set: the stored API key is this account's only "
        + "credential, and if it is lost the account cannot be recovered. Add one before paying if the operator wants "
        + "a way back in; after paying, a person keeps a backup of the key file named in apiKeyStorage.path.";

    /// <summary>Contract <c>keylessReplayAfterStore</c>: the key this claim stored earlier still applies.</summary>
    internal const string ReplayWithoutKeyNote =
        "The server answered this replay without an API key. This claim's API key was stored earlier, in {path} on "
        + "the machine running the MCP server, and is still there (apiKeyStorage describes it); it is not shown in "
        + "this conversation.";

    /// <summary>
    /// A paid claim whose API key could not be stored (<c>shared/l402-producer-sell-url.json</c>
    /// <c>keyNotSaved</c>): the claim stays <c>paid</c> and retryable, never <c>redeemed</c>.
    /// </summary>
    internal const string KeyNotSaved = "api_key_not_saved";
    internal const string KeyNotSavedStage = "key_storage";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Serializes calls for the same claim body within this process.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<string> SellUrlAsync(
        string? targetUrl,
        string? lightningAddress,
        long? defaultPriceSats,
        string? name,
        string? description,
        string? recoveryEmail,
        string? recoveryNostrPubkey,
        bool listPublicly,
        string? acceptTerms,
        string? confirmationNonce,
        IProducerClaimClient? claimClient,
        IL402HttpClient? l402Client,
        IWalletService? walletService,
        IOperationLedger? ledger,
        IBudgetService? budgetService,
        IPriceService? priceService,
        IPaymentHistoryService? paymentHistory,
        IBudgetConfigurationService? configService,
        McpServer? server,
        SellUrlOptions? options,
        CancellationToken cancellationToken)
    {
        options ??= SellUrlOptions.Default;

        // ── Local checks: nothing is sent, nothing is minted. ──────────────────────────
        targetUrl = targetUrl?.Trim();
        lightningAddress = lightningAddress?.Trim();
        if (string.IsNullOrEmpty(targetUrl))
            return LocalRefusal("invalid_target_url", "targetUrl is required: the https URL of the API to sell.");
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var target)
            || target.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(target.Host))
            return LocalRefusal("invalid_target_url", "targetUrl must be an absolute https URL, like https://api.example.com.");
        if (string.IsNullOrEmpty(lightningAddress) || !lightningAddress.Contains('@'))
            return LocalRefusal("invalid_lightning_address",
                "lightningAddress is required, as name@domain from a wallet provider that supports Lightning Addresses.");
        var email = string.IsNullOrWhiteSpace(recoveryEmail) ? null : recoveryEmail.Trim();
        var pubkey = string.IsNullOrWhiteSpace(recoveryNostrPubkey) ? null : recoveryNostrPubkey.Trim();
        if (email != null && pubkey != null)
            return LocalRefusal("invalid_recovery", "Give recoveryEmail or recoveryNostrPubkey, not both.");
        if (defaultPriceSats is < 0)
            return LocalRefusal("invalid_price", "defaultPriceSats must be positive; omit it for the server default.");
        if (claimClient == null)
            return Failure("not_available", "The producer claim client is not available on this server.", stage: "setup");

        var ctx = new Ctx
        {
            ClaimClient = claimClient,
            L402Client = l402Client,
            // IL402HttpClient is always registered, so the wallet itself says whether it can pay.
            HasWallet = l402Client != null && walletService?.IsConfigured != false,
            Ledger = ledger,
            BudgetService = budgetService,
            PriceService = priceService,
            PaymentHistory = paymentHistory,
            Server = server,
            Options = options,
            ConfigPath = options.ConfigPath ?? configService?.ConfigFilePath ?? DefaultConfigPath(),
            ConfirmationNonce = confirmationNonce,
            RecoveryEmail = email,
            HasRecovery = email != null || pubkey != null,
            Redactor = new SecretRedactor(),
        };
        var stateDir = Path.Combine(Path.GetDirectoryName(ctx.ConfigPath) ?? ".", "claim");
        var serviceName = string.IsNullOrWhiteSpace(name) ? target.Host : name.Trim();

        string? body = null;
        SemaphoreSlim? gate = null;
        IDisposable? claimLock = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(acceptTerms))
            {
                body = BuildBody(targetUrl, serviceName, description, defaultPriceSats, lightningAddress, email, pubkey,
                    listPublicly, acceptTerms.Trim());
                var statePath = Path.GetFullPath(Path.Combine(stateDir, ClaimState.FileNameFor(body)));
                var bodyLock = (options.ProcessLocks ?? Locks).GetOrAdd(statePath, _ => new SemaphoreSlim(1, 1));
                await bodyLock.WaitAsync(cancellationToken);
                gate = bodyLock; // released in finally only once actually held

                // The cross-process claim lock (contract claimLock), held around the whole resume,
                // pay, redeem and store sequence, so two server processes never replay one paid
                // claim at once (each replay rotates the key).
                try
                {
                    claimLock = await ClaimLock.AcquireAsync(statePath, options.ClaimLockTimeout, cancellationToken);
                }
                catch (ConfigLockTimeoutException)
                {
                    return ClaimBusy();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Not busy: the lock file cannot be created at all (contract claimLock).
                    return ctx.Redactor.Redact(ClaimLockFailed(ctx, stateDir, body, ex));
                }
            }

            using (TokenDeadline.UseClock(ctx.Options.UtcNow))
                return Finish(ctx, await RunAsync(ctx, stateDir, body, acceptTerms, serviceName, cancellationToken));
        }
        catch (Exception ex)
        {
            // Whatever escaped, the file says whether money may have moved.
            var saved = body == null ? null : ClaimState.Load(stateDir, body);
            using var clock = TokenDeadline.UseClock(ctx.Options.UtcNow);
            if (saved?.Phase == ClaimState.Paid)
                return Finish(ctx, Paid(saved, "sell_url_failed",
                    $"sell_url stopped after the claim was paid: {CreateAccountTool.Scrub(ex.Message, 200, ctx.Redactor)}. "
                    + "Do not pay again and do not change the arguments: call sell_url again with exactly the same "
                    + "arguments promptly (see recovery.retryDeadlineNote); it finishes the paid claim without paying.",
                    paid: true, retryable: true));
            if (saved?.Phase == ClaimState.Paying)
                return Finish(ctx, Unknown(saved, CreateAccountTool.StoppedAtPaymentStep, ctx.WalletAsked));
            if (saved?.Phase == ClaimState.Redeemed)
                return Finish(ctx, AlreadyClaimed(saved, ctx));
            return Finish(ctx,
                Failure("sell_url_failed", $"sell_url failed: {CreateAccountTool.Scrub(ex.Message, 200, ctx.Redactor)}", stage: "unknown"));
        }
        finally
        {
            claimLock?.Dispose();
            gate?.Release();
        }
    }

    /// <summary>
    /// Every result string is redacted on its decoded text, one by one (registered literals, then
    /// the key patterns; contract redaction rule 5 and <c>scope</c>). The ownership-verification
    /// block is never pattern-redacted (<c>scope.neverRedacted</c>): it loses a value only if that
    /// value is a registered one, such as the API key. There is no pass over the serialized text,
    /// so nothing the per-string pass leaves alone is changed afterwards.
    /// </summary>
    private static string Finish(Ctx ctx, string result)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(result);
        }
        catch (JsonException)
        {
            return ctx.Redactor.Redact(result);
        }
        var redacted = CredentialRedaction.RedactStrings(parsed, ctx.Redactor.Redact,
            path => path.StartsWith("$.verification.", StringComparison.Ordinal)
                || path.StartsWith("$.verification[", StringComparison.Ordinal),
            exemptRedact: ctx.Redactor.RedactLiterals);
        return redacted!.ToJsonString(Indented);
    }

    /// <summary>Contract <c>claimBusy</c>: this call requested and paid nothing. No lock file path.</summary>
    private static string ClaimBusy() =>
        JsonSerializer.Serialize(new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "claim_lock",
            ["error"] = "claim_busy",
            ["message"] = "Another sell_url call for exactly this claim is still running (in this or another MCP "
                          + "server process on this machine), so this call did nothing: it requested and paid nothing. "
                          + "Whether the claim is paid is up to that other call. Wait for it to finish, then call "
                          + "sell_url again with exactly the same arguments: it answers from the saved claim and never "
                          + "requests a new invoice while a payment for it may be in flight. A lock left by a stopped "
                          + "process expires after ten minutes.",
            ["retryable"] = true,
            ["paid"] = "unknown",
            ["paidThisCall"] = false,
        }, Indented);

    /// <summary>
    /// The claim lock cannot be created at all (contract <c>claimLock</c> and <c>claimLockFailed</c>):
    /// the saved state decides. Redeemed: the already-claimed answer. No saved state: the
    /// <c>storage_not_writable</c> refusal. Otherwise <c>claim_lock_failed</c>, paid from the saved
    /// state, with the paid-claim recovery block when it is paid. Nothing requested or paid.
    /// </summary>
    private static string ClaimLockFailed(Ctx ctx, string stateDir, string body, Exception error)
    {
        var reason = CreateAccountTool.Scrub(error.Message, 300, ctx.Redactor);
        var saved = ClaimState.Load(stateDir, body);
        if (saved?.Phase == ClaimState.Redeemed)
            return AlreadyClaimed(saved, ctx);
        if (saved == null)
        {
            if (ctx.Preflight() is { } refusal) return refusal;
            var directory = Path.GetFullPath(stateDir);
            return JsonSerializer.Serialize(CredentialPreflight.ToJson(new PreflightRefusal(CredentialPreflight.NotWritable,
                $"The MCP server cannot create the claim's lock file in {directory} ({reason}), so a new claim could "
                + "not be tracked safely. Nothing was paid or requested. A person can fix that directory on the machine "
                + "running the MCP server, then call again.", directory), "sell_url"), Indented);
        }

        JsonNode paid = saved.Phase switch
        {
            ClaimState.Paid => true,
            ClaimState.Paying => "unknown",
            _ => false,
        };
        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "claim_lock",
            ["error"] = "claim_lock_failed",
            ["retryable"] = true,
            ["paid"] = paid,
            ["paidThisCall"] = false,
            ["detail"] = reason,
            ["message"] = "The claim's lock file could not be created, so this call requested and paid nothing. "
                          + (saved.Phase == ClaimState.Paid
                              ? "The claim is paid; do not pay again. Make the claim directory writable, then call "
                                + "sell_url again with exactly the same arguments promptly (see recovery.retryDeadlineNote)."
                              : saved.Phase == ClaimState.Paying
                                  ? "The claim payment may have been made; do not pay again. Make the claim directory "
                                    + "writable, then call sell_url again with exactly the same arguments: it answers from "
                                    + "the saved claim."
                                  : "Make the claim directory writable, then call sell_url again with exactly the same "
                                    + "arguments."),
        };
        if (saved.Phase == ClaimState.Paid) result["recovery"] = RecoveryBlock(saved);
        return JsonSerializer.Serialize(result, Indented);
    }

    private sealed class Ctx
    {
        public required IProducerClaimClient ClaimClient { get; init; }
        public IL402HttpClient? L402Client { get; init; }
        public bool HasWallet { get; init; }
        public IOperationLedger? Ledger { get; init; }
        public IBudgetService? BudgetService { get; init; }
        public IPriceService? PriceService { get; init; }
        public IPaymentHistoryService? PaymentHistory { get; init; }
        public McpServer? Server { get; init; }
        public required SellUrlOptions Options { get; init; }
        public required string ConfigPath { get; init; }
        public string? ConfirmationNonce { get; init; }
        public string? RecoveryEmail { get; init; }
        public bool HasRecovery { get; init; }
        public required SecretRedactor Redactor { get; init; }
        /// <summary>Set just before this call's pay attempt: paidThisCall 'unknown' only then.</summary>
        public bool WalletAsked { get; set; }
        public string StateDirectory => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ConfigPath)) ?? ".", "claim");

        /// <summary>Null, or a refusal before any invoice is requested or paid.</summary>
        public string? Preflight(bool paying = false)
        {
            var refusal = CredentialPreflight.Check(Options.Environment,
                Path.GetDirectoryName(Path.GetFullPath(ConfigPath))!, StateDirectory);
            if (refusal == null) return null;
            var json = CredentialPreflight.ToJson(refusal, "sell_url");
            // A claim already in phase paying: never "nothing was paid", never a free-retry promise.
            if (paying)
            {
                // The saved invoice may have reached the wallet: paid is unknown, not false.
                json["paid"] = "unknown";
                json["paidThisCall"] = false;
                json["message"] = CredentialPreflight.PayingStateMessage(refusal, "claim",
                    "call sell_url again with exactly the same arguments");
            }
            return JsonSerializer.Serialize(json, Indented);
        }
    }

    private static async Task<string> RunAsync(
        Ctx ctx, string stateDir, string? body, string? acceptTerms, string serviceName, CancellationToken ct)
    {
        // ── Resume: the saved state for this exact body decides. ─────────────────────────
        if (body != null && ClaimState.Load(stateDir, body) is { } saved)
        {
            switch (saved.Phase)
            {
                case ClaimState.Redeemed:
                    return AlreadyClaimed(saved, ctx);
                case ClaimState.Paid:
                    if (PaidClaimNotWritable(saved, ctx) is { } notWritable)
                        return notWritable;
                    return await RedeemAsync(saved, ctx, resumed: true, ct);
                case ClaimState.Paying:
                    // A wallet that can report on the payment hash is asked first (contract
                    // signupState.phases.paying, applied to the claim).
                    var looked = await PaymentLookup.AskAsync(ctx.L402Client, saved.PaymentHash, ct);
                    if (looked.Status == PaymentLookupStatus.Settled)
                    {
                        saved.Preimage = looked.Preimage;
                        saved.Phase = ClaimState.Paid;
                        try
                        {
                            saved.Save(); // the preimage first, before anything else can fail
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // The storage check below decides; a directory it finds writable is not
                            // why the save failed, so the failure stands.
                            if (PaidClaimNotWritable(saved, ctx) is { } refused) return refused;
                            throw;
                        }
                        // Contract phases.paying ORDER (3) + resultParity.paidStateStorage: about to
                        // redeem, so the directory must be writable (durability is not required).
                        if (PaidClaimNotWritable(saved, ctx) is { } settledNotWritable)
                            return settledNotWritable;
                        return await RedeemAsync(saved, ctx, resumed: true, ct);
                    }
                    if (looked.Status == PaymentLookupStatus.Unknown)
                        return Unknown(saved, CreateAccountTool.WalletLookupUnclear, walletAsked: false);
                    // The wallet may have been asked. Same rule as the signup (contract
                    // signupState.phases.paying): never stepped back, deleted or given a new invoice;
                    // only a ledger read from disk that never saw the saved invoice, with that invoice
                    // unexpired, lets this call pay THAT SAME invoice, and the state stays paying.
                    var ledgerSays = CreateAccountTool.ReadLedger(ctx.Ledger, saved.Invoice);
                    if (ledgerSays == CreateAccountTool.LedgerVerdict.NeverSubmitted
                        && !saved.InvoiceExpired(ctx.Options.UtcNow()))
                        return await PayThenRedeemAsync(saved, ctx, ct);
                    return Unknown(saved, CreateAccountTool.LedgerDetail(ledgerSays), walletAsked: false);
                default:
                    if (!saved.IsExpired(ctx.Options.UtcNow()))
                        return await PayThenRedeemAsync(saved, ctx, ct);
                    saved.Delete(); // a challenge the wallet never saw, and expired: worth nothing
                    break;
            }
        }

        // ── 1. The quote (free). ───────────────────────────────────────────────────────
        ClaimHttpResponse quoteResponse;
        try
        {
            quoteResponse = await ctx.ClaimClient.GetQuoteAsync(ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return ProblemResult(ProducerClaimErrors.NetworkError, 0, null, null, null, "quote", paid: false);
        }
        if (quoteResponse.Status != 200)
            return HttpProblem(quoteResponse, "quote");

        var quote = ParseObject(quoteResponse.Body);
        if (quote == null)
            return Failure("invalid_quote", "The claim quote was not valid JSON.", stage: "quote");
        if (quote["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var isEnabled) && !isEnabled)
            return ProblemResult("claim_unavailable", 200, null, null, null, "quote", paid: false);

        var termsVersion = GetString(quote["terms"]?["version"]);
        var quotedSats = GetLong(quote["price"]?["sats"]);
        if (string.IsNullOrEmpty(termsVersion) || quotedSats <= 0)
            return Failure("invalid_quote", "The claim quote has no terms version or price.", stage: "quote");

        if (body == null || !string.Equals(acceptTerms!.Trim(), termsVersion, StringComparison.Ordinal))
        {
            return QuoteResult(quote, termsVersion, acceptTerms, serviceName, ctx.RecoveryEmail != null, ctx.HasRecovery);
        }

        // ── 2. Phase 1: the 402. ───────────────────────────────────────────────────────
        if (!ctx.HasWallet)
            return NoWallet("phase1");

        // Before any invoice exists: refuse when a new key could not be stored durably.
        if (ctx.Preflight() is { } phase1Refusal)
            return phase1Refusal;

        ClaimHttpResponse challengeResponse;
        try
        {
            challengeResponse = await ctx.ClaimClient.PostAsync(body, null, ct);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
        {
            return ProblemResult(ProducerClaimErrors.NetworkError, 0, null, null, null, "phase1", paid: false);
        }

        var challenge = challengeResponse.Status == 402 ? ParseObject(challengeResponse.Body) : null;
        var invoice = GetString(challenge?["invoice"]);
        var macaroon = GetString(challenge?["macaroon"]);
        if (challengeResponse.Status != 402 || string.IsNullOrEmpty(invoice) || string.IsNullOrEmpty(macaroon))
            return HttpProblem(challengeResponse, "phase1");

        var challengeSats = GetLong(challenge!["priceSats"]);
        if (challengeSats <= 0 || challengeSats > quotedSats)
        {
            return Failure("price_changed",
                $"The claim invoice asks for {challengeSats:N0} sats but the quote said {quotedSats:N0}. Nothing "
                + "was paid. Show the operator the new figure and call sell_url again if they agree.",
                stage: "phase1", extra: new JsonObject { ["quotedSats"] = quotedSats, ["invoiceSats"] = challengeSats });
        }

        var state = new ClaimState(stateDir, body)
        {
            ClaimUrl = ctx.ClaimClient.ClaimUrl,
            Invoice = invoice,
            Macaroon = macaroon,
            PaymentHash = GetString(challenge["paymentHash"]),
            ExpiresAt = GetString(challenge["expiresAt"]) ?? challenge["expiresAt"]?.ToString(),
            // The paid token's own deadline, when the server states it (newer servers); kept
            // only when it parses, normalized to ISO 8601 UTC. Never derived from expiresAt.
            TokenExpiresAt = TokenDeadline.Normalize(GetString(challenge["tokenExpiresAt"])),
            PriceSats = challengeSats,
            Phase = ClaimState.Challenge,
            ChallengedAt = ctx.Options.UtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        };
        state.Save(); // before paying: a crash from here on is recoverable

        return await PayThenRedeemAsync(state, ctx, ct);
    }

    // ── Pay ──────────────────────────────────────────────────────────────────────────

    private static async Task<string> PayThenRedeemAsync(ClaimState state, Ctx ctx, CancellationToken ct)
    {
        if (!ctx.HasWallet)
            return NoWallet("payment");

        // Before paying (also a resumed, unpaid challenge). A PAID claim never comes here: it
        // always finishes, whatever the storage looks like.
        if (ctx.Preflight(paying: state.Phase == ClaimState.Paying) is { } paymentRefusal)
            return paymentRefusal;

        // A state resumed in phase paying is never stepped back, whatever the pay path answers.
        var resumedPaying = state.Phase == ClaimState.Paying;
        state.Phase = ClaimState.Paying;
        state.Save();

        // The SAME path pay_l402_challenge runs: budget check, out-of-band confirmation through
        // RequestConfirmationAsync, the atomic reservation, receipts and history. The 402's
        // priceSats is the ceiling, so the budget is checked against it.
        ctx.WalletAsked = true;
        var payJson = await PayL402ChallengeTool.PayL402Challenge(
            invoice: state.Invoice,
            macaroon: state.Macaroon,
            maxSats: (int)Math.Min(state.PriceSats, int.MaxValue),
            confirmationNonce: ctx.ConfirmationNonce,
            challengeHeader: null,
            server: ctx.Server,
            l402Client: ctx.L402Client,
            budgetService: ctx.BudgetService,
            priceService: ctx.PriceService,
            paymentHistory: ctx.PaymentHistory,
            cancellationToken: ct);

        var pay = ParseObject(payJson) ?? new JsonObject();
        if (GetBool(pay["success"]))
        {
            var token = GetString(pay["l402Token"]) ?? string.Empty;
            var prefix = state.Macaroon + ":";
            state.Preimage = token.StartsWith(prefix, StringComparison.Ordinal)
                ? token[prefix.Length..]
                : token[(token.LastIndexOf(':') + 1)..];
            state.Phase = ClaimState.Paid;
            state.Save(); // the preimage first, before anything else can fail
            return await RedeemAsync(state, ctx, resumed: false, ct);
        }

        // Money left the wallet (or is in flight) without a proof: the wallet seam wrote a receipt.
        if (pay["receipt_written"] is JsonValue)
        {
            return Paid(state, "payment_unproven",
                "The claim payment left the wallet (or is in flight), but the wallet returned no proof of payment, "
                + "so the claim cannot be redeemed yet. Do NOT pay again.", paid: true,
                detail: CreateAccountTool.Scrub(pay["error"]?.ToString(), 300));
        }

        // Anything not provably refused before the wallet is ambiguous: keep 'paying'. A FRESH claim
        // refused before the wallet never consults the ledger (round 8 H2): it goes back to challenge.
        // Round 9 (smoke 7, A4): the idempotent wallet's unreadable-ledger refusal asked no wallet, and
        // nothing before this call could have paid an invoice still in challenge, so for a FRESH claim
        // it is pre-wallet too; a resumed paying claim keeps payment_state_unknown (operationLedger.read).
        var ledgerUnreadable = CreateAccountTool.IsLedgerUnreadableRefusal(GetString(pay["error"]));
        var refusedBeforeWallet = resumedPaying
            ? IsKnownPreWalletRefusal(pay) && !LedgerKnows(ctx.Ledger, state.Invoice)
            : IsKnownPreWalletRefusal(pay) || ledgerUnreadable;
        if (!refusedBeforeWallet)
        {
            return Unknown(state, CreateAccountTool.AfterPayDetail(GetString(pay["error"]), IsKnownPreWalletRefusal(pay)),
                walletAsked: true);
        }

        // Refused before the wallet was asked, in THIS call, for a state this call moved from
        // challenge: it goes back to challenge (the invoice can then expire and be replaced, as the
        // wallet never saw it). A state that was already paying when this call began stays paying.
        if (!resumedPaying)
        {
            state.Phase = ClaimState.Challenge;
            state.Save(allowDowngradeFromPaying: true);
        }

        if (GetBool(pay["requiresConfirmation"]))
        {
            return JsonSerializer.Serialize(new JsonObject
            {
                ["success"] = false,
                ["action"] = "sell_url",
                ["stage"] = "payment",
                ["requiresConfirmation"] = true,
                ["confirmationChannel"] = pay["confirmationChannel"]?.DeepClone(),
                ["confirmationReason"] = pay["confirmationReason"]?.DeepClone(),
                ["error"] = "The claim payment requires human confirmation",
                ["message"] = pay["message"]?.DeepClone(),
                ["howToConfirm"] =
                    "Ask the human operator for the confirmation code, then call l402_producer(action=\"sell_url\") "
                    + "again with exactly the same arguments plus confirmationNonce=\"<code-from-human>\".",
                ["expiresInSeconds"] = pay["expiresInSeconds"]?.DeepClone(),
                ["amount"] = pay["amount"]?.DeepClone(),
                ["paid"] = false,
            }, Indented);
        }

        var ledgerWriteFailed = CreateAccountTool.IsLedgerWriteRefusal(GetString(pay["error"]));
        // Contract phases.paying / operationLedger.write: paid false, paidThisCall false, retryable true.
        var refused = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "payment",
            ["error"] = "payment_refused",
            ["message"] = "The claim was not paid: " + CreateAccountTool.Scrub(pay["error"]?.ToString(), 300)
                          + " Nothing was charged.",
            ["retryable"] = true,
            ["paid"] = false,
            ["paidThisCall"] = false,
            ["priceSats"] = state.PriceSats,
            ["nextStep"] = (ledgerUnreadable
                               ? "The operation ledger could not be read, so the wallet was not asked. Fix the file's "
                                 + "access (another program may hold it open), then call sell_url again with the same "
                                 + "arguments. The next call reuses the saved invoice while it is valid; the wallet never "
                                 + "saw it, so once it expires the tool requests a new one."
                               : ledgerWriteFailed
                               ? "The record that guards against a double payment could not be saved, so the wallet was "
                                 + "not asked. Fix that file's permissions (or free disk space) on the machine running the "
                                 + "MCP server, then call sell_url again with the same arguments."
                               : "If a confirmation code was rejected, call sell_url again with the same arguments and no "
                                 + "confirmationNonce to request a new one.")
                           + (resumedPaying
                               ? " The next call pays the same saved invoice while it is valid and never requests a new "
                                 + "one; if that invoice expires first, the tool does not start over on its own."
                               : ""),
        };
        if ((ledgerWriteFailed || ledgerUnreadable) && (ctx.Ledger as OperationLedger)?.Path is { } ledgerFile)
            refused["ledgerFile"] = Path.GetFullPath(ledgerFile);
        if (pay["budget"] is JsonNode budget)
            refused["budget"] = budget.DeepClone();
        if (pay["confirmationChannel"] is JsonNode cc)
            refused["confirmationChannel"] = cc.DeepClone();
        return JsonSerializer.Serialize(refused, Indented);
    }

    /// <summary>
    /// The pay results <see cref="PayL402ChallengeTool"/> returns only BEFORE the wallet is
    /// asked: budget deny, confirmation required or refused by the channel, an invalid or
    /// expired code, an amountless or invalid invoice, the <c>maxSats</c> ceiling, the
    /// reservation refusal, and no wallet. Everything else may have reached the wallet.
    /// </summary>
    internal static bool IsKnownPreWalletRefusal(JsonObject pay)
    {
        if (pay.ContainsKey("budget") || pay.ContainsKey("requiresConfirmation"))
            return true;
        var error = GetString(pay["error"]) ?? string.Empty;
        // Contract operationLedger.write: the 'submitted' record could not be saved, so the wallet
        // was not asked. (An unreadable ledger is not listed: it is pre-wallet only for a fresh claim,
        // decided by the caller; for a resumed paying claim it is unknown.)
        return error.StartsWith("Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix, StringComparison.Ordinal)
               || error.StartsWith("Confirmation code is invalid", StringComparison.Ordinal)
               || error.StartsWith("Invoice has no amount", StringComparison.Ordinal)
               || error.StartsWith("Invoice is required", StringComparison.Ordinal)
               || error.StartsWith("L402 HTTP client not available", StringComparison.Ordinal)
               || error.StartsWith("Budget check failed:", StringComparison.Ordinal)
               || error.StartsWith("NWC wallet not configured", StringComparison.Ordinal)
               || (error.StartsWith("Invoice amount ", StringComparison.Ordinal)
                   && error.Contains(" exceeds maximum ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether the operation ledger has a record of this invoice being submitted, read FROM DISK
    /// (never a per-process cache: another process may have paid it since this one loaded the
    /// file), plus any record this process holds whose append failed. Contract
    /// <c>operationLedger.read</c>: a ledger that cannot be read is NOT "never submitted", so it
    /// counts as knowing (the caller then answers payment_state_unknown and pays nothing).
    /// </summary>
    internal static bool LedgerKnows(IOperationLedger? ledger, string? invoice)
    {
        if (ledger == null || string.IsNullOrEmpty(invoice)) return false;
        try
        {
            return ledger.LookupDurable(IdempotentWalletService.DeriveOperationId(invoice)) != null;
        }
        catch (OperationLedgerUnreadableException)
        {
            return true;
        }
    }

    // ── Phase 2 ──────────────────────────────────────────────────────────────────────

    private static async Task<string> RedeemAsync(ClaimState state, Ctx ctx, bool resumed, CancellationToken ct)
    {
        var authorization = $"L402 {state.Macaroon}:{state.Preimage}";
        ctx.Redactor.Add(state.Macaroon);
        ctx.Redactor.Add(state.Preimage);
        var code = ProducerClaimErrors.NetworkError;
        var status = 0;
        JsonObject? problem = null;
        int? retryAfter = null;

        for (var attempt = 1; attempt <= MaxRedeemAttempts; attempt++)
        {
            ClaimHttpResponse? response = null;
            try
            {
                response = await ctx.ClaimClient.PostAsync(state.Body, authorization, ct);
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested)
            {
                code = ProducerClaimErrors.NetworkError;
                status = 0;
                problem = null;
                retryAfter = null;
            }

            if (response != null)
            {
                // Contract redaction (1): every value under a sensitive member name, at any depth,
                // is redacted from whatever this call returns from here on.
                RegisterServerBody(ctx.Redactor, ParseObject(response.Body));
                if (response.Status == 200 && ParseObject(response.Body) is JsonObject claimed)
                {
                    return SuccessResult(claimed, state, ctx);
                }
                status = response.Status;
                problem = ParseObject(response.Body);
                code = response.Status == 200 ? "claim_failed" : CodeFor(response.Status, problem);
                retryAfter = response.RetryAfterSeconds;

                // The paid token is past the server's window (or otherwise refused): final. The
                // payment is spent, the key cannot be re-issued here, and paying again never helps.
                if (code == ExpiredTokenCode)
                    return ExpiredTokenResult(state, status, problem, ctx.Redactor, attempts: attempt);
            }

            var retry = ProducerClaimErrors.Describe(code, status).Retryable
                        || ProducerClaimErrors.RetryAfterPaymentAlso.Contains(code);
            if (!retry || attempt == MaxRedeemAttempts)
            {
                return ProblemResult(code, status, problem, retryAfter, state, "phase2", paid: true, attempts: attempt,
                    redactor: ctx.Redactor);
            }
            await ctx.Options.Delay(BackoffFor(attempt, retryAfter), ct);
        }

        return ProblemResult(code, status, problem, retryAfter, state, "phase2", paid: true, attempts: MaxRedeemAttempts,
            redactor: ctx.Redactor);
    }

    /// <summary>
    /// Registers the sensitive values of a server body for literal redaction. The claim's own
    /// <c>verification.token</c> is exempt: it is the public ownership-verification value this
    /// tool shows once by design (shared/l402-producer-verify.json), never the API key.
    /// </summary>
    private static void RegisterServerBody(SecretRedactor redactor, JsonObject? body)
    {
        if (body == null) return;
        var copy = (JsonObject)body.DeepClone();
        if (copy["verification"] is JsonObject verification
            && GetString(verification["token"]) is { } token
            && !string.Equals(token, GetString(copy["apiKey"]), StringComparison.Ordinal))
        {
            verification.Remove("token");
        }
        redactor.RegisterSensitive(copy);
    }

    private static TimeSpan BackoffFor(int attempt, int? retryAfter) =>
        TimeSpan.FromSeconds(retryAfter is int s
            ? Math.Clamp(s, 1, MaxRetryDelaySeconds)
            : Math.Min(1 << (attempt - 1), MaxRetryDelaySeconds));

    /// <summary>
    /// The claim's <c>verification</c> block: the ownership token (shown once, stored owner-only
    /// beside config.json so <c>verify</c> finds it), the instructions, and the verify route.
    /// </summary>
    /// <summary>Said when the claim carried a verification block without its token (a replay).</summary>
    internal const string NoVerificationTokenNote = "The claim response carried no token (a replay does not return it). If you never saved the token from the first response, call l402_producer action=verification_token proxy_id={proxyId}.";

    internal static JsonObject? VerificationBlock(JsonObject? raw, string configPath, string proxyId)
    {
        if (raw is null)
        {
            return null;
        }

        var instructions = raw["instructions"] as JsonObject;
        var block = new JsonObject();
        var token = GetString(raw["token"]);
        if (!string.IsNullOrEmpty(token))
        {
            var storage = ProducerVerification.StoreToken(configPath, proxyId, token, "sell_url");
            block["token"] = token;
            block["tokenNote"] = "This ownership-verification token is shown once, here. "
                + ProducerVerification.StorageNote(storage)
                + " Publish it by one method below, replacing <token>, then call l402_producer "
                + $"action=verify proxy_id={proxyId}. Only a verified proxy can be listed.";
            block["tokenStorage"] = JsonSerializer.SerializeToNode(ProducerVerification.StorageJson(storage));
        }
        else
        {
            block["tokenNote"] = NoVerificationTokenNote.Replace("{proxyId}", proxyId, StringComparison.Ordinal);
        }
        if (GetString(instructions?["tokenPlaceholder"]) is { } placeholder)
        {
            block["tokenPlaceholder"] = placeholder;
        }
        block["methods"] = JsonSerializer.SerializeToNode(ProducerVerification.MethodsFrom(instructions));
        if ((GetString(raw["verifyEndpoint"]) ?? GetString(instructions?["verifyEndpoint"])) is { } verifyEndpoint)
        {
            block["verifyEndpoint"] = verifyEndpoint;
        }
        return block;
    }

    private static string SuccessResult(JsonObject claimed, ClaimState state, Ctx ctx)
    {
        var proxy = claimed["proxy"] as JsonObject;
        var rawProxyId = GetString(proxy?["proxyId"]);
        var proxyId = rawProxyId ?? "claim";
        var replayed = GetBool(claimed["replayed"]);
        var keyRotated = GetBool(claimed["keyRotated"]);
        var apiKey = GetString(claimed["apiKey"]);
        var recovery = GetString(claimed["recovery"]);

        var result = new JsonObject
        {
            ["success"] = true,
            ["action"] = "sell_url",
            ["replayed"] = replayed,
            ["keyRotated"] = keyRotated,
            ["proxyUrl"] = proxy?["url"]?.DeepClone(),
            ["manifestUrl"] = proxy?["manifest"]?.DeepClone(),
            ["openapiUrl"] = proxy?["openapi"]?.DeepClone(),
            ["proxyId"] = proxyId,
            ["proxyActive"] = proxy?["active"]?.DeepClone(),
            ["receive"] = claimed["receive"]?.DeepClone(),
            ["paidThrough"] = claimed["paidThrough"]?.DeepClone(),
            ["renew"] = claimed["renew"]?.DeepClone(),
            ["recovery"] = recovery,
            ["listing"] = claimed["listing"]?.DeepClone(),
            ["warnings"] = claimed["warnings"]?.DeepClone() ?? new JsonArray(),
            ["claimPaidSats"] = state.PriceSats,
        };

        if (VerificationBlock(claimed["verification"] as JsonObject, ctx.ConfigPath, proxyId) is { } verification)
        {
            result["verification"] = verification;
        }

        var onlyCopy = recovery == "none" || !ctx.HasRecovery;
        KeyStorage? stored = null;
        if (!string.IsNullOrEmpty(apiKey))
        {
            ctx.Redactor.AddIssuedKey(apiKey);

            // The one key-location rule (MerchantKeyStore). A rotated key may replace only this
            // claim's own earlier keys: the last one stored (storedKeySha256, written only after a
            // successful save) and the one a previous attempt was about to store (keySha256,
            // recorded before its write, so a crash between the two still lets this replay find it).
            var replaceable = keyRotated ? state.KeySha256 : null;
            var alsoReplaceable = keyRotated ? state.PendingKeySha256 : null;
            var environmentKey = ctx.Options.EnvironmentApiKey();
            // A rotated key replaces this claim's own key FILE in place (contract keyFiles), wherever
            // that file is (a suffixed name included), while the file still holds that key.
            var ownKeyFile = keyRotated && state.KeyLocation == MerchantKeyStore.LocationKeyFile
                                        && state.KeyPath != null && state.KeySha256 != null
                ? state.KeyPath
                : null;
            var keyFile = ownKeyFile ?? MerchantKeyStore.ClaimKeyFile(ctx.ConfigPath, rawProxyId);
            var plan = ownKeyFile != null
                ? new KeyTarget(MerchantKeyStore.LocationKeyFile, ownKeyFile)
                : MerchantKeyStore.Plan(ctx.ConfigPath, keyFile, apiKey, environmentKey, replaceable, alsoReplaceable);
            // Contract claimState: the key is recorded as pending before the write; the last-stored
            // fields change only once it is on disk. A key already received is never discarded: if
            // the state file cannot take this note, the key is still stored below.
            state.PendingKeySha256 = MerchantKeyStore.KeySha256(apiKey);
            TrySave(state);
            ctx.Options.CrashPoint?.Invoke("before_key_write");
            stored = MerchantKeyStore.Store(plan, ctx.ConfigPath, keyFile, apiKey, environmentKey, replaceable, alsoReplaceable);
            if (stored.Written)
            {
                state.KeyLocation = stored.Location;
                state.KeyPath = stored.Path;
                state.KeySha256 = state.PendingKeySha256;
                state.PendingKeySha256 = null;
                TrySave(state);
            }

            result["apiKeyStorage"] = MerchantKeyStore.ToJson(stored, includeReplacedRotatedKey: true);
            var lead = "The API key is not shown in this conversation."
                       + (replayed || keyRotated ? " " + ReplayRotatedNote : "");
            var where = !stored.Written
                ? $" It could not be saved ({stored.Error}). The claim stays open: make the location writable, then "
                  + "call sell_url again with exactly the same arguments, promptly: "
                  + (TokenDeadline.IsExpired(state.TokenExpiresAt)
                      ? $"the paid token {TokenDeadline.Window(state.TokenExpiresAt)}, so the server will most likely "
                        + "refuse it (see keyRecovery.retryDeadlineNote)"
                      : $"the server accepts the paid token {TokenDeadline.Window(state.TokenExpiresAt)}")
                  + ". That replays the paid claim without "
                  + "paying, the server rotates the key (this one then stops working), and the new key is stored."
                : stored.Location == MerchantKeyStore.LocationConfig
                    ? (stored.ReplacedRotatedKey
                          ? $" It replaced this claim's earlier key in {stored.Path} ({ConfigKey}) on the machine running "
                            + "the MCP server; restart the MCP server so l402_producer uses it."
                          : $" It is saved in {stored.Path} as {ConfigKey} on the machine running the MCP server"
                            + (stored.Active ? "; restart the MCP server so l402_producer uses it." : "."))
                      + (stored.Active
                          ? ""
                          : $" It is not active: {CredentialEnvironment.ApiKey} in the server's environment names another "
                            + "key and wins. A person replaces that variable's value to use this account.")
                    : stored.ReplacedRotatedKey
                        ? $" It replaced this claim's earlier key in its key file, {stored.Path} (readable only by the "
                          + "account running the MCP server)"
                          + (stored.Active
                              ? $"; it is active: {CredentialEnvironment.ApiKey} in the server's environment is this same key."
                              : $". It is not active: a person sets {CredentialEnvironment.ApiKey} to that file's contents "
                                + "and restarts the server to manage this proxy.")
                    : stored.Active
                        ? $" It was stored in {stored.Path} (readable only by the account running the MCP server), and "
                          + $"it is active: {CredentialEnvironment.ApiKey} in the server's environment is this same key."
                        : stored.ConfigFallbackReason is { } why
                        ? $" The config file could not be updated ({why}), so the key was stored in {stored.Path} "
                          + "(readable only by the account running the MCP server) instead. It is not active yet: a "
                          + $"person fixes the config file and sets {ConfigKey} to that file's contents, or sets "
                          + $"{CredentialEnvironment.ApiKey} to them, and restarts the server."
                        : keyRotated
                        // Contract L8: the configured key could not be recognised as this claim's
                        // earlier key, so it was left in place. If it IS that key, it no longer works.
                        ? $" The key already configured on this server could not be recognised as this claim's earlier "
                          + $"key, so it was left in place and this key was stored in {stored.Path} (readable only by the "
                          + "account running the MCP server) instead of the config file. If the configured key is the "
                          + "earlier key from this claim, it no longer works: the server rotated it. To manage this "
                          + $"proxy, a person opens that file on that machine, sets {CredentialEnvironment.ApiKey} (or "
                          + $"{ConfigKey} in the config file) to its contents, and restarts the server."
                        : $" Another account's key is already configured, so this one was stored in {stored.Path} (readable "
                          + "only by the account running the MCP server) instead of the config file. It is not active: to "
                          + $"manage this proxy, a person opens that file on that machine, sets {CredentialEnvironment.ApiKey} "
                          + "to its contents, and restarts the server.";
            var person = stored.Written
                ? " If a person needs the key itself, they open that file on the MCP server's machine themselves; do not "
                  + "read it into this conversation."
                : "";
            var only = !onlyCopy
                ? ""
                : stored.Written
                    ? " With no recovery contact, the stored file is the account's only copy of its credential."
                    : " With no recovery binding it is the account's only credential.";
            result["apiKeyNote"] = lead + where + person + only;
        }
        else if (state.PendingKeySha256 != null || !StoredKeyIsOnDisk(state))
        {
            // Contract keylessReplayAfterStore: a stored key counts only with keySha256 matching
            // what is on disk and no pendingKeySha256 (a key whose write was never recorded).
            // This port never sends X-API-Key on a claim, so every claim is unauthenticated: a 200
            // must carry the new account's key (contract keyNotReturned). Never a success, never
            // finalized: the state stays 'paid' with its token.
            return KeyNotReturnedResult(result, state, ctx);
        }
        else
        {
            // Contract keylessReplayAfterStore: this claim's key is already on disk (fingerprint
            // matches keySha256), so apiKeyStorage describes that stored key.
            result["apiKeyStorage"] = MerchantKeyStore.ToJson(StoredKeyStorage(state, ctx), includeReplacedRotatedKey: true);
            result["apiKeyNote"] = ReplayWithoutKeyNote.Replace("{path}", state.KeyPath, StringComparison.Ordinal);
        }

        if (stored is { Written: false })
        {
            // The key is not on disk, so the claim is NOT finalized: the state stays 'paid' with the
            // paid token, and the next call replays it (no second payment) and stores the rotated key.
            result["success"] = false;
            result["stage"] = KeyNotSavedStage;
            result["error"] = KeyNotSaved;
            result["paid"] = true;
            result["accountCreated"] = true;
            result["retryable"] = true;
            result["keyRecovery"] = RecoveryBlock(state);
            result["message"] = "Paid, and the account and endpoint were created, but the API key was not saved, so "
                                + "the claim is not finished. Do not pay again and do not change the arguments. Make the "
                                + "key location writable, then call sell_url again with exactly the same arguments, "
                                + "promptly: it replays the paid claim without paying and stores the new key, "
                                + (TokenDeadline.IsExpired(state.TokenExpiresAt)
                                    ? $"but the paid token {TokenDeadline.Window(state.TokenExpiresAt)}, so the server "
                                      + "will most likely refuse it. See "
                                    : $"but only {TokenDeadline.Window(state.TokenExpiresAt)}. See ")
                                + "keyRecovery.retryDeadlineNote.";
            if (!ctx.HasRecovery)
                result["recoveryWarning"] = RecoveryWarning;
            return JsonSerializer.Serialize(result, Indented);
        }

        if (!ctx.HasRecovery)
            result["recoveryWarning"] = RecoveryWarning;

        // Replace the token with a secret-free marker, so a re-call answers "already claimed"
        // instead of buying a second claim. Reached only once the key (if any) is stored.
        ctx.Options.CrashPoint?.Invoke("before_redeemed_marker");
        try
        {
            state.MarkRedeemed(proxyId, GetString(proxy?["url"]), GetString(proxy?["manifest"]), ctx.Options.UtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The key is stored and reported either way. Without the marker a re-call replays the
            // paid claim (never pays again); the server then rotates the key and that call stores it.
            result["stateNote"] = "The claim state file could not be marked finished "
                                  + $"({CreateAccountTool.Scrub(ex.Message, 200, ctx.Redactor)}). The key above is stored. "
                                  + "Do not call sell_url again for this claim unless the stored key is lost: a call "
                                  + "would replay it without paying, and the server would rotate the key.";
        }

        result["message"] = "The URL is now a paid L402 endpoint. Share proxyUrl; buyers pay per call to the "
                            + "Lightning Address, and agents find the price at manifestUrl.";
        return JsonSerializer.Serialize(result, Indented);
    }

    private static void TrySave(ClaimState state)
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

    /// <summary>
    /// Whether a key this claim stored is still where it was put: the recorded stored key, or (a
    /// state file written by an earlier version) the key noted before its write, checked on disk.
    /// </summary>
    private static bool StoredKeyIsOnDisk(ClaimState state)
    {
        if (state.KeySha256 == null || state.KeyPath == null) return false;
        string? onDisk;
        try
        {
            onDisk = state.KeyLocation == MerchantKeyStore.LocationConfig
                ? MerchantKeyStore.ReadConfigKey(state.KeyPath)
                : state.KeyLocation == MerchantKeyStore.LocationKeyFile && File.Exists(state.KeyPath)
                    ? MerchantKeyStore.ReadKeyFileText(state.KeyPath)
                    : null;
        }
        catch
        {
            onDisk = null;
        }
        return onDisk != null && MerchantKeyStore.KeySha256(onDisk) == state.KeySha256;
    }

    /// <summary>
    /// The <c>apiKeyStorage</c> of the key this claim stored earlier (contract
    /// <c>keylessReplayAfterStore</c> and the already-claimed answer). Active: the key the server
    /// will use; the environment key outranks config.json.
    /// </summary>
    private static KeyStorage StoredKeyStorage(ClaimState s, Ctx ctx)
    {
        var written = s.KeyPath != null
                      && (s.KeyLocation == MerchantKeyStore.LocationConfig || s.KeyLocation == MerchantKeyStore.LocationKeyFile);
        var location = written ? s.KeyLocation! : MerchantKeyStore.LocationNone;
        var keySha = s.KeySha256;
        var environmentKey = CredentialEnvironment.UsableValue(ctx.Options.EnvironmentApiKey());
        var active = location switch
        {
            // With a recorded fingerprint: still the slot's key, and no different environment key.
            // Without one (an older state file): active unless a different environment key is set.
            MerchantKeyStore.LocationConfig => keySha != null
                ? MerchantKeyStore.KeySha256(MerchantKeyStore.ReadConfigKey(ctx.ConfigPath)) == keySha
                  && (environmentKey == null || MerchantKeyStore.KeySha256(environmentKey) == keySha)
                : environmentKey == null || environmentKey == MerchantKeyStore.ReadConfigKey(ctx.ConfigPath),
            MerchantKeyStore.LocationKeyFile => keySha != null && environmentKey != null
                                                && MerchantKeyStore.KeySha256(environmentKey) == keySha,
            _ => false,
        };
        return new KeyStorage(written, location, written ? s.KeyPath : null, active,
            written ? null : "This claim's result carried no API key, so none was stored.");
    }

    /// <summary>The final recovery block: support, with the payment hash.</summary>
    private static JsonObject SupportRecovery(ClaimState state, string never) => new()
    {
        ["method"] = "support",
        ["paymentHash"] = state.PaymentHash,
        ["instructions"] = $"Write to support@lightningenable.com with the payment hash {state.PaymentHash} (never the "
                           + "saved state file's contents)." + never,
    };

    /// <summary>
    /// The final recovery block for a payment whose outcome this tool cannot learn (retryable false).
    /// </summary>
    private static JsonObject PaymentCheckRecovery(ClaimState state) => new()
    {
        ["method"] = "support",
        ["paymentHash"] = state.PaymentHash,
        ["instructions"] = $"Check the wallet's payment history for the payment hash {state.PaymentHash}, then write to "
                           + "support@lightningenable.com with it (never the saved state file's contents). Do not pay "
                           + "again and do not change the arguments. Calling sell_url again with the same arguments "
                           + "answers from the saved claim and asks the wallet about the payment (an LND node can report "
                           + "it settled). " + CredentialPreflight.PayingRule("It", "claim")
                           + " Keep the saved claim state.",
    };

    /// <summary>The recovery block of a paid claim whose key this tool cannot give back.</summary>
    private static JsonObject DashboardRecovery(ClaimState state, string never)
    {
        var email = GetString((ParseObject(state.Body)?["recovery"] as JsonObject)?["email"]);
        var dashboard = $"{FirstPartyOrigin.ResolveApiBaseUrl()}/dashboard";
        var recovery = new JsonObject { ["method"] = email != null ? "dashboard" : "support" };
        // Contract keyNotReturned / tokenRefused: dashboardUrl only when the method is dashboard.
        if (email != null) recovery["dashboardUrl"] = dashboard;
        recovery["paymentHash"] = state.PaymentHash;
        recovery["instructions"] = email != null
            ? $"Sign in at {dashboard} with {email} (a sign-in link is emailed to that address), open Settings, and "
              + "regenerate the API key; a person then sets it as LIGHTNING_ENABLE_API_KEY in the MCP server's "
              + "environment and restarts the server. If no account exists for that email, write to "
              + $"support@lightningenable.com with the payment hash {state.PaymentHash}." + never
            : $"Write to support@lightningenable.com with the payment hash {state.PaymentHash} (never the saved state "
              + "file's contents)." + never;
        return recovery;
    }

    /// <summary>Contract <c>keyNotReturned</c>: paid, account created, no key in the answer.</summary>
    private static string KeyNotReturnedResult(JsonObject result, ClaimState state, Ctx ctx)
    {
        const string never = " Do not pay again and do not start a new claim for the same URL.";
        result["success"] = false;
        result["stage"] = KeyNotSavedStage;
        result["error"] = "api_key_not_returned";
        result["paid"] = true;
        result["accountCreated"] = true;
        result["retryable"] = false;
        result["phase"] = ClaimState.Paid;
        result["apiKeyStorage"] = MerchantKeyStore.ToJson(
            new KeyStorage(false, MerchantKeyStore.LocationNone, null, false,
                "The server's answer carried no API key, so none was stored."), includeReplacedRotatedKey: true);
        result["recovery"] = DashboardRecovery(state, never);
        result["message"] = "The claim was paid and the server reports the account and endpoint as created, but its "
                            + "answer carried no API key, so none could be stored. Recover the key as described in "
                            + "recovery.instructions." + never;
        if (!ctx.HasRecovery)
            result["recoveryWarning"] = RecoveryWarning;
        return JsonSerializer.Serialize(result, Indented);
    }

    // ── Results ──────────────────────────────────────────────────────────────────────

    private static string QuoteResult(
        JsonObject quote, string termsVersion, string? acceptTerms, string serviceName, bool hasRecoveryEmail,
        bool hasRecovery)
    {
        var mismatch = !string.IsNullOrWhiteSpace(acceptTerms);
        var result = new JsonObject
        {
            ["success"] = true,
            ["action"] = "sell_url",
            ["stage"] = "quote",
            ["requiresTermsAcceptance"] = true,
            ["paid"] = false,
            ["price"] = quote["price"]?.DeepClone(),
            ["covers"] = quote["covers"]?.DeepClone(),
            ["renewal"] = quote["renewal"]?.DeepClone(),
            ["limits"] = quote["limits"]?.DeepClone(),
            ["terms"] = quote["terms"]?.DeepClone(),
            ["listing"] = quote["listing"]?.DeepClone(),
            // The server's own wording, verbatim, so the agent can show it without another call.
            ["pricingNote"] = quote["pricingNote"]?.DeepClone(),
            ["bodyRule"] = quote["bodyRule"]?.DeepClone() ?? FallbackBodyRule,
            ["name"] = serviceName,
            ["message"] = (mismatch
                              ? $"acceptTerms \"{acceptTerms!.Trim()}\" is not the current terms version. "
                              : "")
                          + "Nothing was sent or charged. Show the operator the claim price, what it covers, the renewal, "
                          + "and the terms link, and get an explicit yes before paying.",
            ["nextStep"] = $"Call l402_producer(action=\"sell_url\") again with the same arguments plus acceptTerms=\"{termsVersion}\".",
        };
        if (hasRecoveryEmail)
            result["recoveryEmailWarning"] = RecoveryEmailWarning;
        if (!hasRecovery)
            result["recoveryWarning"] = RecoveryWarning;
        return JsonSerializer.Serialize(result, Indented);
    }

    private static string AlreadyClaimed(ClaimState s, Ctx ctx)
    {
        var storage = StoredKeyStorage(s, ctx);
        var written = storage.Written;
        var keyPath = storage.Path;
        return JsonSerializer.Serialize(new JsonObject
        {
            ["success"] = true,
            ["action"] = "sell_url",
            ["stage"] = "already_claimed",
            ["alreadyClaimed"] = true,
            ["paidThisCall"] = false,
            ["proxyId"] = s.ProxyId,
            ["proxyUrl"] = s.ProxyUrl,
            ["manifestUrl"] = s.ManifestUrl,
            ["paymentHash"] = s.PaymentHash,
            ["apiKeyStorage"] = MerchantKeyStore.ToJson(storage, includeReplacedRotatedKey: true),
            ["redeemedAt"] = s.RedeemedAt,
            ["message"] = $"This exact claim was already completed at {s.RedeemedAt}. Nothing was paid again. "
                          + (written
                              ? $"The API key was stored in {keyPath} on the machine running the MCP server; it is not shown in this conversation."
                              : "The server returned no API key for this claim, so none was stored.")
                          + " Selling a different URL or changing the details is a new claim and a new payment.",
        }, Indented);
    }

    /// <summary>
    /// A paid claim is resumed in a non-durable deployment, but not into a directory that cannot
    /// be written: the token is not sent, because the key it would issue could not be stored
    /// (the same rule as the signup's paidStateStorage).
    /// </summary>
    private static string? PaidClaimNotWritable(ClaimState state, Ctx ctx)
    {
        var refusal = CredentialPreflight.CheckWritable(
            Path.GetDirectoryName(Path.GetFullPath(ctx.ConfigPath))!, ctx.StateDirectory);
        if (refusal == null) return null;
        var result = CredentialPreflight.ToJson(refusal, "sell_url");
        result["paid"] = true;
        result["paidThisCall"] = false;
        result["retryable"] = true;
        result["message"] = $"The claim is already paid, but the MCP server cannot write to {refusal.Directory}, so the "
                            + "paid token was not sent: the API key it would issue could not be stored. Do not pay again "
                            + "and do not change the arguments. A person can fix that directory's permissions on the "
                            + "machine running the MCP server; then call sell_url again with exactly the same arguments "
                            + "promptly (see recovery.retryDeadlineNote).";
        result["recovery"] = RecoveryBlock(state);
        return JsonSerializer.Serialize(result, Indented);
    }

    private static string Unknown(ClaimState state, string detail, bool walletAsked)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "payment",
            ["error"] = "payment_state_unknown",
            ["message"] =
                "The claim payment may have been made: the attempt did not finish cleanly after the wallet may have "
                + "been asked. Do NOT pay again and do not change the arguments. Check the wallet's payment history "
                + "for the payment hash, then contact support@lightningenable.com with it.",
            ["retryable"] = false,
            ["paid"] = "unknown",
            // resultParity (same rule as the signup): 'unknown' only on the call that asked the
            // wallet; false on every other call.
            ["paidThisCall"] = walletAsked ? "unknown" : false,
            // Final answer: the final recovery shape, never the retry block.
            ["recovery"] = PaymentCheckRecovery(state),
            // A fixed sentence per verdict, never text the wallet or an exception supplied.
            ["detail"] = detail,
        };
        return JsonSerializer.Serialize(result, Indented);
    }

    /// <summary>
    /// A paid answer. <paramref name="retryable"/> true only when the same arguments can finish the
    /// claim (a saved paid token), and then the retry recovery block; otherwise the final block.
    /// </summary>
    private static string Paid(ClaimState state, string code, string message, bool paid, string? detail = null,
        bool retryable = false)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = state.Phase == ClaimState.Paid ? "phase2" : "payment",
            ["error"] = code,
            ["message"] = message,
            ["retryable"] = retryable,
            ["paid"] = paid,
            ["recovery"] = retryable ? RecoveryBlock(state) : PaymentCheckRecovery(state),
        };
        if (!string.IsNullOrEmpty(detail)) result["detail"] = detail;
        return JsonSerializer.Serialize(result, Indented);
    }

    private static string NoWallet(string stage) =>
        Failure("no_wallet",
            "No spending wallet is configured, so the claim cannot be paid. Configure LND, NWC, or Strike "
            + "(setup_wallet), then call sell_url again with the same arguments. Nothing was minted or charged.",
            stage: stage);

    private static string HttpProblem(ClaimHttpResponse response, string stage)
    {
        var problem = ParseObject(response.Body);
        return ProblemResult(CodeFor(response.Status, problem), response.Status, problem, response.RetryAfterSeconds,
            null, stage, paid: false);
    }

    private static string CodeFor(int status, JsonObject? problem)
    {
        var code = GetString(problem?["error"]);
        if (!string.IsNullOrEmpty(code)) return code;
        return status switch
        {
            404 => ProducerClaimErrors.FeatureNotEnabled,
            429 => ProducerClaimErrors.RateLimited,
            0 => ProducerClaimErrors.NetworkError,
            _ => $"http_{status}",
        };
    }

    private static readonly HashSet<string> ProblemCoreMembers = new(StringComparer.Ordinal)
    {
        "type", "title", "status", "detail", "error", "message", "instance", "traceId",
        // Never echo a challenge's secrets, should a 402 body ever reach this path.
        "macaroon", "invoice", "preimage", "apiKey",
    };

    private static string ProblemResult(
        string code, int status, JsonObject? problem, int? retryAfter, ClaimState? state, string stage, bool paid,
        int? attempts = null, SecretRedactor? redactor = null)
    {
        // The code may be the server's own "error" member: a copied server string like any other
        // (contract redaction.scope.serverDetailText). A table code passes through unchanged.
        code = CreateAccountTool.ScrubServerText(code, 100, redactor);
        var info = ProducerClaimErrors.Describe(code, status);
        // After payment, a refusal phase 2 re-checks (a resolver or provider briefly down) can clear
        // on a later call with the same arguments: retryable.
        var retryable = info.Retryable || (paid && ProducerClaimErrors.RetryAfterPaymentAlso.Contains(code));
        var message = paid && code == "merchant_exists"
            ? ProducerClaimErrors.MerchantExistsAfterPayment
            : paid ? PaidWording(info.Message) : info.Message;
        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = stage,
            ["error"] = code,
            ["message"] = message,
            ["retryable"] = retryable,
            ["paid"] = paid,
        };
        if (status > 0) result["httpStatus"] = status;
        var detail = GetString(problem?["detail"]) ?? GetString(problem?["message"]);
        if (!string.IsNullOrEmpty(detail)) result["detail"] = CreateAccountTool.ScrubServerText(detail, 300, redactor);
        if (retryAfter is int ra) result["retryAfterSeconds"] = ra;
        if (attempts is int n) result["redeemAttempts"] = n;

        if (problem != null)
        {
            var extras = new JsonObject();
            foreach (var (key, value) in problem)
            {
                // Contract redaction (2): a sensitive member is never copied, at any depth.
                if (!ProblemCoreMembers.Contains(key) && !CredentialRedaction.IsSensitiveMember(key, value) && value is not null)
                    extras[key] = ScrubStrings(CredentialRedaction.WithoutSensitiveMembers(value)!, redactor);
            }
            if (extras.Count > 0) result["problem"] = extras;
        }

        if (paid && state != null)
        {
            // The recovery shape always matches retryable: the retry block only when the same
            // arguments can finish the claim; otherwise the final block (support, payment hash).
            result["recovery"] = retryable
                ? RecoveryBlock(state)
                : SupportRecovery(state, " Do not pay again and do not start a new claim for the same URL.");
        }
        else if (!paid)
        {
            result["note"] = "A refusal before payment costs nothing. Fix the named field and call sell_url again.";
        }
        return JsonSerializer.Serialize(result, Indented);
    }

    internal const string ExpiredTokenCode = "invalid_l402_token";

    /// <summary>
    /// The error table speaks for a refusal BEFORE payment ("Nothing was invoiced"). After the
    /// claim is paid that is false, so its first sentence is kept and the rest replaced.
    /// </summary>
    internal static string PaidWording(string tableMessage)
    {
        var cut = tableMessage.IndexOf(" Nothing", StringComparison.Ordinal);
        if (cut < 0 && !tableMessage.StartsWith("Nothing", StringComparison.Ordinal)) return tableMessage;
        var cause = cut < 0 ? "" : tableMessage[..cut] + " ";
        return cause + "The claim is already paid: do not pay again and do not change the arguments. Call sell_url "
               + "again with exactly the same arguments promptly, before the paid token expires (see "
               + "recovery.retryDeadlineNote): it redeems the saved paid token without paying.";
    }

    /// <summary>
    /// When a call-again stops working: the claim TOKEN's own expiry, the macaroon's
    /// <c>expires</c> caveat (<see cref="TokenDeadline"/>), when it can be read. The 402's
    /// <c>expiresAt</c> is the invoice's expiry (minutes) and is never given as the deadline.
    /// </summary>
    /// <summary>
    /// The window in one clause: with no stated token deadline, the issue time goes INSIDE the
    /// limited-time parenthesis ("(about an hour ..., set by the server; the challenge was issued
    /// at ...)"), never as a second parenthesis.
    /// </summary>
    private static string AcceptanceWindow(ClaimState state)
    {
        var window = TokenDeadline.Window(state.TokenExpiresAt);
        if (TokenDeadline.Iso(state.TokenExpiresAt) != null || TokenDeadline.Iso(state.ChallengedAt) is not { } issued
            || !window.EndsWith(')'))
            return window;
        return window[..^1] + $"; the challenge was issued at {issued})";
    }

    internal static string RetryDeadlineNote(ClaimState state) =>
        (TokenDeadline.IsExpired(state.TokenExpiresAt)
            ? $"This claim's paid token {TokenDeadline.Window(state.TokenExpiresAt)}, so the server will most likely "
              + "refuse the replay (invalid_l402_token). A call to sell_url with exactly the same arguments still tries "
              + "once and pays nothing. When the replay is refused:"
            : $"The server accepts this claim's paid token {AcceptanceWindow(state)}"
              + ". Fix the problem and call sell_url again with exactly the same arguments promptly. After that the "
              + "server refuses the replay (invalid_l402_token):")
        + " the payment is not lost and the account may already exist, but the API key can no longer be re-issued "
        + "through this tool. Recovery is then the dashboard, signing in with the claim's recovery email and "
        + "regenerating the API key, or, with no recovery email, support@lightningenable.com with the payment hash. "
        + "Never pay again for the same claim.";

    /// <summary>A paid claim whose token the server no longer accepts: final, never "pay again".</summary>
    private static string ExpiredTokenResult(ClaimState state, int status, JsonObject? problem, SecretRedactor? redactor,
        int? attempts = null)
    {
        const string never = " Do not pay again and do not start a new claim for the same URL.";
        var recovery = DashboardRecovery(state, never);

        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "phase2",
            ["error"] = ExpiredTokenCode,
            ["message"] = "The claim payment was made, and if an earlier sell_url call reported success (or "
                          + "api_key_not_saved), the account and endpoint exist. The paid token is no longer accepted "
                          + "by the server (its validity, set by the server, has passed), so the API key cannot "
                          + "be re-issued through this tool. Recover as described in recovery.instructions." + never,
            ["retryable"] = false,
            ["paid"] = true,
        };
        if (status > 0) result["httpStatus"] = status;
        var detail = GetString(problem?["detail"]) ?? GetString(problem?["message"]);
        if (!string.IsNullOrEmpty(detail)) result["detail"] = CreateAccountTool.ScrubServerText(detail, 300, redactor);
        if (attempts is int n) result["redeemAttempts"] = n; // parity with the other phase-2 answers
        result["recovery"] = recovery;
        return JsonSerializer.Serialize(result, Indented);
    }

    /// <summary>
    /// Contract redaction.scope.serverDetailText: every string inside a copied problem member, whatever
    /// the member's name, gets the server-error scrub (registered values, the unanchored key-shape
    /// pass and the credential-prefix patterns), never the anchored pass alone.
    /// </summary>
    private static JsonNode ScrubStrings(JsonNode node, SecretRedactor? redactor)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                    if (o[key] is { } child) o[key] = ScrubStrings(child.DeepClone(), redactor);
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (a[i] is { } item) a[i] = ScrubStrings(item.DeepClone(), redactor);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var text):
                return JsonValue.Create(CreateAccountTool.ScrubServerText(text, 300, redactor))!;
            default:
                return node;
        }
    }

    private static JsonObject RecoveryBlock(ClaimState state) => new()
    {
        ["paymentSpent"] = state.Preimage != null ? true : "unknown",
        ["paymentHash"] = state.PaymentHash,
        ["stateFile"] = state.FilePath,
        // The token's own expiry as the server stated it, or null; never the invoice's expiresAt.
        ["tokenExpiresAt"] = TokenDeadline.Iso(state.TokenExpiresAt),
        ["retryDeadlineNote"] = RetryDeadlineNote(state),
        ["instructions"] = state.Preimage != null
            ? "The claim payment is spent; do not pay again. The saved claim state lets this tool finish the claim "
              + "without paying: do not open, edit or share it. To retry, call l402_producer(action=\"sell_url\") "
              + "again with exactly the same arguments promptly, before the deadline in retryDeadlineNote; the tool skips the payment and finishes the paid claim. If it keeps failing, contact "
              + "support@lightningenable.com with the payment hash only."
            : "No proof of payment was saved, and the wallet may have paid. Do not pay again and do not change the "
              + "arguments; calling sell_url again with the same arguments answers from the saved file. "
              + CredentialPreflight.PayingRule("It", "claim")
              + " Check the wallet's payment history for the payment hash, then contact "
              + "support@lightningenable.com with the payment hash only. Keep the saved claim state: do not open, edit "
              + "or share it.",
    };

    private static string LocalRefusal(string code, string message) =>
        JsonSerializer.Serialize(new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = "input",
            ["error"] = code,
            ["message"] = message + " Nothing was sent or charged.",
            ["retryable"] = false,
            ["paid"] = false,
        }, Indented);

    private static string Failure(string code, string message, string stage, JsonObject? extra = null)
    {
        var result = new JsonObject
        {
            ["success"] = false,
            ["action"] = "sell_url",
            ["stage"] = stage,
            ["error"] = code,
            ["message"] = message,
            ["retryable"] = false,
            ["paid"] = false,
        };
        if (extra != null)
        {
            foreach (var (k, v) in extra) result[k] = v?.DeepClone();
        }
        return JsonSerializer.Serialize(result, Indented);
    }

    // ── Body: one canonical serialization, shared with the Python port ───────────────

    /// <summary>
    /// The claim body, serialized ONCE, canonically (<c>shared/l402-producer-sell-url.json</c>
    /// <c>canonicalBody</c>): fixed key order, compact separators, UTF-8, no HTML escaping, and
    /// only <c>"</c>, <c>\</c> and control characters escaped (<c>\b \f \n \r \t</c>, else
    /// lowercase <c>\u00xx</c>). This is exactly Python's
    /// <c>json.dumps(separators=(",", ":"), ensure_ascii=False)</c>, so both ports send the
    /// same bytes and name the same state file.
    /// </summary>
    internal static string BuildBody(
        string targetUrl, string name, string? description, long? defaultPriceSats, string lightningAddress,
        string? email, string? pubkey, bool listPublicly, string acceptTerms)
    {
        var sb = new StringBuilder("{");
        Field(sb, "targetUrl"); Str(sb, targetUrl);
        sb.Append(','); Field(sb, "name"); Str(sb, name);
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.Append(','); Field(sb, "description"); Str(sb, description.Trim());
        }
        if (defaultPriceSats is > 0)
        {
            sb.Append(','); Field(sb, "defaultPriceSats");
            sb.Append(defaultPriceSats.Value.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append(','); Field(sb, "receive"); sb.Append('{'); Field(sb, "lightningAddress"); Str(sb, lightningAddress); sb.Append('}');
        if (email != null)
        {
            sb.Append(','); Field(sb, "recovery"); sb.Append('{'); Field(sb, "email"); Str(sb, email); sb.Append('}');
        }
        else if (pubkey != null)
        {
            sb.Append(','); Field(sb, "recovery"); sb.Append('{'); Field(sb, "nostrPubkey"); Str(sb, pubkey); sb.Append('}');
        }
        sb.Append(','); Field(sb, "listPublicly"); sb.Append(listPublicly ? "true" : "false");
        sb.Append(','); Field(sb, "acceptTerms"); Str(sb, acceptTerms);
        return sb.Append('}').ToString();

        static void Field(StringBuilder b, string key)
        {
            Str(b, key);
            b.Append(':');
        }
    }

    private static void Str(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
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
        node is JsonValue v
            ? v.TryGetValue<long>(out var l) ? l
            : v.TryGetValue<double>(out var d) ? (long)d
            : v.TryGetValue<string>(out var s) && long.TryParse(s, out var p) ? p : 0
            : 0;

    private static bool GetBool(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static string DefaultConfigPath() => HomePaths.ConfigFilePath();

    // ── Scratch state ────────────────────────────────────────────────────────────────

    /// <summary>Thrown when a save would move the state file backwards.</summary>
    internal sealed class ClaimStateConflictException(string message) : InvalidOperationException(message);

    /// <summary>
    /// The claim, one file per exact body: <c>claim/sell-&lt;sha256(body)[:16]&gt;.json</c>, 0600.
    /// The phase only moves forward (see <see cref="ProducerSellUrl"/>).
    /// </summary>
    internal sealed class ClaimState
    {
        public const string Challenge = "challenge";
        public const string Paying = "paying";
        public const string Paid = "paid";
        public const string Redeemed = "redeemed";

        private static int Rank(string? phase) => phase switch
        {
            Paying => 1,
            Paid => 2,
            Redeemed => 3,
            _ => 0,
        };

        public ClaimState(string directory, string body)
        {
            Body = body;
            FilePath = Path.Combine(directory, FileNameFor(body));
        }

        public string Body { get; }
        public string FilePath { get; }
        public string? ClaimUrl { get; set; }
        public string? Invoice { get; set; }
        public string? Macaroon { get; set; }
        public string? PaymentHash { get; set; }
        public string? ExpiresAt { get; set; }
        /// <summary>The paid token's deadline as the server stated it (claim 402 <c>tokenExpiresAt</c>), or null.</summary>
        public string? TokenExpiresAt { get; set; }
        public long PriceSats { get; set; }
        public string Phase { get; set; } = Challenge;
        public string? Preimage { get; set; }
        public string? ProxyId { get; set; }
        public string? ProxyUrl { get; set; }
        public string? ManifestUrl { get; set; }
        /// <summary>
        /// Contract <c>claimState.lastStored</c>: where the LAST key actually written for this claim
        /// went (<c>written: true</c>). Never set from a plan or a failed write, so a claim started
        /// by either port can be resumed by the other.
        /// </summary>
        public string? KeyLocation { get; set; }
        public string? KeyPath { get; set; }

        /// <summary>SHA-256 of that last stored key: lets a rotated key replace only this claim's own.</summary>
        public string? KeySha256 { get; set; }

        /// <summary>
        /// Contract <c>claimState.pending</c>: SHA-256 of a key received but not (yet) stored. Set
        /// before the write, cleared once it lands, so a crash between the write and the state save
        /// still lets the next replay replace that key where it went.
        /// </summary>
        public string? PendingKeySha256 { get; set; }

        /// <summary>When the 402 was received; the server's token window runs from about then.</summary>
        public string? ChallengedAt { get; set; }

        public string? RedeemedAt { get; set; }

        public static string FileNameFor(string body)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
            return $"sell-{hash[..16]}.json";
        }

        /// <summary>Only a <c>challenge</c> the wallet never saw can expire.</summary>
        public bool IsExpired(DateTimeOffset now) => Phase == Challenge && InvoiceExpired(now);

        /// <summary>The saved invoice's own deadline has passed (any phase); unreadable counts as passed.</summary>
        public bool InvoiceExpired(DateTimeOffset now) =>
            !DateTimeOffset.TryParse(ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
            || expires <= now;

        public static ClaimState? Load(string directory, string body)
        {
            var path = Path.Combine(directory, FileNameFor(body));
            if (!File.Exists(path)) return null;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
                // Same file name but a different body would be a hash collision; refuse it.
                if (GetString(o["body"]) != body) return null;
                return new ClaimState(directory, body)
                {
                    ClaimUrl = GetString(o["claimUrl"]),
                    Invoice = GetString(o["invoice"]),
                    Macaroon = GetString(o["macaroon"]),
                    PaymentHash = GetString(o["paymentHash"]),
                    ExpiresAt = GetString(o["expiresAt"]),
                    TokenExpiresAt = GetString(o["tokenExpiresAt"]),
                    PriceSats = GetLong(o["priceSats"]),
                    Phase = GetString(o["phase"]) ?? Challenge,
                    Preimage = GetString(o["preimage"]),
                    ProxyId = GetString(o["proxyId"]),
                    ProxyUrl = GetString(o["proxyUrl"]),
                    ManifestUrl = GetString(o["manifestUrl"]),
                    KeyLocation = GetString(o["keyLocation"]),
                    KeyPath = GetString(o["keyPath"]),
                    KeySha256 = GetString(o["keySha256"]),
                    PendingKeySha256 = GetString(o["pendingKeySha256"]),
                    ChallengedAt = GetString(o["challengedAt"]),
                    RedeemedAt = GetString(o["redeemedAt"]),
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Replace the token with a secret-free marker of the finished claim. The key fields keep
        /// describing the last key actually written (contract <c>claimState</c>).
        /// </summary>
        public void MarkRedeemed(string proxyId, string? proxyUrl, string? manifestUrl, DateTimeOffset now)
        {
            Phase = Redeemed;
            Invoice = null;
            Macaroon = null;
            Preimage = null;
            ProxyId = proxyId;
            ProxyUrl = proxyUrl;
            ManifestUrl = manifestUrl;
            RedeemedAt = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            Save();
        }

        /// <summary>
        /// Writes the state, re-reading the file first: a save never moves the phase backwards,
        /// except <c>paying</c> → <c>challenge</c> when <paramref name="allowDowngradeFromPaying"/>
        /// is set AND the file still says <c>paying</c>.
        /// </summary>
        public void Save(bool allowDowngradeFromPaying = false)
        {
            var directory = Path.GetDirectoryName(FilePath)!;

            var onDisk = Load(directory, Body);
            if (onDisk != null && Rank(onDisk.Phase) > Rank(Phase))
            {
                var permitted = allowDowngradeFromPaying && onDisk.Phase == Paying && Phase == Challenge;
                if (!permitted)
                    throw new ClaimStateConflictException(
                        $"The claim state moved to '{onDisk.Phase}' elsewhere; not overwriting it with '{Phase}'.");
            }

            var o = new JsonObject
            {
                ["version"] = 1,
                ["claimUrl"] = ClaimUrl,
                ["body"] = Body,
                ["paymentHash"] = PaymentHash,
                ["expiresAt"] = ExpiresAt,
                ["priceSats"] = PriceSats,
                ["phase"] = Phase,
            };
            if (TokenExpiresAt != null) o["tokenExpiresAt"] = TokenExpiresAt;
            if (Invoice != null) o["invoice"] = Invoice;
            if (Macaroon != null) o["macaroon"] = Macaroon;
            if (Preimage != null) o["preimage"] = Preimage;
            if (ProxyId != null) o["proxyId"] = ProxyId;
            if (ProxyUrl != null) o["proxyUrl"] = ProxyUrl;
            if (ManifestUrl != null) o["manifestUrl"] = ManifestUrl;
            if (KeyLocation != null) o["keyLocation"] = KeyLocation;
            if (KeyPath != null) o["keyPath"] = KeyPath;
            if (KeySha256 != null) o["keySha256"] = KeySha256;
            if (PendingKeySha256 != null) o["pendingKeySha256"] = PendingKeySha256;
            if (ChallengedAt != null) o["challengedAt"] = ChallengedAt;
            if (RedeemedAt != null) o["redeemedAt"] = RedeemedAt;

            // The credential writer: temp file restricted before the token goes in, flushed,
            // renamed over the old state, read back. A crash mid-write never leaves a torn file.
            CredentialFile.Write(FilePath, o.ToJsonString(Indented));
        }

        public void Delete()
        {
            try { File.Delete(FilePath); } catch { /* best effort */ }
        }
    }
}
