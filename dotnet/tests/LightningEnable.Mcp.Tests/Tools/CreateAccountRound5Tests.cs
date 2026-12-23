using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tools;
using Moq;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Round 5: the signup's pending-payment record (contract <c>signupState</c>). A paid signup is
/// never paid twice: the challenge, the "paying" marker and the preimage are saved before each
/// step, later calls resume from the file, and a finished signup answers already_activated.
/// Every test counts wallet payments. Nothing is sent anywhere; fixture values only.
/// </summary>
public partial class CreateAccountToolTests
{
    private string SignupDir => Path.Combine(Path.GetDirectoryName(ConfigPath)!, "signup");

    private static string SignupApiUrl => SignupState.NormalizeApiUrl(FirstPartyOrigin.ResolveApiBaseUrl());

    private string SignupStatePath(string email = TestEmail) => Path.Combine(SignupDir,
        SignupState.FileNameFor(SignupApiUrl, SignupState.NormalizeEmail(email)));

    private JsonObject SignupFile(string email = TestEmail) =>
        JsonNode.Parse(File.ReadAllText(SignupStatePath(email)))!.AsObject();

    private Task<string> Signup(string email = TestEmail) =>
        CreateAccount(email: email, l402Client: _l402ClientMock.Object, configService: _configServiceMock.Object);

    private static JsonElement J(string raw) => JsonDocument.Parse(raw).RootElement;

    /// <summary>No result ever carries the saved state's secrets or the issued key.</summary>
    private static void AssertNoSignupSecrets(string raw)
    {
        raw.Should().NotContain(SignupMacaroon).And.NotContain(SignupPreimage).And.NotContain(SignupInvoice)
            .And.NotContain(TestKey);
    }

    private void SaveSignupState(string phase, string? preimage = null, DateTimeOffset? expiresAt = null,
        string? macaroon = null, string email = TestEmail)
    {
        new SignupState(SignupDir, SignupApiUrl, SignupState.NormalizeEmail(email))
        {
            PaymentHash = SignupPaymentHash,
            ExpiresAt = (expiresAt ?? _now.AddMinutes(10)).UtcDateTime.ToString("O"),
            PriceSats = 100,
            Phase = phase,
            Invoice = SignupInvoice,
            Macaroon = macaroon ?? SignupMacaroon,
            Preimage = preimage,
            ChallengedAt = _now.UtcDateTime.ToString("O"),
        }.Save();
    }

    // ── Crash after paying, before the retry ───────────────────────────────────────

    [Fact]
    public async Task R5_1_CrashAfterPaid_TheNextCallPaysNothing_AndFinishes()
    {
        _crash = point => { if (point == "paid_saved") throw new IOException("fixture-string simulated crash"); };
        _signup.Enqueue(402, ChallengeBody());
        SetupPay();

        var first = await Signup();

        J(first).GetProperty("paid").GetBoolean().Should().BeTrue(first);
        J(first).GetProperty("retryable").GetBoolean().Should().BeTrue();
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paid");
        SignupFile()["preimage"]!.GetValue<string>().Should().Be(SignupPreimage, "saved before the retry");
        PayCount.Should().Be(1);
        AssertNoSignupSecrets(first);

        _crash = null;
        _signup.Enqueue(200, AccountJson);
        var second = await Signup();

        J(second).GetProperty("success").GetBoolean().Should().BeTrue(second);
        J(second).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        PayCount.Should().Be(1, "the saved preimage is redeemed, never a second payment");
        _signup.Posts.Should().HaveCount(2);
        _signup.Posts[1].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
        AssertNoSignupSecrets(second);
        var done = SignupFile();
        done["phase"]!.GetValue<string>().Should().Be("done");
        done.ContainsKey("macaroon").Should().BeFalse();
        done.ContainsKey("preimage").Should().BeFalse();
        done.ContainsKey("invoice").Should().BeFalse();
    }

    // ── Lost response: the server made the account, the answer never arrived ──────

    [Fact]
    public async Task R5_1_LostResponse_Then409_IsMerchantExists_ThenAThirdCallAnswersFromDone()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.EnqueueThrow(new HttpRequestException("fixture-string connection reset"));
        SetupPay();

        var first = await Signup();
        J(first).GetProperty("error").GetString().Should().Be("network_error", first);
        J(first).GetProperty("paid").GetBoolean().Should().BeTrue();
        J(first).GetProperty("retryable").GetBoolean().Should().BeTrue();

