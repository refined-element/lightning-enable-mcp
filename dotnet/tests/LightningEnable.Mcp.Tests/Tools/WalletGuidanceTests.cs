using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Wallet guidance never steers a person to put an NWC connection string in chat (mirrors
/// <c>python/lightning-enable-mcp/tests/test_wallet_guidance.py</c>). The preferred route is
/// <c>setup_wallet(action="connect")</c>; the manual route is the PERSON setting
/// <c>NWC_CONNECTION_STRING</c> in the server's configuration. Every tool description, hint and
/// message is a literal in the server's source, so the whole source tree is checked, plus every
/// advertised schema and the .NET README.
/// </summary>
public class WalletGuidanceTests
{
    /// <summary>Phrases that ask a person to copy or paste the secret into the conversation.</summary>
    private static readonly string[] Soliciting =
    {
        "copy it from your wallet app",
        "copy the nostr+walletconnect",
        "pass nwc_connection_string=",
        "setup_wallet with nwc_connection_string set to",
        "fallback; exposes",
        "copy the string again",
    };

    private static readonly string[] ReadmeSoliciting =
    {
        "paste the connection string",
        "paste a connection string",
        "pass it as nwc_connection_string",
        "setup_wallet with nwc_connection_string",
        "setup_wallet(nwc_connection_string=\"nostr",
        "copy it from your wallet app",
    };

    private static DirectoryInfo DotnetRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "LightningEnable.Mcp"))) return dir;
        }
        throw new DirectoryNotFoundException("dotnet/src/LightningEnable.Mcp not found above the test output.");
    }

    private static void AssertClean(string text, string where, IEnumerable<string> phrases)
    {
        var lowered = text.ToLowerInvariant();
        foreach (var phrase in phrases)
            lowered.Should().NotContain(phrase, where);
    }

    [Fact]
    public void NoServerSourceText_AsksForTheConnectionStringInChat()
    {
        var src = Path.Combine(DotnetRoot().FullName, "src", "LightningEnable.Mcp");
        var files = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                        && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .ToList();
        files.Should().Contain(f => f.EndsWith("SetupWalletTool.cs", StringComparison.Ordinal));
        foreach (var file in files)
            AssertClean(File.ReadAllText(file), file, Soliciting);
    }

    [Fact]
    public void TheDotnetReadme_NeverAsksForTheConnectionStringInChat()
    {
        var readme = Path.Combine(DotnetRoot().FullName, "src", "LightningEnable.Mcp", "README.md");
        AssertClean(File.ReadAllText(readme), readme, Soliciting.Concat(ReadmeSoliciting));
    }

    [Fact]
    public void B4_TheDotnetReadme_NeverHasAnAgentReadTheStoredKey()
    {
        var readme = Path.Combine(DotnetRoot().FullName, "src", "LightningEnable.Mcp", "README.md");
        var text = File.ReadAllText(readme);
        // The person opens the file themselves; the agent does not read the key.
        AssertClean(text, readme, new[] { "read the key from", "reads the key from", "read it from `apikeystorage", "the agent reads" });
        text.Should().Contain("the agent doesn't read");
    }

    [Theory]
    [InlineData(ToolProfile.Lite)]
    [InlineData(ToolProfile.Standard)]
    [InlineData(ToolProfile.Full)]
    public async Task NoAdvertisedToolDescriptionOrSchema_AsksForTheConnectionStringInChat(ToolProfile profile)
    {
        await using var host = await McpToolHost.StartAsync(profile);
        foreach (var tool in await host.AdvertisedToolsAsync())
            AssertClean((tool.Description ?? "") + "\n" + tool.JsonSchema.GetRawText(), tool.Name, Soliciting);
    }

    [Fact]
    public async Task AnUnparseableString_IsNotAnsweredWithCopyItAgain()
    {
        var raw = await SetupWalletTool.SetupWallet(nwcConnectionString: "nostr+walletconnect://x",
            onboarding: new NoWalletOnboarding());

        AssertClean(raw, "setup_wallet result", Soliciting);
        var hint = System.Text.Json.JsonDocument.Parse(raw).RootElement.GetProperty("hint").GetString();
        hint.Should().Be("The string must be complete, including the relay and secret parameters. Prefer "
                         + "setup_wallet(action=\"connect\"); do not ask a person to paste the string in chat.");
    }

    private sealed class NoWalletOnboarding : IWalletOnboardingService
    {
        public WalletSetupState Describe() => new(false, null, null, false, Array.Empty<string>(), "/tmp/fixture-config.json");
        public string? ResolveOwnNwcConnectionString() => null;
        public Task<NwcProbeResult> ProbeNwcAsync(string connectionString, CancellationToken ct = default) =>
            throw new InvalidOperationException("a malformed string never reaches a relay");
        public void SaveNwcConnectionString(string connectionString) =>
            throw new InvalidOperationException("a malformed string is never saved");
    }
}
