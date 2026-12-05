using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace LightningEnable.Mcp.Services.X402;

/// <summary>
/// Strict JSON parsing and RFC 8785 JSON Canonicalization Scheme (JCS) for the x402
/// <c>exact</c>/<c>lnbtc</c> request binding. Mirror of the Python port's
/// <c>x402_lnbtc.jcs_canonicalize</c>; both run the spec's shared vectors.
/// <para/>
/// Anything outside the JCS data model throws <see cref="FormatException"/>: duplicate object
/// member names, lone surrogates, NaN/Infinity, and integers outside the IEEE-754 exact range
/// (|n| &gt; 2^53-1 — the spec's open "mcp-integer-range" question; this client picks "reject").
/// </summary>
public static class X402Json
{
    private static readonly BigInteger MaxSafeInteger = (BigInteger.One << 53) - 1;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Parses JSON and refuses duplicate object member names anywhere in the document.</summary>
    public static JsonDocument ParseStrict(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64
            });
        }
        catch (JsonException ex)
        {
            throw new FormatException("The text is not valid JSON.", ex);
        }

        try
        {
            CheckDuplicates(document.RootElement);
        }
        catch
        {
            document.Dispose();
            throw;
        }
        return document;
    }

    private static void CheckDuplicates(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!seen.Add(SafeName(property)))
                        throw new FormatException("Duplicate object member name.");
                    CheckDuplicates(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) CheckDuplicates(item);
                break;
            case JsonValueKind.Number:
                // e.g. 1e400 is valid JSON but no double: refused, as the Python port does
                // (otherwise this port would echo it raw while the other could not).
                var raw = element.GetRawText();
                if (raw.IndexOfAny(new[] { '.', 'e', 'E' }) >= 0 &&
                    !double.IsFinite(double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture)))
                    throw new FormatException("A number is outside the IEEE-754 double range.");
                break;
        }
    }

    /// <summary>RFC 8785 canonical JSON text for <paramref name="element"/>.</summary>
    public static string Canonicalize(JsonElement element)
    {
        var sb = new StringBuilder();
        Write(element, sb);
        return sb.ToString();
    }

    private static void Write(JsonElement element, StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = element.EnumerateObject().Select(p => (Name: SafeName(p), p.Value)).ToList();
                if (properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != properties.Count)
                    throw new FormatException("Duplicate object member name.");
                // string.CompareOrdinal compares UTF-16 code units: exactly JCS member order.
                properties.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                sb.Append('{');
                for (var i = 0; i < properties.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteString(properties[i].Name, sb);
                    sb.Append(':');
                    Write(properties[i].Value, sb);
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Write(item, sb);
                }
                sb.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(SafeString(element), sb);
                break;
            case JsonValueKind.Number:
                sb.Append(FormatNumber(element.GetRawText()));
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            default:
                throw new FormatException("Unsupported JSON value.");
        }
    }

    private static string SafeName(JsonProperty property)
    {
        try
        {
            var name = property.Name;
            StrictUtf8.GetByteCount(name); // throws on a lone surrogate
            return name;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new FormatException("An object member name is not valid Unicode.", ex);
        }
    }

    private static string SafeString(JsonElement element)
    {
        try
        {
            var value = element.GetString()!;
            StrictUtf8.GetByteCount(value); // throws on a lone surrogate
            return value;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new FormatException("A string is not valid Unicode.", ex);
        }
    }

    private static void WriteString(string value, StringBuilder sb)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>ECMAScript Number::toString of the JSON number literal (JCS § 3.2.2.3).</summary>
    private static string FormatNumber(string literal)
    {
        if (literal.IndexOfAny(new[] { '.', 'e', 'E' }) < 0)
        {
            var integer = BigInteger.Parse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            if (BigInteger.Abs(integer) > MaxSafeInteger)
                throw new FormatException("Integer is outside the IEEE-754 exact range.");
            return integer.ToString(CultureInfo.InvariantCulture);
        }

        var value = double.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (double.IsNaN(value) || double.IsInfinity(value))
            throw new FormatException("NaN and Infinity are outside the JCS data model.");
        if (value == 0) return "0"; // also -0

        // "R" is the shortest round-trip representation (.NET Core 3.0+), e.g. 1.5E-07.
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = text.StartsWith('-');
        if (negative) text = text[1..];
        var exponentAt = text.IndexOfAny(new[] { 'E', 'e' });
        var mantissa = exponentAt < 0 ? text : text[..exponentAt];
        var exp10 = exponentAt < 0 ? 0 : int.Parse(text[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var dot = mantissa.IndexOf('.');
        var intPart = dot < 0 ? mantissa : mantissa[..dot];
        var fracPart = dot < 0 ? "" : mantissa[(dot + 1)..];
        var all = intPart + fracPart;
        var leadingZeros = all.Length - all.TrimStart('0').Length;
        var digits = all.TrimStart('0').TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        var n = intPart.Length - leadingZeros + exp10;
        var k = digits.Length;
        var sign = negative ? "-" : "";

        if (k <= n && n <= 21) return sign + digits + new string('0', n - k);
        if (0 < n && n <= 21) return sign + digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return sign + "0." + new string('0', -n) + digits;
        var e = n - 1;
        var exponent = "e" + (e >= 0 ? "+" : "-") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        return k == 1 ? sign + digits + exponent : sign + digits[0] + "." + digits[1..] + exponent;
    }
}
