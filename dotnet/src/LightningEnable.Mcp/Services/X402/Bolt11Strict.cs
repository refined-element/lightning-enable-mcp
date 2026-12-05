using System.Numerics;
using System.Text;
using NBitcoin.Secp256k1;

namespace LightningEnable.Mcp.Services.X402;

/// <summary>A strictly decoded, signature-checked BOLT11 invoice.</summary>
public sealed record DecodedBolt11Invoice(
    string Currency,
    long AmountMsat,
    long Timestamp,
    long Expiry,
    byte[] PaymentHash,
    IReadOnlyList<byte[]> DescriptionHashes,
    int DescriptionCount,
    byte[]? Payee,
    byte[] Signer);

/// <summary>
/// Strict BOLT11 decoder with signer recovery, for the x402 <c>exact</c>/<c>lnbtc</c> checks.
/// Unlike <see cref="Bolt11Parser"/> (amount only, used by every budget guard) this decodes the
/// tagged fields and recovers the signing key from the signature, so the client can require the
/// invoice to be signed by <c>payTo</c> and to commit to the request (description hash).
/// Mirror of the Python port's <c>x402_lnbtc.decode_bolt11_strict</c>.
/// <para/>
/// Any structural, checksum, amount or signature problem throws <see cref="X402LnbtcException"/>
/// with reason <c>invalid_exact_lnbtc_invoice_decode_failed</c>. Strictness beyond plain BOLT11:
/// a payment hash, description hash or payee field of the wrong length, non-zero padding bits,
/// a duplicate payment hash / payee / expiry, or an amountless or sub-millisatoshi amount all fail.
/// Description rules (exactly one <c>h</c>, no <c>d</c>) are reported to the caller, which has a
/// separate reason for them.
/// </summary>
public static class Bolt11Strict
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const int MaxInvoiceLength = 7089;
    private const long DefaultExpirySeconds = 3600;
    private static readonly string[] CurrencyPrefixes = { "bcrt", "tbs", "bc", "tb", "sb" };
    private static readonly BigInteger MaxMsat = new BigInteger(21_000_000) * 100_000_000 * 1000;

    public static DecodedBolt11Invoice Decode(string? invoice)
    {
        if (string.IsNullOrEmpty(invoice) || invoice.Length > MaxInvoiceLength)
            throw Bad("empty or oversized");

        var hasLower = false;
        var hasUpper = false;
        foreach (var c in invoice)
        {
            if (c < 33 || c > 126) throw Bad("invalid characters");
            if (c is >= 'a' and <= 'z') hasLower = true;
            else if (c is >= 'A' and <= 'Z') hasUpper = true;
        }
        if (hasLower && hasUpper) throw Bad("mixed case");

        var text = invoice.ToLowerInvariant();
        var sep = text.LastIndexOf('1');
        if (sep < 1) throw Bad("no separator");
        var hrp = text[..sep];
        var dataPart = text[(sep + 1)..];
        if (dataPart.Length < 7 + 104 + 6) throw Bad("too short");

        var words = new int[dataPart.Length];
        for (var i = 0; i < dataPart.Length; i++)
        {
            var v = Charset.IndexOf(dataPart[i]);
            if (v < 0) throw Bad("invalid character");
            words[i] = v;
        }
        if (Polymod(HrpExpand(hrp).Concat(words)) != 1) throw Bad("bad checksum");
        if (!hrp.StartsWith("ln", StringComparison.Ordinal)) throw Bad("not a Lightning invoice");

        var afterLn = hrp[2..];
        var currency = CurrencyPrefixes.FirstOrDefault(p => afterLn.StartsWith(p, StringComparison.Ordinal))
            ?? throw Bad("unknown currency");
        var amountMsat = ParseAmountMsat(afterLn[currency.Length..])
            ?? throw Bad("missing or non-integral millisatoshi amount");

        var data = words[..^6];
        var signatureWords = data[^104..];
        var body = data[..^104];
        var timestamp = (long)WordsToInteger(body.AsSpan(0, 7));

        var paymentHashes = new List<byte[]>();
        var descriptionHashes = new List<byte[]>();
        var descriptionCount = 0;
        var payees = new List<byte[]>();
        var expiries = new List<long>();

        var index = 7;
        while (index < body.Length)
        {
            if (index + 3 > body.Length) throw Bad("truncated tagged field");
            var tag = body[index];
            var length = body[index + 1] * 32 + body[index + 2];
            var start = index + 3;
            var end = start + length;
            if (end > body.Length) throw Bad("truncated tagged field");
            var field = body.AsSpan(start, length);
            switch (tag)
            {
                case 1: // p — payment hash
                    paymentHashes.Add((length == 52 ? WordsToBytesExact(field, 32) : null) ?? throw Bad("malformed payment hash"));
                    break;
                case 23: // h — description hash
                    descriptionHashes.Add((length == 52 ? WordsToBytesExact(field, 32) : null) ?? throw Bad("malformed description hash"));
                    break;
                case 13: // d — inline description
                    descriptionCount++;
                    break;
                case 19: // n — payee public key
                    payees.Add((length == 53 ? WordsToBytesExact(field, 33) : null) ?? throw Bad("malformed payee field"));
                    break;
                case 6: // x — expiry seconds
                    if (length is 0 or > 7) throw Bad("malformed expiry");
                    expiries.Add((long)WordsToInteger(field));
                    break;
            }
            index = end;
        }

        if (paymentHashes.Count != 1) throw Bad("must carry exactly one payment hash");
        if (payees.Count > 1 || expiries.Count > 1) throw Bad("duplicate field");

        var signature = WordsToBytesExact(signatureWords, 65) ?? throw Bad("malformed signature");
        var recoveryId = signature[64];
        if (recoveryId > 3) throw Bad("bad recovery id");
        var message = Encoding.ASCII.GetBytes(hrp).Concat(WordsToBytesPadded(body)).ToArray();
        var signer = RecoverSigner(signature.AsSpan(0, 64), recoveryId, System.Security.Cryptography.SHA256.HashData(message))
            ?? throw Bad("signature does not verify");
        var payee = payees.Count == 1 ? payees[0] : null;
        if (payee != null && !payee.AsSpan().SequenceEqual(signer)) throw Bad("signature does not match the n field");

        return new DecodedBolt11Invoice(
            currency,
            amountMsat,
            timestamp,
            expiries.Count == 1 ? expiries[0] : DefaultExpirySeconds,
            paymentHashes[0],
            descriptionHashes,
            descriptionCount,
            payee,
            signer);
    }

    /// <summary>True for a valid compressed secp256k1 public key in lowercase hex (on the curve).</summary>
    public static bool IsValidCompressedPubKeyHex(string? hex)
    {
        if (hex is null || hex.Length != 66 || !(hex.StartsWith("02", StringComparison.Ordinal) || hex.StartsWith("03", StringComparison.Ordinal)))
            return false;
        foreach (var c in hex)
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return ECPubKey.TryCreate(Convert.FromHexString(hex), Context.Instance, out var compressed, out _) && compressed;
    }

    private static byte[]? RecoverSigner(ReadOnlySpan<byte> compact, int recoveryId, byte[] messageHash)
    {
        if (!SecpRecoverableECDSASignature.TryCreateFromCompact(compact, recoveryId, out var signature) || signature is null)
            return null;
        if (!ECPubKey.TryRecover(Context.Instance, signature, messageHash, out var pubKey) || pubKey is null)
            return null;
        return pubKey.ToBytes(compressed: true);
    }

    private static long? ParseAmountMsat(string amount)
    {
        if (amount.Length == 0) return null;
        var multiplier = amount[^1];
        string digits;
        if (multiplier is 'm' or 'u' or 'n' or 'p')
        {
            digits = amount[..^1];
        }
        else
        {
            digits = amount;
            multiplier = '\0';
        }
        if (digits.Length is 0 or > 25 || digits[0] == '0') return null;
        foreach (var c in digits)
            if (c is < '0' or > '9') return null;

        var value = BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
        BigInteger msat;
        switch (multiplier)
        {
            case '\0': msat = value * 100_000_000_000; break;
            case 'm': msat = value * 100_000_000; break;
            case 'u': msat = value * 100_000; break;
            case 'n': msat = value * 100; break;
            default:
                if (value % 10 != 0) return null; // pico must be a whole number of msat
                msat = value / 10;
                break;
        }
        if (msat <= 0 || msat > MaxMsat) return null;
        return (long)msat;
    }

    private static BigInteger WordsToInteger(ReadOnlySpan<int> words)
    {
        var value = BigInteger.Zero;
        foreach (var w in words) value = (value << 5) | w;
        return value;
    }

    /// <summary>5-bit words to exactly <paramref name="byteCount"/> bytes; the padding bits must be zero.</summary>
    private static byte[]? WordsToBytesExact(ReadOnlySpan<int> words, int byteCount)
    {
        var totalBits = words.Length * 5;
        var pad = totalBits - byteCount * 8;
        if (pad is < 0 or >= 5) return null;
        var value = WordsToInteger(words);
        if ((value & ((BigInteger.One << pad) - 1)) != 0) return null;
        value >>= pad;
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > byteCount) return null;
        var result = new byte[byteCount];
        bytes.CopyTo(result, byteCount - bytes.Length);
        return result;
    }

    /// <summary>BOLT11 signing data: 5-bit words to bytes, zero-padding the final partial byte.</summary>
    private static byte[] WordsToBytesPadded(int[] words)
    {
        var output = new List<byte>(words.Length * 5 / 8 + 1);
        int acc = 0, bits = 0;
        foreach (var w in words)
        {
            acc = (acc << 5) | w;
            bits += 5;
            while (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((acc >> bits) & 0xff));
            }
            acc &= (1 << bits) - 1;
        }
        if (bits > 0) output.Add((byte)((acc << (8 - bits)) & 0xff));
        return output.ToArray();
    }

    private static IEnumerable<int> HrpExpand(string hrp) =>
        hrp.Select(c => c >> 5).Append(0).Concat(hrp.Select(c => c & 31));

    private static uint Polymod(IEnumerable<int> values)
    {
        uint chk = 1;
        foreach (var v in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ (uint)v;
            if ((top & 1) != 0) chk ^= 0x3b6a57b2;
            if ((top & 2) != 0) chk ^= 0x26508e6d;
            if ((top & 4) != 0) chk ^= 0x1ea119fa;
            if ((top & 8) != 0) chk ^= 0x3d4233dd;
            if ((top & 16) != 0) chk ^= 0x2a1462b3;
        }
        return chk;
    }

    private static X402LnbtcException Bad(string detail) =>
        new("invalid_exact_lnbtc_invoice_decode_failed", $"the invoice is not a valid BOLT11 invoice ({detail})");
}
