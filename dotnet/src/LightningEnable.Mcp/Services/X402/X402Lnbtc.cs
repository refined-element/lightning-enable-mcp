using LightningEnable.Mcp.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LightningEnable.Mcp.Services.X402;

/// <summary>
/// A pre-payment refusal (or a post-payment proof check) with one of the spec's stable reasons,
/// e.g. <c>invalid_exact_lnbtc_request_mismatch</c>. The message never contains the invoice, a
/// preimage, or a request header value.
/// </summary>
public class X402LnbtcException : Exception
{
    public X402LnbtcException(string reason, string message) : base(message) => Reason = reason;

    public string Reason { get; }
}

/// <summary>The challenge is valid x402 but offers no <c>lnbtc</c> option at all.</summary>
public sealed class X402NoLightningOptionException : X402LnbtcException
{
    public X402NoLightningOptionException(string message) : base("unsupported_network", message) { }
}

/// <summary>The request exactly as it goes on the wire (and as it will be replayed).</summary>
public sealed record HttpRequestForBinding(
    string Method,
    string Url,
    byte[]? Body = null,
    IReadOnlyList<KeyValuePair<string, string>>? HeaderLines = null);

/// <summary>A Lightning payment requirement that passed every pre-payment check.</summary>
public sealed record X402LnbtcOffer(
    string RequirementJson,
    string Network,
    string Scheme,
    string Invoice,
    long AmountMsat,
    string PaymentHash,
    string PayTo,
    string RequestHash)
{
    public override string ToString() => SafeRecordText.Of(this); // never prints a secret member

    /// <summary>Budget amount: whole sats rounded UP, so every budget check is at or above what the wallet pays.</summary>
    public long AmountSats => (AmountMsat + 999) / 1000;
}

/// <summary>A parsed <c>PAYMENT-RESPONSE</c> (SettlementResponse). Carries the payment hash, never a preimage.</summary>
public sealed record X402SettlementResponse(
    bool? Success,
    string? Transaction,
    string? Network,
    string? ErrorReason,
    string? ErrorMessage,
    string? Payer,
    string? Amount);

/// <summary>
/// x402 <c>exact</c> scheme on Bitcoin Lightning (<c>lnbtc</c>) — buyer side
/// (https://github.com/x402-foundation/x402/blob/main/specs/schemes/exact/scheme_exact_lnbtc.md,
/// protocol version 2, HTTP transport). Mirror of the Python port's <c>x402_lnbtc</c> module.
/// <para/>
/// <see cref="SelectOffer"/> runs every client check of the spec's "Client Payment Construction"
/// BEFORE any payment: strict BOLT11 decode, exact msat amount, currency prefix, expiry equal to
/// <c>maxTimeoutSeconds</c>, creation time and expiry against the clock, signer equal to
/// <c>payTo</c> (<c>n</c> field or key recovery), and the request binding — the invoice's
/// description hash and <c>extra.requestHash</c> must both equal the SHA-256 of the JCS binding
/// object this client builds ITSELF from the request it sends. Nothing here logs.
/// </summary>
public static class X402Lnbtc
{
    public const int X402Version = 2;
    public const string SchemeExact = "exact";
    public const string AssetBtc = "BTC";
    public const string PaymentRequiredHeader = "PAYMENT-REQUIRED";
    public const string PaymentSignatureHeader = "PAYMENT-SIGNATURE";
    public const string PaymentResponseHeader = "PAYMENT-RESPONSE";
    public const string LnbtcMainnet = "lnbtc:000000000019d6689c085ae165831e93";
    public const string LnbtcTestnet = "lnbtc:000000000933ea01ad0ee984209779ba";
    public const string ProfileHttp = "http:1";
    public const string ProfileMcp = "mcp:1";
    public const long DefaultClockSkewSeconds = 60;
    private const string DomainPrefix = "x402:exact:lnbtc:bolt11:";

    /// <summary>Caps shared with the Python port: header text length (JSON depth is 64 in both).</summary>
    public const int MaxPaymentRequiredLength = 65536;
    public const int MaxPaymentResponseLength = 16384;

