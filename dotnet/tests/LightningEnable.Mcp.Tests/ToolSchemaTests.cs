using System.Text;
using System.Text.Json;
using FluentAssertions;
using LightningEnable.Mcp.Tools;
using ModelContextProtocol.Client;

namespace LightningEnable.Mcp.Tests;

/// <summary>
/// Guards on what the advertised tool schemas cost and claim.
///
/// Every advertised schema is loaded into the agent's context at the start of each session,
/// so schema bytes are a per-turn tax; and MCP directory review requires a human-readable
/// title plus an explicit read-only hint on every listed tool.
/// </summary>
public class ToolSchemaTests
{
    // ── Schema-size baseline ─────────────────────────────────────────────────
    // Bytes of the pre-consolidation 26-tool list, measured as the compact JSON of
    // [{name, description, inputSchema}, ...] at commit 10d6c2f (the last commit before
    // this change), through the same McpToolHost harness. That is the schema payload a
    // client receives on tools/list — the thing that lands in the model's context.
    //
    // `annotations` are excluded on BOTH sides of the comparison: the baseline predates
    // them (no tool carried any), so including them would compare a schema against a
    // schema-plus-metadata and understate the reduction. Their own cost is asserted below.
    private const int PreConsolidationSchemaBytes = 17_864;

    /// <summary>
    /// The consolidated surface must be well under the old one, not marginally under.
    ///
    /// <para>Raised 0.60 → 0.65 when <c>setup_wallet</c> was added. That tool is not
    /// sprawl — nothing else in the surface works without a wallet, and an agent had no way
    /// to discover or fix that — but it is ~300 bytes the 0.60 budget did not allow for.</para>
    ///
    /// <para>Raised 0.65 → 0.78 when <c>l402_producer</c> grew the six seller-setup actions
    /// (<c>configure_receive</c>, <c>status</c>, <c>create_proxy</c>, <c>add_endpoint</c>,
    /// <c>publish</c>, <c>list_challenges</c>). That is ~1.3KB of new arguments, and it is
    /// the shape this budget exists to encourage: six capabilities folded into an EXISTING
    /// verb rather than six new tools, and the whole seller side stops needing raw REST. The
    /// surface still lands near 72% of the pre-consolidation payload, and the guard keeps
    /// roughly 1KB of headroom, so it fails again on the next verbose addition.</para>
    ///
    /// <para>Raised 0.78 → 0.83 when <c>docs</c> was added (owner decision 2026-11-03): one new
    /// verb whose arguments are mostly left undescribed to keep it small. The surface lands near
    /// 81%, with roughly 350 bytes of headroom.</para>
    ///
    /// <para>Raised 0.83 → 0.88 when <c>l402_producer</c> gained <c>sell_url</c> (claim-endpoint spec
    /// §14/§15): seven new arguments on an EXISTING verb, so an operator with only a URL and a
    /// Lightning Address can sell an API in one call instead of the skill's shell steps. The
    /// argument descriptions are cut to a few words each; the surface lands near 86%, with
    /// roughly 290 bytes of headroom.</para>
    ///
    /// <para>Raised 0.88 → 0.89 when <c>l402_producer</c> gained ownership verification
    /// (<c>verify</c> with <c>proxyId</c>, and <c>verification_token</c>): one enum value and two
    /// short arguments on an EXISTING verb, so an operator can get a proxy listed without raw
    /// REST. <c>reissue</c> is the costliest of them and is kept on purpose: without it a stray
    /// <c>verification_token</c> call would silently unlist a verified proxy. The descriptions
    /// were cut first; the surface lands near 88.5%, with roughly 90 bytes of headroom.</para>
    ///
    /// <para>Raised 0.89 → 0.915 when <c>agent_services</c> gained client-signed reviews
    /// (<c>review</c>, <c>reviews</c>, <c>reviewer_key</c>; issue #133): three enum values and ONE
    /// new argument (<c>checks</c>) on an EXISTING verb. Everything else reuses arguments the verb
    /// already had (<c>subjectPubkey</c>, <c>l402Endpoint</c>, <c>proof</c> as the payment hash,
    /// <c>rating</c> as the judged quality, <c>content</c>, <c>agreementId</c>, <c>limit</c>);
    /// request/response hashes come from the local receipt log instead of arguments. The surface
    /// lands near 90.9%, with roughly 110 bytes of headroom. Owner to confirm.</para>
    ///
    /// <para>Raised 0.915 → 0.95 when <c>setup_wallet</c> gained one-click wallet connection
    /// (<c>action</c> connect/status/cancel, <c>wallet</c>, <c>hubUrl</c>, <c>relayUrl</c>,
    /// <c>dailyBudgetSats</c>, <c>waitSeconds</c>): six arguments on an EXISTING verb so the human
    /// approves a link in their wallet instead of pasting a spending secret into the chat. Argument
    /// descriptions are cut to a few words each; the surface lands near 94.3%, with roughly 120
    /// bytes of headroom. Owner to confirm.</para>
    ///
    /// <para>The Python guard (<c>tests/test_tool_profiles.py</c>) holds the same line at a
    /// different number — its schemas are smaller because the .NET SDK emits a richer
    /// per-parameter schema — so the two fractions are tuned independently, not copied.</para>
    /// </summary>
    private const double MaxStandardFraction = 0.95;

