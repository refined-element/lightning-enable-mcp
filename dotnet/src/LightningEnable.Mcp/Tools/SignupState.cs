using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tools;

/// <summary>
/// Contract <c>signupState</c> (<c>shared/credential-boundary.json</c>): one file per API base
/// URL and email, <c>signup/signup-&lt;hash&gt;.json</c> beside config.json, owner-only, written
/// through the one credential-file writer. Both ports write the same fields, so a signup
/// started by one can be finished by the other. The phase only moves forward: a
/// <c>paying</c> state is never stepped back, deleted or given a new invoice.
/// </summary>
internal sealed class SignupState
{
    public const string Challenge = "challenge";
    public const string Paying = "paying";
    public const string Paid = "paid";
    public const string Done = "done";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static int Rank(string? phase) => phase switch
    {
        Paying => 1,
        Paid => 2,
        Done => 3,
        _ => 0,
    };

    public SignupState(string directory, string apiUrl, string email)
    {
        ApiUrl = apiUrl;
        Email = email;
        FilePath = Path.Combine(directory, FileNameFor(apiUrl, email));
    }

    /// <summary>The normalized API base URL (<see cref="NormalizeApiUrl"/>).</summary>
    public string ApiUrl { get; }

    /// <summary>The normalized email (<see cref="NormalizeEmail"/>).</summary>
    public string Email { get; }

    public string FilePath { get; }
    public string? PaymentHash { get; set; }

    /// <summary>The 402 body's <c>expiresAt</c>: the INVOICE expiry, used only to reuse a challenge.</summary>
    public string? ExpiresAt { get; set; }

    /// <summary>The paid token's deadline as the server stated it (402 <c>tokenExpiresAt</c>), or null.</summary>
    public string? TokenExpiresAt { get; set; }

    public long PriceSats { get; set; }
    public string Phase { get; set; } = Challenge;
    public string? Invoice { get; set; }
    public string? Macaroon { get; set; }
    public string? Preimage { get; set; }
    public string? KeyLocation { get; set; }
    public string? KeyPath { get; set; }
    public string? KeySha256 { get; set; }
    public string? PendingKeySha256 { get; set; }
    public string? ChallengedAt { get; set; }
    public string? CompletedAt { get; set; }

    /// <summary>
    /// Contract <c>signupState.hash</c>, ASCII-only so both ports agree on every input: ASCII
    /// whitespace (space, tab, CR, LF) trimmed, trailing '/' removed, the scheme and authority
    /// lowercased (A-Z only), the path kept as given.
    /// </summary>
    public static string NormalizeApiUrl(string apiUrl)
    {
        var url = AsciiTrim(apiUrl).TrimEnd('/');
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return url;
        var authorityStart = schemeEnd + 3;
        var pathStart = url.IndexOf('/', authorityStart);
        var authority = pathStart < 0 ? url[authorityStart..] : url[authorityStart..pathStart];
        var rest = pathStart < 0 ? "" : url[pathStart..];
        return AsciiLower(url[..schemeEnd]) + "://" + AsciiLower(authority) + rest;
    }

    /// <summary>
    /// The hashed API URL from a raw <c>LIGHTNING_ENABLE_API_URL</c> value: trimmed (ASCII
    /// whitespace) BEFORE the placeholder check, blank or an unexpanded <c>${...}</c> means the
    /// production default, then <see cref="NormalizeApiUrl"/>. Both ports do exactly this.
    /// </summary>
    public static string ApiUrlFromEnvironment(string? raw)
    {
        var value = AsciiTrim(raw ?? string.Empty);
        if (value.Length == 0 || value.StartsWith("${", StringComparison.Ordinal))
            value = FirstPartyOrigin.DefaultApiBaseUrl;
        return NormalizeApiUrl(value);
    }

    /// <summary>Trimmed (ASCII whitespace only) and lowercased (A-Z only).</summary>
    public static string NormalizeEmail(string email) => AsciiLower(AsciiTrim(email));

    /// <summary>Trims space, tab, CR and LF only (never other whitespace).</summary>
    internal static string AsciiTrim(string value) => value.Trim(' ', '\t', '\r', '\n');

