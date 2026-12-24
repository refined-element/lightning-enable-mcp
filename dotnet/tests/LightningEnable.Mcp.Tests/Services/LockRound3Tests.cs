using FluentAssertions;
using LightningEnable.Mcp.Services;
using LightningEnable.Mcp.Tests.Tools;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// Round 3 of the lock protocol (<c>shared/credential-boundary.json</c> <c>claimLock</c> and
/// <c>lock</c>): the claim-lock heartbeat keeps a live holder from being judged stale, a dead
/// holder is still taken over, and leftover <c>.stale-*</c> files are removed on a later acquire.
/// Short timings stand in for the contract's 600 s / 60 s.
/// </summary>
public sealed class LockRound3Tests : IDisposable
{
    private readonly string _dir;
    private readonly string _statePath;

    public LockRound3Tests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "le-lock3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _statePath = Path.Combine(_dir, "sell-0123456789abcdef.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // Round 4: wide enough that thread-pool delay under full-suite load cannot fail the live-holder
    // test (a beat would have to be late by more than Stale - Beat = 2.6 s).
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(400);

    [Fact]
    public void TheContractSetsTheHeartbeat()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SharedFixture.Path("credential-boundary.json")));
        var seconds = doc.RootElement.GetProperty("claimLock").GetProperty("heartbeatSeconds").GetInt32();
        ClaimLock.Heartbeat.Should().Be(TimeSpan.FromSeconds(seconds));
        ClaimLock.Heartbeat.Should().BeLessThan(ClaimLock.StaleAfter);
    }

    [Fact]
    public async Task ALiveHolder_KeptLongerThanTheStaleLimit_IsNotTakenOver()
    {
        var lockPath = ClaimLock.LockPathFor(_statePath);
        using var held = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(1), CancellationToken.None, Stale, Beat);
        var holderContent = File.ReadAllText(lockPath);

        // The second caller waits for twice the stale limit: without a heartbeat it would take over.
        var act = () => ClaimLock.AcquireAsync(_statePath, Stale * 2, CancellationToken.None, Stale, Beat);

        await act.Should().ThrowAsync<ConfigLockTimeoutException>();
        File.ReadAllText(lockPath).Should().Be(holderContent, "the live holder still owns its lock");
    }

    [Fact]
    public async Task AHeartbeat_KeepsRefreshing_AfterAReaderHeldTheFile()
    {
        // A waiter reading the lock file blocks the refresh for a moment (a sharing violation on
        // Windows). The holder must keep its heartbeat, not stop it for good.
        var lockPath = ClaimLock.LockPathFor(_statePath);
        using var held = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(1), CancellationToken.None,
            Stale, TimeSpan.FromMilliseconds(100));
        using (new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Task.Delay(600); // several beats fail while the reader holds the file
        }
        var before = File.GetLastWriteTimeUtc(lockPath);
        await Task.Delay(800);

        File.GetLastWriteTimeUtc(lockPath).Should().BeAfter(before, "the heartbeat resumed once the reader let go");
    }

    [Fact]
    public async Task ADeadHolder_IsTakenOver()
    {
        var lockPath = ClaimLock.LockPathFor(_statePath);
        File.WriteAllText(lockPath, "fixture-string-left-by-a-stopped-process");
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow - Stale - TimeSpan.FromSeconds(1));

        using var taken = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(3), CancellationToken.None, Stale, Beat);

        File.ReadAllText(lockPath).Should().NotContain("stopped-process");
    }

    [Fact]
    public async Task TheHolderStopsRefreshing_OnRelease_AndOnCancellation()
    {
        var lockPath = ClaimLock.LockPathFor(_statePath);

        // Release: the lock is gone and nothing recreates or touches it.
        var released = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(1), CancellationToken.None, Stale, Beat);
        released.Dispose();
        await Task.Delay(Beat * 3);
        File.Exists(lockPath).Should().BeFalse();

        // Cancellation: the holder stops refreshing, so the lock goes stale and is taken over.
        using var cts = new CancellationTokenSource();
        using var abandoned = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(1), cts.Token, Stale, Beat);
        cts.Cancel();
        var content = File.ReadAllText(lockPath);
        using var next = await ClaimLock.AcquireAsync(_statePath, TimeSpan.FromSeconds(10), CancellationToken.None, Stale, Beat);
        File.ReadAllText(lockPath).Should().NotBe(content, "a holder that stopped refreshing goes stale");
    }

    [Fact]
    public void LeftoverStaleFiles_OlderThanTheStaleLimit_AreRemovedAfterATakeover_NeverOnAnOrdinaryAcquire()
    {
        var configPath = Path.Combine(_dir, "config.json");
        var lockPath = ConfigFileLock.LockPathFor(configPath);
        var old = lockPath + ".stale-" + Guid.NewGuid().ToString("N");
        var fresh = lockPath + ".stale-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(old, "fixture-string-old-leftover");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - ConfigFileLock.StaleAfter - TimeSpan.FromSeconds(5));
        File.WriteAllText(fresh, "fixture-string-a-takeover-in-progress");
        var unrelated = Path.Combine(_dir, "other.lock.stale-abc");
        File.WriteAllText(unrelated, "fixture-string-not-ours");
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow - ConfigFileLock.StaleAfter - TimeSpan.FromSeconds(5));

        // An ordinary acquire does not list the directory (round 4, item 5e).
        using (ConfigFileLock.Acquire(configPath)) { }
        File.Exists(old).Should().BeTrue("only a takeover cleans up");

        // A dead holder's lock: the takeover removes the old leftovers.
        File.WriteAllText(lockPath, "fixture-string-left-by-a-stopped-process");
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow - ConfigFileLock.StaleAfter - TimeSpan.FromSeconds(5));
        using (ConfigFileLock.Acquire(configPath)) { }

        File.Exists(old).Should().BeFalse("a leftover past the stale limit is removed after a takeover");
        File.Exists(fresh).Should().BeTrue("a recent one may still be in a takeover");
        File.Exists(unrelated).Should().BeTrue("only this lock's leftovers are touched");
    }
}
