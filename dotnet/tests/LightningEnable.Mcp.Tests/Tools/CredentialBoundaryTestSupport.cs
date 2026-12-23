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

    /// <summary>
    /// A canary with the real merchant-key shape (base64 of 32 bytes: 43 characters and one '=',
    /// no prefix), built at runtime from fixed bytes so that its text contains '+' and '/'. The
    /// <c>le_live_</c> pattern scrub never matches it; only the key pattern and the literal
    /// redactor can.
    /// </summary>
    public static string RealShapeKey(int seed = 1)
    {
        for (var s = seed; ; s++)
        {
            var bytes = new byte[32];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(0xF8 + i * 29 + s * 13);
            var text = Convert.ToBase64String(bytes);
            if (text.Contains('+') && text.Contains('/')) return text;
        }
    }

    /// <summary>
    /// Makes every key-file write fail (a full disk, as far as the writer can tell) until disposed.
    /// A directory at the key file's name no longer blocks a write (contract keyFiles: the key
    /// goes to a suffixed name), so tests that need "nowhere to store the key" use this.
    /// </summary>
    public static IDisposable BlockKeyFiles() =>
        LightningEnable.Mcp.Services.CredentialFile.Inject(new LightningEnable.Mcp.Services.CredentialFile.Faults
        {
            WriteException = new IOException("fixture-string-disk-full"),
            AppliesTo = path => path.EndsWith(".key", StringComparison.OrdinalIgnoreCase),
        });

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
