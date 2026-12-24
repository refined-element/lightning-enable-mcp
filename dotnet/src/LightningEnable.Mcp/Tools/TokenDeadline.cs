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

    private static readonly AsyncLocal<Func<DateTimeOffset>?> Clock = new();

    /// <summary>The tools' clock for the wording below (each tool sets its own, so tests can too).</summary>
    public static IDisposable UseClock(Func<DateTimeOffset> clock)
    {
        var previous = Clock.Value;
        Clock.Value = clock;
        return new Undo(() => Clock.Value = previous);
    }

    private static DateTimeOffset Now => Clock.Value?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>The server-stated deadline has already passed (false when none was stated).</summary>
    public static bool IsExpired(string? saved) => Parse(saved) is { } at && at <= Now;

    /// <summary>
    /// "until 2026-12-29T04:04:48Z (...)", "expired at 2026-12-29T04:04:48Z (...)" once that time
    /// has passed (contract retryDeadline: never "until" a past time), or the limited-time wording.
    /// </summary>
    public static string Window(string? saved) =>
        Iso(saved) is not { } iso
            ? Unknown
            : IsExpired(saved)
                ? $"expired at {iso} (the paid token's own expiry, as the server stated it)"
                : $"until {iso} (the paid token's own expiry, as the server stated it)";

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
