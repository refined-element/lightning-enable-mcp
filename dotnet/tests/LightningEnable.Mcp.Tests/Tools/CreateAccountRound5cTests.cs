using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 5c (contract signupState.resultParity.paidStateStorage, conflict409, firstRequestFailure;
/// redaction.scope.serverDetailText), and the Python port's real state files loaded here.
/// </summary>
public partial class CreateAccountToolTests
{
    private static IDisposable UnwritableDirectories() =>
        CredentialFile.Inject(new CredentialFile.Faults
        {
            WriteException = new IOException("fixture-string-read-only-volume"),
            AppliesTo = path => Path.GetFileName(path).StartsWith(".le-write-probe", StringComparison.Ordinal),
        });

    [Fact]
    public async Task R5c_APaidState_InADirectoryThatCannotBeWritten_SendsNoToken()
    {
        SaveRefState(SignupState.Paid, preimage: true);
        _signup.Enqueue(200, RefAccount);
        SetupPay();

        string raw;
        using (UnwritableDirectories())
            raw = await RefSignup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("storage_not_writable", raw);
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        var recovery = json.GetProperty("recovery");
        recovery.GetProperty("paymentHash").GetString().Should().Be(RefHash);
        recovery.GetProperty("tokenExpiresAt").GetString().Should().Be(RefTokenExpiry);
        recovery.GetProperty("retryDeadlineNote").GetString().Should().Contain(RefTokenExpiry);
        json.GetProperty("message").GetString().Should().NotContain("Nothing was paid");
        _signup.Posts.Should().BeEmpty("redeeming would issue a key nothing can store");
        PayCount.Should().Be(0);
        SignupFile(RefEmail)["phase"]!.GetValue<string>().Should().Be("paid");
        raw.Should().NotContain(SignupMacaroon).And.NotContain(SignupPreimage);
    }

    [Fact]
    public async Task R5c_APaidState_InANonDurableDeployment_StillFinishes()
    {
        _env["LIGHTNING_ENABLE_CONTAINER"] = "1";
        SaveRefState(SignupState.Paid, preimage: true);
        _signup.Enqueue(200, RefAccount);

        var raw = await RefSignup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5c_A409ThatIsNotMerchantExists_IsSignupRefused_AndStaysPaid()
    {
        SaveRefState(SignupState.Paid, preimage: true);
        _signup.Enqueue(409, "{\"error\":\"fixture_other_conflict\",\"message\":\"something else\"}");

        var raw = await RefSignup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("signup_refused", raw);
        json.GetProperty("httpStatus").GetInt32().Should().Be(409);
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        SignupFile(RefEmail)["phase"]!.GetValue<string>().Should().Be("paid", "only merchant_exists finishes it");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5c_A409MerchantExists_StillFinishes()
    {
        SaveRefState(SignupState.Paid, preimage: true);
        _signup.Enqueue(409, "{\"error\":\"merchant_exists\"}");

        var raw = await RefSignup();

        J(raw).GetProperty("error").GetString().Should().Be("merchant_exists", raw);
        SignupFile(RefEmail)["phase"]!.GetValue<string>().Should().Be("done");
    }

    [Fact]
    public async Task R5c_ATransportFailureBeforeAny402_SaysNothingWasRequestedOrPaid_AndNothingAboutSettling()
    {
        _signup.EnqueueThrow(new HttpRequestException("fixture-string connection refused"));

        var raw = await RefSignup();

        var hint = J(raw).GetProperty("hint").GetString()!;
        hint.Should().Contain("nothing was requested or paid");
        hint.Should().NotContainAny("settle", "NWC", "payment history", "wallet");
        J(raw).GetProperty("paid").GetBoolean().Should().BeFalse();
    }

    [Theory]
    [InlineData(503)]
    [InlineData(401)]
    public async Task R5c_AKeyGluedToOtherBase64_InServerDetail_IsRemoved(int status)
    {
        var key = CredentialBoundary.RealShapeKey(17);
        var glued = "Zq9" + key + "Xy7";
        _signup.Enqueue(402, RefChallenge());
        _signup.Enqueue(status, JsonSerializer.Serialize(new { error = "fixture", message = $"upstream said {glued} end" }));
        SetupPay();

        var raw = await RefSignup();

        raw.Should().NotContain(key).And.NotContain(key.TrimEnd('='));
        J(raw).GetProperty("detail").GetString().Should().Contain("upstream said").And.Contain(SecretRedactor.Marker);
    }

    [Fact]
    public async Task R5c_AKeyGluedToOtherBase64_InAnUnpaidServerError_IsRemoved()
    {
        var key = CredentialBoundary.RealShapeKey(18);
        _signup.Enqueue(500, "{\"message\":\"bad " + "Ab" + key + "Cd" + "\"}");

        var raw = await RefSignup();

        raw.Should().NotContain(key).And.NotContain(key.TrimEnd('='));
    }

    // ── The Python port's own state files, one per phase ──────────────────────────

    private static string PythonFixture(string phase, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "Fixtures", "signup-state", $"python-{phase}.json"));

    [Fact]
    public void R5c_TheFileName_ForTheFixedInputs_IsTheOneBothPortsCompute()
    {
        SignupState.FileNameFor(SignupState.NormalizeApiUrl("https://api.lightningenable.com"),
            SignupState.NormalizeEmail("agent@example.test")).Should().Be("signup-a3be3f55d5d4d722.json");
    }

    [Theory]
    [InlineData("challenge")]
    [InlineData("paying")]
    [InlineData("paid")]
    [InlineData("done")]
    public async Task R5c_ThePythonPortsStateFile_IsHonoured(string phase)
    {
        Directory.CreateDirectory(SignupDir);
        var text = PythonFixture(phase);
        text.Should().NotContain("Users", "machine paths are neutralised");
        File.WriteAllText(Path.Combine(SignupDir, "signup-a3be3f55d5d4d722.json"), text);
        SignupApiUrl.Should().Be("https://api.lightningenable.com", "the fixtures are for the production URL");
        SetupPay();
        _signup.Enqueue(200, RefAccount);

        var raw = await RefSignup();
        var json = J(raw);

        switch (phase)
        {
            case "challenge":
                // Its invoice expired long ago: it is dropped and a fresh request is sent (no payment).
                _signup.Posts.Should().ContainSingle().Which.Authorization.Should().BeNull();
                PayCount.Should().Be(0);
                break;
            case "paying":
                json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
                json.GetProperty("paidThisCall").ValueKind.Should().Be(JsonValueKind.False);
                // Round 6: a final answer (retryable false) carries the final recovery shape.
                json.GetProperty("recovery").GetProperty("method").GetString().Should().Be("support");
                json.GetProperty("recovery").TryGetProperty("retryDeadlineNote", out _).Should().BeFalse();
                PayCount.Should().Be(0);
                _signup.Posts.Should().BeEmpty();
                break;
            case "paid":
                json.GetProperty("success").GetBoolean().Should().BeTrue(raw);
                PayCount.Should().Be(0);
                _signup.Posts.Should().ContainSingle().Which.Authorization
                    .Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
                break;
            case "done":
                json.GetProperty("stage").GetString().Should().Be("already_activated", raw);
                json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
                PayCount.Should().Be(0);
                _signup.Posts.Should().BeEmpty();
                break;
        }
        raw.Should().NotContain(SignupMacaroon).And.NotContain(SignupPreimage);
    }

    [Fact]
    public async Task R5c_ThePythonPortsChallengeFile_IsReused_WhileItsInvoiceIsValid()
    {
        Directory.CreateDirectory(SignupDir);
        _now = DateTimeOffset.Parse("2026-12-22T04:30:00Z");
        File.WriteAllText(Path.Combine(SignupDir, "signup-a3be3f55d5d4d722.json"), PythonFixture("challenge"));
        SetupPay();
        _signup.Enqueue(200, RefAccount);

        var raw = await RefSignup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        PayCount.Should().Be(1);
        _signup.Posts.Should().ContainSingle().Which.Authorization.Should().StartWith("L402 ");
    }
}
