using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tests;

/// <summary>
/// Contract testIsolation: no test may read or write the real <c>~/.lightning-enable</c>.
///
/// <para>Every default path in the server is built from <see cref="HomePaths.LightningEnableDirectory"/>
/// (<c>HomePathsGuardTests</c> pins that no other source file reads the user profile). At load,
/// this assembly sets <see cref="HomePaths.OnResolve"/> to a handler that records the call and
/// throws, so a test that falls back to the real home directory fails before any file is
/// touched. The seam is null in the shipped server; nothing here changes its behaviour.</para>
/// </summary>
internal static class HomeGuard
{
    private static readonly AsyncLocal<bool> NameOnly = new();

    /// <summary>Every resolution that was refused, for the guard tests and for diagnosis.</summary>
    internal static readonly ConcurrentQueue<string> Refused = new();

    [ModuleInitializer]
    internal static void Install() => HomePaths.OnResolve = Refuse;

    /// <summary>
    /// For a test that only compares the default path as a string (no file is opened): allows the
    /// name to be computed in this async flow. Never use it around code that reads or writes.
    /// </summary>
    internal static IDisposable AllowNameOnly()
    {
        NameOnly.Value = true;
        return new Reset();
    }

    private static void Refuse(string directory)
    {
        if (NameOnly.Value) return;
        var frames = new System.Diagnostics.StackTrace(2, false).GetFrames();
        var caller = frames.FirstOrDefault()?.GetMethod();
        // The first frame in this test assembly (outside this class) names the test that got here.
        var test = frames.Select(f => f.GetMethod())
            .FirstOrDefault(m => m?.DeclaringType?.FullName is { } n
                                 && n.StartsWith("LightningEnable.Mcp.Tests.", StringComparison.Ordinal)
                                 && !n.Contains(nameof(HomeGuard), StringComparison.Ordinal));
        var where = (caller == null ? "unknown" : $"{caller.DeclaringType?.Name}.{caller.Name}")
                    + (test == null ? "" : $" <- {test.DeclaringType?.FullName}");
        Refused.Enqueue(where);
        Console.Error.WriteLine($"[testIsolation] a test resolved the real home directory (from {where}); refused.");
        // Also kept beside the test assembly (method names only, never a path or a value), so a
        // refusal that the code under test turned into an error answer is still visible after a run.
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "home-guard-refusals.log"),
                $"{DateTimeOffset.UtcNow:O} {where}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // diagnostics only
        }
        throw new InvalidOperationException(
            $"testIsolation: a test resolved the real home directory (from {where}). "
            + "Give the code under test an explicit temp path (config path, ledger path, receipts path).");
    }

    private sealed class Reset : IDisposable
    {
        public void Dispose() => NameOnly.Value = false;
    }
}