    /// <summary>
    /// Bound headers refused BEFORE paying, because the client cannot guarantee the paid retry
    /// carries the value it hashed: cookies (the handler keeps a cookie container for L402/MPP,
    /// and a 402 may set a cookie that the retry then sends) and hop-by-hop / transport-managed
    /// fields. Same list in the Python port.
    /// </summary>
    public static readonly IReadOnlySet<string> UnreproducibleBoundHeaders = new HashSet<string>(StringComparer.Ordinal)
    {
        "cookie", "connection", "keep-alive", "proxy-authorization", "proxy-connection",
        "te", "trailer", "transfer-encoding", "upgrade", "expect",
        // Distributed-tracing headers the .NET handler adds per request (DiagnosticsHandler).
        "traceparent", "tracestate", "baggage", "request-id",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Networks this client pays on, mapped to their BOLT11 currency prefix. Testnet is defined by
    /// the spec, but this server has no notion of a test network (the wallet decides), so a testnet
    /// offer is refused as unsupported rather than handed to a mainnet wallet.
    /// </summary>
    private static readonly Dictionary<string, string> SupportedNetworks = new(StringComparer.Ordinal)
    {
        [LnbtcMainnet] = "bc",
    };

    private static readonly long MaxMsat = 21_000_000L * 100_000_000L * 1000L;
    private static readonly Regex TokenRegex = new(@"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex LowerTokenRegex = new(@"^[!#$%&'*+\-.^_`|~0-9a-z]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex Hex64Regex = new(@"^[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex AmountRegex = new(@"^[1-9][0-9]*\z", RegexOptions.CultureInvariant);
    private const string UnreservedSubDelims = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$&'()*+,;=";
    private static readonly string AbsentValueHash = Hex(SHA256.HashData(new byte[] { 0 }));

    // ------------------------------------------------------------------ http:1 binding

    /// <summary>Returns the <c>http:1</c> request hash and its canonical description (JCS text).</summary>
    public static (string Hash, string Canonical) ComputeHttpRequestHash(HttpRequestForBinding request, IReadOnlyList<string> boundHeaders)
    {
        if (string.IsNullOrEmpty(request.Method) || !TokenRegex.IsMatch(request.Method))
            throw Fail("invalid_exact_lnbtc_request_binding", "the request method is not an HTTP token");
        ValidateBindingUrl(request.Url);
        ValidateBoundHeaderNames(boundHeaders);

        var headers = new JsonArray();
        foreach (var name in boundHeaders)
        {
            var value = FieldValue(name, request.HeaderLines ?? Array.Empty<KeyValuePair<string, string>>());
            var valueHash = value is null
                ? AbsentValueHash
                : Hex(SHA256.HashData(new byte[] { 1 }.Concat(Encoding.ASCII.GetBytes(value)).ToArray()));
            headers.Add(new JsonObject { ["name"] = name, ["valueHash"] = valueHash });
        }

        var binding = new JsonObject
        {
            ["domain"] = DomainPrefix + ProfileHttp,
            ["method"] = request.Method,
            ["url"] = request.Url,
            ["bodyHash"] = Hex(SHA256.HashData(request.Body ?? Array.Empty<byte>())),
            ["headers"] = headers,
        };
        using var document = JsonDocument.Parse(binding.ToJsonString());
        var canonical = X402Json.Canonicalize(document.RootElement);
        return (Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), canonical);
    }

    /// <summary>
    /// The <c>http:1</c> URL rules: an absolute http/https URL in ASCII URI syntax with the query,
    /// no fragment, no user information, valid percent escapes and a port in 1-65535 (port 0 is
    /// the spec's open "http-port-zero" question; this client refuses it).
    /// </summary>
    public static void ValidateBindingUrl(string? url)
    {
        var bad = Fail("invalid_exact_lnbtc_request_binding", "the request URL cannot be bound");
        if (string.IsNullOrEmpty(url)) throw bad;
        if (url.Any(c => c < 0x21 || c > 0x7e))
            throw Fail("invalid_exact_lnbtc_request_binding", "the request URL is not ASCII URI syntax");
        string rest;
        if (url.StartsWith("https://", StringComparison.Ordinal)) rest = url["https://".Length..];
        else if (url.StartsWith("http://", StringComparison.Ordinal)) rest = url["http://".Length..];
        else throw Fail("invalid_exact_lnbtc_request_binding", "the request URL must be absolute http or https");
        if (url.Contains('#'))
            throw Fail("invalid_exact_lnbtc_request_binding", "the request URL must not carry a fragment");

        var split = rest.IndexOfAny(new[] { '/', '?' });
        var authority = split < 0 ? rest : rest[..split];
        var pathQuery = split < 0 ? "" : rest[split..];
        if (authority.Contains('@'))
            throw Fail("invalid_exact_lnbtc_request_binding", "the request URL must not carry user information");
        if (authority.Length == 0) throw bad;

        string host, portPart;
        if (authority.StartsWith('['))
        {
            var end = authority.IndexOf(']');
            if (end < 0) throw bad;
            host = authority[1..end];
            portPart = authority[(end + 1)..];
            if (host.Length == 0 || host.Any(c => !Uri.IsHexDigit(c) && c is not (':' or '.' or 'v' or 'V'))) throw bad;
        }
        else
        {
            var colon = authority.IndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            portPart = colon < 0 ? "" : authority[colon..];
            if (host.Length == 0 || host.Any(c => !UnreservedSubDelims.Contains(c) && c != '%')) throw bad;
        }
        if (portPart.Length > 0)
        {
            var digits = portPart[1..];
            if (portPart[0] != ':' || digits.Length == 0 || digits.Length > 5 || digits.Any(c => c is < '0' or > '9')) throw bad;
            var port = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
            if (port is < 1 or > 65535)
                throw Fail("invalid_exact_lnbtc_request_binding", "the request URL port is out of range");
        }
        if (pathQuery.Any(c => !UnreservedSubDelims.Contains(c) && c is not (':' or '@' or '/' or '?' or '%'))) throw bad;
        if (!ValidPercentEscapes(authority + pathQuery))
            throw Fail("invalid_exact_lnbtc_request_binding", "the request URL has a malformed percent escape");
    }

    private static bool ValidPercentEscapes(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '%') continue;
            if (i + 2 >= text.Length || !Uri.IsHexDigit(text[i + 1]) || !Uri.IsHexDigit(text[i + 2])) return false;
            i += 2;
        }
        return true;
    }

