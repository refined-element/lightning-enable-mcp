using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tools;

/// <summary>A paid renewal credential the server has not credited yet.</summary>
internal sealed record PendingRenewal(
    string RenewUrl, string Macaroon, string Preimage, string PaymentHash, long PaidSats, string SavedAt);

/// <summary>
/// Keeps a PAID renewal credential (macaroon + preimage) on disk after the server answered a
/// temporary 503 (<c>renewal_unavailable</c> / <c>renewal_contended</c>), so the next
/// <c>renew_lightning_enable_subscription</c> call resends that credential instead of paying a
/// new invoice. The server credits each payment at most once, so a resend is always safe.
/// </summary>
/// <remarks>
/// One file per (API key, renew URL): <c>~/.lightning-enable/renewal/renew-&lt;sha256[:16]&gt;.json</c>,
/// 0600 on POSIX, directory 0700. The key itself is never written, only hashed into the name.
/// Same write-then-rename and restrict-before-write pattern as the producer claim state. The
/// Python port (<c>renew_subscription.py</c>) uses the same layout and field names.
/// </remarks>
internal static class PendingRenewalStore
{
    private static readonly Regex PreimageShape = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    public static string DefaultDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lightning-enable", "renewal");

    public static string FilePathFor(string directory, string apiKey, string renewUrl)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey + "\n" + renewUrl)))
            .ToLowerInvariant();
        return Path.Combine(directory, $"renew-{hash[..16]}.json");
    }

    /// <summary>The saved credential for this key and URL, or null (none, unreadable, or malformed).</summary>
    public static PendingRenewal? Load(string directory, string apiKey, string renewUrl)
    {
        try
        {
            var path = FilePathFor(directory, apiKey, renewUrl);
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
            var url = Str(o["renewUrl"]);
            var macaroon = Str(o["macaroon"]);
            var preimage = Str(o["preimage"]);
            // Same file name for a different URL would be a hash collision; refuse it.
            if (url != renewUrl || string.IsNullOrEmpty(macaroon) || macaroon.Contains(':')
                || preimage == null || !PreimageShape.IsMatch(preimage))
            {
                return null;
            }
            var paidSats = o["paidSats"] is JsonValue v && v.TryGetValue<long>(out var sats) ? sats : 0;
            return new PendingRenewal(url, macaroon, preimage, Str(o["paymentHash"]) ?? PaymentHashOf(preimage),
                paidSats, Str(o["savedAt"]) ?? string.Empty);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the credential. Returns false on ANY failure: the caller must then treat the
    /// credential as lost to this tool (a re-run would pay again) and say so.
    /// </summary>
    public static bool TrySave(string directory, string apiKey, string renewUrl, string macaroon, string preimage, long paidSats)
    {
        try
        {
            if (string.IsNullOrEmpty(macaroon) || macaroon.Contains(':') || !PreimageShape.IsMatch(preimage))
                return false;

            if (!Directory.Exists(directory))
            {
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(directory);
                else
                    Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var o = new JsonObject
            {
                ["version"] = 1,
                ["renewUrl"] = renewUrl,
                ["macaroon"] = macaroon,
                ["preimage"] = preimage,
                ["paymentHash"] = PaymentHashOf(preimage),
                ["paidSats"] = paidSats,
                ["savedAt"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };

            var path = FilePathFor(directory, apiKey, renewUrl);
            var tmp = path + ".tmp";
            // Created empty and restricted BEFORE the credential goes in.
            File.WriteAllText(tmp, string.Empty);
            try { BudgetConfigurationService.RestrictFilePermissions(tmp); } catch { /* best effort */ }
            File.WriteAllText(tmp, o.ToJsonString());
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Delete(string directory, string apiKey, string renewUrl)
    {
        try { File.Delete(FilePathFor(directory, apiKey, renewUrl)); } catch { /* best effort */ }
    }

    /// <summary>SHA256(preimage), lowercase hex: public, and what support needs to find the payment.</summary>
    public static string PaymentHashOf(string preimage) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromHexString(preimage))).ToLowerInvariant();

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
