using System.Reflection;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Xunit;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// Contract testIsolation. The server resolves the user's home directory in exactly one place
/// (<see cref="HomePaths"/>), and under this test assembly that resolution throws (see
/// <see cref="HomeGuard"/>). Together these make it impossible for a test to fall back to the
/// real <c>~/.lightning-enable</c>: a new default path either goes through HomePaths (and is
/// refused here) or reads the user profile itself (and fails the source scan below).
/// </summary>
public class HomePathsGuardTests
{
    [Fact]
    public void TheGuardIsInstalledForTheWholeTestAssembly()
    {
        HomePaths.OnResolve.Should().NotBeNull("the module initializer installs it before any test runs");
    }

    [Fact]
    public void ResolvingTheHomeDirectory_ThrowsUnderTheTestHost()
    {
        var act = () => HomePaths.LightningEnableDirectory();
        act.Should().Throw<InvalidOperationException>().WithMessage("testIsolation:*");
    }

    public static TheoryData<string, Action> EveryDefaultPath() => new()
    {
        { "OperationLedger()", () => _ = new OperationLedger() },
        { "ReceiptService()", () => _ = new ReceiptService() },
        { "BudgetConfigurationService()", () => _ = new BudgetConfigurationService() },
        { "WalletOnboardingService()", () => _ = new WalletOnboardingService() },
        { "AttestationKeyStore()", () => _ = new AttestationKeyStore() },
        { "FileConfirmationChannel.DefaultPath", () => _ = FileConfirmationChannel.DefaultPath },
        { "PendingRenewalStore.DefaultDirectory", () => _ = PendingRenewalStore.DefaultDirectory() },
        { "ProducerVerification.ConfigPathOrDefault", () => _ = ProducerVerification.ConfigPathOrDefault(null) },
        { "CreateAccountTool.DefaultConfigPath", () => InvokePrivateStatic(typeof(CreateAccountTool), "DefaultConfigPath") },
        { "ProducerSellUrl.DefaultConfigPath", () => InvokePrivateStatic(typeof(ProducerSellUrl), "DefaultConfigPath") },
    };

    [Theory]
    [MemberData(nameof(EveryDefaultPath))]
    public void EveryDefaultPath_IsRefusedUnderTheTestHost(string name, Action resolve)
    {
        resolve.Should().Throw<InvalidOperationException>(name).WithMessage("testIsolation:*");
    }

    [Fact]
    public async Task CreateAccount_WithNoConfigPath_NeverReachesTheRealHome()
    {
        // The exact shape the smoke run flagged: neither options.ConfigPath nor a config service.
        // The tool must refuse (its own error answer), and the refusal is the guard's.
        var before = HomeGuard.Refused.Count;
        var result = await CreateAccountTool.RunAsync(
            "test-input@example.com", 1000, null, null, l402Client: null, budgetService: null,
            paymentHistory: null, configService: null, signupClient: null, operationLedger: null,
            options: new SignupOptions(), cancellationToken: default);

        result.Should().Contain("\"success\":false");
        HomeGuard.Refused.Count.Should().BeGreaterThan(before);
    }

    [Fact]
    public void NoServerSourceFile_ReadsTheUserProfile_ExceptHomePaths()
    {
        var root = SourceRoot();
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Path.GetFileName(f) != "HomePaths.cs")
            .Where(f =>
            {
                var text = File.ReadAllText(f);
                return text.Contains("SpecialFolder.") || text.Contains("GetFolderPath(")
                    || text.Contains("\"USERPROFILE\"") || text.Contains("\"HOME\"");
            })
            .Select(f => Path.GetRelativePath(root, f))
            .ToList();

        offenders.Should().BeEmpty("every home-directory path must go through HomePaths, which the test host refuses");
    }

    private static void InvokePrivateStatic(Type type, string method)
    {
        var info = type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(type.Name, method);
        try
        {
            info.Invoke(null, null);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            throw e.InnerException;
        }
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "LightningEnable.Mcp")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "LightningEnable.Mcp");
    }
}
