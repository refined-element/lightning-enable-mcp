using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// One-click wallet connection for <c>setup_wallet</c> (NWC, client-initiated).
///
/// <para>Instead of making the human paste a <c>nostr+walletconnect://…&amp;secret=…</c> string
/// into the chat (where the spending secret lands in the model context, the transcript and the
/// provider's logs), the server generates the NWC client key LOCALLY and hands back an approval
/// link that carries only the PUBLIC key: an Alby Hub <c>/apps/new</c> deep link, or a Nostr
/// Wallet Auth <c>nostr+walletauth://</c> URI for mobile wallets. When the human presses Approve,
/// the wallet publishes its kind 13194 NIP-47 info event, signed by the new per-app wallet key
/// and tagged <c>["p", appPubkey]</c>. A later <c>status</c> call finds that event on the
/// relays, verifies it, builds the connection string in memory, proves it with the existing
/// probe, and saves it through the existing save path.</para>
///
/// <para>The secret is never returned, logged, or put in an exception message. At most ONE
/// connection is pending at a time, in this process's memory only.</para>
/// </summary>
public interface IWalletConnectService
{
    /// <summary>Whether a connection is currently pending (approved or not yet).</summary>
    bool HasPending { get; }

    /// <summary>Starts a connection: new local key, pending state, approval link.</summary>
    object Connect(WalletSetupState state, string? wallet, string? hubUrl, string? relayUrl, int? dailyBudgetSats);

    /// <summary>
    /// Checks the pending connection (waiting up to <paramref name="waitSeconds"/>), or returns
    /// <c>null</c> when nothing is pending so the caller can report the configured wallet.
    /// </summary>
    Task<object?> CheckPendingAsync(WalletSetupState state, int? waitSeconds, CancellationToken cancellationToken);

    /// <summary>Discards the pending connection, if any.</summary>
    object Cancel();

    /// <summary>
    /// Whether a wallet service resolved RIGHT NOW (the way the next tool call resolves it)
    /// already pays from the NWC wallet with <paramref name="walletPubkey"/>. True means the
    /// just-saved wallet is live without a restart.
    /// </summary>
    bool RunningServerUses(string walletPubkey);
}

/// <inheritdoc />
public sealed class WalletConnectService : IWalletConnectService
{
    public const string WalletAlbyHub = "alby_hub";
    public const string WalletNwa = "nwa";
    public const string DefaultHubUrl = "https://my.albyhub.com";
    public const string DefaultNwaRelay = "wss://relay.getalby.com/v1";
    public const string AppName = "Lightning Enable MCP";
    public const int DefaultDailyBudgetSats = 10_000;
    public const int MaxDailyBudgetSats = 10_000_000;
    public const int MaxWaitSeconds = 120;
    public const int InfoEventKind = 13194;

    /// <summary>Exactly the NIP-47 methods this server calls. Nothing else (least privilege).</summary>
    public static readonly IReadOnlyList<string> RequestedMethods = new[]
    {
        "pay_invoice", "get_balance", "get_info", "make_invoice", "lookup_invoice",
    };

    /// <summary>Alby Hub's default relays, plus the legacy <c>/v1</c> endpoint.</summary>
    public static readonly IReadOnlyList<string> DefaultQueryRelays = new[]
    {
        "wss://relay.getalby.com", "wss://relay2.getalby.com", "wss://relay.getalby.com/v1",
    };

    internal static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan PerRelayTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Clock-skew allowance on the info event's <c>created_at</c>.</summary>
    internal const long SkewSeconds = 120;

    internal const string SecurityNote =
        "The wallet secret was generated on this machine and is never shown or sent anywhere "
        + "except in signed NWC requests to your wallet.";

    private readonly IWalletOnboardingService _onboarding;
    private readonly INostrRelayClient _relays;
    private readonly IServiceScopeFactory? _scopes;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<string, string?> _env;
    private readonly object _gate = new();
    private Pending? _pending;

    public WalletConnectService(
        IWalletOnboardingService onboarding,
        INostrRelayClient relays,
        IServiceScopeFactory? scopes = null)
        : this(onboarding, relays, scopes, () => DateTimeOffset.UtcNow, Task.Delay)
    {
    }

