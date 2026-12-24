using LightningEnable.Mcp.Models;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tools;

/// <summary>A paid renewal credential the server has not credited yet, and the file it lives in.</summary>
internal sealed record PendingRenewal(
    string FilePath, string RenewUrl, string Macaroon, string Preimage, string PaymentHash, long PaidSats,
    DateTimeOffset SavedAt, DateTimeOffset ExpiresAt)
{
    public override string ToString() => SafeRecordText.Of(this); // never prints a secret member
}

internal enum PendingLoadState { Absent, Unusable, Found }

/// <summary>
/// What <see cref="PendingRenewalStore.Load"/> found. <see cref="PendingLoadState.Unusable"/> is a
/// file that exists but cannot be read or does not hold a usable credential, or a renewal
/// directory that exists but cannot be listed (<see cref="UnusableIsDirectory"/>): NOT the same
/// as absent, because it may hold a payment that has not been credited yet.
/// </summary>
internal sealed record PendingLoad(
    PendingLoadState State, PendingRenewal? Pending = null, string? UnusablePath = null, string? UnusableReason = null,
    bool UnusableIsDirectory = false);

/// <summary>Where a credential was saved, and a different credential's file that was kept beside it.</summary>
internal sealed record PendingSave(string FilePath, string? OtherFilePath);

/// <summary>
/// Test seam: file-system operations of <see cref="PendingRenewalStore"/> a test can replace, set
/// through the async-local <see cref="PendingRenewalStore.Seams"/> so parallel tests never see
/// each other's. Null members keep the real behaviour.
/// </summary>
internal sealed class PendingRenewalSeams
{
    /// <summary>Stands in for <c>~/.lightning-enable/renewal</c>.</summary>
    public string? DefaultDirectory { get; init; }

    /// <summary>Lists the renewal directory's entries (full paths); may throw like the real listing.</summary>
    public Func<string, IEnumerable<string>>? ListDirectory { get; init; }

    /// <summary>Removes a credential file; false = it could not be removed.</summary>
    public Func<string, bool>? Delete { get; init; }

    /// <summary>Moves an expired credential aside; null = it could not be moved.</summary>
    public Func<string, string?>? MoveAsideExpired { get; init; }
}

/// <summary>
/// Keeps a PAID renewal credential (macaroon + preimage) on disk after the server answered a
/// temporary 503 (<c>renewal_unavailable</c> / <c>renewal_contended</c>), so the next
/// <c>renew_lightning_enable_subscription</c> call resends that credential instead of paying a
/// new invoice. The server credits each payment at most once, so a resend is always safe.
/// </summary>
/// <remarks>
/// One file per (API key, renew URL): <c>~/.lightning-enable/renewal/renew-&lt;sha256[:16]&gt;.json</c>,
/// created 0600 on POSIX, directory 0700. The key itself is never written, only hashed into the
/// name. A file holding a DIFFERENT payment is never overwritten: the new credential goes beside it
/// as <c>renew-&lt;sha256[:16]&gt;-&lt;payment hash[:16]&gt;.json</c> and is resent once the first is
/// gone. Writes go to a unique temp file, then a rename. The file also records <c>expiresAt</c>,
/// read from the macaroon's <c>expires</c> caveat (see <see cref="MacaroonExpiry"/>), or
/// <see cref="FallbackLifetime"/> after saving when none can be read. The Python port
/// (<c>renew_subscription.py</c>) uses the same layout, names and field names.
/// </remarks>
internal static class PendingRenewalStore
{
    private static readonly Regex PreimageShape = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// The credential's life when its macaroon carries no readable <c>expires</c> caveat: the
    /// server's maximum renewal-token validity (its <c>TokenValiditySeconds</c> is validated to at
    /// most 30 days), so the tool never gives up on a credential the server would still take.
    /// </summary>
    public static readonly TimeSpan FallbackLifetime = TimeSpan.FromDays(30);

