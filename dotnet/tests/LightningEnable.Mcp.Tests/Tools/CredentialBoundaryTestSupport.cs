using System.Text;
using System.Text.Json;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>Helpers for the credential-boundary tests (<c>shared/credential-boundary.json</c>).</summary>
internal static class CredentialBoundary
{
    public static JsonDocument Contract() =>
        JsonDocument.Parse(File.ReadAllText(SharedFixture.Path("credential-boundary.json")));

    /// <summary>A synthetic key the pattern scrub would never catch, built at runtime.</summary>
    public static string SyntheticKey(string label) => "fixture-string-" + label + "-" + Guid.NewGuid().ToString("N");

    /// <summary>Every property name anywhere in the document, nested objects and arrays included.</summary>
    public static IEnumerable<string> AllPropertyNames(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                {
                    yield return p.Name;
                    foreach (var n in AllPropertyNames(p.Value)) yield return n;
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    foreach (var n in AllPropertyNames(item)) yield return n;
                break;
        }
    }

    /// <summary>Asserts the contract's removed fields appear nowhere in <paramref name="raw"/>.</summary>
    public static void AssertNoRemovedFields(string raw)
    {
        using var contract = Contract();
        var removed = contract.RootElement.GetProperty("removedResultFields").EnumerateArray().Select(e => e.GetString()).ToList();
        using var doc = JsonDocument.Parse(raw);
        AllPropertyNames(doc.RootElement).Should().NotContain(removed);
    }
}

/// <summary>
/// Captures everything written to stderr while alive. Console is process-wide, so other tests'
/// output can land here too; only the absence of a unique synthetic value is asserted.
/// </summary>
internal sealed class StderrCapture : IDisposable
{
    private readonly TextWriter _previous = Console.Error;
    private readonly StringBuilder _buffer = new();

    public StderrCapture()
    {
        Console.SetError(TextWriter.Synchronized(new StringWriter(_buffer)));
    }

    public string Text
    {
        get { lock (_buffer) return _buffer.ToString(); }
    }

    public void Dispose() => Console.SetError(_previous);
}
