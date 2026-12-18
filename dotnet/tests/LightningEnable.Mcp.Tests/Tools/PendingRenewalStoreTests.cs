using FluentAssertions;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Cross-port vector for the pending-renewal file name: the Python suite
/// (<c>tests/test_renew_subscription.py</c>, <c>test_cross_port_file_name_vector</c>) asserts the
/// same names, so a credential saved by one port is found by the other.
/// </summary>
public class PendingRenewalStoreTests
{
    [Theory]
    [InlineData("https://api.lightningenable.com/api/merchant/subscription/renew", "renew-9d3a43c6ac2666d0.json")]
    [InlineData("https://api.example.test/api/merchant/subscription/renew", "renew-71130dd722fc4aa2.json")]
    public void FileName_MatchesTheSharedCrossPortVector(string renewUrl, string expected)
    {
        Path.GetFileName(PendingRenewalStore.FilePathFor("fixture-dir", "fixture-string-vector-key", renewUrl))
            .Should().Be(expected);
    }
}