    // Test seam: a fake clock and delay, so expiry and polling run without wall-clock time.
    internal WalletConnectService(
        IWalletOnboardingService onboarding,
        INostrRelayClient relays,
        IServiceScopeFactory? scopes,
        Func<DateTimeOffset> now,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<string, string?>? env = null)
    {
        _env = env ?? Environment.GetEnvironmentVariable;
        _onboarding = onboarding;
        _relays = relays;
        _scopes = scopes;
        _now = now;
        _delay = delay;
    }

    /// <summary>
    /// The pending connection. A class (not a record) so the secret can never be printed by a
    /// compiler-generated <c>ToString</c>.
    /// </summary>
    private sealed class Pending
    {
        public required string SecretHex { get; init; }
        public required string AppPubkey { get; init; }
        public required string Wallet { get; init; }
        public required string Link { get; init; }
        public required IReadOnlyList<string> Relays { get; init; }
        public required long CreatedAt { get; init; }
        public required long ExpiresAt { get; init; }
        public required int DailyBudgetSats { get; init; }

        public override string ToString() => $"pending NWC connection {AppPubkey}";
    }

    /// <inheritdoc />
    public bool HasPending
    {
        get { lock (_gate) return _pending != null; }
    }

    // ── connect ─────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public object Connect(
        WalletSetupState state, string? wallet, string? hubUrl, string? relayUrl, int? dailyBudgetSats)
    {
        var kind = string.IsNullOrWhiteSpace(wallet) ? WalletAlbyHub : wallet.Trim().ToLowerInvariant();
        if (kind != WalletAlbyHub && kind != WalletNwa)
        {
            return Error($"Unknown wallet '{Truncate(wallet!)}'. Allowed values: {WalletAlbyHub}, {WalletNwa}.");
        }

        var budget = dailyBudgetSats ?? DefaultDailyBudgetSats;
        if (budget < 1 || budget > MaxDailyBudgetSats)
        {
            return Error($"dailyBudgetSats must be between 1 and {MaxDailyBudgetSats:N0} "
                + $"(got {budget.ToString(CultureInfo.InvariantCulture)}).");
        }

        string? hubBase = null;
        if (kind == WalletAlbyHub)
        {
            var hubProblem = HubUrlProblem(string.IsNullOrWhiteSpace(hubUrl) ? DefaultHubUrl : hubUrl.Trim(), out hubBase);
            if (hubProblem != null)
            {
                return Error($"hubUrl {hubProblem}.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(hubUrl))
        {
            return Error("hubUrl applies only to wallet=\"alby_hub\". For wallet=\"nwa\" omit it "
                + "(use relayUrl to name a relay).");
        }

        string? extraRelay = null;
        if (!string.IsNullOrWhiteSpace(relayUrl))
        {
            extraRelay = relayUrl.Trim();
            if (NostrRelayClient.RelayUrlProblem(extraRelay) is { } relayProblem)
            {
                return Error($"relayUrl {relayProblem}.");
            }
        }

        if (EnvNwcStringRefusal() is { } shadowed)
        {
            return shadowed;
        }

        // Environment wins over the config file, so a saved wallet would never take effect.
        if (state.FromEnvironment)
        {
            return new
            {
                success = false,
                error = $"A wallet is already selected by the environment ({state.Source}), and "
                    + "environment variables take precedence over the config file. No connection "
                    + "was started.",
                wallet = state.Provider,
                source = state.Source,
                howToProceed = "Unset that environment variable and call setup_wallet again, or "
                    + "keep using the wallet the environment selects.",
            };
        }

        var (secretHex, appPubkey) = GenerateKey();

        var relays = new List<string>();
        if (extraRelay != null) relays.Add(extraRelay);
        foreach (var r in DefaultQueryRelays)
        {
            if (!relays.Contains(r, StringComparer.OrdinalIgnoreCase)) relays.Add(r);
        }

        var link = kind == WalletAlbyHub
            ? BuildAlbyHubUrl(hubBase!, appPubkey, budget)
            : BuildNwaUri(appPubkey, budget, extraRelay);

        var createdAt = _now().ToUnixTimeSeconds();
        var pending = new Pending
        {
            SecretHex = secretHex,
            AppPubkey = appPubkey,
            Wallet = kind,
            Link = link,
            Relays = relays,
            CreatedAt = createdAt,
            ExpiresAt = createdAt + (long)PendingLifetime.TotalSeconds,
            DailyBudgetSats = budget,
        };

        lock (_gate)
        {
            _pending = pending; // replaces (discards) any earlier pending connection
        }

        var result = new JsonObject
        {
            ["success"] = true,
            ["status"] = "pending",
            ["wallet"] = kind,
        };
        result[kind == WalletAlbyHub ? "approvalUrl" : "walletAuthUri"] = link;
        result["appPubkey"] = appPubkey;
        result["requestedPermissions"] = new JsonArray(RequestedMethods.Select(m => (JsonNode)m!).ToArray());
        result["dailyBudgetSats"] = budget;
        result["expiresAt"] = Iso(pending.ExpiresAt);
        result["instructions"] = "Open the link, check the budget and permissions, and press "
            + "Approve/Connect in your wallet.";
        if (kind == WalletNwa)
        {
            result["hint"] = "Open this link on the device where your wallet app is installed, or scan or paste it "
                + "where the wallet reads payment links (in Alby Go: Send). It is not a connection secret, so a "
                + "screen that asks for a nostr+walletconnect:// string will refuse it.";
        }
        result["nextStep"] = "After approving, call setup_wallet with action=\"status\" and waitSeconds=60.";
        result["note"] = SecurityNote;

        if (state.Configured)
        {
            result["replaces"] = state.Provider;
            if (state.ConfiguredProviders.Contains("NWC", StringComparer.OrdinalIgnoreCase))
            {
                // The env NWC string was refused above, so this NWC credential is the config file's.
                result["replacesNote"] = "Approving replaces the NWC connection string in the config file.";
            }
            if (OutranksNwc(state) is { } outranker)
            {
                result["warning"] = $"{outranker} is configured and outranks NWC, so the server would keep "
                    + $"using {outranker}. " + PriorityFix(outranker);
            }
        }

        return result;
    }

    // ── status ──────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<object?> CheckPendingAsync(
        WalletSetupState state, int? waitSeconds, CancellationToken cancellationToken)
    {
        Pending? pending;
        lock (_gate) pending = _pending;
        if (pending == null) return null;

        if (_now().ToUnixTimeSeconds() >= pending.ExpiresAt)
        {
            ClearIfCurrent(pending);
            return Expired();
        }

        var wait = TimeSpan.FromSeconds(Math.Clamp(waitSeconds ?? 0, 0, MaxWaitSeconds));
        var deadline = _now() + wait;

        // walletPubkey -> (relay it was found on, permitted methods)
        Dictionary<string, (string Relay, string Content)> found;
        while (true)
        {
            found = await QueryOnceAsync(pending, deadline, cancellationToken);
            if (!IsCurrent(pending)) return CancelledWhileChecking();
            if (found.Count > 0) break;

            var now = _now();
            if (now.ToUnixTimeSeconds() >= pending.ExpiresAt)
            {
                ClearIfCurrent(pending);
                return Expired();
            }
            var remaining = deadline - now;
            if (remaining <= TimeSpan.Zero) break;
            await _delay(remaining < PollInterval ? remaining : PollInterval, cancellationToken);
            if (!IsCurrent(pending)) return CancelledWhileChecking();
            if (_now() >= deadline) break;
        }

        if (found.Count > 1)
        {
            // Two different wallets answered the same request. Picking one could connect the
            // operator to someone else's wallet; refuse and start over.
            ClearIfCurrent(pending);
            return new
            {
                success = false,
                status = "failed",
                saved = false,
                error = "More than one wallet answered this connection request; refusing to guess. Start again.",
                nextStep = "Call setup_wallet(action=\"connect\") again, and delete any unused "
                    + "\"Lightning Enable MCP\" connections in your wallet.",
            };
        }

        if (found.Count == 0)
        {
            var waiting = new JsonObject
            {
                ["success"] = true,
                ["status"] = "pending",
                ["wallet"] = pending.Wallet,
            };
            waiting[pending.Wallet == WalletAlbyHub ? "approvalUrl" : "walletAuthUri"] = pending.Link;
            waiting["expiresAt"] = Iso(pending.ExpiresAt);
            waiting["nextStep"] = "Waiting for approval in your wallet. Call setup_wallet(action=\"status\", "
                + "waitSeconds=60) again after approving.";
            return waiting;
        }

        var (walletPubkey, hit) = found.First();
        var permitted = SanitizeMethods(hit.Content);

        if (EnvNwcStringRefusal() is not null)
        {
            ClearIfCurrent(pending);
            return new
            {
                success = false,
                status = "failed",
                saved = false,
                error = "NWC_CONNECTION_STRING is set in the environment and takes precedence over the "
                    + "config file, so the approved wallet was not saved.",
                howToProceed = "Unset NWC_CONNECTION_STRING and call setup_wallet(action=\"connect\") again.",
            };
        }

        if (state.FromEnvironment)
        {
            ClearIfCurrent(pending);
            return new
            {
                success = false,
                status = "failed",
                saved = false,
                error = $"A wallet is selected by the environment ({state.Source}), which takes "
                    + "precedence over the config file, so the approved wallet was not saved.",
                howToProceed = "Unset that environment variable and call setup_wallet(action=\"connect\") again.",
            };
        }

        var connectionString = $"nostr+walletconnect://{walletPubkey}?relay="
            + Uri.EscapeDataString(hit.Relay) + "&secret=" + pending.SecretHex;

        NwcProbeResult probe;
        try
        {
            probe = await _onboarding.ProbeNwcAsync(connectionString, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            probe = NwcProbeResult.Failed(ex.Message);
        }

        if (!probe.Success)
        {
            return new
            {
                success = false,
                status = "failed",
                saved = false,
                error = "The wallet approved the connection but did not answer a test request: "
                    + Redact(probe.Error, pending),
                relay = hit.Relay,
                permittedMethods = permitted,
                stillPending = true,
                expiresAt = Iso(pending.ExpiresAt),
                nextStep = "Nothing was saved. Check that the wallet is online, then call "
                    + "setup_wallet(action=\"status\") again before the connection expires.",
            };
        }

        // Cancel or a new connect may have run while the relays and the probe were awaited. The
        // gate is held across the (synchronous) save, so neither can slip in between this check
        // and the write: a cancelled or replaced connection is never saved.
        Exception? saveError = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_pending, pending))
            {
                return CancelledWhileChecking();
            }
            try
            {
                _onboarding.SaveNwcConnectionString(connectionString);
                _pending = null;
            }
            catch (Exception ex)
            {
                saveError = ex;
            }
        }

        if (saveError is { } saveEx)
        {
            return new
            {
                success = false,
                status = "failed",
                saved = false,
                error = "The wallet answered, but the connection could not be saved: "
                    + Redact(saveEx.Message, pending),
                configFile = state.ConfigFilePath,
                stillPending = true,
                expiresAt = Iso(pending.ExpiresAt),
                nextStep = "Fix the config file problem above, then call setup_wallet(action=\"status\") again.",
            };
        }

        var canPay = probe.Methods.Contains("pay_invoice", StringComparer.OrdinalIgnoreCase)
            || permitted.Contains("pay_invoice", StringComparer.OrdinalIgnoreCase);
        var live = RunningServerUses(walletPubkey);

        return new
        {
            success = true,
            status = "connected",
            saved = true,
            wallet = "NWC",
            connectedVia = pending.Wallet,
            walletPubkey,
            walletAlias = probe.Alias,
            relay = hit.Relay,
            configFile = state.ConfigFilePath,
            methods = probe.Methods,
            permittedMethods = permitted,
            balanceSats = probe.BalanceSats,
            balanceNote = Redact(probe.Error, pending),
            canPayL402 = canPay,
            dailyBudgetSats = pending.DailyBudgetSats,
            note = canPay
                ? "The wallet permits pay_invoice, so it can pay L402 challenges."
                : "The wallet did not permit pay_invoice. If payments fail, check what this "
                  + "connection is permitted to do in your wallet app.",
            security = SecurityNote + " It was written to the config file, whose permissions "
                + "were restricted to your user.",
            confirmWithUser = ConfirmWithUser,
            restartRequired = !live,
            nextStep = live
                ? "The running server already uses the new wallet - no restart needed. Run "
                  + "test_l402_payment to confirm it can pay an L402 challenge end to end (~1 sat)."
                : "Restart the MCP server so it picks up the new wallet, then run test_l402_payment "
                  + "to confirm it can pay an L402 challenge end to end (~1 sat).",
        };
    }

    /// <summary>One pass over every relay, in parallel, bounded per relay and by the deadline.</summary>
    private async Task<Dictionary<string, (string Relay, string Content)>> QueryOnceAsync(
        Pending pending, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var remaining = deadline - _now();
        // At least one full pass even when waitSeconds is 0.
        var timeout = remaining > PerRelayTimeout || remaining <= TimeSpan.Zero ? PerRelayTimeout : remaining;
        if (timeout < TimeSpan.FromSeconds(1)) timeout = TimeSpan.FromSeconds(1);

        var since = pending.CreatedAt - SkewSeconds;
        var filter = new JsonObject
        {
            ["kinds"] = new JsonArray(InfoEventKind),
            ["#p"] = new JsonArray(pending.AppPubkey),
            ["since"] = since,
            ["limit"] = 10,
        };

        var tasks = pending.Relays.Select(async relay =>
        {
            try
            {
                var outcome = await _relays.QueryAsync((JsonObject)filter.DeepClone(), relay, timeout, cancellationToken);
                return (relay, outcome.Events);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // One unreachable relay must not fail the whole check.
                return (relay, (IReadOnlyList<JsonNode?>)Array.Empty<JsonNode?>());
            }
        }).ToList();

        var results = await Task.WhenAll(tasks);

        var found = new Dictionary<string, (string Relay, string Content)>(StringComparer.Ordinal);
        foreach (var (relay, events) in results) // relay order, so the first listed relay wins
        {
            foreach (var node in events)
            {
                if (node is JsonObject ev && IsAcceptableInfoEvent(ev, pending.AppPubkey, since, out var walletPubkey, out var content)
                    && !found.ContainsKey(walletPubkey))
                {
                    found[walletPubkey] = (relay, content);
                }
            }
        }
        return found;
    }

    /// <summary>
    /// The gates an info event must pass before its author is trusted as the approved wallet:
    /// valid NIP-01 id and BIP-340 signature, kind 13194, lowercase-hex author, a <c>p</c> tag
    /// naming this pending connection, and not older than the request (minus skew).
    /// </summary>
    internal static bool IsAcceptableInfoEvent(
        JsonObject ev, string appPubkey, long since, out string walletPubkey, out string content)
    {
        walletPubkey = string.Empty;
        content = string.Empty;
        try
        {
            if (!NostrEvents.Verify(ev)) return false;
            if (ev["kind"]?.GetValue<int>() != InfoEventKind) return false;

            var pubkey = ev["pubkey"]?.GetValue<string>();
            if (pubkey == null || pubkey.Length != 64 || !pubkey.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;

            // Our own key "approving" our own request proves nothing.
            if (string.Equals(pubkey, appPubkey, StringComparison.OrdinalIgnoreCase)) return false;

            if ((ev["created_at"]?.GetValue<long>() ?? 0) < since) return false;

            var tagged = ev["tags"] is JsonArray tags && tags.Any(t =>
                t is JsonArray tag && tag.Count >= 2
                && tag[0] is JsonValue k && k.TryGetValue<string>(out var key) && key == "p"
                && tag[1] is JsonValue v && v.TryGetValue<string>(out var val)
                && string.Equals(val, appPubkey, StringComparison.Ordinal));
            if (!tagged) return false;

            walletPubkey = pubkey;
            content = ev["content"]?.GetValue<string>() ?? string.Empty;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ── cancel ──────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public object Cancel()
    {
        bool had;
        lock (_gate)
        {
            had = _pending != null;
            _pending = null;
        }
        return new
        {
            success = true,
            cancelled = had,
            note = had
                ? "The pending connection was discarded. If you already approved it in your wallet, "
                  + "delete the unused \"Lightning Enable MCP\" connection there."
                : "No connection was pending.",
        };
    }

    // ── restart check ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public bool RunningServerUses(string walletPubkey)
    {
        if (_scopes == null) return false;
        try
        {
            using var scope = _scopes.CreateScope();
            var wallet = scope.ServiceProvider.GetService<IWalletService>();
            if (wallet == null || !wallet.IsConfigured
                || !string.Equals(wallet.ProviderName, "NWC", StringComparison.Ordinal))
            {
                return false;
            }
            // The decorators hide the concrete service; the typed client is registered only when
            // NWC is the wallet the server was started with.
            var nwc = scope.ServiceProvider.GetService<NwcWalletService>();
            return nwc != null && nwc.IsConfigured
                && string.Equals(nwc.GetConfig()?.WalletPubkey, walletPubkey, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false; // fall back to the conservative "restart" advice
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    internal const string CancelledWhileCheckingError =
        "The connection request was cancelled or replaced while it was being checked. Nothing was saved.";

    internal const string ConfirmWithUser =
        "Confirm with the user that the wallet name and balance above match the wallet they approved "
        + "this connection in. If they do not, remove wallets.nwcConnectionString from the config file "
        + "and delete the \"Lightning Enable MCP\" connection in that wallet.";

    internal const int MaxPermittedMethods = 32;

    private static object CancelledWhileChecking() => new
    {
        success = false,
        status = "cancelled",
        saved = false,
        error = CancelledWhileCheckingError,
    };

    private bool IsCurrent(Pending pending)
    {
        lock (_gate) return ReferenceEquals(_pending, pending);
    }

    internal static string PriorityFix(string provider) =>
        "Set wallets.priority to \"nwc\" in the config file (or WALLET_PRIORITY=nwc), or remove the "
        + $"{provider} credentials, so the new wallet is used.";

    /// <summary>
    /// The configured wallet that would still win over a newly saved NWC string, or null when the
    /// new NWC wallet will be the one used. Default order LND > NWC > Strike > OpenNode; an explicit
    /// priority wins only when it names a configured wallet (as in <c>Describe</c> and Program).
    /// </summary>
    internal static string? OutranksNwc(WalletSetupState state)
    {
        var configured = state.ConfiguredProviders;
        var priority = state.Priority?.Trim();
        if (!string.IsNullOrEmpty(priority))
        {
            if (priority.Equals("nwc", StringComparison.OrdinalIgnoreCase)) return null;
            var named = configured.FirstOrDefault(p => p.Equals(priority, StringComparison.OrdinalIgnoreCase));
            if (named != null) return named;
        }
        return configured.FirstOrDefault(p => p.Equals("LND", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Wallet-signed content is untrusted text headed for the model's context: keep at most
    /// <see cref="MaxPermittedMethods"/> tokens that look like NIP-47 method names.
    /// </summary>
    internal static string[] SanitizeMethods(string content) =>
        content.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(m => m.Length is >= 1 and <= 64
                && m.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
            .Take(MaxPermittedMethods)
            .ToArray();

    /// <summary>
    /// <c>NWC_CONNECTION_STRING</c> (expanded) beats <c>wallets.nwcConnectionString</c>, so a saved
    /// connection would be shadowed even when the winning wallet comes from the config file.
    /// </summary>
    private object? EnvNwcStringRefusal()
    {
        var value = _env("NWC_CONNECTION_STRING");
        if (string.IsNullOrEmpty(value) || value.StartsWith("${", StringComparison.Ordinal)) return null;
        return new
        {
            success = false,
            error = "NWC_CONNECTION_STRING is set in the environment and takes precedence over the "
                + "config file, so a connected wallet would never be used. No connection was started.",
            source = "environment (NWC_CONNECTION_STRING)",
            howToProceed = "Unset NWC_CONNECTION_STRING and call setup_wallet(action=\"connect\") again, "
                + "or keep using the wallet it selects.",
        };
    }

    private void ClearIfCurrent(Pending pending)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pending, pending)) _pending = null;
        }
    }

    private static object Expired() => new
    {
        success = false,
        status = "expired",
        error = "The connection request expired before the wallet approved it.",
        nextStep = "Call setup_wallet(action=\"connect\") again. If you approved after expiry, delete "
            + "the unused \"Lightning Enable MCP\" connection in your wallet.",
    };

    private static object Error(string message) => new { success = false, error = message };

    /// <summary>A fresh CSPRNG secp256k1 key; retried until the scalar is valid.</summary>
    private static (string SecretHex, string PubkeyHex) GenerateKey()
    {
        while (true)
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            try
            {
                var hex = Convert.ToHexString(bytes).ToLowerInvariant();
                if (NostrEvents.TryParseSecretKey(hex, out var key) && key != null)
                {
                    using (key)
                    {
                        return (hex, NostrEvents.XOnlyPubkeyHex(key));
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }

    internal static string BuildAlbyHubUrl(string hubBase, string appPubkey, int dailyBudgetSats)
    {
        var sb = new StringBuilder(hubBase.TrimEnd('/'));
        sb.Append("/apps/new?name=").Append(Uri.EscapeDataString(AppName));
        sb.Append("&pubkey=").Append(appPubkey);
        sb.Append("&request_methods=").Append(Uri.EscapeDataString(string.Join(' ', RequestedMethods)));
        sb.Append("&max_amount=").Append(((long)dailyBudgetSats * 1000).ToString(CultureInfo.InvariantCulture));
        sb.Append("&budget_renewal=daily");
        return sb.ToString();
    }

    internal static string BuildNwaUri(string appPubkey, int dailyBudgetSats, string? extraRelay)
    {
        var sb = new StringBuilder("nostr+walletauth://").Append(appPubkey);
        sb.Append("?request_methods=").Append(Uri.EscapeDataString(string.Join(' ', RequestedMethods)));
        sb.Append("&name=").Append(Uri.EscapeDataString(AppName));
        sb.Append("&max_amount=").Append(((long)dailyBudgetSats * 1000).ToString(CultureInfo.InvariantCulture));
        sb.Append("&budget_renewal=daily");
        var relays = new List<string>();
        if (extraRelay != null) relays.Add(extraRelay);
        if (!relays.Contains(DefaultNwaRelay, StringComparer.OrdinalIgnoreCase)) relays.Add(DefaultNwaRelay);
        foreach (var r in relays) sb.Append("&relay=").Append(Uri.EscapeDataString(r));
        return sb.ToString();
    }

    /// <summary>
    /// Null when <paramref name="raw"/> is an acceptable hub base URL (returned in
    /// <paramref name="hubBase"/>, trailing slash trimmed), else why not. The server never
    /// fetches it; it only builds a link the human opens.
    /// </summary>
    internal static string? HubUrlProblem(string raw, out string? hubBase)
    {
        hubBase = null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return "is not a valid absolute URL";
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return "must use https:// (or http:// for a hub on your own machine or local network)";
        if (!string.IsNullOrEmpty(uri.UserInfo) || raw.Contains('@'))
            return "must not contain a user name or password";
        if (raw.Contains('\\'))
            return "must not contain a backslash";
        if (raw.Contains('?') || raw.Contains('#'))
            return "must not contain a query string or fragment";
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocalHost(uri))
            return "must use https:// - http:// is allowed only for localhost, *.local, or a "
                + "private/link-local IP address";
        hubBase = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return null;
    }

    private static bool IsLocalHost(Uri uri)
    {
        var host = uri.Host.TrimStart('[').TrimEnd(']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host, out var ip)) return false;
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10
                || b[0] == 127
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }
        // Link-local fe80::/10 and unique-local fc00::/7.
        return ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

    private static string? Redact(string? text, Pending pending)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var redacted = text.Replace(pending.SecretHex, "[redacted]", StringComparison.OrdinalIgnoreCase);
        var i = redacted.IndexOf("secret=", StringComparison.OrdinalIgnoreCase);
        return i < 0 ? redacted : redacted[..i] + "secret=[redacted]";
    }

    private static string Iso(long unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40] + "...";
}
