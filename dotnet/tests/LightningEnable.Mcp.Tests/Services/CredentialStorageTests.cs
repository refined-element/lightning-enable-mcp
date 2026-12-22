using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tests.Tools;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// The credential-storage primitives behind <c>create_lightning_enable_account</c> and
/// <c>l402_producer(action="sell_url")</c> (<c>shared/credential-boundary.json</c>): the one
/// credential-file writer, the cross-process <c>config.json.lock</c>, the never-overwrite rule
/// for an unparseable config, the one key-location rule, the storage preflight, and the
/// literal-value redactor. Everything runs in a temporary directory with synthetic values.
/// </summary>
public sealed class CredentialStorageTests : IDisposable
{
    private const string KeyA = "fixture-string-merchant-a-0001";
    private const string KeyB = "fixture-string-merchant-b-0002";

    private readonly string _dir;
    private readonly string _configPath;

    public CredentialStorageTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "le-credstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _configPath = Path.Combine(_dir, "config.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static JsonDocument Contract() =>
        JsonDocument.Parse(File.ReadAllText(SharedFixture.Path("credential-boundary.json")));

    private string[] FilesInDir() => Directory.GetFiles(_dir).Select(Path.GetFileName).OrderBy(n => n).ToArray()!;

    private static void AssertOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(path).GetAccessControl();
            acl.AreAccessRulesProtected.Should().BeTrue("inherited permissions are removed");
            var me = WindowsIdentity.GetCurrent().User!;
            var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            rules.Should().NotBeEmpty();
            rules.Should().OnlyContain(r => r.IdentityReference.Equals(me), "only the current user may read the file");
        }
        else
        {
            var mode = File.GetUnixFileMode(path);
            (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                     | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute))
                .Should().Be(UnixFileMode.None);
        }
    }

    // ── The one writer ───────────────────────────────────────────────────────────────

    [Fact]
    public void Writer_WritesOwnerOnly_AndLeavesNoTemporaryFile()
    {
        var path = Path.Combine(_dir, "claim-x.key");

        CredentialFile.Write(path, KeyA + "\n");

        File.ReadAllText(path).Should().Be(KeyA + "\n");
        AssertOwnerOnly(path);
        FilesInDir().Should().Equal("claim-x.key");
    }

    [Fact]
    public void Writer_ReplacesAnExistingFile_AsAWhole()
    {
        var path = Path.Combine(_dir, "claim-x.key");
        File.WriteAllText(path, "fixture-string-old-contents-that-are-longer-than-the-new-ones");

        CredentialFile.Write(path, KeyB);

        File.ReadAllText(path).Should().Be(KeyB);
        AssertOwnerOnly(path);
        FilesInDir().Should().Equal("claim-x.key");
    }

    [Fact]
    public void Writer_PermissionTighteningFailure_IsAFailure_AndNoContentIsWrittenAnywhere()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, "{\"keep\":true}");

        using (CredentialFile.Inject(new CredentialFile.Faults { FailRestrict = true }))
        {
            var act = () => CredentialFile.Write(path, "{\"secretish\":\"" + KeyA + "\"}");
            act.Should().Throw<CredentialWriteException>().WithMessage("*permission*");
        }

        File.ReadAllText(path).Should().Be("{\"keep\":true}", "the target is untouched");
        FilesInDir().Should().Equal("config.json");
        foreach (var f in Directory.GetFiles(_dir))
            File.ReadAllText(f).Should().NotContain(KeyA, "content goes in only after the file is restricted");
    }

    [Fact]
    public void Writer_DiskFull_IsAFailure_TargetUntouched_AndTheTemporaryFileRemoved()
    {
        var path = Path.Combine(_dir, "claim-x.key");
        File.WriteAllText(path, "fixture-string-previous");

        using (CredentialFile.Inject(new CredentialFile.Faults
               { WriteException = new IOException("There is not enough space on the disk.") }))
        {
            var act = () => CredentialFile.Write(path, KeyA);
            act.Should().Throw<CredentialWriteException>().WithMessage("*space*");
        }

        File.ReadAllText(path).Should().Be("fixture-string-previous");
        FilesInDir().Should().Equal("claim-x.key");
    }

    [Fact]
    public void Writer_ReadBackMismatch_IsAFailure()
    {
        var path = Path.Combine(_dir, "claim-x.key");

        using (CredentialFile.Inject(new CredentialFile.Faults { CorruptReadBack = true }))
        {
            var act = () => CredentialFile.Write(path, KeyA);
            act.Should().Throw<CredentialWriteException>().WithMessage("*read back*");
        }
    }

    [Fact]
    public void Writer_TargetOccupiedByADirectory_IsAFailure()
    {
        var path = Path.Combine(_dir, "claim-x.key");
        Directory.CreateDirectory(path);

        var act = () => CredentialFile.Write(path, KeyA);

        act.Should().Throw<CredentialWriteException>();
        Directory.Exists(path).Should().BeTrue();
        FilesInDir().Should().BeEmpty();
    }

    // ── The lock ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Lock_MatchesTheSharedContract()
    {
        using var doc = Contract();
        var spec = doc.RootElement.GetProperty("lock");

        Path.GetFileName(ConfigFileLock.LockPathFor(_configPath)).Should().Be(spec.GetProperty("file").GetString());
        ConfigFileLock.AcquireTimeout.Should().Be(TimeSpan.FromSeconds(spec.GetProperty("acquireTimeoutSeconds").GetInt32()));
        ConfigFileLock.StaleAfter.Should().Be(TimeSpan.FromSeconds(spec.GetProperty("staleAfterSeconds").GetInt32()));
    }

    [Fact]
    public void Lock_IsAnExclusivelyCreatedFile_RemovedOnRelease()
    {
        var lockPath = ConfigFileLock.LockPathFor(_configPath);

        using (ConfigFileLock.Acquire(_configPath))
        {
            File.Exists(lockPath).Should().BeTrue();
        }

        File.Exists(lockPath).Should().BeFalse();
    }

    [Fact]
    public void Lock_HeldByAnotherProcess_IsWaitedFor_ThenTimesOut()
    {
        // Another process (the Python port, for example) holds the lock: the file exists and is fresh.
        var lockPath = ConfigFileLock.LockPathFor(_configPath);
        File.WriteAllText(lockPath, "fixture-string-held-by-another-process");

        var act = () => ConfigFileLock.Acquire(_configPath, TimeSpan.FromMilliseconds(300));

        act.Should().Throw<ConfigLockTimeoutException>();
        File.ReadAllText(lockPath).Should().Be("fixture-string-held-by-another-process", "a fresh lock is never taken");
    }

    [Fact]
    public void Lock_OlderThanTheStaleLimit_IsTakenOver()
    {
        var lockPath = ConfigFileLock.LockPathFor(_configPath);
        File.WriteAllText(lockPath, "fixture-string-left-by-a-crashed-process");
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow - ConfigFileLock.StaleAfter - TimeSpan.FromSeconds(5));

        using (ConfigFileLock.Acquire(_configPath, TimeSpan.FromSeconds(2)))
        {
            File.ReadAllText(lockPath).Should().NotContain("crashed");
        }

        File.Exists(lockPath).Should().BeFalse();
    }

    [Fact]
    public void Lock_ReleaseNeverDeletesALockThatIsNoLongerOurs()
    {
        var lockPath = ConfigFileLock.LockPathFor(_configPath);
        var held = ConfigFileLock.Acquire(_configPath);
        // Our lock went stale and another process took it over.
        File.Delete(lockPath);
        File.WriteAllText(lockPath, "fixture-string-the-other-process");

        held.Dispose();

        File.ReadAllText(lockPath).Should().Be("fixture-string-the-other-process");
    }

    // ── Config read-modify-write ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("fixture-string-not-json {")]
    [InlineData("[1,2,3]")]
    [InlineData("\"a string\"")]
    [InlineData("null")]
    public void ConfigUpdate_NeverOverwritesAnUnparseableOrNonObjectConfig(string original)
    {
        File.WriteAllText(_configPath, original);

        var act = () => ConfigFile.Update(_configPath, root => { root["x"] = 1; return (true, 0); });

        act.Should().Throw<ConfigNotUpdatableException>();
        File.ReadAllText(_configPath).Should().Be(original);
        File.Exists(ConfigFileLock.LockPathFor(_configPath)).Should().BeFalse("the lock is released on failure");
    }

    [Fact]
    public void ConfigUpdate_KeepsEveryOtherKey_AndHoldsTheLockWhileItRuns()
    {
        File.WriteAllText(_configPath, "{\"currency\":\"USD\",\"wallets\":{\"priority\":\"nwc\"}}");
        var lockSeen = false;

        ConfigFile.Update(_configPath, root =>
        {
            lockSeen = File.Exists(ConfigFileLock.LockPathFor(_configPath));
            root["added"] = "yes";
            return (true, 0);
        });

        lockSeen.Should().BeTrue();
        var saved = JsonNode.Parse(File.ReadAllText(_configPath))!;
        saved["currency"]!.GetValue<string>().Should().Be("USD");
        saved["wallets"]!["priority"]!.GetValue<string>().Should().Be("nwc");
        saved["added"]!.GetValue<string>().Should().Be("yes");
        AssertOwnerOnly(_configPath);
    }

    [Fact]
    public void ConfigUpdate_WhitespaceOnlyFile_IsWrittenFresh()
    {
        File.WriteAllText(_configPath, "  \n\t ");

        ConfigFile.Update(_configPath, root => { root["x"] = 1; return (true, 0); });

        JsonNode.Parse(File.ReadAllText(_configPath))!["x"]!.GetValue<int>().Should().Be(1);
    }

    [Theory]
    [InlineData("fixture-string-not-json {")]
    [InlineData("[1,2,3]")]
    public void NwcSave_NeverOverwritesAnUnparseableOrNonObjectConfig(string original)
    {
        File.WriteAllText(_configPath, original);
        var onboarding = new WalletOnboardingService(_configPath);

        var act = () => onboarding.SaveNwcConnectionString("nostr+walletconnect://fixture-string-wallet");

        act.Should().Throw<Exception>();
        File.ReadAllText(_configPath).Should().Be(original);
    }

    [Fact]
    public void NwcSave_GoesThroughTheCredentialWriter()
    {
        var onboarding = new WalletOnboardingService(_configPath);

        using (CredentialFile.Inject(new CredentialFile.Faults { FailRestrict = true }))
        {
            var act = () => onboarding.SaveNwcConnectionString("nostr+walletconnect://fixture-string-wallet");
            act.Should().Throw<Exception>().WithMessage("*permission*");
        }

        File.Exists(_configPath).Should().BeFalse("a file whose permissions cannot be restricted is not written");
    }

    [Fact]
    public void DefaultConfigCreation_NeverOverwritesAnExistingFile()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");

        _ = new BudgetConfigurationService(_configPath);
        ConfigFile.CreateIfMissing(_configPath, "{}").Should().BeFalse();

        File.ReadAllText(_configPath).Should().Be("fixture-string-not-json {");
    }

    [Fact]
    public void ConcurrentWriters_LoseNoUpdate()
    {
        // Real concurrent read-modify-writes of one config.json through every writer kind: the
        // NWC save, the merchant key store, and plain config updates. Each writer sets its own
        // keys; with no lock, one writer's read-modify-write silently drops the other's.
        const int rounds = 25;
        var onboarding = new WalletOnboardingService(_configPath);
        var start = new ManualResetEventSlim();

        var writers = new List<Task>
        {
            Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < rounds; i++)
                    onboarding.SaveNwcConnectionString($"nostr+walletconnect://fixture-string-{i}");
            }),
            Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < rounds; i++)
                {
                    var plan = new KeyTarget("config", _configPath);
                    MerchantKeyStore.Store(plan, _configPath, Path.Combine(_dir, "account-1.key"), KeyA, null);
                }
            }),
        };
        for (var w = 0; w < 2; w++)
        {
            var writer = w;
            writers.Add(Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < rounds; i++)
                    ConfigFile.Update(_configPath, root => { root[$"w{writer}-{i}"] = i; return (true, 0); });
            }));
        }

        start.Set();
        Task.WaitAll(writers.ToArray());

        var saved = JsonNode.Parse(File.ReadAllText(_configPath))!.AsObject();
        saved["lightningEnableApiKey"]!.GetValue<string>().Should().Be(KeyA);
        saved["wallets"]!["nwcConnectionString"]!.GetValue<string>().Should().Be($"nostr+walletconnect://fixture-string-{rounds - 1}");
        for (var w = 0; w < 2; w++)
            for (var i = 0; i < rounds; i++)
                saved.ContainsKey($"w{w}-{i}").Should().BeTrue($"update w{w}-{i} was lost");
        File.Exists(ConfigFileLock.LockPathFor(_configPath)).Should().BeFalse();
    }

    // ── The key-location rule ────────────────────────────────────────────────────────

    private string KeyFile => Path.Combine(_dir, "account-7.key");

    [Fact]
    public void Plan_EmptySlot_IsTheConfig()
    {
        MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, null).Should().Be(new KeyTarget("config", _configPath));
    }

    [Fact]
    public void Plan_SameKeyInTheSlot_IsTheConfig()
    {
        File.WriteAllText(_configPath, $"{{\"lightningEnableApiKey\":\"{KeyA}\"}}");
        MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, null).Location.Should().Be("config");
    }

    [Fact]
    public void Plan_AnotherAccountsKeyInTheSlot_IsTheKeyFile()
    {
        File.WriteAllText(_configPath, $"{{\"lightningEnableApiKey\":\"{KeyB}\"}}");
        MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, null).Should().Be(new KeyTarget("key_file", KeyFile));
    }

    [Fact]
    public void Plan_AnotherKeyInTheEnvironment_CountsAsAnotherAccount()
    {
        MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, environmentKey: KeyB).Location.Should().Be("key_file");
    }

    [Fact]
    public void Store_ReChecksTheSlotUnderTheLock_AndNeverOverwritesADifferentKey()
    {
        var plan = MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, null);
        plan.Location.Should().Be("config");
        // Between the plan and the write, another process configures a different account.
        File.WriteAllText(_configPath, $"{{\"lightningEnableApiKey\":\"{KeyB}\"}}");

        var stored = MerchantKeyStore.Store(plan, _configPath, KeyFile, KeyA, null);

        stored.Written.Should().BeTrue();
        stored.Location.Should().Be("key_file");
        stored.Active.Should().BeFalse();
        JsonNode.Parse(File.ReadAllText(_configPath))!["lightningEnableApiKey"]!.GetValue<string>().Should().Be(KeyB);
        File.ReadAllText(KeyFile).Trim().Should().Be(KeyA);
        AssertOwnerOnly(KeyFile);
    }

    [Fact]
    public void Store_InTheConfig_IsActiveOnlyWithoutAnEnvironmentOverride()
    {
        var stored = MerchantKeyStore.Store(new KeyTarget("config", _configPath), _configPath, KeyFile, KeyA, null);

        stored.Should().Be(new KeyStorage(true, "config", _configPath, true, null));
        AssertOwnerOnly(_configPath);
    }

    [Fact]
    public void Store_UnparseableConfig_FallsBackToTheKeyFile_WithoutTouchingTheConfig()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");

        var stored = MerchantKeyStore.Store(new KeyTarget("config", _configPath), _configPath, KeyFile, KeyA, null);

        stored.Location.Should().Be("key_file");
        stored.Written.Should().BeTrue();
        File.ReadAllText(_configPath).Should().Be("fixture-string-not-json {");
    }

    [Fact]
    public void Store_NothingWritable_IsNone_WithAReasonAndNoPath()
    {
        File.WriteAllText(_configPath, "fixture-string-not-json {");
        Directory.CreateDirectory(KeyFile);

        var stored = MerchantKeyStore.Store(new KeyTarget("config", _configPath), _configPath, KeyFile, KeyA, null);

        stored.Written.Should().BeFalse();
        stored.Location.Should().Be("none");
        stored.Path.Should().BeNull();
        stored.Active.Should().BeFalse();
        stored.Error.Should().NotBeNullOrWhiteSpace().And.NotContain(KeyA);
    }

    [Fact]
    public void Store_RotatedKey_ReplacesOnlyThisClaimsOwnEarlierKey()
    {
        var oldHash = MerchantKeyStore.KeySha256(KeyB);
        File.WriteAllText(_configPath, $"{{\"lightningEnableApiKey\":\"{KeyB}\"}}");

        var plan = MerchantKeyStore.Plan(_configPath, KeyFile, KeyA, null, replaceableKeySha256: oldHash);
        var stored = MerchantKeyStore.Store(plan, _configPath, KeyFile, KeyA, null, replaceableKeySha256: oldHash);

        stored.Location.Should().Be("config");
        stored.ReplacedRotatedKey.Should().BeTrue();
        JsonNode.Parse(File.ReadAllText(_configPath))!["lightningEnableApiKey"]!.GetValue<string>().Should().Be(KeyA);

        // A different account's key is never "this claim's earlier key".
        var other = MerchantKeyStore.Plan(_configPath, KeyFile, KeyB + "x", null,
            replaceableKeySha256: MerchantKeyStore.KeySha256("fixture-string-unrelated"));
        other.Location.Should().Be("key_file");
    }

    [Fact]
    public void KeyStorageJson_HasExactlyTheContractFields()
    {
        using var doc = Contract();
        var spec = doc.RootElement.GetProperty("apiKeyStorage");
        var fields = spec.GetProperty("fields").EnumerateArray().Select(e => e.GetString()).ToList();
        var extra = spec.GetProperty("sellUrlExtraFields").EnumerateArray().Select(e => e.GetString()).ToList();
        var storage = new KeyStorage(true, "config", _configPath, true, null);

        MerchantKeyStore.ToJson(storage, false).Select(p => p.Key).Should().BeEquivalentTo(fields);
        MerchantKeyStore.ToJson(storage, true).Select(p => p.Key).Should().BeEquivalentTo(fields.Concat(extra));
        MerchantKeyStore.ToJson(storage, false)["host"]!.GetValue<string>().Should().Be(spec.GetProperty("host").GetString());
        spec.GetProperty("locations").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("config", "key_file", "none");
    }

    [Fact]
    public void KeyFileNames_FollowTheSharedPattern()
    {
        using var doc = Contract();
        var files = doc.RootElement.GetProperty("keyFiles");

        Path.GetFileName(MerchantKeyStore.ClaimKeyFile(_configPath, "claimed-api"))
            .Should().Be(files.GetProperty("claim").GetString()!.Replace("{proxyId}", "claimed-api"));
        Path.GetFileName(MerchantKeyStore.AccountKeyFile(_configPath, "42"))
            .Should().Be(files.GetProperty("account").GetString()!.Replace("{merchantId}", "42"));
        Path.GetFileName(MerchantKeyStore.AccountKeyFile(_configPath, "Merch_1/../x")).Should().Be("account-merch-1----x.key");
        Path.GetDirectoryName(MerchantKeyStore.AccountKeyFile(_configPath, "42")).Should().Be(_dir);
        doc.RootElement.GetProperty("configKey").GetString().Should().Be(MerchantKeyStore.ConfigKey);
    }

    // ── Preflight ────────────────────────────────────────────────────────────────────

    private static Func<string, string?> Env(params (string Name, string Value)[] values)
    {
        var map = values.ToDictionary(v => v.Name, v => (string?)v.Value);
        return name => map.TryGetValue(name, out var v) ? v : null;
    }

    [Theory]
    [InlineData("LIGHTNING_ENABLE_CONTAINER", "1")]
    [InlineData("LIGHTNING_ENABLE_HOSTED", "1")]
    [InlineData("LIGHTNING_ENABLE_HOSTED", "true")]
    public void Preflight_ContainerOrHosted_WithoutPersistentStorage_IsNotDurable(string name, string value)
    {
        using var doc = Contract();
        var env = doc.RootElement.GetProperty("environment");
        new[] { env.GetProperty("container").GetString(), env.GetProperty("hosted").GetString() }.Should().Contain(name);

        var refusal = CredentialPreflight.Check(Env((name, value)), _dir);

        refusal!.Error.Should().Be(doc.RootElement.GetProperty("preflight").GetProperty("notDurable").GetString());
        refusal.Message.Should().Contain(env.GetProperty("persistentStorage").GetString()).And.Contain(_dir);
        FilesInDir().Should().BeEmpty();
    }

    [Fact]
    public void Preflight_PersistentStorageDeclared_Proceeds()
    {
        CredentialPreflight.Check(
            Env(("LIGHTNING_ENABLE_CONTAINER", "1"), ("LIGHTNING_ENABLE_PERSISTENT_STORAGE", "1")), _dir)
            .Should().BeNull();
    }

    [Fact]
    public void Preflight_UnwritableDirectory_IsNotWritable()
    {
        var blocked = Path.Combine(_dir, "occupied");
        File.WriteAllText(blocked, "fixture-string-a-file-not-a-directory");

        var refusal = CredentialPreflight.Check(Env(), _dir, Path.Combine(blocked, "claim"));

        refusal!.Error.Should().Be("storage_not_writable");
        refusal.Directory.Should().Be(Path.Combine(blocked, "claim"));
    }

    [Fact]
    public void Preflight_PermissionFailure_IsNotWritable()
    {
        using (CredentialFile.Inject(new CredentialFile.Faults { FailRestrict = true }))
        {
            CredentialPreflight.Check(Env(), _dir)!.Error.Should().Be("storage_not_writable");
        }
        FilesInDir().Should().BeEmpty();
    }

    [Fact]
    public void Preflight_ProbeLeavesNothingBehind_AndNeverTouchesAnExistingFile()
    {
        File.WriteAllText(_configPath, "{\"keep\":true}");
        var before = File.GetLastWriteTimeUtc(_configPath);

        CredentialPreflight.Check(Env(), _dir).Should().BeNull();

        FilesInDir().Should().Equal("config.json");
        File.ReadAllText(_configPath).Should().Be("{\"keep\":true}");
        File.GetLastWriteTimeUtc(_configPath).Should().Be(before);
    }

    [Fact]
    public void PreflightJson_CarriesTheContractFields()
    {
        using var doc = Contract();
        var spec = doc.RootElement.GetProperty("preflight");

        var json = CredentialPreflight.ToJson(new PreflightRefusal("storage_not_durable", "msg", _dir), "sell_url");

        json["success"]!.GetValue<bool>().Should().BeFalse();
        json["error"]!.GetValue<string>().Should().Be("storage_not_durable");
        json["stage"]!.GetValue<string>().Should().Be(spec.GetProperty("stage").GetString());
        json["paid"]!.GetValue<bool>().Should().Be(spec.GetProperty("paid").GetBoolean());
        json["retryable"]!.GetValue<bool>().Should().Be(spec.GetProperty("retryable").GetBoolean());
        json["message"]!.GetValue<string>().Should().Be("msg");
        json["action"]!.GetValue<string>().Should().Be("sell_url");
    }

    // ── The redactor ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Redactor_ReplacesTheLiteralValue_AndItsJsonEscapedForms()
    {
        // Shaped so the pattern scrub would never catch it, with characters JSON escapes.
        var key = "fixture+string&value<" + Guid.NewGuid().ToString("N");
        var redactor = new SecretRedactor();
        redactor.Add(key);

        var json = JsonSerializer.Serialize(new { nested = new { text = "the key is " + key } });
        var redacted = redactor.Redact(json + " / " + key);

        redacted.Should().NotContain(key);
        redacted.Should().NotContain(JsonSerializer.Serialize(key).Trim('"'));
        redacted.Should().Contain(SecretRedactor.Marker);
        redactor.Redact(null).Should().BeEmpty();
    }

    [Fact]
    public void Store_JoinedError_PassesThePatternScrub()
    {
        var dir = Path.Combine(Path.GetTempPath(), "le-scrub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var config = Path.Combine(dir, "config.json");
            var keyFile = MerchantKeyStore.AccountKeyFile(config, "1");
            var token = "Bearer " + "fixture-string-bearer-value";
            KeyStorage stored;
            using (CredentialFile.Inject(new CredentialFile.Faults { WriteException = new IOException("refused " + token) }))
            {
                stored = MerchantKeyStore.Store(MerchantKeyStore.Plan(config, keyFile, "fixture-string-k", null),
                    config, keyFile, "fixture-string-k", null);
            }
            stored.Written.Should().BeFalse();
            stored.Error.Should().StartWith("config: ").And.Contain("; key file: ").And.Contain("[REDACTED]");
            stored.Error.Should().NotContain("fixture-string-bearer-value");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
