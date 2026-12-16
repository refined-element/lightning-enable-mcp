using Microsoft.Extensions.DependencyInjection;

namespace LightningEnable.Mcp.Services;

/// <summary>
/// How the composition root registers the wallet the server pays from. Lifted out of
/// <c>Program</c> so a test can build the EXACT registration and prove what a freshly
/// resolved wallet sees after <c>setup_wallet</c> writes the config file (the "no restart
/// needed" claim depends on it).
/// </summary>
internal static class WalletRegistration
{
    /// <summary>
    /// Registers <typeparamref name="TWallet"/> as a typed HTTP client (transient) and
    /// <see cref="IWalletService"/> as a TRANSIENT decorator chain around it.
    ///
    /// <para>Every registration wraps the resolved wallet in ReceiptRecordingWalletService —
    /// the single durable-receipt seam. All payment tools funnel through
    /// IWalletService.PayInvoiceAsync/SendOnChainAsync, so every payment (pay_invoice,
    /// L402 flows, on-chain, and any future tool) leaves exactly one receipts.jsonl
    /// line without per-tool receipt code.</para>
    ///
    /// <para>Transient on purpose: each resolution re-reads its credential, so a wallet that
    /// <c>setup_wallet</c> saves is picked up by the next tool call.</para>
    /// </summary>
    public static void AddWallet<TWallet>(IServiceCollection services) where TWallet : class, IWalletService
    {
        var walletClient = services.AddHttpClient<TWallet>();
        if (typeof(TWallet) == typeof(LndWalletService))
        {
            // A self-signed LND tls.cert needs LND_TLS_CERT_PATH (pin) or
            // LND_SKIP_TLS_VERIFY=true (dev); both are documented on LndWalletService.
            walletClient.ConfigurePrimaryHttpMessageHandler(LndWalletService.CreateHttpHandler);
        }
        // Decorator chain (outermost first): IdempotentWalletService guards against a
        // blind duplicate payment (durable operation ledger) BEFORE the receipt seam and
        // the real wallet — so a refused duplicate neither pays nor writes a receipt.
        services.AddTransient<IWalletService>(sp => new IdempotentWalletService(
            new ReceiptRecordingWalletService(
                sp.GetRequiredService<TWallet>(),
                sp.GetRequiredService<IReceiptService>(),
                sp.GetRequiredService<IBudgetService>()),
            sp.GetRequiredService<IOperationLedger>()));
    }
}
