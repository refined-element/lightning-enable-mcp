namespace LightningEnable.Mcp.Models;

/// <summary>
/// Read-time report of the session budget for <c>get_balance</c> (issue #142).
///
/// <para>The configured limits are reported in their own currency, and their sats
/// equivalents are computed at read time. A sats figure that cannot be computed is
/// <c>null</c> with <see cref="SatsEquivalentNote"/> saying why — never 0, which reads as
/// "no budget".</para>
///
/// <para>Reporting only: building this report never changes what the budget gate
/// enforces and never primes its threshold cache.</para>
/// </summary>
public sealed record SessionLimitsReport
{
    /// <summary>The configured limit currency (<c>limits</c> are in this currency).</summary>
    public string Currency { get; init; } = "USD";

    /// <summary>Configured per-payment limit in <see cref="Currency"/>; null = not configured.</summary>
    public decimal? MaxPerPaymentUsd { get; init; }

    /// <summary>Configured per-session limit in <see cref="Currency"/>; null = not configured.</summary>
    public decimal? MaxPerSessionUsd { get; init; }

    /// <summary>Session spend in <see cref="Currency"/>; null when it needs a price that is unavailable.</summary>
    public decimal? SpentUsd { get; init; }

    /// <summary>Remaining session budget in <see cref="Currency"/>; null when not configured or unknown.</summary>
    public decimal? RemainingSessionUsd { get; init; }

    /// <summary>
    /// Effective per-request cap in sats: the strictest of the USD limit (converted), the
    /// sats limit and the tighten-only runtime cap. Null when unknown or unlimited.
    /// </summary>
    public long? MaxPerRequestSats { get; init; }

    /// <summary>Effective per-session cap in sats (same rule). Null when unknown or unlimited.</summary>
    public long? MaxPerSessionSats { get; init; }

    /// <summary>Remaining session budget in sats (same rule, floored at 0). Null when unknown or unlimited.</summary>
    public long? RemainingBudgetSats { get; init; }

    /// <summary>Why a sats field is null; null when every sats field was computed.</summary>
    public string? SatsEquivalentNote { get; init; }
}
