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
    DateTimeOffset SavedAt);

internal enum PendingLoadState { Absent, Unusable, Found }

/// <summary>
/// What <see cref="PendingRenewalStore.Load"/> found. <see cref="PendingLoadState.Unusable"/> is a
/// file that exists but cannot be read or does not hold a usable credential: NOT the same as
/// absent, because it may hold a payment that has not been credited yet.
/// </summary>
internal sealed record PendingLoad(
    PendingLoadState State, PendingRenewal? Pending = null, string? UnusablePath = null, string? UnusableReason = null);

/// <summary>Where a credential was saved, and a different credential's file that was kept beside it.</summary>
internal sealed record PendingSave(string FilePath, string? OtherFilePath);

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
/// gone. Writes go to a unique temp file, then a rename. The Python port
/// (<c>renew_subscription.py</c>) uses the same layout, names and field names.
/// </remarks>
internal static class PendingRenewalStore
{
    private static readonly Regex PreimageShape = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>A renewal macaroon lives 7 days.</summary>
    public static readonly TimeSpan CredentialLifetime = TimeSpan.FromDays(7);

    // A credential is never given up early: a resend after the macaroon expired only gets a
    // definitive 401 invalid_l402_token, while giving up early could strand a creditable payment.
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromHours(1);

    public static string DefaultDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lightning-enable", "renewal");

    private static string Stem(string apiKey, string renewUrl)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey + "\n" + renewUrl)))
            .ToLowerInvariant();
        return $"renew-{hash[..16]}";
    }

    public static string FilePathFor(string directory, string apiKey, string renewUrl) =>
        Path.Combine(directory, Stem(apiKey, renewUrl) + ".json");

    /// <summary>The primary file, then any credential saved beside a different one, in name order.</summary>
    private static IEnumerable<string> Candidates(string directory, string apiKey, string renewUrl)
    {
        var primary = FilePathFor(directory, apiKey, renewUrl);
        yield return primary;
        string[] side;
        try
        {
            side = Directory.Exists(directory)
                ? Directory.GetFiles(directory, Stem(apiKey, renewUrl) + "-*.json")
                : Array.Empty<string>();
        }
        catch
        {
            side = Array.Empty<string>();
        }
        // GetFiles' "*.json" can also match longer extensions on Windows; keep exact ones only.
        foreach (var path in side.Where(p => p.EndsWith(".json", StringComparison.Ordinal) && p != primary)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            yield return path;
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>The saved credential for this key and URL, a present-but-unusable file, or absent.</summary>
    public static PendingLoad Load(string directory, string apiKey, string renewUrl)
    {
        foreach (var path in Candidates(directory, apiKey, renewUrl))
        {
            if (!Exists(path)) continue;

            string raw;
            try
            {
                raw = File.ReadAllText(path);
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

            DateTimeOffset savedAt;
            if (!DateTimeOffset.TryParse(Str(o["savedAt"]), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out savedAt))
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

            var paidSats = o["paidSats"] is JsonValue v && v.TryGetValue<long>(out var sats) ? sats : 0;
            return new PendingLoad(PendingLoadState.Found,
                new PendingRenewal(path, url, macaroon, preimage, PaymentHashOf(preimage), paidSats, savedAt));
        }

        return new PendingLoad(PendingLoadState.Absent);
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

            var o = new JsonObject
            {
                ["version"] = 1,
                ["renewUrl"] = renewUrl,
                ["macaroon"] = macaroon,
                ["preimage"] = preimage,
                ["paymentHash"] = paymentHash,
                ["paidSats"] = paidSats,
                ["savedAt"] = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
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

    public static bool IsExpired(DateTimeOffset savedAt, DateTimeOffset now) =>
        now - savedAt > CredentialLifetime + ExpiryMargin;

    /// <summary>Whole hours left in the credential's life (floored, never negative).</summary>
    public static int RemainingHours(DateTimeOffset savedAt, DateTimeOffset now) =>
        (int)Math.Max(0, Math.Floor((savedAt + CredentialLifetime - now).TotalHours));

    /// <summary>SHA256(preimage), lowercase hex: public, and what support needs to find the payment.</summary>
    public static string PaymentHashOf(string preimage) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString(preimage))).ToLowerInvariant();

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