        _signup.Enqueue(409, "{\"error\":\"merchant_exists\",\"message\":\"email already registered\"}");
        var second = await Signup();

        var json = J(second);
        json.GetProperty("success").GetBoolean().Should().BeFalse(second);
        json.GetProperty("error").GetString().Should().Be("merchant_exists");
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("recovery").GetProperty("method").GetString().Should().Be("dashboard");
        json.GetProperty("recovery").GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        PayCount.Should().Be(1);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("done");
        AssertNoSignupSecrets(second);

        var postsBefore = _signup.Posts.Count;
        var third = await Signup();

        _signup.Posts.Should().HaveCount(postsBefore, "done answers with no request that could charge");
        PayCount.Should().Be(1);
        J(third).GetProperty("stage").GetString().Should().Be("already_activated", third);
        J(third).GetProperty("alreadyActivated").GetBoolean().Should().BeTrue();
        J(third).GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        AssertNoSignupSecrets(third);
    }

    // ── Phase paying: sell_url's ledger rule ───────────────────────────────────────

    [Fact]
    public async Task R5_1_Paying_WithoutALedger_IsPaymentStateUnknown_AndPaysNothing()
    {
        SaveSignupState(SignupState.Paying);
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        json.GetProperty("paid").GetString().Should().Be("unknown");
        json.GetProperty("recovery").GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paying");
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R5_1_Paying_TheLedgerKnowsTheInvoice_IsPaymentStateUnknown_AndPaysNothing()
    {
        SaveSignupState(SignupState.Paying);
        _ledger = new Mock<IOperationLedger>();
        _ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Returns(new OperationRecord("fixture-string-op", default, 100, SignupPaymentHash));
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5_1_Paying_TheLedgerNeverSawTheInvoice_PaysTheSavedChallengeOnce()
    {
        SaveSignupState(SignupState.Paying);
        _ledger = new Mock<IOperationLedger>();
        _ledger.Setup(l => l.LookupDurable(It.IsAny<string>())).Returns((OperationRecord?)null);
        SetupPay();
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        PayCount.Should().Be(1);
        _signup.Posts.Should().ContainSingle("the saved challenge is paid, no new 402");
        _signup.Posts[0].Authorization.Should().StartWith("L402 ");
    }

    // ── Challenge reuse ────────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_1_AnUnexpiredChallenge_IsReused()
    {
        SaveSignupState(SignupState.Challenge, expiresAt: _now.AddMinutes(5));
        SetupPay();
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _signup.Posts.Should().ContainSingle();
        _signup.Posts[0].Authorization.Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
        _l402ClientMock.Verify(c => c.PayChallengeAsync(SignupMacaroon, SignupInvoice, It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Once);
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R5_1_AnExpiredChallenge_IsReplacedByANewOne()
    {
        SaveSignupState(SignupState.Challenge, expiresAt: _now.AddMinutes(-1));
        SetupSuccessfulFetch();

        var raw = await Signup();

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        _signup.Posts.Should().HaveCount(2);
        _signup.Posts[0].Authorization.Should().BeNull("a new 402 was requested");
        PayCount.Should().Be(1);
    }

    // ── Done ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_1_Done_IsAlreadyActivated_WithNoRequestAndNoPayment()
    {
        SetupSuccessfulFetch();
        var first = await Signup();
        J(first).GetProperty("success").GetBoolean().Should().BeTrue(first);
        J(first).GetProperty("paidThisCall").GetBoolean().Should().BeTrue();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("success").GetBoolean().Should().BeTrue(raw);
        json.GetProperty("stage").GetString().Should().Be("already_activated");
        json.GetProperty("alreadyActivated").GetBoolean().Should().BeTrue();
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
        _signup.Posts.Should().HaveCount(2, "no third request");
        PayCount.Should().Be(1);
        AssertNoSignupSecrets(raw);
    }

    // ── Two processes ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_1_TheLockHeldByAnotherProcess_IsSignupBusy_AndDoesNothing()
    {
        _lockTimeout = TimeSpan.FromMilliseconds(300);
        SetupSuccessfulFetch();
        using (await ClaimLock.AcquireAsync(SignupStatePath(), TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            var raw = await Signup();

            using var contract = CredentialBoundary.Contract();
            var spec = contract.RootElement.GetProperty("signupState").GetProperty("lock");
            var json = J(raw);
            json.GetProperty("error").GetString().Should().Be("signup_busy", raw);
            spec.ToString().Should().Contain("signup_busy");
            json.GetProperty("stage").GetString().Should().Be("signup_lock");
            json.GetProperty("retryable").GetBoolean().Should().BeTrue();
            json.GetProperty("paid").GetString().Should().Be("unknown");
            json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        }
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5_1_TwoConcurrentCalls_OnePays_TheOtherIsBusyOrAnswersFromTheState()
    {
        _lockTimeout = TimeSpan.FromMilliseconds(200);
        var release = new TaskCompletionSource();
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson);
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? m, string _, long __, CancellationToken ___) =>
            {
                await release.Task;
                return $"{m}:{SignupPreimage}";
            });

        // A separate process has its own in-process gate: only the file lock is shared.
        var other = new System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>();
        var firstTask = Signup();
        while (!File.Exists(SignupStatePath()) || SignupFile()["phase"]!.GetValue<string>() != "paying")
            await Task.Delay(20);
        string second;
        using (CredentialEnvironment.Use(_env))
        {
            second = await CreateAccountTool.RunAsync(TestEmail, 1000, null, null, _l402ClientMock.Object, null, null,
                _configServiceMock.Object, _signup, null,
                new SignupOptions { ConfigPath = ConfigPath, UtcNow = () => _now, ProcessLocks = other,
                    LockTimeout = TimeSpan.FromMilliseconds(200) }, default);
        }
        release.SetResult();
        var first = await firstTask;

        J(second).GetProperty("error").GetString().Should().Be("signup_busy", second);
        J(first).GetProperty("success").GetBoolean().Should().BeTrue(first);
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R5_1_TheLockCannotBeCreated_WithAPaidState_IsSignupLockFailed_PaidTrue()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        Directory.CreateDirectory(ClaimLock.LockPathFor(SignupStatePath()));
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("signup_lock_failed", raw);
        json.GetProperty("stage").GetString().Should().Be("signup_lock");
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("paidThisCall").GetBoolean().Should().BeFalse();
        json.GetProperty("recovery").GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R5_1_TheLockCannotBeCreated_WithADoneState_IsAlreadyActivated()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        var state = SignupState.Load(SignupDir, SignupApiUrl, TestEmail, out _)!;
        state.MarkDone(_now);
        Directory.CreateDirectory(ClaimLock.LockPathFor(SignupStatePath()));

        var raw = await Signup();

        J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
        _signup.Posts.Should().BeEmpty();
        PayCount.Should().Be(0);
    }

    // ── The file: owner-only, never returned, secrets gone at done ────────────────

    [Fact]
    public async Task R5_1_TheStateFile_IsOwnerOnly_NeverInAResult_AndLosesItsSecretsAtDone()
    {
        _crash = point => { if (point == "paid_saved") throw new IOException("fixture-string simulated crash"); };
        SetupSuccessfulFetch();
        var paidRaw = await Signup();

        AssertOwnerOnly(SignupStatePath());
        var paid = SignupFile();
        paid["macaroon"]!.GetValue<string>().Should().Be(SignupMacaroon);
        AssertNoSignupSecrets(paidRaw);
        paidRaw.Should().NotContain(File.ReadAllText(SignupStatePath()).Trim());

        _crash = null;
        var doneRaw = await Signup();
        AssertNoSignupSecrets(doneRaw);
        var text = File.ReadAllText(SignupStatePath());
        text.Should().NotContain(SignupMacaroon).And.NotContain(SignupPreimage).And.NotContain(SignupInvoice);
        text.Should().NotContain(TestKey, "the key is stored elsewhere; the state keeps only its fingerprint");
        SignupFile()["keySha256"]!.GetValue<string>().Should().Be(MerchantKeyStore.KeySha256(TestKey));
        SignupFile().ContainsKey("pendingKeySha256").Should().BeFalse();
        AssertOwnerOnly(SignupStatePath());
        PayCount.Should().Be(1);
    }

    private static void AssertOwnerOnly(string path)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var user = WindowsIdentity.GetCurrent().User!;
            var rules = new FileInfo(path).GetAccessControl(AccessControlSections.Access)
                .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            rules.Should().ContainSingle().Which.IdentityReference.Should().Be(user);
        }
        else
        {
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // ── Separate states ────────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_1_ADifferentEmail_GetsASeparateState()
    {
        SetupSuccessfulFetch();
        J(await Signup()).GetProperty("success").GetBoolean().Should().BeTrue();
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson.Replace("agent@example.com", "other@example.com"));

        var raw = await Signup("other@example.com");

        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        J(raw).TryGetProperty("alreadyActivated", out _).Should().BeFalse();
        Directory.GetFiles(SignupDir, "signup-*.json").Should().HaveCount(2);
        PayCount.Should().Be(2, "a different email is a different signup");
    }

    [Fact]
    public void R5_1_ADifferentApiUrl_OrEmail_NamesADifferentFile_AndNormalizationIsStable()
    {
        var a = SignupState.FileNameFor(SignupState.NormalizeApiUrl("https://api.lightningenable.com"), "agent@example.com");
        SignupState.FileNameFor(SignupState.NormalizeApiUrl("HTTPS://API.LightningEnable.com/"),
            SignupState.NormalizeEmail("  Agent@Example.COM ")).Should().Be(a);
        SignupState.FileNameFor(SignupState.NormalizeApiUrl("https://api.example.test"), "agent@example.com")
            .Should().NotBe(a);
        SignupState.FileNameFor(SignupState.NormalizeApiUrl("https://api.lightningenable.com"), "other@example.com")
            .Should().NotBe(a);
        a.Should().MatchRegex("^signup-[0-9a-f]{16}\\.json$");
    }

    // ── Cross-port: a file as the Python port writes it loads in every phase ──────

    private static string PythonStyleFile(string apiUrl, string keyPath, string phase, string? macaroon, string? preimage,
        string? invoice, string expiresAt)
    {
        // json.dumps(indent=2) key order of the Python port, datetime.isoformat() offsets.
        var o = new JsonObject
        {
            ["version"] = 1,
            ["apiUrl"] = apiUrl,
            ["email"] = TestEmail,
            ["paymentHash"] = SignupPaymentHash,
            ["expiresAt"] = expiresAt,
            ["priceSats"] = 100,
            ["phase"] = phase,
        };
        if (invoice != null) o["invoice"] = invoice;
        if (macaroon != null) o["macaroon"] = macaroon;
        if (preimage != null) o["preimage"] = preimage;
        o["challengedAt"] = "2026-12-22T03:00:00.123456+00:00";
        o["tokenExpiresAt"] = "2026-12-29T03:00:00Z";
        if (phase == "done")
        {
            o["keyLocation"] = "config";
            o["keyPath"] = keyPath;
            o["keySha256"] = MerchantKeyStore.KeySha256(TestKey);
            o["completedAt"] = "2026-12-22T03:01:00.654321+00:00";
        }
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n");
    }

    private void WritePythonStyle(string phase)
    {
        Directory.CreateDirectory(SignupDir);
        var paidish = phase is "paid";
        File.WriteAllText(SignupStatePath(), PythonStyleFile(SignupApiUrl, ConfigPath, phase,
            phase == "done" ? null : SignupMacaroon, paidish ? SignupPreimage : null,
            phase == "done" ? null : SignupInvoice, _now.AddMinutes(10).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")));
    }

    [Theory]
    [InlineData("challenge")]
    [InlineData("paying")]
    [InlineData("paid")]
    [InlineData("done")]
    public async Task R5_1_CrossPort_APythonWrittenState_IsHonouredInEveryPhase(string phase)
    {
        WritePythonStyle(phase);
        if (phase == "done")
            File.WriteAllText(ConfigPath, new JsonObject { ["lightningEnableApiKey"] = TestKey }.ToJsonString());
        SetupPay();
        _signup.Enqueue(200, AccountJson);

        var raw = await Signup();
        var json = J(raw);

        switch (phase)
        {
            case "challenge":
                json.GetProperty("success").GetBoolean().Should().BeTrue(raw);
                PayCount.Should().Be(1);
                _signup.Posts.Should().ContainSingle().Which.Authorization.Should().StartWith("L402 ");
                break;
            case "paying":
                json.GetProperty("error").GetString().Should().Be("payment_state_unknown", raw);
                PayCount.Should().Be(0);
                _signup.Posts.Should().BeEmpty();
                break;
            case "paid":
                json.GetProperty("success").GetBoolean().Should().BeTrue(raw);
                SignupFile()["tokenExpiresAt"]!.GetValue<string>().Should().Be("2026-12-29T03:00:00Z",
                    "a field written by the other port survives this port's saves");
                PayCount.Should().Be(0);
                _signup.Posts.Should().ContainSingle().Which.Authorization
                    .Should().Be($"L402 {SignupMacaroon}:{SignupPreimage}");
                break;
            case "done":
                json.GetProperty("stage").GetString().Should().Be("already_activated", raw);
                json.GetProperty("apiKeyStorage").GetProperty("written").GetBoolean().Should().BeTrue();
                PayCount.Should().Be(0);
                _signup.Posts.Should().BeEmpty();
                break;
        }
        AssertNoSignupSecrets(raw);
    }

    [Fact]
    public async Task R5_1_ThisPort_WritesEveryPhase_InTheContractShape()
    {
        var seen = new Dictionary<string, JsonObject>();
        _crash = point => seen[point] = SignupFile();
        _signup.Enqueue(402, ChallengeBodyWithTokenExpiry(StatedTokenExpiry));
        _signup.Enqueue(200, AccountJson);
        _l402ClientMock
            .Setup(c => c.PayChallengeAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? m, string _, long __, CancellationToken ___) =>
            {
                seen["challenge_then_paying"] = SignupFile();
                return $"{m}:{SignupPreimage}";
            });

        var raw = await Signup();
        J(raw).GetProperty("success").GetBoolean().Should().BeTrue(raw);
        seen["done"] = SignupFile();

        using var contract = CredentialBoundary.Contract();
        var allowed = contract.RootElement.GetProperty("signupState").GetProperty("fields")
            .EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString()! : f.GetProperty("name").GetString()!)
            .ToHashSet();
        foreach (var (point, file) in seen)
        {
            file.Select(p => p.Key).Should().BeSubsetOf(allowed, point);
            file["version"]!.GetValue<int>().Should().Be(1);
            file["apiUrl"]!.GetValue<string>().Should().Be(SignupApiUrl);
            file["email"]!.GetValue<string>().Should().Be(TestEmail);
        }
        seen["paying_saved"]["phase"]!.GetValue<string>().Should().Be("paying");
        seen["paid_saved"]["phase"]!.GetValue<string>().Should().Be("paid");
        seen["paid_saved"]["preimage"]!.GetValue<string>().Should().Be(SignupPreimage);
        seen["done"]["phase"]!.GetValue<string>().Should().Be("done");

        // The reference state files (fixed inputs) are written by R5b_ReferenceStateFiles_OnePerPhase.
        PayCount.Should().Be(1);
    }

    // ── Paid-retry answers ────────────────────────────────────────────────────────

    [Fact]
    public async Task R5_1_A401AfterPayingThisCall_IsInvalidToken_WithSupportRecovery_AndStaysPaid()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(401, "{\"error\":\"invalid_l402_token\"}");
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("error").GetString().Should().Be("invalid_l402_token", raw);
        json.GetProperty("paid").GetBoolean().Should().BeTrue();
        json.GetProperty("retryable").GetBoolean().Should().BeFalse();
        json.GetProperty("recovery").GetProperty("method").GetString().Should().Be("support");
        json.GetProperty("recovery").GetProperty("paymentHash").GetString().Should().Be(SignupPaymentHash);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paid");
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R5_1_A401OnAResumedPaidState_IsInvalidToken_WithDashboardRecovery()
    {
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage);
        _signup.Enqueue(401, "{\"error\":\"invalid_l402_token\"}");
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("error").GetString().Should().Be("invalid_l402_token", raw);
        J(raw).GetProperty("recovery").GetProperty("method").GetString().Should().Be("dashboard");
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5_1_A5xxAfterPaying_IsPaidRetryable_AndStaysPaid()
    {
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        SetupPay();

        var raw = await Signup();

        var json = J(raw);
        json.GetProperty("paid").GetBoolean().Should().BeTrue(raw);
        json.GetProperty("retryable").GetBoolean().Should().BeTrue();
        json.GetProperty("httpStatus").GetInt32().Should().Be(503);
        SignupFile()["phase"]!.GetValue<string>().Should().Be("paid");
        raw.Should().NotContain("remove").And.NotContain("delete the", "the tool never suggests removing the file");
        PayCount.Should().Be(1);
    }

    // ── Retry deadline: the server-stated token expiry, never the invoice's ───────

    private const string StatedTokenExpiry = "2026-12-29T04:04:48Z";

    private static string ChallengeBodyWithTokenExpiry(string? tokenExpiresAt)
    {
        var o = JsonNode.Parse(ChallengeBody())!.AsObject();
        if (tokenExpiresAt != null) o["tokenExpiresAt"] = tokenExpiresAt;
        return o.ToJsonString();
    }

    [Fact]
    public async Task R5_1_A402WithTokenExpiresAt_IsSaved_AndIsTheRetryDeadline()
    {
        _signup.Enqueue(402, ChallengeBodyWithTokenExpiry(StatedTokenExpiry));
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        SetupPay();

        var raw = await Signup();

        var recovery = J(raw).GetProperty("recovery");
        recovery.GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry, raw);
        recovery.GetProperty("retryDeadlineNote").GetString().Should().Contain(StatedTokenExpiry)
            .And.NotContain("about an hour");
        raw.Should().NotContain("about an hour");
        SignupFile()["tokenExpiresAt"]!.GetValue<string>().Should().Be(StatedTokenExpiry);
        PayCount.Should().Be(1);

        // A resumed call states the saved deadline too.
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        var again = await Signup();
        J(again).GetProperty("recovery").GetProperty("tokenExpiresAt").GetString().Should().Be(StatedTokenExpiry, again);
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R5_1_A402WithoutTokenExpiresAt_UsesTheLimitedTimeWording_AndNoInvoiceTimestamp()
    {
        _signup.Enqueue(402, ChallengeBodyWithTokenExpiry(null));
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        SetupPay();

        var raw = await Signup();

        var recovery = J(raw).GetProperty("recovery");
        recovery.GetProperty("tokenExpiresAt").ValueKind.Should().Be(JsonValueKind.Null, raw);
        recovery.GetProperty("retryDeadlineNote").GetString().Should().Contain("about an hour on current servers");
        var invoiceExpiry = SignupFile()["expiresAt"]!.GetValue<string>();
        raw.Should().NotContain(invoiceExpiry[..16], "the invoice expiry is never given as the retry deadline");
        SignupFile().ContainsKey("tokenExpiresAt").Should().BeFalse();
        PayCount.Should().Be(1);
    }

    [Fact]
    public async Task R5_1_AMacaroonExpiryAlone_PrintsNoTimestamp()
    {
        // Contract retryDeadline: only the server-stated tokenExpiresAt is printed.
        var expires = DateTimeOffset.UtcNow.AddMinutes(55);
        var macaroon = PendingRenewalStoreTests.MacaroonWithExpiry(expires.ToUnixTimeSeconds());
        SaveSignupState(SignupState.Paid, preimage: SignupPreimage, macaroon: macaroon);
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");

        var raw = await Signup();

        var recovery = J(raw).GetProperty("recovery");
        recovery.GetProperty("tokenExpiresAt").ValueKind.Should().Be(JsonValueKind.Null, raw);
        recovery.GetProperty("retryDeadlineNote").GetString().Should().Contain("about an hour on current servers");
        raw.Should().NotContain(expires.UtcDateTime.ToString("yyyy-MM-ddTHH:mm")).And.NotContain(macaroon);
        PayCount.Should().Be(0);
    }

    [Fact]
    public async Task R5_1_AnUnparseableTokenExpiresAt_IsIgnored()
    {
        _signup.Enqueue(402, ChallengeBodyWithTokenExpiry("fixture-string-not-a-date"));
        _signup.Enqueue(503, "{\"error\":\"unavailable\"}");
        SetupPay();

        var raw = await Signup();

        J(raw).GetProperty("recovery").GetProperty("tokenExpiresAt").ValueKind.Should().Be(JsonValueKind.Null, raw);
        raw.Should().NotContain("fixture-string-not-a-date");
        SignupFile().ContainsKey("tokenExpiresAt").Should().BeFalse();
    }

    // ── Redaction of the new answers (fourth review D) ────────────────────────────

    [Fact]
    public async Task R5_D_TheIssuedKey_IsRemovedFromTheNewAnswers_EvenWithoutItsPadding()
    {
        var issued = CredentialBoundary.RealShapeKey(13);
        _signup.Enqueue(402, ChallengeBody());
        _signup.Enqueue(200, AccountJson.Replace(TestKey, issued));
        SetupPay();
        (await Signup()).Should().NotContain(issued);

        var raw = await Signup();

        J(raw).GetProperty("stage").GetString().Should().Be("already_activated", raw);
        raw.Should().NotContain(issued).And.NotContain(issued.TrimEnd('='));
        PayCount.Should().Be(1);
    }
}
