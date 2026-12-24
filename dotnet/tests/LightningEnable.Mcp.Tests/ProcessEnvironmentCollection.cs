namespace LightningEnable.Mcp.Tests;

/// <summary>
/// Test classes that set or read wallet/credential environment variables process-wide
/// (NWC_CONNECTION_STRING, LIGHTNING_ENABLE_API_KEY, LIGHTNING_ENABLE_API_URL) run here,
/// one at a time and never beside each other. xunit runs classes in parallel by default,
/// so one class's temporary process-wide value could otherwise leak into another's
/// assertions (seen as a flake in WalletConnectRestartTests). New tests should prefer
/// CredentialEnvironment.Use or an injected environment over a process-wide variable.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "ProcessEnvironment";
}
