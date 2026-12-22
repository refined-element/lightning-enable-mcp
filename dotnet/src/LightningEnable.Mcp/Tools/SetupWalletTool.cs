using System.ComponentModel;
using System.Text.Json;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using ModelContextProtocol.Server;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// Wallet onboarding — the tool an agent reaches for BEFORE it can do anything else.
///
/// <para>Called with no arguments it answers "is there a wallet, and where did it come
/// from?" and, when there is not, hands back the shortest path to one.
/// <c>action="connect"</c> starts a one-click connection (<see cref="IWalletConnectService"/>):
/// the NWC key is generated locally and only an approval link with the PUBLIC key is
/// returned; <c>action="status"</c> (the default) then finishes it once the wallet approves,
/// and <c>action="cancel"</c> discards it. The manual route is the person setting
/// <c>NWC_CONNECTION_STRING</c> themselves; the agent never asks for the string in chat.
/// <c>nwcConnectionString</c> still works for direct configuration: it is validated, proven
/// against the live wallet, and only then written to <c>~/.lightning-enable/config.json</c>.</para>
///
/// <para>Two rules shape everything here:</para>
/// <list type="number">
/// <item><description><b>The credential never comes back.</b> Not in the report, not in an
/// error, not in the probe result. Only the provider, the source, and what the wallet says
/// about itself (engineering standard #5).</description></item>
/// <item><description><b>Environment wins over the config file.</b> If an env var already
/// selects a wallet, writing the config file would be a silent no-op, so the tool refuses
/// and says which variable to unset rather than leaving the operator with a file that looks
/// configured and a server that ignores it.</description></item>
/// </list>
/// </summary>
[McpServerToolType]
public static class SetupWalletTool
{
    /// <summary>The config shape a human can paste by hand instead of using this tool.</summary>
    internal const string ConfigShape =
        "{ \"wallets\": { \"nwcConnectionString\": \"nostr+walletconnect://<64-hex pubkey>"
        + "?relay=wss://<relay>&secret=<64-hex>\" } }";

