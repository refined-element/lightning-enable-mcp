namespace LightningEnable.Mcp.Services;

/// <summary>
/// The one place that resolves the user's home directory (<c>~/.lightning-enable</c>).
/// Every default path in the server (config.json, key files, signup and claim state, the
/// operation ledger, receipts, renewals, approvals, the attestation key) is built from
/// <see cref="LightningEnableDirectory"/>; <c>HomePathsGuardTests</c> fails if any other file
/// in the server reads <c>SpecialFolder.UserProfile</c>.
/// </summary>
public static class HomePaths
{
    /// <summary>
    /// Test seam, null in every shipped build: the server never sets it. The test assembly
    /// sets it once, at load, to a handler that throws, so a test that would fall back to the
    /// real home directory fails instead of reading or writing there.
    /// </summary>
    internal static Action<string>? OnResolve;

    /// <summary><c>~/.lightning-enable</c> for the current user.</summary>
    public static string LightningEnableDirectory()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lightning-enable");
        OnResolve?.Invoke(dir);
        return dir;
    }

    /// <summary><c>~/.lightning-enable/config.json</c> for the current user.</summary>
    public static string ConfigFilePath() => Path.Combine(LightningEnableDirectory(), "config.json");
}