    /// <summary>Bound header names: lowercase field-name tokens, strictly ascending, never payment-signature.</summary>
    public static void ValidateBoundHeaderNames(IReadOnlyList<string?> names)
    {
        string? previous = null;
        foreach (var name in names)
        {
            if (name is null || !LowerTokenRegex.IsMatch(name))
                throw Fail("invalid_exact_lnbtc_request_binding", "bound header names must be lowercase HTTP field-name tokens");
            if (name == "payment-signature")
                throw Fail("invalid_exact_lnbtc_request_binding", "payment-signature must not be a bound header");
            if (previous != null && string.CompareOrdinal(name, previous) <= 0)
                throw Fail("invalid_exact_lnbtc_request_binding", "bound header names must be sorted and unique");
            previous = name;
        }
    }

    /// <summary>
    /// RFC 9421 § 2.1 default field value: every line with this name (case-insensitive), each
    /// trimmed of SP/HTAB, joined with ", ". Null when absent. Values outside visible ASCII (plus
    /// SP/HTAB) cannot be bound and are refused.
    /// </summary>
    private static string? FieldValue(string name, IReadOnlyList<KeyValuePair<string, string>> lines)
    {
        var values = new List<string>();
        foreach (var (lineName, lineValue) in lines)
        {
            if (!string.Equals(lineName, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (lineValue.Any(c => !(c == '\t' || (c >= 0x20 && c <= 0x7e))))
                throw Fail("invalid_exact_lnbtc_request_binding", $"bound header {name} has a value this client cannot bind");
            values.Add(lineValue.Trim(' ', '\t'));
        }
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    // ------------------------------------------------------------------ challenge

    /// <summary>Decodes the base64 JSON <c>PAYMENT-REQUIRED</c> header (structure and version checked).</summary>
    public static JsonDocument DecodePaymentRequired(string headerValue)
    {
        if (headerValue is null || headerValue.Length > MaxPaymentRequiredLength)
            throw Fail("invalid_payment_required", "the PAYMENT-REQUIRED header is missing or too large");
        JsonDocument document;
        try
        {
            document = X402Json.ParseStrict(StrictUtf8.GetString(DecodeBase64(headerValue)));
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException or ArgumentException)
        {
            throw Fail("invalid_payment_required", "the PAYMENT-REQUIRED header is not base64-encoded JSON");
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw Fail("invalid_payment_required", "the PAYMENT-REQUIRED header is not a JSON object");
        }
        if (!root.TryGetProperty("x402Version", out var version) ||
            version.ValueKind != JsonValueKind.Number || version.GetRawText() != "2")
        {
            var shown = root.TryGetProperty("x402Version", out var v) ? v.GetRawText() : "missing";
            document.Dispose();
            throw Fail("unsupported_x402_version",
                $"unsupported x402Version {Truncate(shown)}: this client speaks x402 version {X402Version} only");
        }
        if (!root.TryGetProperty("accepts", out var accepts) || accepts.ValueKind != JsonValueKind.Array || accepts.GetArrayLength() == 0)
        {
            document.Dispose();
            throw Fail("invalid_payment_required", "the PAYMENT-REQUIRED header lists no payment options");
        }
        return document;
    }

    /// <summary>Decodes a <c>PAYMENT-REQUIRED</c> header and returns a fully validated Lightning offer.</summary>
    public static X402LnbtcOffer SelectOffer(string headerValue, HttpRequestForBinding request, long nowUnix, long skewSeconds = DefaultClockSkewSeconds)
    {
        using var document = DecodePaymentRequired(headerValue);
        try
        {
            return SelectOfferFromDocument(document.RootElement, request, nowUnix, skewSeconds);
        }
        catch (InvalidOperationException)
        {
            // JsonElement.GetString on text that is not valid UTF-16 (a lone surrogate escape).
            throw Fail("invalid_payment_required", "the PAYMENT-REQUIRED header contains invalid text");
        }
    }

    private static X402LnbtcOffer SelectOfferFromDocument(JsonElement root, HttpRequestForBinding request, long nowUnix, long skewSeconds)
    {
        string? resourceUrl = null;
        if (root.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object &&
            resource.TryGetProperty("url", out var resUrl) && resUrl.ValueKind == JsonValueKind.String)
            resourceUrl = resUrl.GetString();

        var candidates = root.GetProperty("accepts").EnumerateArray()
            .Where(r => r.ValueKind == JsonValueKind.Object &&
                        r.TryGetProperty("network", out var n) && n.ValueKind == JsonValueKind.String &&
                        n.GetString()!.StartsWith("lnbtc:", StringComparison.Ordinal))
            .ToList();
        if (candidates.Count == 0)
            throw new X402NoLightningOptionException(
                "the x402 challenge offers no Lightning (lnbtc) payment option; this client pays only over Lightning");

        X402LnbtcException? firstError = null;
        foreach (var candidate in candidates)
        {
            try
            {
                return ValidateRequirement(candidate, resourceUrl, request, nowUnix, skewSeconds);
            }
            catch (X402LnbtcException ex)
            {
                firstError ??= ex;
            }
        }
        throw firstError!;
    }

    private static X402LnbtcOffer ValidateRequirement(JsonElement r, string? resourceUrl, HttpRequestForBinding request, long now, long skew)
    {
        // 1. Core fields.
        var scheme = StringProp(r, "scheme");
        if (scheme != SchemeExact)
            throw Fail("unsupported_scheme", $"Lightning option uses scheme '{Truncate(scheme)}'; only 'exact' is supported");
        var network = StringProp(r, "network")!;
        if (!SupportedNetworks.TryGetValue(network, out var expectedCurrency))
        {
            var detail = network == LnbtcTestnet ? "Bitcoin testnet is not supported by this client" : $"network '{Truncate(network)}' is not supported";
            throw Fail("unsupported_network", $"{detail}; only Lightning mainnet ({LnbtcMainnet}) is paid");
        }
        if (StringProp(r, "asset") != AssetBtc)
            throw Fail("invalid_exact_lnbtc_asset", "asset must be 'BTC'");
        var amount = StringProp(r, "amount");
        if (amount is null || amount.Length > 19 || !AmountRegex.IsMatch(amount) || long.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) > MaxMsat)
            throw Fail("invalid_exact_lnbtc_amount", "amount must be a positive integer number of millisatoshis as a decimal string");
        var amountMsat = long.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        if (!r.TryGetProperty("maxTimeoutSeconds", out var maxTimeoutElement) || maxTimeoutElement.ValueKind != JsonValueKind.Number ||
            !Regex.IsMatch(maxTimeoutElement.GetRawText(), @"^[1-9][0-9]{0,17}\z"))
            throw Fail("invalid_exact_lnbtc_max_timeout", "maxTimeoutSeconds must be a positive integer");
        var maxTimeout = long.Parse(maxTimeoutElement.GetRawText(), System.Globalization.CultureInfo.InvariantCulture);
        var payTo = StringProp(r, "payTo");
        if (!Bolt11Strict.IsValidCompressedPubKeyHex(payTo))
            throw Fail("invalid_exact_lnbtc_pay_to_malformed", "payTo must be a compressed secp256k1 public key in lowercase hex");

        // 2. Flow, transfer method, invoice.
        var extra = r.TryGetProperty("extra", out var e) && e.ValueKind == JsonValueKind.Object ? e : default;
        bool HasExtra(string name, out JsonElement value)
        {
            value = default;
            return extra.ValueKind == JsonValueKind.Object && extra.TryGetProperty(name, out value);
        }
        if (!HasExtra("paymentFlow", out var flow) || flow.ValueKind != JsonValueKind.String || flow.GetString() != "upfront")
            throw Fail("invalid_exact_lnbtc_payment_flow", "extra.paymentFlow must be 'upfront'");
        if (HasExtra("assetTransferMethod", out var atm) && (atm.ValueKind != JsonValueKind.String || atm.GetString() != "bolt11"))
            throw Fail("invalid_exact_lnbtc_asset_transfer_method", "extra.assetTransferMethod must be 'bolt11' when present");
        if (!HasExtra("invoice", out var invoiceElement) || invoiceElement.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(invoiceElement.GetString()))
            throw Fail("invalid_exact_lnbtc_invoice_missing", "extra.invoice is missing");
        var invoice = invoiceElement.GetString()!;

        // 4. Request binding — computed by THIS client from the request it sends.
        HasExtra("requestBindingProfile", out var profileElement);
        var profile = profileElement.ValueKind == JsonValueKind.String ? profileElement.GetString() : null;
        if (profile == ProfileMcp)
            throw Fail("invalid_exact_lnbtc_request_mismatch",
                "the challenge binds an MCP tool call (mcp:1) but this is an HTTP request; refusing (no fallback between profiles)");
        if (profile != ProfileHttp)
            throw Fail("invalid_exact_lnbtc_request_binding",
                $"missing or unsupported requestBindingProfile '{Truncate(profile)}'; only http:1 is supported for HTTP");
        if (!HasExtra("requestHash", out var hashElement) || hashElement.ValueKind != JsonValueKind.String || !Hex64Regex.IsMatch(hashElement.GetString()!))
            throw Fail("invalid_exact_lnbtc_request_binding", "extra.requestHash must be 64 lowercase hex characters");
        var requestHash = hashElement.GetString()!;
        if (!HasExtra("requestBindingParams", out var paramsElement) || paramsElement.ValueKind != JsonValueKind.Object ||
            paramsElement.EnumerateObject().Count() != 1 || !paramsElement.TryGetProperty("headers", out var headersElement) ||
            headersElement.ValueKind != JsonValueKind.Array)
            throw Fail("invalid_exact_lnbtc_request_binding", "requestBindingParams must contain exactly 'headers'");
        var boundHeaders = headersElement.EnumerateArray()
            .Select(h => h.ValueKind == JsonValueKind.String ? h.GetString() : null).ToList();
        ValidateBoundHeaderNames(boundHeaders);
        var unreproducible = boundHeaders.Where(h => UnreproducibleBoundHeaders.Contains(h!)).ToList();
        if (unreproducible.Count > 0)
            throw Fail("invalid_exact_lnbtc_request_binding",
                $"the challenge binds the header(s) {string.Join(", ", unreproducible)}, whose value on the paid retry " +
                "this client cannot guarantee (cookies can be set by the 402 itself; the others are managed by the HTTP stack)");
        var (computedHash, _) = ComputeHttpRequestHash(request, boundHeaders!);
        if (!string.Equals(resourceUrl, request.Url, StringComparison.Ordinal))
            throw Fail("invalid_exact_lnbtc_request_mismatch", "PaymentRequired.resource.url does not equal the URL of this request");
        if (computedHash != requestHash)
            throw Fail("invalid_exact_lnbtc_request_mismatch", "extra.requestHash does not match the request this client is sending");

        // 3./5.-9. Invoice.
        var decoded = Bolt11Strict.Decode(invoice);
        if (decoded.DescriptionHashes.Count != 1 || decoded.DescriptionCount > 0)
            throw Fail("invalid_exact_lnbtc_invoice_description", "the invoice must carry exactly one description hash and no inline description");
        if (Hex(decoded.DescriptionHashes[0]) != computedHash)
            throw Fail("invalid_exact_lnbtc_invoice_request_mismatch", "the invoice's signed description hash does not commit to this request");
        var payToBytes = Convert.FromHexString(payTo!);
        if ((decoded.Payee != null && !decoded.Payee.AsSpan().SequenceEqual(payToBytes)) || !decoded.Signer.AsSpan().SequenceEqual(payToBytes))
            throw Fail("invalid_exact_lnbtc_invoice_payee_mismatch", "the invoice is not signed by payTo");
        if (decoded.Currency != expectedCurrency)
            throw Fail("invalid_exact_lnbtc_invoice_currency_mismatch", "the invoice currency does not match the network");
        if (decoded.AmountMsat != amountMsat)
            throw Fail("invalid_exact_lnbtc_invoice_amount_mismatch",
                $"the invoice is for {decoded.AmountMsat} msat but the requirement quotes {amountMsat} msat");
        if (decoded.Expiry != maxTimeout)
            throw Fail("invalid_exact_lnbtc_invoice_expiry_mismatch",
                $"the invoice expiry ({decoded.Expiry}s) does not equal maxTimeoutSeconds ({maxTimeout}s)");
        if (decoded.Timestamp > now + skew)
            throw Fail("invalid_exact_lnbtc_invoice_created_in_future", "the invoice was created in the future");
        // Open question "client-expiry-boundary": expired once now >= created + expiry.
        if (now >= decoded.Timestamp + decoded.Expiry)
            throw Fail("invalid_exact_lnbtc_invoice_expired", "the invoice has expired");

        return new X402LnbtcOffer(
            r.GetRawText(), network, SchemeExact, invoice, decoded.AmountMsat,
            Hex(decoded.PaymentHash), payTo!, computedHash);
    }

    // ------------------------------------------------------------------ after payment

    /// <summary>
    /// Validates the wallet's preimage for the paid invoice and returns the 64 lowercase hex
    /// characters the payload requires. Uppercase hex is normalized (same 32 bytes); anything
    /// else is refused.
    /// </summary>
    public static string VerifyPreimage(string? preimage, string paymentHashHex)
    {
        if (string.IsNullOrWhiteSpace(preimage))
            throw Fail("invalid_exact_lnbtc_payer_preimage_required", "the wallet returned no preimage");
        var normalized = preimage.Trim().ToLowerInvariant();
        if (!Hex64Regex.IsMatch(normalized))
            throw Fail("invalid_exact_lnbtc_payer_preimage_malformed", "the wallet's preimage is not 32 bytes of hex");
        if (Hex(SHA256.HashData(Convert.FromHexString(normalized))) != paymentHashHex)
            throw Fail("invalid_exact_lnbtc_payer_preimage_hash_mismatch", "the wallet's preimage does not hash to the invoice's payment hash");
        return normalized;
    }

    /// <summary>
    /// The <c>PAYMENT-SIGNATURE</c> header value: base64 of the PaymentPayload JSON, with the chosen
    /// requirement echoed byte-for-byte as it arrived (its raw JSON text) as <c>accepted</c>.
    /// </summary>
    public static string BuildPaymentSignature(X402LnbtcOffer offer, string preimageHex)
    {
        var json = "{\"x402Version\":2,\"accepted\":" + offer.RequirementJson +
                   ",\"payload\":{\"preimage\":\"" + preimageHex + "\"}}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Parses a <c>PAYMENT-RESPONSE</c> header tolerantly: null when absent or malformed — a bad
    /// settlement header must never fail a paid request.
    /// </summary>
    public static X402SettlementResponse? ParsePaymentResponse(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue) || headerValue.Length > MaxPaymentResponseLength) return null;
        try
        {
            using var document = X402Json.ParseStrict(StrictUtf8.GetString(DecodeBase64(headerValue)));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            bool? success = root.TryGetProperty("success", out var s) && s.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? s.GetBoolean()
                : null;
            return new X402SettlementResponse(success,
                StringProp(root, "transaction"), StringProp(root, "network"), StringProp(root, "errorReason"),
                StringProp(root, "errorMessage"), StringProp(root, "payer"), StringProp(root, "amount"));
        }
        catch (Exception)
        {
            // Never throw: this runs after the payment settled (lone surrogates make
            // JsonElement.GetString throw InvalidOperationException, for one).
            return null;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] DecodeBase64(string value)
    {
        var text = value.Trim();
        // Convert.FromBase64String skips embedded whitespace; the Python port refuses it, so do we.
        foreach (var c in text)
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/' or '='))
                throw new FormatException("not base64");
        text += new string('=', (4 - text.Length % 4) % 4);
        return Convert.FromBase64String(text);
    }

    private static string? StringProp(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Truncate(string? value) =>
        value is null ? "null" : value.Length <= 80 ? value : value[..80] + "...";

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static X402LnbtcException Fail(string reason, string message) => new(reason, message);
}
