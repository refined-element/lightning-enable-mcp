using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace LightningEnable.Mcp.Models;

/// <summary>
/// The ToString of a record that holds a secret. A record's compiler-generated ToString prints
/// every member, so an object interpolated into a log line or exception message would carry its
/// key, macaroon, preimage, invoice, token or connection secret. This prints the type and its
/// members with every secret-named member shown as <c>[REDACTED]</c> (or <c>null</c>), and any
/// member that is not a plain value (an object, a JSON node, a collection) as its type name only.
/// <c>SecretRecordToStringTests</c> sweeps the assembly for records that still print a secret.
/// </summary>
internal static class SafeRecordText
{
    private static readonly Regex SecretName = new(
        @"^(Preimage\w*|Macaroon\w*|\w*Secret\w*|\w*Token|Invoice|Bolt11|\w*ApiKey|\w*ConnectionString|\w*Credential\w*)$",
        RegexOptions.Compiled);

    public static string Of(object record)
    {
        var type = record.GetType();
        var text = new StringBuilder(type.Name).Append(" { ");
        var first = true;
        foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            if (!first) text.Append(", ");
            first = false;
            text.Append(p.Name).Append(" = ");
            object? value;
            try
            {
                value = p.GetValue(record);
            }
            catch
            {
                text.Append('?');
                continue;
            }
            if (value == null)
                text.Append("null");
            else if (SecretName.IsMatch(p.Name))
                text.Append("[REDACTED]");
            else if (value is string or bool or char or Enum or DateTime or DateTimeOffset or TimeSpan or Guid
                     || value.GetType().IsPrimitive || value is decimal)
                text.Append(value);
            else
                text.Append('<').Append(value.GetType().Name).Append('>');
        }
        return text.Append(" }").ToString();
    }
}
