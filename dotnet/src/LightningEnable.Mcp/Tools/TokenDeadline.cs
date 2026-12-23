using System.Globalization;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// How long the server accepts a paid L402 token for a retry (contract <c>retryDeadline</c>):
/// the deadline the server states for the token, the 402's <c>tokenExpiresAt</c>, saved in the
/// claim or signup state. The 402's <c>expiresAt</c> is the INVOICE deadline and is never used
/// as the retry deadline. When the server stated none (an older server), no timestamp is
/// printed and the limited-time wording is used. No duration is ever assumed.
/// </summary>
internal static class TokenDeadline
{
    /// <summary>The wording when the server stated no token deadline.</summary>
    internal const string Unknown =
        "only for a limited time after the challenge (about an hour on current servers, set by the server)";

    /// <summary>A server-stated ISO 8601 timestamp, or null when absent or unparseable.</summary>
    public static DateTimeOffset? Parse(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : null;

    /// <summary>ISO 8601 UTC to whole seconds, or null.</summary>
    public static string? Format(DateTimeOffset? at) =>
        at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The 402's <c>tokenExpiresAt</c> as it is saved in a state: normalized, or null.</summary>
    public static string? Normalize(string? serverStated) => Format(Parse(serverStated));

    /// <summary>The saved token deadline as ISO 8601 UTC, or null.</summary>
    public static string? Iso(string? saved) => Normalize(saved);

    /// <summary>"until 2026-12-29T04:04:48Z (...)" or the limited-time wording.</summary>
    public static string Window(string? saved) =>
        Iso(saved) is { } iso
            ? $"until {iso} (the paid token's own expiry, as the server stated it)"
            : Unknown;
}
