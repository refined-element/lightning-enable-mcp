using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using Xunit;

namespace LightningEnable.Mcp.Tests.Models;

/// <summary>
/// A record's compiler-generated ToString prints every member, so a record holding a key,
/// macaroon, preimage, invoice, token or connection secret would put it into any log line or
/// exception message that interpolates the object. Every such record in the server assembly
/// must print without those values. The sweep is by reflection, so a new record with a
/// secret-named member fails here until it gets a safe ToString.
/// </summary>
public class SecretRecordToStringTests
{
    private static readonly Regex SecretName = new(
        @"^(Preimage\w*|Macaroon\w*|\w*Secret\w*|\w*Token|Invoice|Bolt11|\w*ApiKey|\w*ConnectionString)$",
        RegexOptions.Compiled);

    private static bool IsRecord(Type t) =>
        t.GetMethod("<Clone>$") != null
        || t.GetProperty("EqualityContract", BindingFlags.Instance | BindingFlags.NonPublic) != null
        || (t.IsValueType && t.GetMethod("PrintMembers", BindingFlags.Instance | BindingFlags.NonPublic) != null);

    private static IEnumerable<(Type Type, PropertyInfo[] Secrets)> SecretRecords() =>
        typeof(NwcConfig).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsGenericTypeDefinition && IsRecord(t))
            .Select(t => (t, t.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(p => p.PropertyType == typeof(string) && p.CanWrite && SecretName.IsMatch(p.Name))
                .ToArray()))
            .Where(x => x.Item2.Length > 0);

    [Fact]
    public void TheSweepFindsTheKnownSecretRecords()
    {
        SecretRecords().Select(r => r.Type.Name).Should().Contain(new[]
        {
            nameof(NwcConfig), nameof(NwcPaymentResult), nameof(L402ClientChallenge), nameof(L402FetchResult),
        });
    }

    [Fact]
    public void NoRecordPrintsASecretMember()
    {
        var leaks = new List<string>();
        foreach (var (type, secrets) in SecretRecords())
        {
            var instance = RuntimeHelpers.GetUninitializedObject(type);
            foreach (var p in secrets)
                p.SetValue(instance, $"fixture-string-value-{p.Name}");
            var text = instance.ToString() ?? string.Empty;
            foreach (var p in secrets)
                if (text.Contains($"fixture-string-value-{p.Name}", StringComparison.Ordinal))
                    leaks.Add($"{type.FullName}.{p.Name}");
            text.Should().Contain(type.Name, "the safe text still names the type");
        }

        leaks.Should().BeEmpty("a secret-bearing record must not print its secret members from ToString: " + string.Join(", ", leaks));
    }

    [Fact]
    public void SignupAndClaimState_NeverPrintTheirSecrets()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"le-mcp-test-{Guid.NewGuid():N}");
        var signup = new LightningEnable.Mcp.Tools.SignupState(dir, "https://api.example.test", "test-input@example.com")
        {
            Macaroon = "fixture-string-value-macaroon", Preimage = "fixture-string-value-preimage",
            Invoice = "fixture-string-value-invoice",
        };
        var claim = new LightningEnable.Mcp.Tools.ProducerSellUrl.ClaimState(dir, "{}")
        {
            Macaroon = "fixture-string-value-macaroon", Preimage = "fixture-string-value-preimage",
            Invoice = "fixture-string-value-invoice",
        };

        foreach (var text in new[] { signup.ToString()!, claim.ToString()!, $"{signup} {claim}" })
            text.Should().NotContain("fixture-string-value");
    }
}