    /// <summary>Reports or sets up the wallet this server pays from.</summary>
    [McpServerTool(
        Name = "setup_wallet",
        Title = "Set up wallet",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    // The description is deliberately terse: it is re-sent to the model every session,
    // while the guided setup path costs nothing until the tool is actually called.
    [Description(
        "Report the wallet this server pays from, or connect one. action=\"connect\" returns a "
        + "one-click approval link (Alby Hub or any NWA wallet); call with no arguments first.")]
    public static async Task<string> SetupWallet(
        [Description("status (default), connect or cancel.")]
        string? action = null,
        [Description("alby_hub (default) or nwa.")]
        string? wallet = null,
        [Description("Self-hosted Alby Hub.")]
        string? hubUrl = null,
        [Description("Extra wss:// relay.")]
        string? relayUrl = null,
        [Description("Default 10000.")]
        int? dailyBudgetSats = null,
        [Description("status: wait 0-120 s.")]
        int? waitSeconds = null,
        [Description("For direct configuration; never ask for it in chat. Prefer action=connect.")]
        string? nwcConnectionString = null,
        IWalletOnboardingService? onboarding = null,
        IWalletConnectService? walletConnect = null,
        CancellationToken cancellationToken = default)
    {
        if (onboarding == null)
        {
            return Json(new
            {
                success = false,
                error = "Wallet onboarding is not available in this server instance.",
            });
        }

        var verb = string.IsNullOrWhiteSpace(action) ? "status" : action.Trim().ToLowerInvariant();
        if (verb != "status" && verb != "connect" && verb != "cancel")
        {
            return Json(new
            {
                success = false,
                error = $"Unknown action. Allowed values: {string.Join(", ", Actions)}.",
            });
        }

        var pasted = !string.IsNullOrWhiteSpace(nwcConnectionString);
        if (pasted && verb != "status")
        {
            return Json(new
            {
                success = false,
                error = $"nwcConnectionString cannot be combined with action=\"{verb}\". Nothing was done.",
                hint = "Use action=\"connect\" on its own: the wallet secret never enters the chat.",
            });
        }

        if (verb == "cancel")
        {
            return walletConnect == null
                ? Json(new { success = true, cancelled = false, note = "No connection was pending." })
                : Json(walletConnect.Cancel());
        }

        WalletSetupState state;
        try
        {
            state = onboarding.Describe();
        }
        catch (Exception ex)
        {
            return Json(new
            {
                success = false,
                error = $"Could not read the current wallet configuration: {ex.Message}",
            });
        }

        if (verb == "connect")
        {
            if (walletConnect == null)
            {
                return Json(new
                {
                    success = false,
                    error = "One-click wallet connection is not available in this server instance.",
                    hint = ManualNwcRoute,
                });
            }
            try
            {
                return Json(walletConnect.Connect(state, wallet, hubUrl, relayUrl, dailyBudgetSats));
            }
            catch (Exception ex)
            {
                return Json(new { success = false, error = $"Could not start the wallet connection: {ex.Message}" });
            }
        }

        if (pasted)
        {
            // Whatever a parser, relay or file system echoes back, the connection string and its
            // secret never reach the result.
            var redactor = new SecretRedactor();
            redactor.Add(nwcConnectionString!.Trim());
            redactor.Add(nwcConnectionString);
            var secretMatch = System.Text.RegularExpressions.Regex.Match(
                nwcConnectionString, @"[?&]secret=([^&#\s]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (secretMatch.Success)
            {
                redactor.Add(secretMatch.Groups[1].Value);
                redactor.Add(Uri.UnescapeDataString(secretMatch.Groups[1].Value));
            }
            return redactor.Redact(
                await ConnectNwcAsync(nwcConnectionString, state, onboarding, walletConnect, cancellationToken));
        }

        if (walletConnect != null)
        {
            try
            {
                var pending = await walletConnect.CheckPendingAsync(state, waitSeconds, cancellationToken);
                if (pending != null)
                {
                    return Json(pending);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Json(new
                {
                    success = false,
                    status = "failed",
                    error = $"Could not check the pending wallet connection: {ex.GetType().Name}",
                    nextStep = "Call setup_wallet(action=\"status\") again, or start over with action=\"connect\".",
                });
            }
        }

        return Report(state);
    }

    private static readonly string[] Actions = { "status", "connect", "cancel" };

    /// <summary>Added to every paste-path answer: the string travelled through the chat.</summary>
    internal const string PasteSecurityNote =
        "Pasting a connection string puts the wallet secret in this conversation. Prefer "
        + "setup_wallet(action=\"connect\"), which never exposes it, or have the person set "
        + "NWC_CONNECTION_STRING in the server's environment themselves. Never ask for the string in chat.";

    /// <summary>The manual route: the person configures the secret; the agent never sees it.</summary>
    internal const string ManualNwcRoute =
        "Ask the person to create a Nostr Wallet Connect connection in their wallet app and set the "
        + "nostr+walletconnect:// string as NWC_CONNECTION_STRING in this MCP server's environment "
        + "themselves, then restart the server. Do not ask them to paste the string into chat.";

    /// <summary>The no-arguments answer: what is configured, or how to configure something.</summary>
    private static string Report(WalletSetupState state)
    {
        if (state.Configured)
        {
            return Json(new
            {
                success = true,
                configured = true,
                wallet = state.Provider,
                source = state.Source,
                configuredWallets = state.ConfiguredProviders,
                configFile = state.ConfigFilePath,
                note = "The credential itself is never reported by this tool.",
                nextStep = "Run test_l402_payment to confirm the wallet can pay an L402 challenge "
                    + "end to end (~1 sat).",
            });
        }

        return Json(new
        {
            success = true,
            configured = false,
            configFile = state.ConfigFilePath,
            nextStep = "Connect a wallet. The shortest path is one-click: call setup_wallet with "
                + "action=\"connect\", open the link it returns, and press Approve in your wallet.",
            options = new object[]
            {
                new
                {
                    wallet = "One-click connect (recommended - Alby Hub, or any NWA wallet such as Alby Go)",
                    how = "setup_wallet with action=\"connect\" (add wallet=\"nwa\" for a mobile wallet, "
                        + "or hubUrl for a self-hosted Alby Hub). It returns an approval link with a "
                        + "daily budget; open it and press Approve.",
                    then = "setup_wallet with action=\"status\" and waitSeconds=60. The wallet secret is "
                        + "generated on this machine and never passes through the chat.",
                    l402 = "Alby Hub returns a preimage, so L402 works.",
                },
                new
                {
                    wallet = "NWC connection string (fallback for wallets without connect links - CoinOS, "
                        + "CLINK, or any NIP-47 wallet)",
                    how = "The person creates a Nostr Wallet Connect connection in the wallet app and "
                        + "sets the nostr+walletconnect:// string it gives as NWC_CONNECTION_STRING in "
                        + "this MCP server's environment themselves (or under wallets.nwcConnectionString "
                        + "in the config file, shape below).",
                    then = "The person restarts the server; then setup_wallet shows the wallet. Do not "
                        + "paste the string into chat: the agent never needs to see it.",
                    l402 = "Returns a preimage, so L402 works.",
                },
                new
                {
                    wallet = "LND",
                    how = "Set LND_REST_HOST (host:port) and LND_MACAROON_HEX (admin macaroon as hex).",
                    then = "Restart the server.",
                    l402 = "Always returns a preimage, so L402 works.",
                },
                new
                {
                    wallet = "Strike",
                    how = "Set STRIKE_API_KEY from https://dashboard.strike.me/.",
                    then = "Restart the server.",
                    l402 = "Returns a preimage, so L402 works.",
                },
                new
                {
                    wallet = "OpenNode",
                    how = "Set OPENNODE_API_KEY.",
                    then = "Restart the server.",
                    l402 = "Receiving and invoicing only - OpenNode does not return a preimage, so it "
                        + "CANNOT pay L402 challenges.",
                },
            },
            configFileShape = ConfigShape,
            priority = "When several wallets are configured: LND > NWC > Strike > OpenNode. "
                + "Environment variables win over the config file.",
        });
    }

    /// <summary>Validate, refuse-if-env-wins, probe, save.</summary>
    private static async Task<string> ConnectNwcAsync(
        string nwcConnectionString,
        WalletSetupState state,
        IWalletOnboardingService onboarding,
        IWalletConnectService? walletConnect,
        CancellationToken cancellationToken)
    {
        // 1. Parse only. A malformed string never reaches a relay, and the failure names the
        //    malformed field without echoing it.
        NwcConfig config;
        try
        {
            config = NwcConfig.Parse(nwcConnectionString.Trim());
        }
        catch (ArgumentException ex)
        {
            return Json(new
            {
                success = false,
                error = $"That is not a valid NWC connection string: {ex.Message}",
                expectedShape = "nostr+walletconnect://<64-hex wallet pubkey>?relay=wss://<relay>"
                    + "&secret=<64-hex client secret>",
                hint = "Copy the string again from your wallet app - it must be complete, including "
                    + "the relay and secret parameters.",
                security = PasteSecurityNote,
            });
        }

        // 2. Environment wins over the config file, so writing the file here would leave the
        //    operator with a config that looks right and a server that ignores it.
        if (state.FromEnvironment)
        {
            return Json(new
            {
                success = false,
                saved = false,
                error = $"A wallet is already selected by the environment ({state.Source}), and "
                    + "environment variables take precedence over the config file. Nothing was "
                    + "written.",
                wallet = state.Provider,
                source = state.Source,
                howToProceed = "Unset that environment variable and call setup_wallet again, or "
                    + "keep using the wallet the environment selects.",
                security = PasteSecurityNote,
            });
        }

        // 3. Prove the string reaches a live wallet BEFORE persisting it — a saved-but-dead
        //    credential fails later, at a payment, where it is far more expensive to diagnose.
        NwcProbeResult probe;
        try
        {
            probe = await onboarding.ProbeNwcAsync(nwcConnectionString.Trim(), cancellationToken);
        }
        catch (Exception ex)
        {
            probe = NwcProbeResult.Failed(ex.Message);
        }

        if (!probe.Success)
        {
            return Json(new
            {
                success = false,
                saved = false,
                error = $"The connection string is well-formed but the wallet could not be reached: "
                    + $"{probe.Error}",
                relay = config.RelayUrl,
                hint = "Check that the relay is reachable and that this connection is still active "
                    + "in your wallet app. Nothing was saved.",
                security = PasteSecurityNote,
            });
        }

        // 4. Persist.
        try
        {
            onboarding.SaveNwcConnectionString(nwcConnectionString.Trim());
        }
        catch (Exception ex)
        {
            return Json(new
            {
                success = false,
                saved = false,
                error = $"The wallet answered, but the connection string could not be saved: {ex.Message}",
                configFile = state.ConfigFilePath,
                configFileShape = ConfigShape,
                hint = "A person can add the connection string to the config file using the shape above, "
                    + "or set NWC_CONNECTION_STRING in the server's environment.",
                security = PasteSecurityNote,
            });
        }

        var canPay = probe.Methods.Contains("pay_invoice", StringComparer.OrdinalIgnoreCase);
        var live = walletConnect?.RunningServerUses(config.WalletPubkey) ?? false;

        return Json(new
        {
            success = true,
            saved = true,
            wallet = "NWC",
            walletAlias = probe.Alias,
            relay = config.RelayUrl,
            configFile = state.ConfigFilePath,
            methods = probe.Methods,
            balanceSats = probe.BalanceSats,
            balanceNote = probe.Error,
            canPayL402 = canPay,
            note = canPay
                ? "The wallet declares pay_invoice, so it can pay L402 challenges."
                : "The wallet did not declare pay_invoice in get_info. If payments fail, check what "
                  + "this connection is permitted to do in your wallet app.",
            security = PasteSecurityNote,
            storage = "The connection string was written to the config file and the file's "
                + "permissions were restricted to your user. It is never returned by this tool.",
            restartRequired = !live,
            nextStep = live
                ? "The running server already uses the new wallet - no restart needed. Run "
                  + "test_l402_payment to confirm it can pay an L402 challenge end to end (~1 sat)."
                : "Restart the MCP server so it picks up the new wallet, then run "
                  + "test_l402_payment to confirm it can pay an L402 challenge end to end (~1 sat).",
        });
    }

    private static string Json(object value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true });
}