    /// <summary>Lowercases A-Z only; every other character is kept as it is.</summary>
    internal static string AsciiLower(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] is >= 'A' and <= 'Z') chars[i] = (char)(chars[i] + 32);
        return new string(chars);
    }

    public static string HashFor(string normalizedApiUrl, string normalizedEmail) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedApiUrl + "|" + normalizedEmail)))
            .ToLowerInvariant()[..16];

    public static string FileNameFor(string normalizedApiUrl, string normalizedEmail) =>
        $"signup-{HashFor(normalizedApiUrl, normalizedEmail)}.json";

    /// <summary>Only a <c>challenge</c> can be dropped as expired (contract phases.challenge).</summary>
    public bool IsExpired(DateTimeOffset now) => Phase == Challenge && InvoiceExpired(now);

    /// <summary>
    /// Whether the saved invoice's own deadline has passed (any phase). An unreadable deadline
    /// counts as expired: a paying state then pays nothing (contract phases.paying).
    /// </summary>
    public bool InvoiceExpired(DateTimeOffset now) =>
        !DateTimeOffset.TryParse(ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires)
        || expires <= now;

    /// <summary>
    /// Reads the state for this API URL and email. Null when there is no file. A file that
    /// exists but cannot be read, is not this signup's (a hash collision) or names an unknown
    /// phase sets <paramref name="unreadable"/>: the caller must not pay on top of it.
    /// </summary>
    public static SignupState? Load(string directory, string apiUrl, string email, out bool unreadable)
    {
        unreadable = false;
        var path = Path.Combine(directory, FileNameFor(apiUrl, email));
        if (!File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path);
            if (text.Length > 0 && text[0] == '﻿') text = text[1..];
            if (JsonNode.Parse(text) is not JsonObject o
                || GetString(o["apiUrl"]) != apiUrl
                || GetString(o["email"]) != email)
            {
                unreadable = true;
                return null;
            }

            var phase = GetString(o["phase"]) ?? Challenge;
            if (Rank(phase) == 0 && phase != Challenge)
            {
                unreadable = true;
                return null;
            }

            return new SignupState(directory, apiUrl, email)
            {
                PaymentHash = GetString(o["paymentHash"]),
                ExpiresAt = GetString(o["expiresAt"]) ?? o["expiresAt"]?.ToString(),
                TokenExpiresAt = GetString(o["tokenExpiresAt"]),
                PriceSats = o["priceSats"] is JsonValue v && v.TryGetValue<long>(out var sats) ? sats : 0,
                Phase = phase,
                Invoice = GetString(o["invoice"]),
                Macaroon = GetString(o["macaroon"]),
                Preimage = GetString(o["preimage"]),
                KeyLocation = GetString(o["keyLocation"]),
                KeyPath = GetString(o["keyPath"]),
                KeySha256 = GetString(o["keySha256"]),
                PendingKeySha256 = GetString(o["pendingKeySha256"]),
                ChallengedAt = GetString(o["challengedAt"]),
                CompletedAt = GetString(o["completedAt"]),
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            unreadable = true;
            return null;
        }
    }

    /// <summary>
    /// Finished: the key is stored or the server said the account exists. The macaroon, preimage
    /// and invoice are removed; the key fields keep describing the last key actually written.
    /// </summary>
    public void MarkDone(DateTimeOffset now)
    {
        Phase = Done;
        Invoice = null;
        Macaroon = null;
        Preimage = null;
        // Contract phases.paid: the done state never keeps pendingKeySha256 (the key* fields
        // describe the key actually written, or nothing).
        PendingKeySha256 = null;
        CompletedAt = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        Save();
    }

    /// <summary>
    /// Writes the state, re-reading the file first: a save never moves the phase backwards
    /// (contract phases.paying: a paying state is never stepped back to challenge).
    /// </summary>
    /// <param name="allowDowngradeFromPaying">
    /// Only for a state THIS call moved from challenge to paying and that was refused before the
    /// wallet was asked (contract operationLedger.write, round 8 H2): paying may go back to challenge.
    /// </param>
    public void Save(bool allowDowngradeFromPaying = false)
    {
        var directory = Path.GetDirectoryName(FilePath)!;
        var onDisk = Load(directory, ApiUrl, Email, out _);
        var allowed = allowDowngradeFromPaying && onDisk?.Phase == Paying && Phase == Challenge;
        if (onDisk != null && !allowed && Rank(onDisk.Phase) > Rank(Phase))
            throw new ProducerSellUrl.ClaimStateConflictException(
                $"The signup state moved to '{onDisk.Phase}' elsewhere; not overwriting it with '{Phase}'.");

        var o = new JsonObject
        {
            ["version"] = 1,
            ["apiUrl"] = ApiUrl,
            ["email"] = Email,
            ["paymentHash"] = PaymentHash,
            ["expiresAt"] = ExpiresAt,
            ["priceSats"] = PriceSats,
            ["phase"] = Phase,
        };
        if (Invoice != null) o["invoice"] = Invoice;
        if (Macaroon != null) o["macaroon"] = Macaroon;
        if (Preimage != null) o["preimage"] = Preimage;
        if (KeyLocation != null) o["keyLocation"] = KeyLocation;
        if (KeyPath != null) o["keyPath"] = KeyPath;
        if (KeySha256 != null) o["keySha256"] = KeySha256;
        if (PendingKeySha256 != null && Phase != Done) o["pendingKeySha256"] = PendingKeySha256;
        if (ChallengedAt != null) o["challengedAt"] = ChallengedAt;
        if (CompletedAt != null) o["completedAt"] = CompletedAt;
        if (TokenExpiresAt != null) o["tokenExpiresAt"] = TokenExpiresAt;

        // The credential writer: restricted before the token goes in, atomic, read back.
        CredentialFile.Write(FilePath, o.ToJsonString(Indented));
    }

    public void Delete()
    {
        try { File.Delete(FilePath); } catch { /* best effort */ }
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
