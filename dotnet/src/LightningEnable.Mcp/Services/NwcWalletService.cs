using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Models;
using NBitcoin.Secp256k1;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// Service for interacting with a Lightning wallet via Nostr Wallet Connect (NWC).
/// Implements NIP-47 wallet connect protocol with proper secp256k1 cryptography.
/// </summary>
public class NwcWalletService : IWalletService, IDisposable
{
    // JSON options that don't escape special characters (needed for correct Nostr event ID)
    private static readonly JsonSerializerOptions NostrJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Track recently used preimages to detect stale relay responses.
    // Some NWC relays (e.g. Coinos) ignore #e tag filters and return cached
    // responses from previous payments. We reject any preimage already used.
    // Capped at MaxUsedPreimages to prevent unbounded memory growth.
    private const int MaxUsedPreimages = 10000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _usedPreimages = new();

    private static void PruneUsedPreimagesIfNeeded()
    {
        if (_usedPreimages.Count <= MaxUsedPreimages) return;

        // Remove oldest entries (by timestamp) to get back to 75% capacity
        var toRemove = _usedPreimages
            .OrderBy(kvp => kvp.Value)
            .Take(_usedPreimages.Count - (MaxUsedPreimages * 3 / 4))
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in toRemove)
        {
            _usedPreimages.TryRemove(key, out _);
        }
    }

    private readonly NwcConfig? _config;
    private readonly ECPrivKey? _privateKey;
    private readonly ECXOnlyPubKey? _publicKey;
    private readonly string? _myPubkeyHex;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    // Auto-detect cache. When _config.Encryption == "auto", the first call to
    // SendNwcRequestAsync triggers a one-time fetch of the wallet's NIP-47 INFO
    // event (kind 13194); the resolved scheme ("nip04" or "nip44_v2") is stored
    // here and reused for the lifetime of the service instance. The lock
    // serialises concurrent first-request fetches so we don't open N relay
    // connections at startup.
    private string? _resolvedAutoEncryption;
    private readonly SemaphoreSlim _autoResolveLock = new(1, 1);

    /// <summary>
    /// How long to wait for the NIP-47 INFO event before falling back to NIP-04.
    /// Made internal so tests can override with reflection. Kept short so a missing
    /// or stale relay never delays a real request by more than a few seconds.
    /// </summary>
    internal static TimeSpan AutoResolveTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Per-relay connect budget on the pay/send path. Bounds each relay's WebSocket handshake so a
    /// hung / black-holed primary relay fails over to the next advertised relay quickly instead of
    /// blocking on the OS TCP/socket-read timeout (tens of seconds — or indefinitely for a host
    /// that accepts the TCP connection but never completes the upgrade). Long enough for a
    /// slow-but-healthy relay's handshake, short enough to fail over well before the send path's
    /// 30s receive timeout. Internal + mutable so tests can shorten it to keep failover tests fast.
    /// </summary>
    internal static TimeSpan SendPerRelayConnectBudget = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Test-only instrumentation. Incremented every time
    /// <see cref="FetchEncryptionFromInfoEventAsync"/> is actually invoked
    /// (i.e., NOT when the cache short-circuits). Tests assert this stays at 1
    /// across multiple <see cref="ResolveAutoEncryptionAsync"/> calls to verify
    /// the cache is working — preferred over wall-clock timing thresholds which
    /// flake on busy CI agents.
    /// </summary>
    internal int InfoEventFetchCount;

    public NwcWalletService(HttpClient httpClient, IBudgetConfigurationService? budgetConfigService = null)
        : this(httpClient, ResolveConnectionString(budgetConfigService))
    {
    }

    /// <summary>
    /// Builds a service bound to an EXPLICIT connection string rather than the one the
    /// environment/config selects. Used by wallet onboarding (<c>setup_wallet</c>) to probe a
    /// connection string a human just pasted, before anything is written to disk.
    /// </summary>
    internal NwcWalletService(HttpClient httpClient, string? connectionString)
    {
        _httpClient = httpClient;

        _config = NwcConfig.TryParse(connectionString);

        if (_config != null)
        {
            // Outbound encryption override. Default is "auto" (per NwcEncryption.Default)
            // which fetches the wallet's NIP-47 INFO event and picks the strongest
            // advertised scheme. NWC_ENCRYPTION lets the operator pin to "auto",
            // "nip04", or "nip44_v2" — useful when the INFO fetch is unreliable on
            // a particular relay or when the wallet doesn't publish kind 13194 and
            // the operator already knows which scheme it accepts. Invalid values are
            // ignored with a warning so a typo doesn't silently break requests on a
            // previously-working wallet.
            var encOverride = Environment.GetEnvironmentVariable("NWC_ENCRYPTION");
            if (!string.IsNullOrWhiteSpace(encOverride))
            {
                var normalized = encOverride.Trim().ToLowerInvariant();
                if (NwcEncryption.IsValid(normalized))
                {
                    _config = _config with { Encryption = normalized };
                    Console.Error.WriteLine($"[NWC] Outbound encryption overridden via NWC_ENCRYPTION: {normalized}");
                }
                else
                {
                    Console.Error.WriteLine($"[NWC] Ignoring invalid NWC_ENCRYPTION='{encOverride}' (allowed: {NwcEncryption.AllowedValuesCsv}). Falling back to default '{NwcEncryption.Default}'.");
                }
            }

            // Derive secp256k1 key pair from secret
            var secretBytes = Convert.FromHexString(_config.Secret);
            if (ECPrivKey.TryCreate(secretBytes, out var privKey))
            {
                _privateKey = privKey;
                _publicKey = privKey.CreateXOnlyPubKey();
                _myPubkeyHex = Convert.ToHexString(_publicKey.ToBytes()).ToLowerInvariant();
            }
        }
    }

    /// <summary>
    /// The connection string the environment/config selects: <c>NWC_CONNECTION_STRING</c>
    /// first, then <c>wallets.nwcConnectionString</c> in the config file.
    /// </summary>
    private static string? ResolveConnectionString(IBudgetConfigurationService? budgetConfigService)
    {
        var connectionString = Environment.GetEnvironmentVariable("NWC_CONNECTION_STRING");
        if (string.IsNullOrEmpty(connectionString) || connectionString.StartsWith("${"))
        {
            // Env var not set or not expanded - try config file
            connectionString = budgetConfigService?.Configuration?.Wallets?.NwcConnectionString;
            if (!string.IsNullOrEmpty(connectionString))
            {
                Console.Error.WriteLine("[NWC] Using connection string from config file");
            }
        }
        return connectionString;
    }

    public bool IsConfigured => _config != null && _privateKey != null;

    public string ProviderName => "NWC";

    public NwcConfig? GetConfig() => _config;

    public async Task<NwcPaymentResult> PayInvoiceAsync(string bolt11, CancellationToken cancellationToken = default)
    {
        void DebugLog(string msg)
        {
            Console.Error.WriteLine($"[NWC] {msg}");
        }

        DebugLog("=== PayInvoiceAsync called ===");
        DebugLog($"Invoice: {bolt11[..Math.Min(30, bolt11.Length)]}...");

        if (_config == null || _privateKey == null)
        {
            DebugLog("ERROR: NWC not configured");
            return NwcPaymentResult.Failed("NOT_CONFIGURED", "NWC connection string not configured. Set NWC_CONNECTION_STRING environment variable.");
        }

        try
        {
            // Create NIP-47 pay_invoice request
            var request = new JsonObject
            {
                ["method"] = "pay_invoice",
                ["params"] = new JsonObject
                {
                    ["invoice"] = bolt11
                }
            };

            // Extract payment hash from BOLT11 for preimage verification
            var expectedPaymentHash = ExtractPaymentHashFromBolt11(bolt11);
            DebugLog($"Payment hash from BOLT11: {(expectedPaymentHash != null ? Convert.ToHexString(expectedPaymentHash).ToLowerInvariant() : "PARSE_FAILED")}");

            DebugLog("Sending NWC request...");
            var outcome = await SendNwcRequestAsync(request, cancellationToken, expectedPaymentHash);

            if (!outcome.Success)
            {
                DebugLog($"ERROR: {outcome.FormatFailure()}");
                // Map structured failure kind to a stable error code so callers can
                // discriminate (e.g. retry on no_response, abort on connect_failed).
                var code = outcome.FailureKind switch
                {
                    FailKindConnect => "CONNECTION_ERROR",
                    FailKindNoResponse => "NO_RESPONSE",
                    FailKindCancelled => "CANCELLED",
                    FailKindProtocol => "PROTOCOL_ERROR",
                    _ => "ERROR"
                };
                return NwcPaymentResult.Failed(code, outcome.FormatFailure() ?? "Unknown NWC failure");
            }

            var response = outcome.Response!;
            DebugLog($"Got response (result_type: {response["result_type"]?.GetValue<string>() ?? "unknown"})");

            return MapPayInvoiceResponse(response, expectedPaymentHash, DebugLog);
        }
        catch (Exception ex)
        {
            DebugLog($"EXCEPTION: {ex.Message}");
            DebugLog($"Stack: {ex.StackTrace}");
            return NwcPaymentResult.Failed("EXCEPTION", ex.Message);
        }
    }

    /// <summary>
    /// Maps a successful NWC pay_invoice response envelope to an <see cref="NwcPaymentResult"/>.
    /// Extracted from <see cref="PayInvoiceAsync"/> so the settled-but-unprovable branches can
    /// be unit-tested without a live relay. <paramref name="expectedPaymentHash"/> (parsed from
    /// the paid BOLT11) is used as the reconciliation tracking_id when the wallet settles without
    /// a usable preimage.
    /// </summary>
    internal static NwcPaymentResult MapPayInvoiceResponse(
        JsonObject response,
        byte[]? expectedPaymentHash,
        Action<string>? debug = null)
    {
        void Log(string msg) => debug?.Invoke(msg);

        // Check for error response — a real provider error means the payment did NOT
        // settle, so this stays a retryable failure.
        var error = response["error"]?.AsObject();
        if (error != null)
        {
            var code = error["code"]?.GetValue<string>() ?? "UNKNOWN";
            var message = error["message"]?.GetValue<string>() ?? "Unknown error";
            Log($"NWC Error: {code} - {message}");
            return NwcPaymentResult.Failed(code, message);
        }

        // Extract preimage from result. Read every step defensively: a non-object
        // "result" (response["result"] as a bare value) would throw on .AsObject(), and
        // a non-string "preimage" (e.g. a JSON number) would throw on .GetValue<string>().
        // Either exception propagates to the generic catch in PayInvoiceAsync ->
        // Failed("EXCEPTION") -> retryable -> double-pay. A settled payment (no "error")
        // whose preimage is missing OR the wrong type is settled-but-unprovable, not a
        // failure, and must reach the SucceededWithoutPreimage branch below. (Mirrors the
        // Python nwc_wallet non-dict-result / non-str-preimage guards.)
        var result = response["result"] as JsonObject;
        string? preimage = null;
        if (result?["preimage"] is JsonValue preimageValue
            && preimageValue.TryGetValue<string>(out var preimageStr))
        {
            preimage = preimageStr;
        }

        Log($"Preimage present: {!string.IsNullOrEmpty(preimage)}, length: {preimage?.Length ?? 0}");

        if (string.IsNullOrEmpty(preimage))
        {
            // The wallet reported NO error, so the payment SETTLED — the funds are gone.
            // Returning Failed here made the consumer (L402HttpClient) throw "Payment
            // failed" WITHOUT recording the spend, so the agent retries and pays twice
            // (and the budget under-counts). A settled payment with no preimage is
            // settled-but-unprovable, NOT a failure — return SucceededWithoutPreimage,
            // exactly like the invalid-format branch below (and the SucceededWithoutPreimage
            // contract in Models/NwcConfig.cs).
            Log("No preimage in result object — settled but unprovable");
            var trackingId = expectedPaymentHash != null
                ? Convert.ToHexString(expectedPaymentHash).ToLowerInvariant()
                : "unknown";
            return NwcPaymentResult.SucceededWithoutPreimage(
                trackingId,
                "The payment settled, but the wallet returned no preimage, so L402/MPP " +
                "verification is not possible without a real preimage.");
        }

        // Validate preimage format (should be 64 hex chars = 32 bytes).
        // This detection used to only WARN and then return the value anyway — so a
        // Coinos UUID went out to the agent in the field L402 treats as proof of
        // payment, producing an Authorization header the server always rejects.
        // A value that isn't a preimage is not proof of anything: report the payment
        // as settled (the funds ARE gone — reporting failure would invite a retry
        // and a double-spend) but WITHOUT a preimage.
        if (!Preimage.IsValid(preimage))
        {
            Log("WARNING: Preimage is not valid 64 hex chars");
            var looksLikeUuid = preimage.Contains('-') && preimage.Length == 36;
            if (looksLikeUuid)
            {
                Log("DETECTED: Preimage looks like a UUID - Coinos internal transfer bug");
            }

            var detail = looksLikeUuid
                ? "The wallet returned a UUID instead of a preimage (known Coinos internal-transfer bug). "
                : "The wallet returned a value that is not a valid 64-character hex preimage. ";

            return NwcPaymentResult.SucceededWithoutPreimage(
                preimage,
                detail +
                "The payment settled, but L402/MPP verification is not possible without a real " +
                "preimage. Paying an external Lightning invoice (rather than an internal transfer " +
                "within the same wallet provider) normally returns one.");
        }

        Log("Returning preimage");
        return NwcPaymentResult.Succeeded(preimage);
    }

    public async Task<NwcBalanceInfo> GetBalanceAsync(CancellationToken cancellationToken = default)
    {
        if (_config == null || _privateKey == null)
        {
            throw new InvalidOperationException("NWC connection string not configured");
        }

        // Create NIP-47 get_balance request
        var request = new JsonObject
        {
            ["method"] = "get_balance",
            ["params"] = new JsonObject()
        };

        var outcome = await SendNwcRequestAsync(request, cancellationToken);

        if (!outcome.Success)
        {
            // Bubble the actual failure reason instead of collapsing every failure
            // into a generic "Failed to connect" — that string was misleading because
            // SendNwcRequestAsync reaches this code path on connect failure, no-response
            // timeout, encryption mismatch, AND unexpected exceptions.
            throw new InvalidOperationException(outcome.FormatFailure() ?? "Unknown NWC failure");
        }

        var response = outcome.Response!;

        // Check for error
        var error = response["error"]?.AsObject();
        if (error != null)
        {
            var message = error["message"]?.GetValue<string>() ?? "Unknown error";
            throw new InvalidOperationException($"Get balance failed: {message}");
        }

        // Extract balance
        var result = response["result"]?.AsObject();
        var balanceMsat = result?["balance"]?.GetValue<long>() ?? 0;

        return new NwcBalanceInfo { BalanceMsat = balanceMsat };
    }

    /// <summary>
    /// NIP-47 <c>get_info</c>: what the wallet says about itself — most usefully the
    /// <c>methods</c> it supports. Used by wallet onboarding to prove a pasted connection
    /// string reaches a live wallet, and to tell the operator whether that wallet can pay
    /// (<c>pay_invoice</c>) rather than only receive.
    ///
    /// Returns the raw NIP-47 <c>result</c> object. Throws with the underlying failure
    /// reason — never with the connection string — when the request cannot be completed.
    /// </summary>
    internal async Task<JsonObject> GetInfoAsync(CancellationToken cancellationToken = default)
    {
        if (_config == null || _privateKey == null)
        {
            throw new InvalidOperationException("NWC connection string not configured");
        }

        var request = new JsonObject
        {
            ["method"] = "get_info",
            ["params"] = new JsonObject()
        };

        var outcome = await SendNwcRequestAsync(request, cancellationToken);

        if (!outcome.Success)
        {
            throw new InvalidOperationException(outcome.FormatFailure() ?? "Unknown NWC failure");
        }

        var response = outcome.Response!;

        var error = response["error"]?.AsObject();
        if (error != null)
        {
            var message = error["message"]?.GetValue<string>() ?? "Unknown error";
            throw new InvalidOperationException($"Get info failed: {message}");
        }

        return response["result"]?.AsObject() ?? new JsonObject();
    }

    /// <summary>
    /// Creates a Lightning invoice using NIP-47 make_invoice method.
    /// Note: Not all NWC wallets support this method.
    /// </summary>
    public async Task<WalletInvoiceResult> CreateInvoiceAsync(
        long amountSats,
        string? memo = null,
        int expirySecs = 3600,
        CancellationToken cancellationToken = default)
    {
        if (_config == null || _privateKey == null)
        {
            return WalletInvoiceResult.Failed("NOT_CONFIGURED",
                "NWC connection string not configured. Set NWC_CONNECTION_STRING environment variable.");
        }

        try
        {
            // Create NIP-47 make_invoice request
            // Amount is in millisatoshis for NWC
            var request = new JsonObject
            {
                ["method"] = "make_invoice",
                ["params"] = new JsonObject
                {
                    ["amount"] = amountSats * 1000, // Convert to millisatoshis
                    ["description"] = memo ?? "Lightning payment",
                    ["expiry"] = expirySecs
                }
            };

            Console.Error.WriteLine($"[NWC] Creating invoice for {amountSats} sats...");

            var outcome = await SendNwcRequestAsync(request, cancellationToken);

            if (!outcome.Success)
            {
                var code = outcome.FailureKind switch
                {
                    FailKindConnect => "CONNECTION_ERROR",
                    FailKindNoResponse => "NO_RESPONSE",
                    FailKindCancelled => "CANCELLED",
                    FailKindProtocol => "PROTOCOL_ERROR",
                    _ => "ERROR"
                };
                return WalletInvoiceResult.Failed(code, outcome.FormatFailure() ?? "Unknown NWC failure");
            }

            var response = outcome.Response!;

            var error = response["error"]?.AsObject();
            if (error != null)
            {
                var code = error["code"]?.GetValue<string>() ?? "UNKNOWN";
                var message = error["message"]?.GetValue<string>() ?? "Unknown error";
                return WalletInvoiceResult.Failed(code, message);
            }

            var result = response["result"]?.AsObject();
            var bolt11 = result?["invoice"]?.GetValue<string>();
            var paymentHash = result?["payment_hash"]?.GetValue<string>();

            if (string.IsNullOrEmpty(bolt11))
            {
                return WalletInvoiceResult.Failed("NO_INVOICE", "No invoice returned from wallet");
            }

            Console.Error.WriteLine($"[NWC] Invoice created");

            return WalletInvoiceResult.Succeeded(
                paymentHash ?? "",
                bolt11,
                amountSats,
                DateTime.UtcNow.AddSeconds(expirySecs));
        }
        catch (Exception ex)
        {
            return WalletInvoiceResult.Failed("EXCEPTION", ex.Message);
        }
    }

    /// <summary>
    /// Checks invoice status - NIP-47 doesn't have a standard method for this.
    /// </summary>
    public Task<WalletInvoiceStatus> GetInvoiceStatusAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        // NIP-47 doesn't have a standard invoice lookup method
        return Task.FromResult(WalletInvoiceStatus.Failed("NOT_SUPPORTED",
            "NWC does not support invoice status lookup. Check your wallet app directly."));
    }

    /// <summary>
    /// Gets BTC price ticker - not supported by NWC.
    /// </summary>
    public Task<WalletTickerResult> GetTickerAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(WalletTickerResult.NotSupported());
    }

    /// <summary>
    /// Sends an on-chain Bitcoin payment - not supported by NWC protocol.
    /// </summary>
    public Task<OnChainPaymentResult> SendOnChainAsync(
        string address,
        long amountSats,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(OnChainPaymentResult.NotSupported());
    }

    /// <summary>
    /// Exchanges currency - not supported by NWC protocol.
    /// </summary>
    public Task<CurrencyExchangeResult> ExchangeCurrencyAsync(
        string sourceCurrency,
        string targetCurrency,
        decimal amount,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(CurrencyExchangeResult.NotSupported());
    }

    /// <summary>
    /// Gets all currency balances - NWC is Lightning-only (no fiat).
    /// </summary>
    public async Task<MultiCurrencyBalance> GetAllBalancesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var balance = await GetBalanceAsync(cancellationToken);
            var sats = balance.BalanceSats;

            // Convert to BTC for consistency
            return MultiCurrencyBalance.Succeeded(new List<CurrencyBalance>
            {
                new CurrencyBalance
                {
                    Currency = "BTC",
                    Available = sats / 100_000_000m,
                    Total = sats / 100_000_000m,
                    Pending = 0
                }
            });
        }
        catch (Exception ex)
        {
            return MultiCurrencyBalance.Failed("ERROR", ex.Message);
        }
    }

    /// <summary>
    /// Outcome of an NWC request round-trip. Carries either a successful response or a
    /// structured failure reason (kind + detail) so callers can surface the actual cause
    /// instead of collapsing every failure into a generic "connect failed" message.
    /// </summary>
    internal sealed record NwcSendOutcome(JsonObject? Response, string? FailureKind, string? FailureDetail)
    {
        public bool Success => Response != null;
        public static NwcSendOutcome Ok(JsonObject response) => new(response, null, null);
        public static NwcSendOutcome Fail(string kind, string detail) => new(null, kind, detail);

        /// <summary>
        /// Renders this outcome as a user-facing message suitable for an error string.
        /// Returns null if the outcome was successful.
        /// </summary>
        public string? FormatFailure() =>
            Success ? null : $"NWC request failed ({FailureKind}): {FailureDetail}";
    }

    // Failure-kind constants — used by FormatFailure() and asserted by tests so we
    // don't drift the user-facing error contract.
    internal const string FailKindConnect = "connect_failed";
    internal const string FailKindNoResponse = "no_response";
    internal const string FailKindCancelled = "cancelled";
    internal const string FailKindProtocol = "protocol_error";
    internal const string FailKindUnknown = "unknown";

    /// <summary>
    /// Opens a <see cref="ClientWebSocket"/> to the first reachable advertised relay, trying each
    /// relay in <paramref name="relays"/> order. Each relay's connect attempt is bounded by
    /// <paramref name="perRelayConnectBudget"/> so a hung / black-holed relay (one that accepts the
    /// TCP connection or drops SYNs but never completes the WebSocket upgrade) can't consume the OS
    /// TCP/socket-read timeout and starve the remaining relays of any attempt. A connect FAILURE —
    /// either a socket error (refused / DNS / malformed) OR the per-relay budget firing while the
    /// caller token is still live — disposes the half-open socket and fails over to the next relay;
    /// the last failure is thrown only once EVERY relay is exhausted (so the single-relay case keeps
    /// its throw-on-failure behaviour, which the caller maps to a structured connect failure /
    /// NIP-04 fallback). CALLER cancellation (<paramref name="ct"/> cancelled — the passed-in token,
    /// or an overall probe timeout linked into it) propagates immediately rather than failing over.
    /// The caller owns disposing the returned socket.
    /// </summary>
    private static async Task<ClientWebSocket> ConnectToFirstReachableRelayAsync(
        IReadOnlyList<string> relays, TimeSpan perRelayConnectBudget, CancellationToken ct)
    {
        Exception? lastError = null;
        foreach (var relay in relays)
        {
            ct.ThrowIfCancellationRequested();
            var ws = new ClientWebSocket();

            // Bound THIS relay's handshake. The linked child is cancelled by either the caller's
            // token OR the per-relay budget; we disambiguate the two in the catch below so a budget
            // expiry fails over (relay's fault) while a caller cancel propagates (caller's intent).
            using var perRelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            perRelayCts.CancelAfter(perRelayConnectBudget);
            try
            {
                Console.Error.WriteLine($"[NWC] Connecting to: {relay}");
                await ws.ConnectAsync(new Uri(relay), perRelayCts.Token).ConfigureAwait(false);
                Console.Error.WriteLine($"[NWC] Connected, state: {ws.State}");
                return ws;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // CALLER cancelled (their token, or an overall probe timeout linked into ct) —
                // propagate immediately; don't fail over. Caller cancel takes precedence over a
                // per-relay budget that may have fired in the same instant.
                ws.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                // Either the per-relay budget fired (perRelayCts cancelled, caller token STILL live
                // — a hung/black-holed relay) or a genuine connect error (refused / DNS / malformed
                // Uri). Both are relay CONNECT FAILURES: dispose the half-open socket, record, and
                // fail over to the next advertised relay.
                ws.Dispose();
                if (perRelayCts.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"[NWC] Relay {relay} connect exceeded per-relay budget ({perRelayConnectBudget.TotalSeconds:0.##}s); trying next");
                    lastError = new TimeoutException(
                        $"Connect to {relay} exceeded the per-relay budget of {perRelayConnectBudget.TotalSeconds:0.##}s", ex);
                }
                else
                {
                    Console.Error.WriteLine($"[NWC] Relay {relay} unreachable ({ex.GetType().Name}: {ex.Message}); trying next");
                    lastError = ex;
                }
            }
        }

        // Every advertised relay failed to connect (refused or per-relay timeout).
        throw lastError ?? new InvalidOperationException("NWC connection string missing relay URL");
    }

    /// <summary>
    /// Picks the strongest encryption scheme advertised in <paramref name="encryptionTagValue"/>,
    /// which is the value of the NIP-47 INFO event's <c>encryption</c> tag (a space-separated
    /// list of supported schemes per the spec, e.g. <c>"nip04 nip44_v2"</c>).
    /// Prefers <see cref="NwcEncryption.Nip44V2"/> when both are listed; otherwise picks
    /// <see cref="NwcEncryption.Nip04"/>; falls back to <see cref="NwcEncryption.Nip04"/>
    /// when the tag is empty/missing/unknown (NIP-04 is the original NIP-47 default so it's
    /// the safest fallback for spec-pre-13194 wallets).
    /// Pulled out as a static method so it can be unit-tested without a relay.
    /// </summary>
    internal static string PickEncryptionFromInfoTag(string? encryptionTagValue)
    {
        if (string.IsNullOrWhiteSpace(encryptionTagValue))
            return NwcEncryption.Nip04;

        var schemes = encryptionTagValue
            .Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .ToHashSet();

        if (schemes.Contains(NwcEncryption.Nip44V2)) return NwcEncryption.Nip44V2;
        if (schemes.Contains(NwcEncryption.Nip04)) return NwcEncryption.Nip04;
        return NwcEncryption.Nip04;
    }

    /// <summary>
    /// Resolves the outbound encryption scheme by fetching the wallet's NIP-47 INFO
    /// event (kind 13194). Caches on the service instance — subsequent calls return
    /// the cached choice without a relay round trip. On any failure (relay unreachable,
    /// timeout, malformed event) falls back to <see cref="NwcEncryption.Nip04"/>, which
    /// is the original NIP-47 default and what every spec-pre-13194 wallet expects.
    /// </summary>
    /// <remarks>
    /// Concurrent first calls are serialised by <see cref="_autoResolveLock"/> so we
    /// don't open N relay connections for N parallel first-requests at startup.
    /// </remarks>
    internal async Task<string> ResolveAutoEncryptionAsync(CancellationToken cancellationToken)
    {
        // Fast-path cache check (volatile read is fine — single-writer once initialised)
        if (_resolvedAutoEncryption != null)
            return _resolvedAutoEncryption;

        await _autoResolveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring the lock — another caller may have populated it.
            if (_resolvedAutoEncryption != null)
                return _resolvedAutoEncryption;

            var resolved = await FetchEncryptionFromInfoEventAsync(cancellationToken).ConfigureAwait(false);
            _resolvedAutoEncryption = resolved;
            Console.Error.WriteLine($"[NWC] Auto-detect resolved outbound encryption: {resolved}");
            return resolved;
        }
        finally
        {
            _autoResolveLock.Release();
        }
    }

    /// <summary>
    /// One-shot WebSocket REQ for the wallet's kind 13194 (NIP-47 INFO) event,
    /// reads the <c>encryption</c> tag, and returns the picked scheme. Always returns
    /// a value — exceptions and timeouts are translated to the NIP-04 fallback.
    /// </summary>
    private async Task<string> FetchEncryptionFromInfoEventAsync(CancellationToken cancellationToken)
    {
        if (_config == null) return NwcEncryption.Nip04;

        // Test-only: count actual fetcher invocations so cache-hit tests can
        // assert this stays at 1 instead of relying on wall-clock thresholds.
        System.Threading.Interlocked.Increment(ref InfoEventFetchCount);

        ClientWebSocket? ws = null;
        try
        {
            using var timeout = new CancellationTokenSource(AutoResolveTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            // Connect to the first reachable relay, failing over across the advertised list. A dead
            // OR hung primary relay must not defeat the auto-detect probe when a working relay is
            // listed. Give each relay only a SLICE of the overall AutoResolveTimeout so a single
            // hung relay can't consume the whole probe budget and starve the others of an attempt;
            // the linked token still caps the TOTAL probe at AutoResolveTimeout regardless, and the
            // probe is best-effort (it falls back to NIP-04), so err toward staying within the 3s.
            var infoPerRelayBudget = TimeSpan.FromMilliseconds(
                AutoResolveTimeout.TotalMilliseconds / Math.Max(1, _config.Relays.Count));
            ws = await ConnectToFirstReachableRelayAsync(_config.Relays, infoPerRelayBudget, linked.Token).ConfigureAwait(false);

            // Subscribe to the wallet's INFO event. NIP-47 says the wallet service
            // SHOULD publish kind 13194 — relays usually have it stored, so this
            // returns quickly with EVENT then EOSE. If the wallet hasn't published
            // one (older implementation), we hit EOSE without an EVENT and fall back.
            var subId = Guid.NewGuid().ToString("N")[..8];
            var reqMessage = new JsonArray
            {
                "REQ",
                subId,
                new JsonObject
                {
                    ["kinds"] = new JsonArray { 13194 },
                    ["authors"] = new JsonArray { _config.WalletPubkey },
                    ["limit"] = 1
                }
            };
            var reqBytes = Encoding.UTF8.GetBytes(reqMessage.ToJsonString(NostrJsonOptions));
            await ws.SendAsync(reqBytes, WebSocketMessageType.Text, true, linked.Token).ConfigureAwait(false);

            var buffer = new byte[8192];
            var sb = new StringBuilder();
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, linked.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;

                var message = sb.ToString();
                sb.Clear();

                var parsed = JsonNode.Parse(message)?.AsArray();
                if (parsed == null || parsed.Count < 2) continue;

                var msgType = parsed[0]?.GetValue<string>();
                if (msgType == "EVENT" && parsed.Count >= 3)
                {
                    // Validate the subscription id matches the one we just generated.
                    // A relay (or hostile peer) could otherwise inject an unsolicited
                    // EVENT we'd treat as the wallet's INFO event and silently downgrade
                    // (or upgrade) the encryption scheme used for real NIP-47 calls.
                    var rcvSubId = parsed[1]?.GetValue<string>();
                    if (rcvSubId != subId) continue;

                    var ev = parsed[2]?.AsObject();
                    if (ev?["kind"]?.GetValue<int>() != 13194) continue;

                    // Defence in depth: verify the event was published by the wallet
                    // pubkey we're talking to.
                    var pubkeyHex = ev["pubkey"]?.GetValue<string>();
                    if (!string.Equals(pubkeyHex, _config.WalletPubkey, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Cryptographic verification of the event signature. Without this,
                    // a malicious relay could forge a kind 13194 event attributed to
                    // the wallet pubkey and force an encryption downgrade or DoS.
                    // VerifyNostrEventSignature recomputes the event id from the
                    // canonical serialisation and verifies the BIP340 Schnorr signature
                    // against the claimed pubkey — so any tampered tag (including the
                    // encryption tag we're about to read) breaks verification.
                    if (!VerifyNostrEventSignature(ev))
                    {
                        Console.Error.WriteLine("[NWC] INFO event signature verification failed; ignoring");
                        continue;
                    }

                    var encTagValue = ev["tags"]?.AsArray()
                        .Select(t => t?.AsArray())
                        .Where(t => t != null && t.Count >= 2 && t[0]?.GetValue<string>() == "encryption")
                        .Select(t => t![1]?.GetValue<string>())
                        .FirstOrDefault();
                    return PickEncryptionFromInfoTag(encTagValue);
                }
                else if (msgType == "EOSE")
                {
                    // EOSE is sub-id-scoped too — ignore EOSEs for other subscriptions.
                    var rcvSubId = parsed[1]?.GetValue<string>();
                    if (rcvSubId != subId) continue;
                    // No INFO event in stored history — older wallet that never
                    // published 13194. Fall back to NIP-04.
                    Console.Error.WriteLine("[NWC] No NIP-47 INFO event found; falling back to NIP-04");
                    return NwcEncryption.Nip04;
                }
            }

            Console.Error.WriteLine("[NWC] WS closed before INFO event arrived; falling back to NIP-04");
            return NwcEncryption.Nip04;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller cancellation must propagate untouched so awaiting tasks can shut
            // down cleanly. The outer SendNwcRequestAsync wrapper translates this to
            // a cancelled outcome.
            throw;
        }
        catch (OperationCanceledException)
        {
            // Internal AutoResolveTimeout fired; safe fallback.
            Console.Error.WriteLine($"[NWC] INFO-event fetch timed out after {AutoResolveTimeout.TotalSeconds}s; falling back to NIP-04");
            return NwcEncryption.Nip04;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NWC] INFO-event fetch failed ({ex.GetType().Name}: {ex.Message}); falling back to NIP-04");
            return NwcEncryption.Nip04;
        }
        finally
        {
            // ws is owned here (created via the connect helper, not a `using`) — dispose it
            // explicitly after a best-effort graceful close. Null when every relay was unreachable
            // (the helper threw before returning a socket).
            if (ws != null)
            {
                if (ws.State == WebSocketState.Open)
                {
                    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None).ConfigureAwait(false); }
                    catch { /* best-effort close */ }
                }
                ws.Dispose();
            }
        }
    }

    /// <summary>
    /// Sends a NIP-47 request, choosing the outbound encryption scheme so that a wallet which
    /// advertises one scheme but only answers the other still works without operator action.
    ///
    /// <list type="bullet">
    /// <item>Pinned scheme (<c>NWC_ENCRYPTION=nip04|nip44_v2</c>): one attempt, exactly as pinned.</item>
    /// <item>Auto (default), read-only methods: try the verified scheme (or the INFO-event pick),
    /// and on <c>no_response</c> retry once with the other scheme. The first scheme the wallet
    /// answers is remembered for the rest of the session.</item>
    /// <item>Auto, <c>pay_invoice</c>: never sent under two schemes (a slow wallet could settle
    /// both). If no scheme is verified yet, a read-only <c>get_info</c> negotiation runs first;
    /// the payment is then sent once, under the verified scheme only.</item>
    /// </list>
    ///
    /// When the wallet answers neither scheme the failure says so plainly: that rules out an
    /// encryption mismatch and points at the wallet or the connection itself.
    /// </summary>
    private async Task<NwcSendOutcome> SendNwcRequestAsync(JsonObject request, CancellationToken cancellationToken, byte[]? expectedPaymentHash = null)
    {
        if (_config == null || _privateKey == null || _publicKey == null || _myPubkeyHex == null)
            return NwcSendOutcome.Fail(FailKindUnknown, "NWC connection string not configured");

        if (_config.Encryption != NwcEncryption.Auto)
        {
            var pinned = await SendNwcRequestOnceAsync(request, _config.Encryption, RequestReceiveTimeout, cancellationToken, expectedPaymentHash);
            return pinned.FailureKind == FailKindNoResponse
                ? NwcSendOutcome.Fail(FailKindNoResponse, PinnedSchemeSilentMessage(_config.Encryption))
                : pinned;
        }

        var method = request["method"]?.GetValue<string>();
        if (method == "pay_invoice")
        {
            // Read the field ONCE into a local: a concurrent read-only call that finds the wallet
            // silent clears it, and the payment must go out under a scheme this call saw verified.
            var scheme = _verifiedEncryption;
            if (scheme == null)
            {
                var negotiation = await NegotiateEncryptionAsync(cancellationToken);
                if (!negotiation.Success)
                {
                    return NwcSendOutcome.Fail(negotiation.FailureKind!,
                        $"{negotiation.FailureDetail} No payment was sent.");
                }

                scheme = _verifiedEncryption;
                if (scheme == null)
                {
                    // Verified a moment ago, cleared by a concurrent call that found the wallet
                    // silent. Refuse instead of guessing a scheme for a payment.
                    return NwcSendOutcome.Fail(FailKindNoResponse,
                        "The wallet stopped answering while the payment was being prepared. No payment was sent.");
                }
            }

            var paid = await SendNwcRequestOnceAsync(request, scheme, RequestReceiveTimeout, cancellationToken, expectedPaymentHash);
            if (paid.FailureKind == FailKindNoResponse)
            {
                // The wallet answered this scheme earlier but not now. Do NOT retry the payment
                // under the other scheme (it may still settle). Forget the verified scheme so the
                // next call re-negotiates with a read-only request.
                _verifiedEncryption = null;
                return NwcSendOutcome.Fail(FailKindNoResponse,
                    $"Wallet did not answer the payment within {RequestReceiveTimeout.TotalSeconds:0}s using {scheme}, " +
                    "a scheme it answered earlier this session, so this is not an encryption mismatch. " +
                    "The payment may still settle: check the wallet's history before paying again.");
            }
            return paid;
        }

        return await SendWithEncryptionFallbackAsync(request, RequestReceiveTimeout, cancellationToken);
    }

    /// <summary>
    /// Establishes which scheme the wallet answers with a read-only <c>get_info</c> request
    /// (any reply, even a NIP-47 error such as RESTRICTED, proves the wallet decrypted it).
    /// On success <see cref="_verifiedEncryption"/> is set.
    /// </summary>
    internal Task<NwcSendOutcome> NegotiateEncryptionAsync(CancellationToken cancellationToken)
    {
        var probe = new JsonObject { ["method"] = "get_info", ["params"] = new JsonObject() };
        return SendWithEncryptionFallbackAsync(probe, ProbeReceiveTimeout, cancellationToken);
    }

    /// <summary>
    /// Read-only send with scheme fallback: verified scheme (else the INFO-event pick) first,
    /// then the other scheme once if the wallet stays silent. Must only be used for requests
    /// that are safe to send twice.
    /// </summary>
    private async Task<NwcSendOutcome> SendWithEncryptionFallbackAsync(
        JsonObject request, TimeSpan receiveTimeout, CancellationToken cancellationToken)
    {
        string primary;
        if (_verifiedEncryption != null)
        {
            primary = _verifiedEncryption;
        }
        else
        {
            try
            {
                primary = await ResolveAutoEncryptionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return NwcSendOutcome.Fail(FailKindCancelled, "Cancelled while resolving wallet's NIP-47 capabilities");
            }
        }

        var first = await SendNwcRequestOnceAsync(request, primary, receiveTimeout, cancellationToken);
        if (first.Success)
        {
            _verifiedEncryption = primary;
            return first;
        }
        if (first.FailureKind != FailKindNoResponse)
            return first;

        var alternate = OtherScheme(primary);
        Console.Error.WriteLine($"[NWC] No reply using {primary}; retrying once with {alternate}");
        var second = await SendNwcRequestOnceAsync(request, alternate, receiveTimeout, cancellationToken);
        if (second.Success)
        {
            Console.Error.WriteLine($"[NWC] Wallet answered {alternate}; using it for the rest of this session");
            _verifiedEncryption = alternate;
            return second;
        }
        if (second.FailureKind != FailKindNoResponse)
            return second;

        _verifiedEncryption = null;
        return NwcSendOutcome.Fail(FailKindNoResponse, BothSchemesSilentMessage(receiveTimeout));
    }

    internal static string OtherScheme(string scheme) =>
        scheme == NwcEncryption.Nip44V2 ? NwcEncryption.Nip04 : NwcEncryption.Nip44V2;

    internal static string BothSchemesSilentMessage(TimeSpan perAttempt) =>
        $"Wallet did not answer with either encryption scheme ({NwcEncryption.Nip44V2} and {NwcEncryption.Nip04}, " +
        $"{perAttempt.TotalSeconds:0}s each), so this is not an encryption mismatch. The relay accepted the request, " +
        "but the wallet service is offline or this NWC connection was revoked or deleted in the wallet app. " +
        "Check the connection still exists in the wallet's Nostr Wallet Connect settings, or create a new one " +
        "and pass it to setup_wallet. Leave NWC_ENCRYPTION unset.";

    internal static string PinnedSchemeSilentMessage(string pinned) =>
        $"Wallet did not respond within {RequestReceiveTimeout.TotalSeconds:0}s using {pinned} encryption, " +
        $"which is pinned by NWC_ENCRYPTION. Unset NWC_ENCRYPTION so the server tries both schemes and keeps " +
        "the one the wallet answers.";

    /// <summary>
    /// The scheme the wallet has answered at least once this session (auto mode). Null until a
    /// reply arrives; cleared when a previously-answering wallet goes silent.
    /// </summary>
    /// <remarks>
    /// Stored per CONNECTION in a process-wide map, not on the instance: the server resolves a
    /// new <see cref="NwcWalletService"/> for every tool call (transient typed HttpClient), so an
    /// instance field would be forgotten between a <c>get_balance</c> and the <c>pay_invoice</c>
    /// that follows it, and every call would pay the silent-probe wait again. The key is the
    /// wallet pubkey, this client's pubkey and the relay list; it holds no secret.
    /// </remarks>
    private string? _verifiedEncryption
    {
        get => VerifiedEncryptionKey is { } key && VerifiedEncryptionByConnection.TryGetValue(key, out var scheme)
            ? scheme
            : null;
        set
        {
            if (VerifiedEncryptionKey is not { } key) return;
            if (value == null) VerifiedEncryptionByConnection.TryRemove(key, out _);
            else VerifiedEncryptionByConnection[key] = value;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> VerifiedEncryptionByConnection = new();

    private string? VerifiedEncryptionKey =>
        _config == null || _myPubkeyHex == null
            ? null
            : $"{_config.WalletPubkey}|{_myPubkeyHex}|{string.Join(",", _config.Relays)}";

    /// <summary>Receive window for a real request. Internal + mutable so tests stay fast.</summary>
    internal static TimeSpan RequestReceiveTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Receive window for each scheme during read-only negotiation. Shorter than a real
    /// request: a live wallet answers get_info in a few seconds.
    /// </summary>
    internal static TimeSpan ProbeReceiveTimeout = TimeSpan.FromSeconds(15);

    internal string? VerifiedEncryption => _verifiedEncryption;

    private async Task<NwcSendOutcome> SendNwcRequestOnceAsync(
        JsonObject request, string effectiveEncryption, TimeSpan receiveTimeout,
        CancellationToken cancellationToken, byte[]? expectedPaymentHash = null)
    {
        if (_config == null || _privateKey == null || _publicKey == null || _myPubkeyHex == null)
            return NwcSendOutcome.Fail(FailKindUnknown, "NWC connection string not configured");

        // Extract the method from the request so we can filter responses by result_type
        var expectedResultType = request["method"]?.GetValue<string>();
        Console.Error.WriteLine($"[NWC] Sending request, method: {expectedResultType}, encryption: {effectiveEncryption}");

        // Connect first, failing over across ALL advertised relays; report a specific failure
        // kind only if every relay's WS handshake fails. Separating connect from send/receive lets
        // the caller distinguish "couldn't reach any relay" from "a relay accepted us but the
        // wallet never replied" — the latter is the most common silent-encryption-mismatch symptom.
        // Relays are pre-validated in NwcConfig.Parse (absolute ws/wss), so new Uri(relay) inside
        // the connect helper can't throw UriFormatException here; any residual failure classifies
        // as connect_failed via the generic catch below rather than escaping unhandled.
        // NOTE: not a `using` — the connect helper owns the returned socket, so once it hands us a
        // connected socket we dispose it explicitly on EVERY exit below. Two disposal sites cover
        // every path after connect: (1) the encryption-resolution block disposes on BOTH its
        // caller-cancel path AND any other throw (Finding 2 — a non-cancellation throw here, e.g.
        // an ObjectDisposedException from a dispose race, previously escaped before the
        // send/receive try/finally and leaked the socket); (2) the send/receive block's `finally`
        // disposes on every path that reaches it. Together they restore full `using`-equivalent
        // disposal coverage.
        ClientWebSocket ws;
        try
        {
            ws = await ConnectToFirstReachableRelayAsync(_config.Relays, SendPerRelayConnectBudget, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Caller cancelled — preserve cancelled semantics. No socket was returned (the helper
            // disposed the half-open one on its way out), so there's nothing to dispose here.
            return NwcSendOutcome.Fail(FailKindCancelled, $"Cancelled before WebSocket connection to {_config.RelayUrl} completed");
        }
        catch (Exception ex)
        {
            // Every advertised relay failed to connect (refused, or exceeded its per-relay connect
            // budget); ex is the last relay's error. No socket was returned — nothing to dispose.
            return NwcSendOutcome.Fail(FailKindConnect,
                $"WebSocket connection failed for all NWC relays [{string.Join(", ", _config.Relays)}]: {ex.Message}");
        }

        // The scheme is chosen by the caller (SendNwcRequestAsync), so there is nothing between
        // connect and the send/receive try/finally that could leak the socket.
        try
        {
            var createdAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var requestJson = request.ToJsonString();

            // Inbound auto-detects, so the effectiveEncryption above only affects outbound.
            var walletPubkeyBytes = Convert.FromHexString(_config.WalletPubkey);
            string content;
            JsonArray tags;
            if (effectiveEncryption == NwcEncryption.Nip44V2)
            {
                content = EncryptNip44(requestJson, walletPubkeyBytes, _privateKey);
                tags = new JsonArray { new JsonArray { "p", _config.WalletPubkey }, new JsonArray { "encryption", "nip44_v2" } };
            }
            else
            {
                content = EncryptNip04(requestJson, walletPubkeyBytes, _privateKey);
                // No "encryption" tag for NIP-04 — that's the original NIP-47 default.
                tags = new JsonArray { new JsonArray { "p", _config.WalletPubkey } };
            }

            // Compute proper event ID as SHA256 of serialized event data
            var eventId = ComputeEventId(_myPubkeyHex, createdAt, 23194, tags, content);

            // Sign with BIP340 Schnorr signature
            var sigHex = NostrEvents.SignId(_privateKey, eventId);

            var nostrEvent = new JsonObject
            {
                ["id"] = eventId,
                ["pubkey"] = _myPubkeyHex,
                ["created_at"] = createdAt,
                ["kind"] = 23194, // NIP-47 request
                ["tags"] = tags,
                ["content"] = content,
                ["sig"] = sigHex
            };

            // Send REQ FIRST to subscribe before publishing the payment event.
            // This ensures our subscription is active before the wallet processes
            // the payment, so the response arrives as a real-time event (after EOSE).
            var subId = Guid.NewGuid().ToString("N")[..8];
            var reqMessage = new JsonArray
            {
                "REQ",
                subId,
                new JsonObject
                {
                    ["kinds"] = new JsonArray { 23195 }, // NIP-47 response
                    ["authors"] = new JsonArray { _config.WalletPubkey },
                    ["#p"] = new JsonArray { _myPubkeyHex },
                    ["#e"] = new JsonArray { eventId },
                    ["since"] = createdAt
                }
            };
            var reqBytes = Encoding.UTF8.GetBytes(reqMessage.ToJsonString(NostrJsonOptions));
            await ws.SendAsync(reqBytes, WebSocketMessageType.Text, true, cancellationToken);
            Console.Error.WriteLine($"[NWC] Sent REQ, subId: {subId}");

            // Now send EVENT (payment request) after subscription is active
            var eventMessage = new JsonArray { "EVENT", nostrEvent };
            var messageBytes = Encoding.UTF8.GetBytes(eventMessage.ToJsonString(NostrJsonOptions));
            await ws.SendAsync(messageBytes, WebSocketMessageType.Text, true, cancellationToken);
            Console.Error.WriteLine($"[NWC] Sent EVENT, id: {eventId}");

            // Wait for response. Stale cached responses from previous payments
            // are filtered by preimage deduplication (layer 3 defense below).
            var buffer = new byte[8192];
            var responseBuilder = new StringBuilder();

            using var timeout = new CancellationTokenSource(receiveTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, linked.Token);

                if (result.MessageType == WebSocketMessageType.Close)
                    break;

                responseBuilder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));

                if (result.EndOfMessage)
                {
                    var message = responseBuilder.ToString();
                    responseBuilder.Clear();
                    Console.Error.WriteLine($"[NWC] Received: {message[..Math.Min(200, message.Length)]}...");

                    // Parse Nostr message
                    var parsed = JsonNode.Parse(message)?.AsArray();
                    if (parsed == null || parsed.Count < 2)
                        continue;

                    var msgType = parsed[0]?.GetValue<string>();
                    Console.Error.WriteLine($"[NWC] Message type: {msgType}");

                    if (msgType == "OK" && parsed.Count >= 3)
                    {
                        var accepted = parsed[2]?.GetValue<bool>() ?? false;
                        Console.Error.WriteLine($"[NWC] Event accepted: {accepted}");
                        if (!accepted && parsed.Count >= 4)
                        {
                            var reason = parsed[3]?.GetValue<string>();
                            Console.Error.WriteLine($"[NWC] Rejection reason: {reason}");
                        }
                    }
                    else if (msgType == "EVENT" && parsed.Count >= 3)
                    {
                        var responseEvent = parsed[2]?.AsObject();
                        if (responseEvent != null)
                        {
                            var kind = responseEvent["kind"]?.GetValue<int>();
                            Console.Error.WriteLine($"[NWC] Event kind: {kind}");
                            if (kind == 23195) // NIP-47 response
                            {
                                // F-11: defence-in-depth on top of the NIP-04/44 encryption
                                // layer. See IsResponseEventTrustworthy for the policy +
                                // rationale; extracted to keep the gate independently
                                // unit-testable (Copilot review on PR #21).
                                if (!IsResponseEventTrustworthy(responseEvent, _config.WalletPubkey, out var rejectionReason))
                                {
                                    Console.Error.WriteLine($"[NWC] Response event rejected: {rejectionReason}");
                                    continue;
                                }

                                // Verify this response is for our specific request via e tag
                                var responseTags = responseEvent["tags"]?.AsArray();
                                var responseETag = responseTags?
                                    .Where(t => t?.AsArray()?.Count >= 2 && t![0]?.GetValue<string>() == "e")
                                    .Select(t => t![1]?.GetValue<string>())
                                    .FirstOrDefault();

                                if (responseETag != null && responseETag != eventId)
                                {
                                    Console.Error.WriteLine($"[NWC] Ignoring response for different request (e={responseETag[..16]}..., expected={eventId[..16]}...)");
                                    continue;
                                }

                                var encryptedContent = responseEvent["content"]?.GetValue<string>();
                                if (!string.IsNullOrEmpty(encryptedContent))
                                {
                                    Console.Error.WriteLine($"[NWC] Decrypting response...");
                                    var senderPubkeyHex = responseEvent["pubkey"]?.GetValue<string>() ?? _config.WalletPubkey;
                                    var senderPubkeyBytes = Convert.FromHexString(senderPubkeyHex);
                                    var decrypted = DecryptContent(encryptedContent, senderPubkeyBytes, _privateKey);
                                    // H-3: NEVER log the decrypted NWC response — it contains the
                                    // preimage and wallet balance (engineering standard #5: never log
                                    // preimages/credentials). Log only that decryption succeeded.
                                    Console.Error.WriteLine("[NWC] Response decrypted OK");

                                    var responseObj = JsonNode.Parse(decrypted)?.AsObject();
                                    var resultType = responseObj?["result_type"]?.GetValue<string>();
                                    Console.Error.WriteLine($"[NWC] Response result_type: {resultType}, expected: {expectedResultType}");

                                    // Only return if result_type matches what we're waiting for
                                    // (ignore cached responses from previous requests)
                                    if (resultType == expectedResultType)
                                    {
                                        // For pay_invoice responses, verify preimage matches payment hash.
                                        // SHA256(preimage) must equal the invoice's payment hash.
                                        // This catches stale relay responses from previous payments.
                                        if (resultType == "pay_invoice" && expectedPaymentHash != null)
                                        {
                                            var preimageVal = responseObj?["result"]?["preimage"]?.GetValue<string>();
                                            if (!string.IsNullOrEmpty(preimageVal) && preimageVal.Length == 64)
                                            {
                                                var preimageBytes = Convert.FromHexString(preimageVal);
                                                var computedHash = System.Security.Cryptography.SHA256.HashData(preimageBytes);
                                                if (!computedHash.SequenceEqual(expectedPaymentHash))
                                                {
                                                    var expected = Convert.ToHexString(expectedPaymentHash).ToLowerInvariant();
                                                    var got = Convert.ToHexString(computedHash).ToLowerInvariant();
                                                    Console.Error.WriteLine($"[NWC] Preimage mismatch! SHA256(preimage)={got[..16]}... expected={expected[..16]}... — stale relay response, continuing...");
                                                    continue;
                                                }
                                                Console.Error.WriteLine("[NWC] Preimage verified: SHA256(preimage) matches payment hash");
                                            }
                                        }
                                        return NwcSendOutcome.Ok(responseObj!);
                                    }
                                    else
                                    {
                                        Console.Error.WriteLine($"[NWC] Ignoring cached response with wrong result_type, continuing to wait...");
                                        continue;
                                    }
                                }
                            }
                        }
                    }
                    else if (msgType == "EOSE")
                    {
                        Console.Error.WriteLine("[NWC] End of stored events, waiting for real-time events...");
                        continue;
                    }
                    else if (msgType == "NOTICE")
                    {
                        var notice = parsed.Count > 1 ? parsed[1]?.GetValue<string>() : null;
                        Console.Error.WriteLine($"[NWC] NOTICE: {notice}");
                    }
                }
            }

            Console.Error.WriteLine("[NWC] Loop ended without response");
            // Connect succeeded but the wallet never sent a matching reply. The caller decides
            // what that means (retry under the other scheme, or report both silent).
            return NwcSendOutcome.Fail(FailKindNoResponse,
                $"Wallet did not respond within {receiveTimeout.TotalSeconds:0}s using {effectiveEncryption} encryption.");
        }
        catch (OperationCanceledException)
        {
            // Both the caller's token and the 30s timeout token feed the linked CTS
            // used for ReceiveAsync. Distinguish so that a silent-encryption-mismatch
            // timeout (the common Primal/CoinOS/Alby case) reports as no_response
            // with the encryption-swap hint, and an actual caller cancellation reports
            // as cancelled. Callers can also discriminate on FailKind to decide
            // retry/abort behavior.
            if (cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine("[NWC] Caller cancellation observed");
                return NwcSendOutcome.Fail(FailKindCancelled,
                    $"Operation cancelled by caller after sending request (encryption={effectiveEncryption}).");
            }

            Console.Error.WriteLine($"[NWC] {receiveTimeout.TotalSeconds:0}s receive-loop timeout — no matching response from wallet");
            return NwcSendOutcome.Fail(FailKindNoResponse,
                $"Wallet did not respond within {receiveTimeout.TotalSeconds:0}s using {effectiveEncryption} encryption.");
        }
        catch (Exception ex)
        {
            // Unknown bucket — protocol_error is reserved for confirmed parse/decrypt
            // issues, which the receive loop catches and `continue`s rather than
            // letting bubble. Anything that escapes to here (socket send failures,
            // unexpected errors, etc.) is genuinely unclassified.
            Console.Error.WriteLine($"[NWC] Exception: {ex.Message}");
            return NwcSendOutcome.Fail(FailKindUnknown,
                $"Unexpected error after WebSocket connect (encryption={effectiveEncryption}): {ex.Message}");
        }
        finally
        {
            // Best-effort graceful close, then dispose. The socket is helper-owned (no `using`),
            // so this finally is the sole disposal site for every path that reached the big
            // send/receive block — restoring the original `using var ws` disposal guarantee.
            if (ws.State == WebSocketState.Open)
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
            }
            ws.Dispose();
        }
    }

    /// <summary>
    /// Extracts the payment hash from a BOLT11 Lightning invoice.
    /// Parses bech32 data to find the tagged field with type 1 (payment hash).
    /// </summary>
    internal static byte[]? ExtractPaymentHashFromBolt11(string bolt11)
    {
        const string bech32Chars = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";

        // Find the bech32 data separator '1' (last occurrence)
        var sepIndex = bolt11.ToLowerInvariant().LastIndexOf('1');
        if (sepIndex < 0) return null;

        var data = bolt11[(sepIndex + 1)..].ToLowerInvariant();
        // Need at least: 7 (timestamp) + 3 (tag header) + 52 (payment hash) + 104 (signature)
        if (data.Length < 166) return null;

        // Skip timestamp (7 bech32 chars = 35 bits)
        var pos = 7;

        // Parse tagged fields until we find payment hash (type 1)
        // Stop before signature (last 104 chars)
        while (pos + 3 <= data.Length - 104)
        {
            var type = bech32Chars.IndexOf(data[pos]);
            if (type < 0) return null;

            var len1 = bech32Chars.IndexOf(data[pos + 1]);
            var len2 = bech32Chars.IndexOf(data[pos + 2]);
            if (len1 < 0 || len2 < 0) return null;
            var dataLen = (len1 << 5) | len2; // length in 5-bit groups

            pos += 3; // skip type + 2 length chars

            if (type == 1 && dataLen == 52) // payment hash: type 1, exactly 256 bits
            {
                if (pos + dataLen > data.Length) return null;

                // Convert 52 bech32 chars (5-bit groups) to 32 bytes (8-bit)
                var acc = 0;
                var bits = 0;
                var result = new List<byte>();
                for (int i = 0; i < dataLen; i++)
                {
                    var val = bech32Chars.IndexOf(data[pos + i]);
                    if (val < 0) return null;
                    acc = (acc << 5) | val;
                    bits += 5;
                    while (bits >= 8)
                    {
                        bits -= 8;
                        result.Add((byte)((acc >> bits) & 0xff));
                    }
                }
                return result.Count == 32 ? result.ToArray() : null;
            }

            pos += dataLen;
        }

        return null;
    }

    /// <summary>
    /// Computes the Nostr event id: SHA-256 of the canonical NIP-01 serialisation. Delegates
    /// to <see cref="NostrEvents.ComputeId"/>, shared with signed attestations.
    /// </summary>
    private static string ComputeEventId(string pubkey, long createdAt, int kind, JsonArray tags, string content)
        => NostrEvents.ComputeId(pubkey, createdAt, kind, tags, content);

    /// <summary>
    /// Verifies a Nostr event's BIP340 Schnorr signature against its claimed pubkey.
    /// Returns true only if the recomputed event id matches the event's <c>id</c> field
    /// AND the <c>sig</c> field is a valid BIP340 signature of that id under the
    /// claimed <c>pubkey</c>. Used by the INFO-event auto-detect path so a malicious
    /// relay can't forge an INFO event attributed to the wallet pubkey and force an
    /// encryption downgrade. Returns false on any malformed input.
    /// </summary>
    internal static bool VerifyNostrEventSignature(JsonObject ev) =>
        VerifyNostrEventSignatureImpl(ev);

    /// <summary>
    /// F-11 gate for kind-23195 (NIP-47 response) events: rejects any event
    /// whose <c>pubkey</c> doesn't match the configured wallet OR whose BIP340
    /// signature fails verification. Defence-in-depth on top of NIP-04/44 ECDH
    /// encryption — see comment at the call site in the response loop.
    ///
    /// Extracted from the response loop so it's directly unit-testable
    /// (Copilot review on PR #21 noted no test coverage for the gate).
    /// </summary>
    internal static bool IsResponseEventTrustworthy(JsonObject ev, string expectedWalletPubkey, out string rejectionReason)
    {
        var eventPubkey = ev["pubkey"]?.GetValue<string>();
        if (!string.Equals(eventPubkey, expectedWalletPubkey, StringComparison.OrdinalIgnoreCase))
        {
            var preview = eventPubkey != null
                ? eventPubkey[..Math.Min(16, eventPubkey.Length)] + "..."
                : "<null>";
            rejectionReason = $"pubkey mismatch ({preview})";
            return false;
        }

        if (!VerifyNostrEventSignatureImpl(ev))
        {
            rejectionReason = "BIP340 signature verification failed";
            return false;
        }

        rejectionReason = string.Empty;
        return true;
    }

    // Recomputes the id from the canonical serialisation (so a relay that swapped e.g. the
    // encryption tag fails) and checks the BIP340 signature. Shared with attestations.
    private static bool VerifyNostrEventSignatureImpl(JsonObject ev) => NostrEvents.Verify(ev);

    /// <summary>
    /// Encrypts content using NIP-04 (ECDH + AES-256-CBC).
    /// </summary>
    internal static string EncryptNip04(string plaintext, byte[] recipientPubkeyBytes, ECPrivKey senderPrivKey)
    {
        // Get recipient's public key as ECPubKey for ECDH
        if (!ECXOnlyPubKey.TryCreate(recipientPubkeyBytes, out var recipientXOnlyPubKey))
            throw new ArgumentException("Invalid recipient public key");

        // Convert x-only pubkey to full pubkey (assume even y-coordinate)
        var fullPubkeyBytes = new byte[33];
        fullPubkeyBytes[0] = 0x02; // Even y-coordinate
        recipientPubkeyBytes.CopyTo(fullPubkeyBytes, 1);

        if (!ECPubKey.TryCreate(fullPubkeyBytes, Context.Instance, out _, out var recipientPubKey))
            throw new ArgumentException("Failed to create ECPubKey");

        // Compute ECDH shared secret
        var sharedPoint = recipientPubKey.GetSharedPubkey(senderPrivKey);
        var sharedX = sharedPoint.ToBytes()[1..33]; // Take x-coordinate only

        // Encrypt with AES-256-CBC using raw shared-X as the AES key.
        //
        // The NIP-04 spec text is genuinely ambiguous on the key derivation —
        // some readings call for sha256(shared_x), others for raw shared_x. v1.12.5
        // round-2 (commit e572f57) flipped this to sha256(shared_x) under the framing
        // of "spec compliance," but the framing's claim that CoinOS / Primal / Mutiny
        // also used sha256 turned out to be wrong about CoinOS — empirically verified
        // by `l402-ts/src/wallets/nwc.ts` which uses raw shared-X (lines 137 + 222)
        // and is confirmed working against CoinOS in production. After v1.12.5
        // shipped, NIP-04 NWC payments to CoinOS started silently timing out at 30s
        // (NWC request failed (no_response)) because CoinOS couldn't decrypt the
        // sha256-keyed ciphertext we were sending.
        //
        // This is now pinned by `EncryptNip04_DerivesKeyAsRawSharedX_ForCoinOSAndL402TsCompat`
        // which encrypts independently with raw shared-X and asserts our DecryptContent
        // reads it. Don't flip back to sha256 without empirically verifying compatibility
        // against the wallets we care about (CoinOS confirmed raw, others to-be-tested).
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var iv = new byte[16];
        RandomNumberGenerator.Fill(iv);

        using var aes = Aes.Create();
        aes.Key = sharedX; // raw 32-byte X coordinate — matches l402-ts + CoinOS
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(plaintextBytes, 0, plaintextBytes.Length);

        return Convert.ToBase64String(encrypted) + "?iv=" + Convert.ToBase64String(iv);
    }

    /// <summary>
    /// Encrypts content using NIP-44 v2 (ECDH + HKDF + ChaCha20 + HMAC-SHA256).
    /// </summary>
    internal static string EncryptNip44(string plaintext, byte[] recipientPubkeyBytes, ECPrivKey senderPrivKey)
    {
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        if (plaintextBytes.Length < 1 || plaintextBytes.Length > 65535)
            throw new ArgumentException($"Plaintext length {plaintextBytes.Length} out of range (1-65535)");

        // Compute ECDH shared x-coordinate
        if (!ECXOnlyPubKey.TryCreate(recipientPubkeyBytes, out _))
            throw new ArgumentException("Invalid recipient public key");

        var fullPubkeyBytes = new byte[33];
        fullPubkeyBytes[0] = 0x02;
        recipientPubkeyBytes.CopyTo(fullPubkeyBytes, 1);

        if (!ECPubKey.TryCreate(fullPubkeyBytes, Context.Instance, out _, out var recipientPubKey))
            throw new ArgumentException("Failed to create ECPubKey");

        var sharedPoint = recipientPubKey.GetSharedPubkey(senderPrivKey);
        var sharedX = sharedPoint.ToBytes()[1..33];

        // conversation_key = HKDF-Extract(salt="nip44-v2", ikm=sharedX)
        var salt = Encoding.UTF8.GetBytes("nip44-v2");
        var conversationKey = HKDF.Extract(HashAlgorithmName.SHA256, sharedX, salt);

        // Generate random 32-byte nonce
        var nonce = new byte[32];
        RandomNumberGenerator.Fill(nonce);

        // Derive message keys via HKDF-Expand
        var messageKeys = new byte[76];
        HKDF.Expand(HashAlgorithmName.SHA256, conversationKey, messageKeys, nonce);

        var chachaKey = messageKeys[0..32];
        var chachaNonce = messageKeys[32..44];
        var hmacKey = messageKeys[44..76];

        // Pad plaintext: 2-byte big-endian length + plaintext + zero padding
        var paddedLen = CalcPaddedLen(plaintextBytes.Length);
        var padded = new byte[2 + paddedLen];
        padded[0] = (byte)(plaintextBytes.Length >> 8);
        padded[1] = (byte)(plaintextBytes.Length & 0xFF);
        plaintextBytes.CopyTo(padded, 2);
        // Remaining bytes are already zero

        // Encrypt with ChaCha20 (stream cipher — encrypt and decrypt are the same XOR)
        var ciphertext = ChaCha20Decrypt(padded, chachaKey, chachaNonce);

        // Compute HMAC over nonce + ciphertext
        var hmacInput = new byte[nonce.Length + ciphertext.Length];
        nonce.CopyTo(hmacInput, 0);
        ciphertext.CopyTo(hmacInput, nonce.Length);
        using var hmac = new System.Security.Cryptography.HMACSHA256(hmacKey);
        var mac = hmac.ComputeHash(hmacInput);

        // Assemble: version(0x02) + nonce + ciphertext + mac
        var payload = new byte[1 + nonce.Length + ciphertext.Length + mac.Length];
        payload[0] = 0x02;
        nonce.CopyTo(payload, 1);
        ciphertext.CopyTo(payload, 33);
        mac.CopyTo(payload, 33 + ciphertext.Length);

        return Convert.ToBase64String(payload);
    }

    /// <summary>
    /// Calculates NIP-44 padded length for plaintext.
    /// </summary>
    internal static int CalcPaddedLen(int unpaddedLen)
    {
        if (unpaddedLen <= 0) throw new ArgumentException("Length must be > 0");
        if (unpaddedLen <= 32) return 32;

        // Next power of 2
        var nextPower = 1;
        var temp = unpaddedLen - 1;
        while (temp > 0) { nextPower <<= 1; temp >>= 1; }

        var chunk = Math.Max(32, nextPower >> 3);
        return chunk * ((unpaddedLen + chunk - 1) / chunk);
    }

    /// <summary>
    /// Detects NIP-04 vs NIP-44 format and dispatches to the correct decryption method.
    /// NIP-04: base64(ciphertext)?iv=base64(iv)
    /// NIP-44: single base64 blob (version_byte + nonce + ciphertext + mac)
    /// </summary>
    internal static string DecryptContent(string encryptedContent, byte[] senderPubkeyBytes, ECPrivKey recipientPrivKey)
    {
        if (encryptedContent.Contains("?iv="))
        {
            return DecryptNip04(encryptedContent, senderPubkeyBytes, recipientPrivKey);
        }
        else
        {
            return DecryptNip44(encryptedContent, senderPubkeyBytes, recipientPrivKey);
        }
    }

    /// <summary>
    /// Decrypts content using NIP-04 (ECDH + AES-256-CBC).
    /// </summary>
    private static string DecryptNip04(string ciphertext, byte[] senderPubkeyBytes, ECPrivKey recipientPrivKey)
    {
        var parts = ciphertext.Split("?iv=");
        if (parts.Length != 2)
            throw new InvalidOperationException("Invalid NIP-04 ciphertext format");

        var encryptedBytes = Convert.FromBase64String(parts[0]);
        var iv = Convert.FromBase64String(parts[1]);

        // Get sender's public key as ECPubKey for ECDH
        if (!ECXOnlyPubKey.TryCreate(senderPubkeyBytes, out var senderXOnlyPubKey))
            throw new ArgumentException("Invalid sender public key");

        // Convert x-only pubkey to full pubkey (assume even y-coordinate)
        var fullPubkeyBytes = new byte[33];
        fullPubkeyBytes[0] = 0x02; // Even y-coordinate
        senderPubkeyBytes.CopyTo(fullPubkeyBytes, 1);

        if (!ECPubKey.TryCreate(fullPubkeyBytes, Context.Instance, out _, out var senderPubKey))
            throw new ArgumentException("Failed to create ECPubKey");

        // Compute ECDH shared secret
        var sharedPoint = senderPubKey.GetSharedPubkey(recipientPrivKey);
        var sharedX = sharedPoint.ToBytes()[1..33]; // Take x-coordinate only

        // Decrypt with AES-256-CBC using raw shared-X. Symmetric with EncryptNip04
        // — see the longer comment there for the empirical evidence (l402-ts uses
        // raw shared-X and works against CoinOS) that drove this away from sha256.
        using var aes = Aes.Create();
        aes.Key = sharedX; // raw 32-byte X coordinate — matches l402-ts + CoinOS
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var decryptor = aes.CreateDecryptor();
        var decrypted = decryptor.TransformFinalBlock(encryptedBytes, 0, encryptedBytes.Length);

        return Encoding.UTF8.GetString(decrypted);
    }

    /// <summary>
    /// Decrypts content using NIP-44 v2 (ECDH + HKDF + ChaCha20 + HMAC-SHA256).
    /// Format: base64(version_byte(1) + nonce(32) + ciphertext(N) + mac(32))
    /// </summary>
    internal static string DecryptNip44(string content, byte[] senderPubkeyBytes, ECPrivKey recipientPrivKey)
    {
        var data = Convert.FromBase64String(content);
        if (data.Length < 99) // 1 (version) + 32 (nonce) + 32 (min ciphertext with 2-byte length + 1 byte padded to 32) + 32 (mac) + 2 (length prefix)
            throw new InvalidOperationException("NIP-44 ciphertext too short");

        // 1. Check version byte
        if (data[0] != 0x02)
            throw new InvalidOperationException($"Unsupported NIP-44 version: {data[0]}");

        // 2. Extract components
        var nonce = data[1..33];
        var ciphertext = data[33..^32];
        var mac = data[^32..];

        // 3. Compute ECDH shared secret (same as NIP-04)
        if (!ECXOnlyPubKey.TryCreate(senderPubkeyBytes, out _))
            throw new ArgumentException("Invalid sender public key");

        var fullPubkeyBytes = new byte[33];
        fullPubkeyBytes[0] = 0x02; // Even y-coordinate
        senderPubkeyBytes.CopyTo(fullPubkeyBytes, 1);

        if (!ECPubKey.TryCreate(fullPubkeyBytes, Context.Instance, out _, out var senderPubKey))
            throw new ArgumentException("Failed to create ECPubKey");

        var sharedPoint = senderPubKey.GetSharedPubkey(recipientPrivKey);
        var sharedX = sharedPoint.ToBytes()[1..33]; // x-coordinate only

        // 4. Derive conversation_key via HKDF-extract
        var salt = Encoding.UTF8.GetBytes("nip44-v2");
        var conversationKey = HKDF.Extract(HashAlgorithmName.SHA256, sharedX, salt);

        // 5. Derive message keys via HKDF-expand
        var messageKeys = new byte[76];
        HKDF.Expand(HashAlgorithmName.SHA256, conversationKey, messageKeys, nonce);

        var chachaKey = messageKeys[0..32];
        var chachaNonce = messageKeys[32..44]; // 12 bytes
        var hmacKey = messageKeys[44..76];

        // 6. Verify HMAC over nonce + ciphertext
        using var hmac = new System.Security.Cryptography.HMACSHA256(hmacKey);
        var hmacInput = new byte[nonce.Length + ciphertext.Length];
        nonce.CopyTo(hmacInput, 0);
        ciphertext.CopyTo(hmacInput, nonce.Length);
        var computedMac = hmac.ComputeHash(hmacInput);

        if (!CryptographicOperations.FixedTimeEquals(computedMac, mac))
            throw new InvalidOperationException("NIP-44 HMAC verification failed");

        // 7. Decrypt with ChaCha20
        var decrypted = ChaCha20Decrypt(ciphertext, chachaKey, chachaNonce);

        // 8. Extract plaintext: first 2 bytes are big-endian length
        if (decrypted.Length < 2)
            throw new InvalidOperationException("NIP-44 decrypted data too short");

        var plaintextLength = (decrypted[0] << 8) | decrypted[1];
        if (plaintextLength <= 0 || 2 + plaintextLength > decrypted.Length)
            throw new InvalidOperationException($"NIP-44 invalid plaintext length: {plaintextLength}");

        return Encoding.UTF8.GetString(decrypted, 2, plaintextLength);
    }

    /// <summary>
    /// ChaCha20 stream cipher (IETF variant, RFC 8439).
    /// Raw stream cipher (NOT AEAD). 32-byte key, 12-byte nonce, counter starts at 0.
    /// </summary>
    internal static byte[] ChaCha20Decrypt(byte[] ciphertext, byte[] key, byte[] nonce)
    {
        if (key.Length != 32) throw new ArgumentException("Key must be 32 bytes", nameof(key));
        if (nonce.Length != 12) throw new ArgumentException("Nonce must be 12 bytes", nameof(nonce));

        var output = new byte[ciphertext.Length];
        var state = new uint[16];
        var keyStream = new byte[64];
        uint counter = 0;

        // Parse key as 8 little-endian uint32s
        var keyWords = new uint[8];
        for (int i = 0; i < 8; i++)
            keyWords[i] = BitConverter.ToUInt32(key, i * 4);

        // Parse nonce as 3 little-endian uint32s
        var nonceWords = new uint[3];
        for (int i = 0; i < 3; i++)
            nonceWords[i] = BitConverter.ToUInt32(nonce, i * 4);

        for (int offset = 0; offset < ciphertext.Length; offset += 64)
        {
            // Initialize state
            // "expand 32-byte k" constants
            state[0] = 0x61707865;
            state[1] = 0x3320646e;
            state[2] = 0x79622d32;
            state[3] = 0x6b206574;

            // Key
            for (int i = 0; i < 8; i++)
                state[4 + i] = keyWords[i];

            // Counter + nonce
            state[12] = counter;
            state[13] = nonceWords[0];
            state[14] = nonceWords[1];
            state[15] = nonceWords[2];

            // Copy initial state for addition after rounds
            var initialState = (uint[])state.Clone();

            // 20 rounds (10 double rounds)
            for (int i = 0; i < 10; i++)
            {
                // Column rounds
                QuarterRound(state, 0, 4, 8, 12);
                QuarterRound(state, 1, 5, 9, 13);
                QuarterRound(state, 2, 6, 10, 14);
                QuarterRound(state, 3, 7, 11, 15);

                // Diagonal rounds
                QuarterRound(state, 0, 5, 10, 15);
                QuarterRound(state, 1, 6, 11, 12);
                QuarterRound(state, 2, 7, 8, 13);
                QuarterRound(state, 3, 4, 9, 14);
            }

            // Add initial state
            for (int i = 0; i < 16; i++)
                state[i] += initialState[i];

            // Serialize state to keystream bytes (little-endian)
            for (int i = 0; i < 16; i++)
            {
                keyStream[i * 4] = (byte)(state[i]);
                keyStream[i * 4 + 1] = (byte)(state[i] >> 8);
                keyStream[i * 4 + 2] = (byte)(state[i] >> 16);
                keyStream[i * 4 + 3] = (byte)(state[i] >> 24);
            }

            // XOR with ciphertext
            var blockLen = Math.Min(64, ciphertext.Length - offset);
            for (int i = 0; i < blockLen; i++)
                output[offset + i] = (byte)(ciphertext[offset + i] ^ keyStream[i]);

            counter++;
        }

        return output;
    }

    private static uint RotateLeft(uint v, int n) => (v << n) | (v >> (32 - n));

    private static void QuarterRound(uint[] s, int a, int b, int c, int d)
    {
        s[a] += s[b]; s[d] ^= s[a]; s[d] = RotateLeft(s[d], 16);
        s[c] += s[d]; s[b] ^= s[c]; s[b] = RotateLeft(s[b], 12);
        s[a] += s[b]; s[d] ^= s[a]; s[d] = RotateLeft(s[d], 8);
        s[c] += s[d]; s[b] ^= s[c]; s[b] = RotateLeft(s[b], 7);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            // SemaphoreSlim is IDisposable — its underlying wait handle leaks if
            // we don't release it explicitly. Matters for long-running processes
            // that recreate the wallet service (e.g. config reload).
            // Direct call (not null-conditional) since the field is
            // non-nullable and eagerly initialised at construction.
            _autoResolveLock.Dispose();
            _disposed = true;
        }
    }
}