    private static readonly IReadOnlySet<string> MoneyMovingTools = new HashSet<string>
    {
        "pay_invoice", "access_l402_resource", "pay_l402_challenge", "test_l402_payment",
        "create_lightning_enable_account", "wallet_ops", "agent_services",
        "renew_lightning_enable_subscription", "l402_producer",
    };

    private static readonly IReadOnlySet<string> PureReadTools = new HashSet<string>
    {
        "get_balance", "receipts", "discover_api", "docs", "check_invoice_status",
        "verify_confirmation_code",
    };

    // Parameter names the tools take by dependency injection. None may ever surface as a
    // tool ARGUMENT: it would be noise the model has to read past, and the config service
    // in particular expands into the shape of the wallet-credential file.
    private static readonly IReadOnlySet<string> InjectedServiceParameters = new HashSet<string>(
        StringComparer.OrdinalIgnoreCase)
    {
        "walletService", "budgetService", "priceService", "configService", "paymentHistory",
        "paymentHistoryService", "historyService", "receiptService", "l402Client",
        "apiService", "agentService", "rateLimiter", "operationLedger", "httpClientFactory",
        "onboarding", "walletConnect", "docsService", "claimClient",
        "server", "cancellationToken",
    };

    private static int SchemaBytes(IEnumerable<McpClientTool> tools)
    {
        var payload = tools.Select(t => new
        {
            name = t.Name,
            description = t.Description ?? string.Empty,
            inputSchema = t.JsonSchema,
        });
        return Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(payload));
    }

    private static int AnnotationBytes(IEnumerable<McpClientTool> tools)
        => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(tools.Select(t => t.ProtocolTool.Annotations)));

    [Fact]
    public async Task StandardProfileIsWellUnderTheOld26ToolSurface()
    {
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var actual = SchemaBytes(await host.AdvertisedToolsAsync());
        var budget = (int)(PreConsolidationSchemaBytes * MaxStandardFraction);

        actual.Should().BeLessThan(budget,
            $"the standard-profile schema is {actual} bytes "
            + $"({100.0 * actual / PreConsolidationSchemaBytes:F1}% of the pre-consolidation "
            + $"{PreConsolidationSchemaBytes}); the budget is {budget} ({MaxStandardFraction:P0}). "
            + "Adding a tool or a verbose description costs every session's context - trim, "
            + "or consolidate.");
    }

    [Fact]
    public async Task LiteProfileIsFarSmallerStill()
    {
        await using var lite = await McpToolHost.StartAsync(ToolProfile.Lite);
        await using var standard = await McpToolHost.StartAsync(ToolProfile.Standard);

        SchemaBytes(await lite.AdvertisedToolsAsync())
            .Should().BeLessThan(SchemaBytes(await standard.AdvertisedToolsAsync()) / 3);
    }

    [Fact]
    public async Task FullProfileIsNotSmallerThanStandard()
    {
        // `full` is an escape hatch for old prompts, not a recommendation.
        await using var full = await McpToolHost.StartAsync(ToolProfile.Full);
        await using var standard = await McpToolHost.StartAsync(ToolProfile.Standard);

        SchemaBytes(await full.AdvertisedToolsAsync())
            .Should().BeGreaterThan(SchemaBytes(await standard.AdvertisedToolsAsync()));
    }

    [Fact]
    public async Task AnnotationsStayASmallFractionOfThePayload()
    {
        // Annotations earn their bytes, but must not undo the consolidation.
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var tools = await host.AdvertisedToolsAsync();
        var overhead = AnnotationBytes(tools);

        overhead.Should().BeGreaterThan(0).And.BeLessThan((int)(SchemaBytes(tools) * 0.20));
    }

    [Theory]
    [InlineData(ToolProfile.Lite)]
    [InlineData(ToolProfile.Standard)]
    [InlineData(ToolProfile.Full)]
    public async Task EveryListedToolHasATitleAndAnExplicitReadOnlyHint(ToolProfile profile)
    {
        await using var host = await McpToolHost.StartAsync(profile);

        foreach (var tool in await host.AdvertisedToolsAsync())
        {
            var annotations = tool.ProtocolTool.Annotations;
            annotations.Should().NotBeNull($"'{tool.Name}' must carry MCP tool annotations");
            annotations!.Title.Should().NotBeNullOrWhiteSpace($"'{tool.Name}' must have a human-readable title");
            annotations.ReadOnlyHint.Should().NotBeNull(
                $"'{tool.Name}' must declare readOnlyHint explicitly, so a client never has to guess "
                + "whether calling it changes anything");
        }
    }

    [Fact]
    public async Task MoneyMovingToolsAreDestructiveAndNotReadOnly()
    {
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var byName = (await host.AdvertisedToolsAsync()).ToDictionary(t => t.Name);

        foreach (var name in MoneyMovingTools)
        {
            var annotations = byName[name].ProtocolTool.Annotations!;
            annotations.ReadOnlyHint.Should().BeFalse(name);
            annotations.DestructiveHint.Should().BeTrue($"'{name}' can spend the wallet");
        }
    }

    [Fact]
    public async Task PureReadsAreReadOnly()
    {
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var byName = (await host.AdvertisedToolsAsync()).ToDictionary(t => t.Name);

        foreach (var name in PureReadTools)
        {
            byName[name].ProtocolTool.Annotations!.ReadOnlyHint.Should().BeTrue(name);
        }
    }

    [Fact]
    public async Task BudgetIsIdempotentAndNotReadOnly()
    {
        // `budget` mixes a read (status) with a write (tighten). Annotations are per tool,
        // so the widest action decides: not read-only, but not destructive either.
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var annotations = (await host.AdvertisedToolsAsync()).Single(t => t.Name == "budget")
            .ProtocolTool.Annotations!;

        annotations.ReadOnlyHint.Should().BeFalse();
        annotations.DestructiveHint.Should().BeFalse();
        annotations.IdempotentHint.Should().BeTrue("tightening to the same caps twice is the same state");
    }

    [Fact]
    public async Task EveryStandardToolIsClassifiedAsAReadOrAWrite()
    {
        // No tool may fall outside both lists: an unclassified tool is one nobody decided
        // the safety posture of.
        await using var host = await McpToolHost.StartAsync(ToolProfile.Standard);
        var names = (await host.AdvertisedToolsAsync()).Select(t => t.Name).ToHashSet();

        // budget, create_invoice and setup_wallet are writes that are not destructive: none
        // of them can spend the wallet. (l402_producer moved to MoneyMovingTools with sell_url.)
        var classifiedElsewhere = new[]
        {
            "budget", "create_invoice", "setup_wallet",
        };
        names.Except(MoneyMovingTools).Except(PureReadTools).Except(classifiedElsewhere)
            .Should().BeEmpty("every advertised tool needs a deliberate read/write classification");
    }

    [Fact]
    public async Task DeprecatedNamesAreTitledAsDeprecated()
    {
        await using var host = await McpToolHost.StartAsync(ToolProfile.Full);
        var byName = (await host.AdvertisedToolsAsync()).ToDictionary(t => t.Name);

        foreach (var name in ToolProfiles.LegacyToolNames)
        {
            byName[name].ProtocolTool.Annotations!.Title!.ToLowerInvariant()
                .Should().Contain("deprecated", $"'{name}' is only advertised for compatibility");
        }
    }

    [Theory]
    [InlineData(ToolProfile.Standard)]
    [InlineData(ToolProfile.Full)]
    public async Task NoAdvertisedTool_ExposesAnInjectedService(ToolProfile profile)
    {
        // The SDK drops a parameter from the schema only when its type is registered in DI.
        // If a tool starts injecting something the composition root does not register, the
        // service leaks into the tool's arguments — bytes the model must read past, and for
        // the config service, the shape of the wallet-credential file.
        await using var host = await McpToolHost.StartAsync(profile);

        foreach (var tool in await host.AdvertisedToolsAsync())
        {
            if (!tool.JsonSchema.TryGetProperty("properties", out var properties))
            {
                continue;
            }

            foreach (var property in properties.EnumerateObject())
            {
                InjectedServiceParameters.Should().NotContain(property.Name,
                    $"'{tool.Name}' exposes the injected service '{property.Name}' as a tool argument - "
                    + "register its type in the composition root (and in McpToolHost)");
            }
        }
    }
}
