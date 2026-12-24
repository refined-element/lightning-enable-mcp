using LightningEnable.Mcp.Models;
using System.Security.Cryptography;

namespace LightningEnable.Mcp.Services;

/// <summary>What a wallet can say about an outgoing payment, looked up by its payment hash.</summary>
public enum PaymentLookupStatus
{
    /// <summary>The wallet has no lookup by payment hash (or none is configured).</summary>
    Unsupported,

    /// <summary>The wallet answered, but not with a settled or a certain-failed payment (in flight, unclear, error).</summary>
    Unknown,

    /// <summary>Settled, with a preimage whose SHA-256 is the payment hash.</summary>
    Settled,

    /// <summary>The wallet knows the payment and it failed for certain.</summary>
    Failed,

    /// <summary>The wallet has no payment for this hash: it was never sent from this wallet.</summary>
    NotFound,
}

/// <summary>The answer of <see cref="IPaymentLookup.LookupOutgoingPaymentAsync"/>.</summary>
public sealed record PaymentLookupResult(PaymentLookupStatus Status, string? Preimage = null)
{
    public override string ToString() => SafeRecordText.Of(this); // never prints a secret member

    public static readonly PaymentLookupResult Unsupported = new(PaymentLookupStatus.Unsupported);
    public static readonly PaymentLookupResult Unknown = new(PaymentLookupStatus.Unknown);
    public static readonly PaymentLookupResult Failed = new(PaymentLookupStatus.Failed);
    public static readonly PaymentLookupResult NotFound = new(PaymentLookupStatus.NotFound);

    public static PaymentLookupResult Settled(string preimageHex) => new(PaymentLookupStatus.Settled, preimageHex);
}

/// <summary>
/// A wallet that can report on an outgoing payment by its payment hash (contract
/// signupState.phases.paying). In this port only LND can (routerrpc TrackPaymentV2); Strike looks
/// payments up by its own payment id, OpenNode has no such lookup, and NWC's lookup_invoice is not
/// reliable across wallets for outgoing payments, so those answer <see cref="PaymentLookupStatus.Unsupported"/>.
/// Implementations never throw except on caller cancellation.
/// </summary>
public interface IPaymentLookup
{
    Task<PaymentLookupResult> LookupOutgoingPaymentAsync(string paymentHashHex, CancellationToken cancellationToken = default);
}

internal static class PaymentLookup
{
    /// <summary>
    /// Asks the wallet behind <paramref name="client"/> about <paramref name="paymentHashHex"/>. A settled
    /// answer whose preimage does not hash to the payment hash is Unknown; any failure other than
    /// cancellation is Unknown when the wallet supports lookups.
    /// </summary>
    public static async Task<PaymentLookupResult> AskAsync(
        IL402HttpClient? client, string? paymentHashHex, CancellationToken cancellationToken)
    {
        if (client == null || !IsHashHex(paymentHashHex))
            return PaymentLookupResult.Unsupported;
        PaymentLookupResult? answer;
        try
        {
            answer = await client.LookupOutgoingPaymentAsync(paymentHashHex!, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return PaymentLookupResult.Unknown;
        }
        answer ??= PaymentLookupResult.Unsupported;
        if (answer.Status != PaymentLookupStatus.Settled)
            return answer;
        return ProvesPayment(answer.Preimage, paymentHashHex!) ? answer : PaymentLookupResult.Unknown;
    }

    internal static bool ProvesPayment(string? preimageHex, string paymentHashHex)
    {
        if (!IsHashHex(preimageHex)) return false;
        var hash = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(preimageHex!)));
        return string.Equals(hash, paymentHashHex, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHashHex(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
