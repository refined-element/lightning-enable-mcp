using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 3 of the credential boundary for <c>create_lightning_enable_account</c>: a paid signup
/// whose answer is an error body carrying keys (redaction rule 5), a paid 2xx with no key
/// (<c>keyNotReturned</c>), the config-fallback wording, and the config block's null handling.
/// Real-shape keys are built at runtime; nothing is sent anywhere.
/// </summary>
public partial class CreateAccountToolTests
{
    /// <summary>The body as ASP.NET writes it: System.Text.Json's default encoder turns '+' into +.</summary>
    private static string AspNetStyleBody(string issued, string other, string padding = "") =>
        JsonSerializer.Serialize(new
        {
            apiKey = issued,
            note = $"{padding}Your key {issued} was issued; an older key {other} is revoked.",
        });

    private static void AssertKeyAbsent(string text, string key, string because)
    {
        foreach (var form in new[] { key, JsonSerializer.Serialize(key).Trim('"') })
        {
            text.Should().NotContain(form, because);
            text.Should().NotContain(form[..9], because + " (not even a prefix longer than 8 characters)");
        }
    }

    private async Task<(string Result, string Logs)> CreateAccountCapturingStderr()
    {
        var previous = Console.Error;
        var logs = new StringWriter();
        Console.SetError(logs);
        try
        {
            var result = await CreateAccount(
                email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);
            return (result, logs.ToString());
        }
        finally
        {
            Console.SetError(previous);
        }
    }

    [Theory]
    [InlineData(500)]
    [InlineData(409)]
    public async Task R3_1a_APaidSignupAnsweredWithAnErrorBody_LeaksNeitherKey_RawEscapedOrAsAPrefix(int status)
    {
        var issued = CredentialBoundary.RealShapeKey(1);
        var other = CredentialBoundary.RealShapeKey(11);
        other.Should().NotBe(issued);
        // Pad the note so the never-issued key straddles the 200-character cut of the error text:
        // redacting after truncation would leave its first characters behind.
        var probe = $"Request failed after payment: HTTP {status}: {AspNetStyleBody(issued, other)}";
        var at = probe.IndexOf(JsonSerializer.Serialize(other).Trim('"')[..9], StringComparison.Ordinal);
        var body = AspNetStyleBody(issued, other, new string('n', Math.Max(0, 185 - at)));
        body.Should().Contain("\\u002B", "the server escapes '+' the ASP.NET way");
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(status, body);
        SetupPay();

        var (result, logs) = await CreateAccountCapturingStderr();

        JsonDocument.Parse(result).RootElement.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeTrue();
        AssertKeyAbsent(result, issued, "the issued key never reaches the result");
        AssertKeyAbsent(result, other, "a never-issued key-shaped value is scrubbed too");
        AssertKeyAbsent(logs, issued, "nor the logs");
        AssertKeyAbsent(logs, other, "nor the logs");
    }

    [Fact]
    public async Task R3_1a_TheRawFailureBody_IsParsed_ItsSensitiveMembersDropped_AndItsStringsScrubbed()
    {
        var issued = CredentialBoundary.RealShapeKey(2);
        var other = CredentialBoundary.RealShapeKey(12);
        var body = JsonSerializer.Serialize(new
        {
            apiKey = issued,
            message = $"Your key {issued} was issued; an older key {other} is revoked.",
        });
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(500, body);
        SetupPay();

        var (result, _) = await CreateAccountCapturingStderr();

        AssertKeyAbsent(result, issued, "the issued key never reaches the result");
        AssertKeyAbsent(result, other, "a never-issued key-shaped value is scrubbed too");
        var json = JsonDocument.Parse(result).RootElement;
        json.TryGetProperty("apiKey", out _).Should().BeFalse("a sensitive member of a server body is never copied");
        json.GetProperty("detail").GetString().Should().Contain("was issued").And.Contain(SecretRedactor.Marker);
    }

    [Fact]
    public async Task R3_3f_APaidSignupAnswered2xxWithoutAKey_IsApiKeyNotReturned_WithDashboardRecovery()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, "{\"status\":\"active\",\"merchantId\":123}");
        SetupPay();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        using var contract = CredentialBoundary.Contract();
        var spec = contract.RootElement.GetProperty("keyNotReturned");
        json.GetProperty("success").GetBoolean().Should().BeFalse(result);
        json.GetProperty("error").GetString().Should().Be(spec.GetProperty("error").GetString());
        json.GetProperty("stage").GetString().Should().Be(spec.GetProperty("stage").GetString());
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("accountCreated").GetBoolean().Should().BeTrue();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("phase").GetString().Should().Be(spec.GetProperty("phase").GetString());
        var recovery = json.GetProperty(spec.GetProperty("recoveryField").GetString()!);
        recovery.GetProperty("method").GetString().Should().Be("dashboard");
        recovery.GetProperty("dashboardUrl").GetString().Should().StartWith("https://");
        recovery.GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        recovery.GetProperty("instructions").GetString().Should().Contain("do not pay again");
        json.GetProperty("warning").GetString().Should().Contain("Do NOT re-run");
        json.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("none");
        json.TryGetProperty("paymentHash", out _).Should().BeFalse("no top-level paymentHash");
        result.Should().NotContain(SignupPreimage);
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R3_3b_ConfigCannotBeWritten_AndNoOtherKeyExists_SaysWhy_NeverAnotherKey()
    {
        File.WriteAllText(ConfigPath, "fixture-string-not-json {");
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeTrue(result);
        json.GetProperty("apiKeyStorage").GetProperty("location").GetString().Should().Be("key_file");
        json.GetProperty("apiKeyStorage").GetProperty("active").GetBoolean().Should().BeFalse();
        foreach (var text in new[]
                 {
                     json.GetProperty("apiKeyNote").GetString()!,
                     json.GetProperty("config").GetProperty("error").GetString()!,
                     json.GetProperty("message").GetString()!,
                 })
        {
            text.Should().NotContain("Another account").And.NotContain("another account")
                .And.NotContain("already configured").And.NotContain("keeps using the key it already has");
        }
        json.GetProperty("apiKeyNote").GetString().Should().Contain("could not be updated");
    }

    [Fact]
    public async Task R3_3i_TheConfigBlock_OmitsErrorWhenThereIsNone_AndApiKeyStorageCarriesAllSix()
    {
        SetupSuccessfulFetch();

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("config").GetProperty("written").GetBoolean().Should().BeTrue(result);
        json.GetProperty("config").TryGetProperty("error", out _).Should().BeFalse();
        var storage = json.GetProperty("apiKeyStorage");
        storage.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo("written", "location", "path", "active", "host", "error");
        storage.GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task R5_A_A2xxWithoutAKey_WhenNothingWasPaid_IsAnOrdinaryError_WithNoPhase()
    {
        // Contract keyNotReturned: nothing paid by this call or a saved state is not that result.
        _signup.Enqueue(200, "{\"status\":\"active\",\"merchantId\":123}");

        var result = await CreateAccount(
            email: TestEmail, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

        var json = JsonDocument.Parse(result).RootElement;
        json.GetProperty("success").GetBoolean().Should().BeFalse(result);
        json.GetProperty("error").GetString().Should().NotBe("api_key_not_returned");
        json.GetProperty("paid").GetBoolean().Should().BeFalse();
        json.GetProperty("activation").GetProperty("paid").GetBoolean().Should().BeFalse();
        json.TryGetProperty("phase", out _).Should().BeFalse("an unpaid error has no phase");
        result.Should().NotContain("already paid");
        PayCount.Should().Be(0);
    }
}