    // A credential is never given up early: a resend after the macaroon expired only gets a
    // refusal, while giving up early could strand a creditable payment.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromHours(1);

    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    // The caveat the API's L402Service mints: "expires = <unix seconds>".
    private const string ExpiresCaveatPrefix = "expires = ";
    private static readonly Regex PacketLengthShape = new(@"^[0-9a-fA-F]{4}$", RegexOptions.Compiled);
    private static readonly Regex UnixSecondsShape = new(@"^[0-9]{1,19}$", RegexOptions.Compiled);

    /// <summary>Test seam (async-local, so parallel tests never share it). Null in production.</summary>
    internal static readonly AsyncLocal<PendingRenewalSeams?> Seams = new();

    public static string DefaultDirectory() => Seams.Value?.DefaultDirectory ?? Path.Combine(
        HomePaths.LightningEnableDirectory(), "renewal");

    private static string Stem(string apiKey, string renewUrl)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey + "\n" + renewUrl)))
            .ToLowerInvariant();
        return $"renew-{hash[..16]}";
    }

    public static string FilePathFor(string directory, string apiKey, string renewUrl) =>
        Path.Combine(directory, Stem(apiKey, renewUrl) + ".json");

    /// <summary>
    /// The primary file, then any credential saved beside a different one, in name order, taken
    /// from ONE listing of the directory. The caller has already handled a listing that failed.
    /// </summary>
    private static IEnumerable<string> Candidates(string directory, string apiKey, string renewUrl, string[] entries)
    {
        var stem = Stem(apiKey, renewUrl);
        var primaryName = stem + ".json";
        var names = entries.Select(Path.GetFileName).Where(n => n != null).Select(n => n!).ToArray();
        if (names.Contains(primaryName, StringComparer.Ordinal))
        {
            yield return Path.Combine(directory, primaryName);
        }
        foreach (var name in names
                     .Where(n => n.StartsWith(stem + "-", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
                     .OrderBy(n => n, StringComparer.Ordinal))
        {
            yield return Path.Combine(directory, name);
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static IEnumerable<string> ListEntries(string directory) => Directory.EnumerateFileSystemEntries(directory);

    /// <summary>
    /// The saved credential for this key and URL, a present-but-unusable file or directory, or
    /// absent. Absent means the directory truly does not exist (or a non-directory sits at its
    /// path, which cannot hold a credential), or it was listed and holds no matching file. A
    /// directory that exists but cannot be listed is unusable: it may hold an uncredited payment.
    /// </summary>
    public static PendingLoad Load(string directory, string apiKey, string renewUrl)
    {
        string[] entries;
        try
        {
            entries = (Seams.Value?.ListDirectory ?? ListEntries)(directory).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            return new PendingLoad(PendingLoadState.Absent);
        }
        catch (Exception) when (File.Exists(directory))
        {
            // A regular file where the directory should be: no credential can be inside it.
            return new PendingLoad(PendingLoadState.Absent);
        }
        catch (Exception ex)
        {
            var reason = ex is UnauthorizedAccessException or System.Security.SecurityException
                ? "permission denied"
                : "listing it failed";
            return new PendingLoad(PendingLoadState.Unusable, UnusablePath: directory, UnusableReason: reason,
                UnusableIsDirectory: true);
        }

        foreach (var path in Candidates(directory, apiKey, renewUrl, entries))
        {
            string raw;
            try
            {
                raw = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // removed between the listing and the read
            }
            catch
            {
                return Unusable(path, "could not be read");
            }

            JsonObject? o;
            try
            {
                o = JsonNode.Parse(raw) as JsonObject;
            }
            catch
            {
                return Unusable(path, "is not valid JSON");
            }

            var macaroon = Str(o?["macaroon"]);
            var preimage = Str(o?["preimage"]);
            if (o == null || string.IsNullOrEmpty(macaroon) || macaroon.Contains(':')
                || preimage == null || !PreimageShape.IsMatch(preimage))
            {
                return Unusable(path, "does not hold a usable credential");
            }

            // Same file name for a different URL would be a hash collision or a hand edit.
            var url = Str(o["renewUrl"]);
            if (url != renewUrl)
            {
                return Unusable(path, "was saved for a different Lightning Enable URL");
            }

            if (ParseIso(Str(o["savedAt"])) is not { } savedAt)
            {
                try
                {
                    savedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                }
                catch
                {
                    return Unusable(path, "could not be read");
                }
            }

            // Stored when saved; a file from the previous format (no expiresAt) derives it the same way.
            var expiresAt = ParseIso(Str(o["expiresAt"])) ?? DeriveExpiry(macaroon, savedAt);

            var paidSats = o["paidSats"] is JsonValue v && v.TryGetValue<long>(out var sats) ? sats : 0;
            return new PendingLoad(PendingLoadState.Found,
                new PendingRenewal(path, url, macaroon, preimage, PaymentHashOf(preimage), paidSats, savedAt, expiresAt));
        }

        return new PendingLoad(PendingLoadState.Absent);
    }

    private static DateTimeOffset? ParseIso(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString(IsoFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// When the credential stops being accepted: the macaroon's <c>expires</c> caveat when it
    /// carries one, else <paramref name="savedAt"/> + <see cref="FallbackLifetime"/>.
    /// </summary>
    public static DateTimeOffset DeriveExpiry(string macaroon, DateTimeOffset savedAt) =>
        MacaroonExpiry(macaroon) ?? savedAt + FallbackLifetime;

    /// <summary>
    /// Reads the <c>expires = &lt;unix seconds&gt;</c> first-party caveat out of a serialized V1
    /// macaroon (the format the API's Macaroons.Net library writes): base64 or base64url, padding
    /// optional; then packets of a 4-hex-digit total length, <c>key value</c>, and a newline,
    /// walked by length (the binary identifier may contain newline bytes). Several
    /// <c>expires</c> caveats: the earliest. Null when the macaroon cannot be decoded, a packet
    /// is malformed, an <c>expires</c> value is not whole seconds in range, or there is none.
    /// Never logs or returns any part of the macaroon.
    /// </summary>
    public static DateTimeOffset? MacaroonExpiry(string? macaroon)
    {
        if (string.IsNullOrWhiteSpace(macaroon)) return null;
        byte[] raw;
        try
        {
            var s = macaroon.Trim().Replace('-', '+').Replace('_', '/').TrimEnd('=');
            raw = Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
        catch
        {
            return null;
        }

        long? earliest = null;
        var pos = 0;
        while (pos < raw.Length)
        {
            if (pos + 4 > raw.Length) return null;
            var lengthText = Encoding.ASCII.GetString(raw, pos, 4);
            if (!PacketLengthShape.IsMatch(lengthText)) return null;
            var length = int.Parse(lengthText, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            // 4 length digits + at least "k " + newline.
            if (length < 7 || pos + length > raw.Length || raw[pos + length - 1] != (byte)'\n') return null;

            var body = raw.AsSpan(pos + 4, length - 5);
            var space = body.IndexOf((byte)' ');
            if (space <= 0) return null;
            if (body[..space].SequenceEqual("cid"u8))
            {
                var value = Encoding.UTF8.GetString(body[(space + 1)..]);
                if (value.StartsWith(ExpiresCaveatPrefix, StringComparison.Ordinal))
                {
                    var seconds = value[ExpiresCaveatPrefix.Length..];
                    if (!UnixSecondsShape.IsMatch(seconds)
                        || !long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var exp)
                        || exp > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                    {
                        return null;
                    }
                    earliest = earliest is { } e ? Math.Min(e, exp) : exp;
                }
            }
            pos += length;
        }

        return earliest is { } unix ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
    }

    private static PendingLoad Unusable(string path, string reason) =>
        new(PendingLoadState.Unusable, UnusablePath: path, UnusableReason: reason);

    /// <summary>
    /// Saves the credential. Returns null on ANY failure (including when the owner-only
    /// restriction cannot be applied): the caller must then treat the credential as lost to this
    /// tool (a re-run would pay again) and say so.
    /// </summary>
    public static PendingSave? TrySave(string directory, string apiKey, string renewUrl, string macaroon, string preimage, long paidSats)
    {
        string? tmp = null;
        try
        {
            if (string.IsNullOrEmpty(macaroon) || macaroon.Contains(':') || !PreimageShape.IsMatch(preimage))
                return null;

            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory, OwnerOnlyDirectory);
            }
            else
            {
                // Tighten a directory that already existed; a failure fails the save.
                File.SetUnixFileMode(directory, OwnerOnlyDirectory);
            }

            var paymentHash = PaymentHashOf(preimage);
            var target = FilePathFor(directory, apiKey, renewUrl);
            string? other = null;
            if (Exists(target) && ExistingPaymentHash(target) != paymentHash)
            {
                // Never replace a file holding a different (or unreadable) payment.
                other = target;
                target = Path.Combine(directory, $"{Stem(apiKey, renewUrl)}-{paymentHash[..16]}.json");
            }

            // Whole seconds, so the stored savedAt and the fallback expiry agree exactly.
            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var o = new JsonObject
            {
                ["version"] = 1,
                ["renewUrl"] = renewUrl,
                ["macaroon"] = macaroon,
                ["preimage"] = preimage,
                ["paymentHash"] = paymentHash,
                ["paidSats"] = paidSats,
                ["savedAt"] = Iso(now),
                ["expiresAt"] = Iso(DeriveExpiry(macaroon, now)),
            };
            var bytes = Encoding.UTF8.GetBytes(o.ToJsonString());

            // A unique temp name per write, so two server processes never interleave.
            tmp = $"{target}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()}.tmp";
            if (OperatingSystem.IsWindows())
            {
                // Created empty and restricted BEFORE the credential goes in (the profile
                // directory's ACL already limits it to the user; icacls tightens it further).
                using (new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                try { BudgetConfigurationService.RestrictFilePermissions(tmp); } catch { /* profile ACL still applies */ }
                using var fs = new FileStream(tmp, FileMode.Truncate, FileAccess.Write, FileShare.None);
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            else
            {
                // Created owner-only from the start: there is no moment the file is readable by others.
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = OwnerReadWrite,
                };
                using var fs = new FileStream(tmp, options);
                if ((File.GetUnixFileMode(fs.SafeFileHandle) & ~OwnerReadWrite) != 0)
                {
                    throw new IOException("The pending renewal file could not be restricted to its owner.");
                }
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmp, target, overwrite: true);
            tmp = null;
            return new PendingSave(target, other);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (tmp != null)
            {
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }
    }

    private static string? ExistingPaymentHash(string path)
    {
        try
        {
            var preimage = Str((JsonNode.Parse(File.ReadAllText(path)) as JsonObject)?["preimage"]);
            return preimage != null && PreimageShape.IsMatch(preimage) ? PaymentHashOf(preimage) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Removes a credential file; false when it could not be removed.</summary>
    public static bool Delete(string path)
    {
        if (Seams.Value?.Delete is { } seam) return seam(path);
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Moves an expired credential aside to <c>*.expired</c> (never a silent delete); null on failure.</summary>
    public static string? MoveAsideExpired(string path)
    {
        if (Seams.Value?.MoveAsideExpired is { } seam) return seam(path);
        try
        {
            var target = path + ".expired";
            if (Exists(target))
            {
                target = $"{path}.{DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}.expired";
            }
            File.Move(path, target);
            return target;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Expired once <paramref name="now"/> is more than an hour past <paramref name="expiresAt"/>.</summary>
    public static bool IsExpired(DateTimeOffset expiresAt, DateTimeOffset now) =>
        now > expiresAt + ExpiryMargin;

    /// <summary>Whole hours left in the credential's life (floored, never negative).</summary>
    public static int RemainingHours(DateTimeOffset expiresAt, DateTimeOffset now) =>
        (int)Math.Max(0, Math.Floor((expiresAt - now).TotalHours));

    /// <summary>The expiry as the messages show it (UTC, whole seconds; same text in both ports).</summary>
    public static string ExpiryText(DateTimeOffset expiresAt) => Iso(expiresAt);

    /// <summary>SHA256(preimage), lowercase hex: public, and what support needs to find the payment.</summary>
    public static string PaymentHashOf(string preimage) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString(preimage))).ToLowerInvariant();

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
