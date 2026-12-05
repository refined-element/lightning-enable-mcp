using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// The USD figure shown on a result for money that has ALREADY moved. It is decoration: a price
/// outage (<see cref="PriceUnavailableException"/>) or any other failure here must never turn a
/// paid result into an error, so it returns <c>null</c> (USD omitted) instead of throwing.
/// </summary>
internal static class PaidUsd
{
    /// <summary>
    /// Rounded USD for <paramref name="sats"/>: <c>0</c> when no price service is wired (the
    /// historical output), <c>null</c> when the price cannot be had.
    /// </summary>
    public static async Task<decimal?> TryConvertAsync(IPriceService? priceService, long sats, CancellationToken cancellationToken)
    {
        if (priceService == null) return 0m;
        try
        {
            return Math.Round(await priceService.SatsToUsdAsync(sats, cancellationToken), 2);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] USD figure omitted from a paid result: {ex.GetType().Name}");
            return null;
        }
    }
}
