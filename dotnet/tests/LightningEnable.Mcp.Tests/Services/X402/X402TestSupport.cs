using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NBitcoin.Secp256k1;

namespace LightningEnable.Mcp.Tests.Services.X402;

/// <summary>
/// Test-only helpers for the x402 <c>exact</c>/<c>lnbtc</c> tests (mirror of the Python
/// <c>tests/x402_test_support.py</c>):
/// <list type="bullet">
/// <item>An independent BOLT11 encoder + RFC 6979 recoverable signer, so hostile-seller invoices
/// (wrong signer, wrong amount, wrong description hash, ...) can be minted on demand. It reproduces
/// the spec's example invoice byte for byte, pinning it to the spec, not to the production decoder.</item>
/// <item>Loaders for the shared vectors in <c>shared/</c> at the repo root.</item>
/// <item>A minimal RFC 6902 JSON Patch (add/remove/replace on object members, as the vectors use).</item>
/// </list>
/// </summary>
internal static class X402TestSupport
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";

    public static readonly byte[] TestKey1 = Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000001");
    public static readonly byte[] TestKey2 = Convert.FromHexString("0000000000000000000000000000000000000000000000000000000000000002");
    public const string PayTo1 = "0279be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798";
    public const string ArticleAUrl = "https://api.example.com/article/A";
    public const string ArticleAHash = "0d6623f775e025501fa7f0a30b54da25aad62b6ccfe35c85da38016711e6c018";
    public const string ArticleBHash = "4a99860f75eed1ea8178a5db488e044173bc570c8a6210f2c8590cdf8622d509";
    public const string SpecPreimage = "0001020304050607080900010203040506070809000102030405060708090102";
    public const string LnbtcMainnet = "lnbtc:000000000019d6689c085ae165831e93";
    public const long Now = 1700000000;

    public static string SpecPaymentHash =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(SpecPreimage))).ToLowerInvariant();

    public sealed class InvoiceSpec
    {
        public string Hrp { get; init; } = "lnbc250n";
        public long Timestamp { get; init; } = Now;
        public byte[]? PaymentHash { get; init; }
        public byte[]? DescriptionHash { get; init; } = Convert.FromHexString(ArticleAHash);
        public string? Description { get; init; }
        public long? Expiry { get; init; } = 300;
        public byte[]? Payee { get; init; }
        public long? MinFinalCltv { get; init; } = 18;
        public byte[] Key { get; init; } = TestKey1;
        public byte[]? Secret { get; init; } = Enumerable.Repeat((byte)0x11, 32).ToArray();
        public bool OmitDescriptionHash { get; init; }
    }

    /// <summary>Encode and sign a BOLT11 invoice. Field order matches the spec example: p, s, h, [d], [n], x, c.</summary>
    public static string EncodeInvoice(InvoiceSpec? spec = null)
    {
        spec ??= new InvoiceSpec();
        var data = new List<int>(IntToWords(spec.Timestamp, 7));
        data.AddRange(Tagged('p', BytesToWords(spec.PaymentHash ?? Convert.FromHexString(SpecPaymentHash))));
        if (spec.Secret != null) data.AddRange(Tagged('s', BytesToWords(spec.Secret)));
        if (spec.DescriptionHash != null && !spec.OmitDescriptionHash) data.AddRange(Tagged('h', BytesToWords(spec.DescriptionHash)));
        if (spec.Description != null) data.AddRange(Tagged('d', BytesToWords(Encoding.UTF8.GetBytes(spec.Description))));
        if (spec.Payee != null) data.AddRange(Tagged('n', BytesToWords(spec.Payee)));
        if (spec.Expiry != null) data.AddRange(Tagged('x', IntToWords(spec.Expiry.Value)));
        if (spec.MinFinalCltv != null) data.AddRange(Tagged('c', IntToWords(spec.MinFinalCltv.Value)));

        var message = Encoding.ASCII.GetBytes(spec.Hrp).Concat(WordsToBytesPadded(data)).ToArray();
        var key = ECPrivKey.Create(spec.Key);
        key.TrySignRecoverable(System.Security.Cryptography.SHA256.HashData(message), out var sig).Should().BeTrue();
        var compact = new byte[64];
        sig!.WriteToSpanCompact(compact, out var recid);
        data.AddRange(BytesToWords(compact.Append((byte)recid).ToArray()));

        var sb = new StringBuilder(spec.Hrp).Append('1');
        foreach (var w in data) sb.Append(Charset[w]);
        foreach (var w in Checksum(spec.Hrp, data)) sb.Append(Charset[w]);
        return sb.ToString();
    }

    /// <summary>The spec's example requirement (GET article A).</summary>
    public static JsonObject Requirement(string? invoice = null) => new()
    {
        ["scheme"] = "exact",
        ["network"] = LnbtcMainnet,
        ["amount"] = "25000",
        ["asset"] = "BTC",
        ["payTo"] = PayTo1,
        ["maxTimeoutSeconds"] = 300,
        ["extra"] = new JsonObject
        {
            ["assetTransferMethod"] = "bolt11",
            ["paymentFlow"] = "upfront",
            ["requestHash"] = ArticleAHash,
            ["requestBindingProfile"] = "http:1",
            ["requestBindingParams"] = new JsonObject { ["headers"] = new JsonArray() },
            ["invoice"] = invoice ?? EncodeInvoice(),
        },
    };

    public static JsonObject PaymentRequired(IEnumerable<JsonNode> accepts, string url = ArticleAUrl, JsonNode? version = null) => new()
    {
        ["x402Version"] = version ?? JsonValue.Create(2),
        ["resource"] = new JsonObject { ["url"] = url },
        ["accepts"] = new JsonArray(accepts.Select(a => a.DeepClone()).ToArray()),
    };

    public static string B64Json(JsonNode node) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(node.ToJsonString()));

    // ------------------------------------------------------------------ shared files
    public static string? FindShared(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "shared", name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static JsonNode LoadShared(string name)
    {
        var path = FindShared(name) ?? throw new FileNotFoundException($"shared/{name} not found above the test output directory.");
        return JsonNode.Parse(File.ReadAllText(path))!;
    }

    /// <summary>RFC 6902 add/remove/replace on object members (all the vectors use).</summary>
    public static JsonNode ApplyPatch(JsonNode document, JsonNode? patch)
    {
        var doc = document.DeepClone();
        foreach (var op in patch?.AsArray() ?? new JsonArray())
        {
            var parts = op!["path"]!.GetValue<string>().Split('/').Skip(1)
                .Select(p => p.Replace("~1", "/").Replace("~0", "~")).ToArray();
            var target = doc;
            foreach (var part in parts[..^1]) target = target[part]!;
            var obj = target.AsObject();
            var last = parts[^1];
            switch (op["op"]!.GetValue<string>())
            {
                case "remove":
                    obj.Remove(last).Should().BeTrue();
                    break;
                case "replace":
                    obj.ContainsKey(last).Should().BeTrue();
                    obj[last] = op["value"]?.DeepClone();
                    break;
                case "add":
                    obj[last] = op["value"]?.DeepClone();
                    break;
                default:
                    throw new InvalidOperationException(op["op"]!.GetValue<string>());
            }
        }
        return doc;
    }

    // ------------------------------------------------------------------ bech32 bits
    private static IEnumerable<int> Tagged(char tag, List<int> words)
    {
        yield return Charset.IndexOf(tag);
        yield return words.Count >> 5;
        yield return words.Count & 31;
        foreach (var w in words) yield return w;
    }

    private static List<int> BytesToWords(byte[] data)
    {
        var output = new List<int>();
        int acc = 0, bits = 0;
        foreach (var b in data)
        {
            acc = (acc << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                output.Add((acc >> bits) & 31);
            }
            acc &= (1 << bits) - 1;
        }
        if (bits > 0) output.Add((acc << (5 - bits)) & 31);
        return output;
    }

    private static List<int> IntToWords(long value, int? length = null)
    {
        var words = new List<int>();
        while (value > 0)
        {
            words.Insert(0, (int)(value & 31));
            value >>= 5;
        }
        if (length != null)
            while (words.Count < length) words.Insert(0, 0);
        if (words.Count == 0) words.Add(0);
        return words;
    }

    private static byte[] WordsToBytesPadded(List<int> words)
    {
        var output = new List<byte>();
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

    private static int[] Checksum(string hrp, List<int> data)
    {
        var values = hrp.Select(c => c >> 5).Append(0).Concat(hrp.Select(c => c & 31)).Concat(data).Concat(new int[6]).ToList();
        var pm = Polymod(values) ^ 1;
        return Enumerable.Range(0, 6).Select(i => (int)((pm >> (5 * (5 - i))) & 31)).ToArray();
    }

    private static uint Polymod(List<int> values)
    {
        uint chk = 1;
        uint[] gen = { 0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3 };
        foreach (var v in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ (uint)v;
            for (var i = 0; i < 5; i++)
                if (((top >> i) & 1) != 0) chk ^= gen[i];
        }
        return chk;
    }
}
