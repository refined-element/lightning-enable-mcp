using System.Globalization;
using System.Text;
using FluentAssertions;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Tests.Tools;

/// <summary>
/// Cross-port vector for the pending-renewal file name: the Python suite
/// (<c>tests/test_renew_subscription.py</c>, <c>test_cross_port_file_name_vector</c>) asserts the
/// same names, so a credential saved by one port is found by the other. Also the credential
/// expiry read from the macaroon (parity: Python <c>TestMacaroonExpiry</c>) and the directory
/// listing outcomes (parity: Python <c>TestUnreadableDirectory</c>).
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

    /// <summary>
    /// A V1 macaroon in the layout the API's Macaroons.Net library serializes: packets of a
    /// 4-hex-digit length, "key value", and a newline, base64url without padding. Built at run
    /// time from fixture values (a 0x0a byte inside the identifier proves the parser goes by
    /// length, not by newline). Same builder as the Python port's <c>_macaroon_with_expiry</c>.
    /// </summary>
    internal static string MacaroonWithExpiry(params long[] expires) => BuildMacaroon(expires.Select(e =>
        "expires = " + e.ToString(CultureInfo.InvariantCulture)).ToArray(), urlSafe: true);

    internal static string BuildMacaroon(string[] extraCaveats, bool urlSafe)
    {
        using var ms = new MemoryStream();
        void Packet(string key, byte[] value)
        {
            var len = 4 + key.Length + 1 + value.Length + 1;
            ms.Write(Encoding.ASCII.GetBytes(len.ToString("x4", CultureInfo.InvariantCulture) + key + " "));
            ms.Write(value);
            ms.WriteByte((byte)'\n');
        }

        Packet("location", Encoding.UTF8.GetBytes("https://api.example.test"));
        Packet("identifier", new byte[] { 0, 0, 0x0a, 1, 2, 3, 0x0a, 4, 5, 6, 7, 8 });
        Packet("cid", Encoding.UTF8.GetBytes("services = fixture:0"));
        foreach (var caveat in extraCaveats) Packet("cid", Encoding.UTF8.GetBytes(caveat));
        Packet("signature", new byte[32]);
        var b64 = Convert.ToBase64String(ms.ToArray());
        return urlSafe ? b64.TrimEnd('=').Replace('+', '-').Replace('/', '_') : b64;
    }

    [Fact]
    public void MacaroonExpiry_ReadsTheExpiresCaveat_Base64Url()
    {
        PendingRenewalStore.MacaroonExpiry(MacaroonWithExpiry(1_800_000_000))
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    }

    [Fact]
    public void MacaroonExpiry_ReadsTheExpiresCaveat_StandardBase64WithPadding()
    {
        PendingRenewalStore.MacaroonExpiry(BuildMacaroon(new[] { "expires = 1800000000" }, urlSafe: false))
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    }

    [Fact]
    public void MacaroonExpiry_SeveralExpiresCaveats_TheEarliestWins()
    {
        PendingRenewalStore.MacaroonExpiry(MacaroonWithExpiry(1_900_000_000, 1_800_000_000))
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    }

    [Theory]
    [InlineData("fixture-string-macaroon")]
    [InlineData("")]
    [InlineData("!!!not-base64!!!")]
    public void MacaroonExpiry_NotAMacaroon_IsNull(string macaroon)
    {
        PendingRenewalStore.MacaroonExpiry(macaroon).Should().BeNull();
    }

    [Theory]
    [InlineData("expires = soon")]
    [InlineData("expires = -5")]
    [InlineData("expires = 99999999999999999999")]
    public void MacaroonExpiry_MalformedExpiresValue_IsNull(string caveat)
    {
        PendingRenewalStore.MacaroonExpiry(BuildMacaroon(new[] { caveat }, urlSafe: true)).Should().BeNull();
    }

    [Fact]
    public void MacaroonExpiry_NoExpiresCaveat_IsNull()
    {
        PendingRenewalStore.MacaroonExpiry(MacaroonWithExpiry()).Should().BeNull();
    }

    [Fact]
    public void DeriveExpiry_NoReadableExpiry_FallsBackToThirtyDaysAfterSaving()
    {
        var savedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        PendingRenewalStore.DeriveExpiry("fixture-string-macaroon", savedAt).Should().Be(savedAt.AddDays(30));
        PendingRenewalStore.DeriveExpiry(MacaroonWithExpiry(1_800_000_000), savedAt)
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    }

    [Fact]
    public void IsExpired_OnlyAfterTheExpiryPlusAnHour()
    {
        var expiresAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        PendingRenewalStore.IsExpired(expiresAt, expiresAt.AddMinutes(59)).Should().BeFalse();
        PendingRenewalStore.IsExpired(expiresAt, expiresAt.AddMinutes(61)).Should().BeTrue();
    }

    // ----- A directory that exists but cannot be listed is never "absent" -----

    private const string Key = "fixture-string-vector-key";
    private const string Url = "https://api.example.test/api/merchant/subscription/renew";

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "le-renew-store-" + Guid.NewGuid().ToString("N"));

    private static PendingLoad LoadWithLister(string directory, Func<string, IEnumerable<string>> lister)
    {
        PendingRenewalStore.Seams.Value = new PendingRenewalSeams { ListDirectory = lister };
        try
        {
            return PendingRenewalStore.Load(directory, Key, Url);
        }
        finally
        {
            PendingRenewalStore.Seams.Value = null;
        }
    }

    [Fact]
    public void Load_DirectoryListingDenied_IsUnusable_NamesTheDirectory()
    {
        var dir = TempDir();
        var load = LoadWithLister(dir, _ => throw new UnauthorizedAccessException("fixture denied"));

        load.State.Should().Be(PendingLoadState.Unusable);
        load.UnusablePath.Should().Be(dir);
        load.UnusableIsDirectory.Should().BeTrue();
        load.UnusableReason.Should().Contain("permission");
    }

    [Fact]
    public void Load_DirectoryListingFailsWithIoError_IsUnusable()
    {
        var dir = TempDir();
        var load = LoadWithLister(dir, _ => throw new IOException("fixture io failure"));

        load.State.Should().Be(PendingLoadState.Unusable);
        load.UnusablePath.Should().Be(dir);
        load.UnusableIsDirectory.Should().BeTrue();
    }

    [Fact]
    public void Load_DirectoryDoesNotExist_IsAbsent()
    {
        var dir = TempDir();
        PendingRenewalStore.Load(dir, Key, Url).State.Should().Be(PendingLoadState.Absent);
        LoadWithLister(dir, _ => throw new DirectoryNotFoundException("fixture missing")).State
            .Should().Be(PendingLoadState.Absent);
    }

    [Fact]
    public void Load_ReadableDirectoryWithNoMatchingFiles_IsAbsent()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "renew-0000000000000000.json"), "fixture-string-other-key-file");
            PendingRenewalStore.Load(dir, Key, Url).State.Should().Be(PendingLoadState.Absent);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_DirectoryWithNoPermissions_IsUnusable_OnPosix()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX modes only; the seam tests above cover Windows
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        try
        {
            File.SetUnixFileMode(dir, UnixFileMode.None);
            if (CanList(dir)) return; // running as root: modes are not enforced
            var load = PendingRenewalStore.Load(dir, Key, Url);

            load.State.Should().Be(PendingLoadState.Unusable);
            load.UnusablePath.Should().Be(dir);
            load.UnusableIsDirectory.Should().BeTrue();
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, recursive: true);
        }
    }

    private static bool CanList(string dir)
    {
        try { _ = Directory.EnumerateFileSystemEntries(dir).ToArray(); return true; }
        catch { return false; }
    }
}
