using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightningEnable.Mcp.Tools;

namespace LightningEnable.Mcp.Services;

// Credential storage for the tools that create a merchant API key
// (create_lightning_enable_account, l402_producer action=sell_url) and for every other writer
// of config.json. The contract both ports implement is shared/credential-boundary.json and the
// Vault spec "MCP credential boundary". This is transcript hygiene: a key kept out of tool
// results is still readable by anything running as the same OS user.

/// <summary>
/// Reads the environment variables the credential boundary depends on. Tests replace the whole
/// environment for one async flow with <see cref="Use"/>, so a key set on the machine running
/// the tests can never leak into them.
/// </summary>
internal static class CredentialEnvironment
{
    public const string Container = "LIGHTNING_ENABLE_CONTAINER";
    public const string Hosted = "LIGHTNING_ENABLE_HOSTED";
    public const string PersistentStorage = "LIGHTNING_ENABLE_PERSISTENT_STORAGE";
    public const string ApiKey = "LIGHTNING_ENABLE_API_KEY";

    private static readonly AsyncLocal<IReadOnlyDictionary<string, string?>?> Override = new();

    public static string? Get(string name)
    {
        var values = Override.Value;
        if (values != null) return values.TryGetValue(name, out var v) ? v : null;
        return Environment.GetEnvironmentVariable(name);
    }

    /// <summary>Replaces the whole environment for the current async flow until disposed.</summary>
    public static IDisposable Use(IReadOnlyDictionary<string, string?> values)
    {
        var previous = Override.Value;
        Override.Value = values;
        return new Restore(() => Override.Value = previous);
    }

    /// <summary>An API key value that is set and expanded (not a literal <c>${...}</c>), else null.</summary>
    public static string? UsableValue(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || raw.StartsWith("${", StringComparison.Ordinal) ? null : raw;

    private sealed class Restore(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }
}

/// <summary>A credential file could not be written; the target was left as it was.</summary>
internal sealed class CredentialWriteException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// The one writer for every file that can hold a credential (config.json, key files, the NWC
/// connection string save, the sell_url claim state): a temporary file in the same directory,
/// restricted to the owner BEFORE any content goes in, written, flushed to disk, renamed over
/// the target, then read back and compared. Any failure, including a failure to restrict
/// permissions, throws <see cref="CredentialWriteException"/> and leaves the target untouched.
/// </summary>
internal static class CredentialFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Fault injection for tests; flows with the async call that set it.</summary>
    internal sealed class Faults
    {
        public bool FailRestrict { get; init; }
        public Exception? WriteException { get; init; }
        public bool CorruptReadBack { get; init; }

        /// <summary>Which files the faults hit (the target path, or the probe path); null = all.</summary>
        public Func<string, bool>? AppliesTo { get; init; }
    }

    private static Faults? FaultsFor(string path)
    {
        var faults = Injected.Value;
        return faults != null && (faults.AppliesTo == null || faults.AppliesTo(path)) ? faults : null;
    }

    private static readonly AsyncLocal<Faults?> Injected = new();

    internal static IDisposable Inject(Faults faults)
    {
        var previous = Injected.Value;
        Injected.Value = faults;
        return new Undo(() => Injected.Value = previous);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }

    /// <summary>Writes <paramref name="contents"/> to <paramref name="path"/>, owner-only, atomically.</summary>
    public static void Write(string path, string contents) => Write(path, contents, Prepare(path));

    /// <summary>
    /// The first half of <see cref="Write(string, string)"/>: creates the empty, owner-only temporary
    /// file beside <paramref name="path"/> (on Windows restricting it runs icacls, tens of
    /// milliseconds). Done before the config lock is taken so the lock is held only for the read,
    /// the write and the rename. Hand the result to <see cref="Write(string, string, PreparedFile)"/>,
    /// or dispose it to remove the file.
    /// </summary>
    public static PreparedFile Prepare(string path)
    {
        var target = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(target)!;
        string? temp = null;
        try
        {
            EnsureDirectory(directory);
            temp = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
            CreateRestricted(temp, FaultsFor(target));
            return new PreparedFile(temp);
        }
        catch (CredentialWriteException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            throw new CredentialWriteException(ex.Message, ex);
        }
    }

    /// <summary>An owner-only temporary file made by <see cref="Prepare"/>; removed on dispose unless used.</summary>
    internal sealed class PreparedFile(string path) : IDisposable
    {
        private string? _path = path;
        public string Take() => Interlocked.Exchange(ref _path, null) ?? throw new InvalidOperationException("already used");
        public void Dispose() => TryDelete(Interlocked.Exchange(ref _path, null));
    }

    /// <summary>Writes <paramref name="contents"/> through a file made by <see cref="Prepare"/>.</summary>
    public static void Write(string path, string contents, PreparedFile prepared)
    {
        var target = Path.GetFullPath(path);
        string? temp = null;
        try
        {
            temp = prepared.Take();
            var faults = FaultsFor(target);
            WriteDurably(temp, contents, faults);
            MoveOver(temp, target);
            temp = null;
        }
        catch (CredentialWriteException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            throw new CredentialWriteException(ex.Message, ex);
        }

        string readBack;
        try
        {
            readBack = File.ReadAllText(target, Utf8);
        }
        catch (Exception ex)
        {
            throw new CredentialWriteException($"The file was written but could not be read back: {ex.Message}", ex);
        }
        if (FaultsFor(target)?.CorruptReadBack == true || !string.Equals(readBack, contents, StringComparison.Ordinal))
        {
            throw new CredentialWriteException("The file did not read back as written.");
        }
    }

    /// <summary>
    /// Proves a credential file can be created in <paramref name="directory"/>: a uniquely named
    /// probe is created, restricted, written, flushed and deleted. Never touches an existing file.
    /// </summary>
    public static void ProbeDirectory(string directory)
    {
        string? probe = null; // set only once this call created the file, so only that is removed
        try
        {
            EnsureDirectory(directory);
            var candidate = Path.Combine(directory, $".le-write-probe-{Guid.NewGuid():N}.tmp");
            var faults = FaultsFor(candidate);
            CreateRestricted(candidate, faults);
            probe = candidate;
            var contents = "probe " + Guid.NewGuid().ToString("N");
            WriteDurably(probe, contents, faults);
            var readBack = File.ReadAllText(probe, Utf8);
            if (faults?.CorruptReadBack == true || !string.Equals(readBack, contents, StringComparison.Ordinal))
                throw new CredentialWriteException("The probe file did not read back as written.");
        }
        catch (CredentialWriteException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CredentialWriteException(ex.Message, ex);
        }
        finally
        {
            TryDelete(probe);
        }
    }

    internal static void EnsureDirectory(string directory)
    {
        if (Directory.Exists(directory)) return;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Creates the file empty and owner-only; nothing secret is in it yet.</summary>
    private static void CreateRestricted(string path, Faults? faults)
    {
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        }
        else
        {
            using (new FileStream(path, new FileStreamOptions
                   {
                       Mode = FileMode.CreateNew,
                       Access = FileAccess.Write,
                       Share = FileShare.None,
                       UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                   })) { }
        }

        string? error = null;
        var restricted = faults?.FailRestrict != true
                         && BudgetConfigurationService.TryRestrictFilePermissions(path, out error);
        if (!restricted)
        {
            TryDelete(path);
            throw new CredentialWriteException(
                "The file's permissions could not be restricted to the current user, so nothing was written"
                + (string.IsNullOrEmpty(error) ? "." : $" ({error})."));
        }
    }

    private static void WriteDurably(string path, string contents, Faults? faults)
    {
        if (faults?.WriteException is { } fault) throw fault;
        using var stream = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.None);
        var bytes = Utf8.GetBytes(contents);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Renames the temporary file over the target. On Windows a target open elsewhere (an editor,
    /// an antivirus scan) refuses the rename for a moment, so it is retried for about a second
    /// (20 tries, 50 ms apart, as in the Python port) before it is a failure.
    /// </summary>
    private static void MoveOver(string temp, string target)
    {
        const int attempts = 20;
        for (var i = 1; ; i++)
        {
            try
            {
                File.Move(temp, target, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && i < attempts && OperatingSystem.IsWindows() && File.Exists(target))
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void TryDelete(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); } catch { /* best effort */ }
    }
}

/// <summary>The config lock could not be taken in time.</summary>
internal sealed class ConfigLockTimeoutException(string message) : TimeoutException(message);

/// <summary>
/// The cross-process lock-file protocol shared with the Python port (contract <c>lock</c> and
/// <c>claimLock</c>). Acquire: exclusive creation (<see cref="FileMode.CreateNew"/>, O_CREAT|O_EXCL)
/// of the lock file, holding a unique token. Busy: wait 10-40 ms (jittered), checking the deadline
/// on every iteration. Stale: a lock FILE whose last write is older than the stale limit (a missing
/// file is never stale). It is taken over only by the holder of the takeover guard
/// <c>{lock}.takeover</c> (created exclusively, like the lock): under the guard the taker judges the
/// lock again (still stale, still the exact bytes it read), renames it to
/// <c>{lock}.stale-{32 hex}</c>, checks the renamed file is the one judged stale, then deletes it.
/// Without the guard, a taker delayed after judging could rename a FRESH lock another taker had
/// just created, leaving the path empty for a third waiter while the fresh holder is still inside
/// (CI, Linux, round 7). A guard older than <see cref="GuardStaleAfter"/> was left by a taker that
/// stopped and is itself taken over the same way. Release: delete the lock only while its content
/// is exactly what this holder wrote.
/// A lock that cannot be created for a reason other than being held (permission, a directory in
/// its place) is reported as such, never as "another process".
/// </summary>
internal static class FileLock
{
    private static readonly AsyncLocal<Action<string>?> BeforeTakeover = new();
    private static readonly AsyncLocal<Action<string>?> AfterTakeoverRename = new();

    /// <summary>A takeover guard older than this was left by a taker that stopped mid-takeover.</summary>
    internal static readonly TimeSpan GuardStaleAfter = TimeSpan.FromSeconds(10);

    /// <summary>The takeover guard beside a lock file.</summary>
    internal static string GuardPathFor(string lockPath) => lockPath + ".takeover";

    /// <summary>Test seam: runs after the takeover rename succeeded, before the renamed file is checked.</summary>
    internal static IDisposable InjectAfterStaleRename(Action<string> hook)
    {
        var previous = AfterTakeoverRename.Value;
        AfterTakeoverRename.Value = hook;
        return new Reset(() => AfterTakeoverRename.Value = previous);
    }

    /// <summary>Test seam: runs after a lock is judged stale, before the takeover rename.</summary>
    internal static IDisposable InjectBeforeStaleTakeover(Action<string> hook)
    {
        var previous = BeforeTakeover.Value;
        BeforeTakeover.Value = hook;
        return new Reset(() => BeforeTakeover.Value = previous);
    }

    private sealed class Reset(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }

    /// <summary>How long a create refused with "access denied" may last before it is a permission problem.</summary>
    private static readonly TimeSpan PermissionGrace = TimeSpan.FromSeconds(1);

    /// <summary>True only for an existing lock FILE last written longer ago than <paramref name="staleAfter"/>.</summary>
    public static bool IsStale(string lockPath, TimeSpan staleAfter)
    {
        try
        {
            var info = new FileInfo(lockPath);
            if (!info.Exists) return false;
            var written = info.LastWriteTimeUtc;
            // .NET reports 1601-01-01 for a file that vanished between the two reads.
            if (written.Year < 1700) return false;
            return DateTime.UtcNow - written > staleAfter;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Blocking acquire (the config lock). A busy lock is polled every 1-2 ms: config writes hold
    /// the lock for tens of milliseconds and a holder that writes again re-takes it within a
    /// fraction of a millisecond of releasing it, so a waiter that sleeps 10-40 ms (on Windows the
    /// default timer rounds every sleep up to about 15.6 ms) almost never sees the lock free and
    /// can starve for seconds. While waiting on Windows the timer resolution is raised to 1 ms.
    /// </summary>
    public static IDisposable Acquire(string lockPath, TimeSpan timeout, TimeSpan staleAfter, Func<string> busyMessage)
    {
        var attempt = new Attempt(lockPath, staleAfter);
        if (attempt.TryOnce() is { } first) return first;
        var clock = Stopwatch.StartNew();
        using var resolution = FineTimer.Begin();
        while (true)
        {
            var wait = NextWait(clock.Elapsed, timeout, FinePollMs) ?? throw new ConfigLockTimeoutException(busyMessage());
            Thread.Sleep(wait);
            if (attempt.TryOnce() is { } handle) return handle;
        }
    }

    private static readonly (int Min, int Max) FinePollMs = (1, 3);
    private static readonly (int Min, int Max) CoarsePollMs = (10, 41);

    /// <summary>Raises the Windows timer resolution to 1 ms for the lifetime of the handle (no-op elsewhere).</summary>
    private static class FineTimer
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint period);

        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint period);

        public static IDisposable? Begin()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                return timeBeginPeriod(1) == 0 ? new Reset(() => timeEndPeriod(1)) : null;
            }
            catch
            {
                return null; // no winmm: the default timer only makes waits coarser
            }
        }
    }

    /// <param name="heartbeat">
    /// When set, the holder refreshes the lock file's modification time this often while it holds
    /// the lock (contract <c>claimLock.heartbeatSeconds</c>), so a live holder is never judged stale.
    /// Refreshing stops on release, on the first failure (the file is gone or no longer this
    /// holder's) and when <paramref name="cancellationToken"/> is cancelled.
    /// </param>
    public static async Task<IDisposable> AcquireAsync(string lockPath, TimeSpan timeout, TimeSpan staleAfter,
        Func<string> busyMessage, CancellationToken cancellationToken, TimeSpan? heartbeat = null)
    {
        var attempt = new Attempt(lockPath, staleAfter, heartbeat, cancellationToken);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt.TryOnce() is { } handle) return handle;
            var wait = NextWait(clock.Elapsed, timeout, CoarsePollMs) ?? throw new ConfigLockTimeoutException(busyMessage());
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The next sleep (jittered in <paramref name="poll"/>, never past the deadline), or null when the deadline has passed.</summary>
    private static TimeSpan? NextWait(TimeSpan elapsed, TimeSpan timeout, (int Min, int Max) poll)
    {
        var remaining = timeout - elapsed;
        if (remaining <= TimeSpan.Zero) return null;
        var jittered = TimeSpan.FromMilliseconds(Random.Shared.Next(poll.Min, poll.Max));
        return jittered < remaining ? jittered : remaining;
    }

    private sealed class Attempt(string lockPath, TimeSpan staleAfter, TimeSpan? heartbeat = null,
        CancellationToken heartbeatCancellation = default)
    {
        private readonly string _content =
            $"{{\"pid\":{Environment.ProcessId},\"token\":\"{Guid.NewGuid():N}\",\"createdAt\":\""
            + DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) + "\"}";
        private Stopwatch? _deniedSince;

        public IDisposable? TryOnce()
        {
            var directory = Path.GetDirectoryName(lockPath)!;
            if (Directory.Exists(lockPath))
                throw CannotCreate(directory, "a directory is in the lock file's place");
            try
            {
                using (var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(_content);
                    stream.Write(bytes, 0, bytes.Length);
                }
                return new Handle(lockPath, _content, heartbeat, heartbeatCancellation);
            }
            catch (UnauthorizedAccessException) when (!File.Exists(lockPath))
            {
                // No lock file, yet creation is refused. On Windows a lock being deleted gives the
                // same answer for a moment; past the grace (at once on POSIX) it is a permission problem.
                _deniedSince ??= Stopwatch.StartNew();
                if (!OperatingSystem.IsWindows() || _deniedSince.Elapsed >= PermissionGrace)
                    throw CannotCreate(directory, "permission denied");
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                throw CannotCreate(directory, "the directory does not exist");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _deniedSince = null;
                TakeOverIfStale();
                return null;
            }
        }

        /// <summary>
        /// Removes <c>{lock}.stale-*</c> files a takeover left behind (it could not delete them at
        /// the time) once they are older than the stale limit. Best effort. Runs only after a
        /// takeover, before this caller holds the lock, so an ordinary acquire never lists the
        /// directory and no holder waits on the listing.
        /// </summary>
        private void RemoveOldStaleFiles()
        {
            try
            {
                var directory = Path.GetDirectoryName(lockPath)!;
                foreach (var leftover in Directory.EnumerateFiles(directory, Path.GetFileName(lockPath) + ".stale-*"))
                {
                    if (IsStale(leftover, staleAfter))
                    {
                        try { File.Delete(leftover); } catch { /* next acquire tries again */ }
                    }
                }
            }
            catch
            {
                // Listing failed: nothing depends on the cleanup.
            }
        }

        private void TakeOverIfStale()
        {
            string judged;
            try
            {
                if (!IsStale(lockPath, staleAfter)) return;
                judged = File.ReadAllText(lockPath);
            }
            catch
            {
                return; // gone or unreadable right now: the next attempt decides
            }
            BeforeTakeover.Value?.Invoke(lockPath);

            var guard = TryTakeGuard();
            if (guard == null) return; // another taker is at work: the next attempt decides
            var tookOver = false;
            try
            {
                // Judged again under the guard: a taker delayed since its first look must never move
                // a lock someone created after that look.
                string current;
                try
                {
                    if (!IsStale(lockPath, staleAfter)) return;
                    current = File.ReadAllText(lockPath);
                }
                catch
                {
                    return;
                }
                if (!string.Equals(current, judged, StringComparison.Ordinal)) return;

                var renamed = $"{lockPath}.stale-{Guid.NewGuid():N}";
                try
                {
                    File.Move(lockPath, renamed, overwrite: false);
                }
                catch
                {
                    return; // the owner released it meanwhile
                }
                tookOver = true;
                AfterTakeoverRename.Value?.Invoke(lockPath);
                FinishTakeover(renamed, judged);
            }
            finally
            {
                ReleaseGuard(guard);
                if (tookOver) RemoveOldStaleFiles();
            }
        }

        /// <summary>
        /// Creates the takeover guard exclusively, or null when another taker holds it. A guard left
        /// by a taker that stopped (older than <see cref="GuardStaleAfter"/>) is removed by rename
        /// (only while it still holds the bytes judged), and this attempt gives way to the next.
        /// </summary>
        private string? TryTakeGuard()
        {
            var guardPath = GuardPathFor(lockPath);
            var content = $"{{\"pid\":{Environment.ProcessId},\"token\":\"{Guid.NewGuid():N}\",\"takeover\":true}}";
            try
            {
                using (var stream = new FileStream(guardPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(content);
                    stream.Write(bytes, 0, bytes.Length);
                }
                return content;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RemoveStaleGuard(guardPath);
                return null;
            }
        }

        private static void RemoveStaleGuard(string guardPath)
        {
            try
            {
                if (!IsStale(guardPath, GuardStaleAfter)) return;
                var judged = File.ReadAllText(guardPath);
                var renamed = $"{guardPath}.stale-{Guid.NewGuid():N}";
                File.Move(guardPath, renamed, overwrite: false);
                string? got;
                try { got = File.ReadAllText(renamed); } catch { got = null; }
                if (string.Equals(got, judged, StringComparison.Ordinal))
                    File.Delete(renamed);
                else
                    File.Move(renamed, guardPath, overwrite: false); // a live guard: put it back
            }
            catch
            {
                // Gone, or another waiter removed it: the next attempt decides.
            }
        }

        private void ReleaseGuard(string content)
        {
            var guardPath = GuardPathFor(lockPath);
            try
            {
                if (string.Equals(File.ReadAllText(guardPath), content, StringComparison.Ordinal))
                    File.Delete(guardPath);
            }
            catch
            {
                // Left behind, it goes stale after GuardStaleAfter and is removed.
            }
        }

        private void FinishTakeover(string renamed, string judged)
        {
            string? got;
            try { got = File.ReadAllText(renamed); } catch { got = null; }
            if (string.Equals(got, judged, StringComparison.Ordinal) && IsStale(renamed, staleAfter))
            {
                try { File.Delete(renamed); } catch { /* an orphan .stale file holds no lock */ }
                return;
            }

            // The file renamed is not the stale one judged: a fresh holder replaced it in between.
            // Put it back (never over a newer lock); its holder still owns it.
            try
            {
                File.Move(renamed, lockPath, overwrite: false);
            }
            catch
            {
                // A third lock appeared at the path in the same instant. Leave the renamed file:
                // it is not a lock any more, and deleting it would not make anything safer.
            }
        }
    }

    private static CredentialWriteException CannotCreate(string directory, string reason) =>
        new($"cannot create the lock file in {directory}: {reason}. Nothing was changed. A person can fix that "
            + "directory's permissions on the machine running the MCP server.");

    private sealed class Handle : IDisposable
    {
        private readonly string _lockPath;
        private readonly string _content;
        private readonly object _gate = new();
        // The heartbeat runs on a dedicated background thread, not a thread-pool timer, so a
        // starved thread pool (a busy process) can never delay refreshes until the lock looks stale.
        private ManualResetEventSlim? _heartbeat;
        private CancellationTokenRegistration _cancellation;
        private int _released;

        public Handle(string lockPath, string content, TimeSpan? heartbeat, CancellationToken cancellation)
        {
            _lockPath = lockPath;
            _content = content;
            if (heartbeat is { } period && period > TimeSpan.Zero)
            {
                var stop = new ManualResetEventSlim(false);
                _heartbeat = stop;
                new Thread(() =>
                {
                    while (!stop.Wait(period)) Beat();
                    stop.Dispose();
                })
                {
                    IsBackground = true,
                    Name = "lightning-enable-lock-heartbeat",
                }.Start();
                _cancellation = cancellation.Register(StopHeartbeat);
            }
        }

        /// <summary>Refreshes the lock file's modification time while it is still exactly ours.</summary>
        private void Beat()
        {
            lock (_gate)
            {
                if (_heartbeat == null) return;
                // A transient I/O error (another process touching the file at that moment, an
                // antivirus scan) is retried briefly and, if it persists, left to the next beat.
                // Stop only when the file is gone or holds another owner's content: one failed
                // refresh must not end the heartbeat for good.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (!string.Equals(File.ReadAllText(_lockPath), _content, StringComparison.Ordinal))
                        {
                            StopHeartbeatLocked();
                            return;
                        }
                        File.SetLastWriteTimeUtc(_lockPath, DateTime.UtcNow);
                        return;
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        StopHeartbeatLocked(); // gone: not ours any more
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (attempt >= 4) return; // keep the timer; the next beat tries again
                        Thread.Sleep(10);
                    }
                    catch
                    {
                        StopHeartbeatLocked();
                        return;
                    }
                }
            }
        }

        private void StopHeartbeat()
        {
            lock (_gate) StopHeartbeatLocked();
        }

        private void StopHeartbeatLocked()
        {
            _heartbeat?.Set(); // the thread wakes, sees the signal and exits; it disposes the event
            _heartbeat = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            StopHeartbeat(); // waits for a refresh in progress, so none runs after the release
            _cancellation.Dispose();
            var lockPath = _lockPath;
            var content = _content;
            try
            {
                // Remove it only while it is still exactly ours: a lock taken over as stale is someone else's.
                if (File.Exists(lockPath) && string.Equals(File.ReadAllText(lockPath), content, StringComparison.Ordinal))
                    File.Delete(lockPath);
            }
            catch
            {
                // Left behind, it goes stale and is taken over.
            }
        }
    }
}

/// <summary>The one cross-process lock around every config.json read-modify-write (contract <c>lock</c>).</summary>
internal static class ConfigFileLock
{
    public const string Suffix = ".lock";
    public static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    /// <summary><c>config.json.lock</c> for the real config (the config path plus <c>.lock</c>).</summary>
    public static string LockPathFor(string configPath) => Path.GetFullPath(configPath) + Suffix;

    public static IDisposable Acquire(string configPath, TimeSpan? timeout = null)
    {
        var lockPath = LockPathFor(configPath);
        CredentialFile.EnsureDirectory(Path.GetDirectoryName(lockPath)!);
        var limit = timeout ?? AcquireTimeout;
        return FileLock.Acquire(lockPath, limit, StaleAfter, () =>
            $"Another process is updating {Path.GetFileName(configPath)} (lock file {lockPath}); "
            + $"gave up after {limit.TotalSeconds:0.#} seconds. Nothing was changed.");
    }
}

/// <summary>
/// The cross-process lock around one sell_url claim's whole resume, pay, redeem and store sequence
/// (contract <c>claimLock</c>): <c>sell-{hash}.json.lock</c> beside the claim state file.
/// </summary>
internal static class ClaimLock
{
    public static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(600);

    /// <summary>Contract <c>claimLock.heartbeatSeconds</c>.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(60);

    public static string LockPathFor(string statePath) => Path.GetFullPath(statePath) + ConfigFileLock.Suffix;

    /// <param name="staleAfter">Test seam; the contract's 600 seconds otherwise.</param>
    /// <param name="heartbeat">Test seam; the contract's 60 seconds otherwise.</param>
    public static Task<IDisposable> AcquireAsync(string statePath, TimeSpan? timeout, CancellationToken cancellationToken,
        TimeSpan? staleAfter = null, TimeSpan? heartbeat = null)
    {
        var lockPath = LockPathFor(statePath);
        CredentialFile.EnsureDirectory(Path.GetDirectoryName(lockPath)!);
        var limit = timeout ?? AcquireTimeout;
        return FileLock.AcquireAsync(lockPath, limit, staleAfter ?? StaleAfter, () =>
            $"Another sell_url call is working on this claim right now (lock file {lockPath}); gave up waiting "
            + $"after {limit.TotalSeconds:0.#} seconds.", cancellationToken, heartbeat ?? Heartbeat);
    }
}

/// <summary>Contract <c>redaction</c>: the merchant-key shape and the sensitive member names.</summary>
internal static class CredentialRedaction
{
    /// <summary>Base64 of 32 bytes (a real merchant key): 43 characters and '=', not inside a longer run.</summary>
    public static readonly System.Text.RegularExpressions.Regex MerchantKeyPattern =
        new(@"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{43}=(?![A-Za-z0-9+/=])", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex SensitiveName =
        new(@"(?i)api.?key|secret|token|macaroon|preimage|password|credential", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsSensitiveName(string name) => SensitiveName.IsMatch(name);

    // Contract redaction.scope.timestampsAreNotSecrets, exactly: YYYY-MM-DDTHH:MM:SS, optional
    // fractional seconds, then 'Z' or +hh:mm/-hh:mm; ASCII digits only ([0-9], never \d, which
    // matches other scripts' digits); \z, never $, which also matches before a final newline.
    private static readonly System.Text.RegularExpressions.Regex IsoTimestamp =
        new(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?(Z|[+-][0-9]{2}:[0-9]{2})\z",
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>An ISO 8601 date-time exactly as the contract defines it (see the pattern above).</summary>
    public static bool IsIsoTimestamp(string? value) => value != null && IsoTimestamp.IsMatch(value);

    /// <summary>
    /// Contract <c>redaction.scope.timestampsAreNotSecrets</c>: a member is sensitive when its name
    /// matches the pattern, unless its value is an ISO 8601 timestamp (for example
    /// <c>tokenExpiresAt</c>), which is neither registered nor dropped.
    /// </summary>
    public static bool IsSensitiveMember(string name, JsonNode? value) =>
        IsSensitiveName(name)
        && !(value is JsonValue v && v.GetValueKind() == JsonValueKind.String && IsIsoTimestamp(v.GetValue<string>()));

    /// <summary>
    /// Contract <c>redaction.scope</c> (B): the same shape as <see cref="MerchantKeyPattern"/>
    /// written with JSON escapes (<c>\u002B</c>, <c>\u002F</c>, <c>\/</c>, <c>\u003D</c>) or URL
    /// encoding (<c>%2B</c>, <c>%2F</c>, <c>%3D</c>), always INCLUDING the padding. Nothing else:
    /// no heuristic for a key without its '=', glued to other characters, or after a '/'
    /// (those matched ownership-verification tokens, path segments and ids; contract
    /// <c>knownLimit</c>).
    /// </summary>
    public static readonly System.Text.RegularExpressions.Regex[] EncodedKeyPatterns =
    {
        // JSON-escaped. A preceding \uXXXX escape (other than an escaped '+', '/' or '=') ends a
        // token, so a key inside a body that was itself serialized as a string still matches.
        new(@"(?:(?<![A-Za-z0-9+/])|(?<=\\u[0-9A-Fa-f]{4})(?<!\\u002[BbFf]|\\u003[Dd]))(?:[A-Za-z0-9+/]|\\u002[BbFf]|\\/){43}(?:=|\\u003[Dd])(?![A-Za-z0-9+/=]|\\u002[BbFf]|\\u003[Dd]|\\/)",
            System.Text.RegularExpressions.RegexOptions.Compiled),
        // URL-encoded. A preceding %XX (other than an encoded '+', '/' or '=') ends a token.
        new(@"(?:(?<![A-Za-z0-9+/])|(?<=%[0-9A-Fa-f]{2})(?<!%2[BbFf]|%3[Dd]))(?:[A-Za-z0-9+/]|%2[BbFf]){43}(?:=|%3[Dd])(?![A-Za-z0-9+/=]|%2[BbFf]|%3[Dd])",
            System.Text.RegularExpressions.RegexOptions.Compiled),
    };

    private static readonly System.Text.RegularExpressions.Regex GluedKeyPattern =
        new(@"[A-Za-z0-9+/]{43}=", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Contract <c>redaction.scope.serverDetailText</c>: free text copied from a server error into a
    /// result's detail or message also gets an UNANCHORED key-shape pass, so a key glued to other
    /// base64 characters is removed. Only for that text: it is never a verification block, path,
    /// id or hash.
    /// </summary>
    public static string ScrubGluedKeys(string text) => GluedKeyPattern.Replace(text, SecretRedactor.Marker);

    /// <summary>Contract <c>redaction.scope</c> (B): <see cref="MerchantKeyPattern"/>, then <see cref="EncodedKeyPatterns"/>.</summary>
    public static string ScrubKeys(string text)
    {
        text = MerchantKeyPattern.Replace(text, SecretRedactor.Marker);
        foreach (var pattern in EncodedKeyPatterns)
            text = pattern.Replace(text, SecretRedactor.Marker);
        return text;
    }

    /// <summary>
    /// A deep copy of <paramref name="node"/> with <paramref name="redact"/> applied to every string
    /// value (on the DECODED text, so a '+' the serializer would write as <c>+</c> is still
    /// matched) except those <paramref name="exempt"/> names by their JSON path.
    /// </summary>
    public static JsonNode? RedactStrings(JsonNode? node, Func<string, string> redact, Func<string, bool>? exempt = null,
        string path = "$", Func<string, string>? exemptRedact = null)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (k, v) in obj) copy[k] = RedactStrings(v, redact, exempt, path + "." + k, exemptRedact);
                return copy;
            case JsonArray arr:
                var list = new JsonArray();
                var i = 0;
                foreach (var item in arr) list.Add(RedactStrings(item, redact, exempt, $"{path}[{i++}]", exemptRedact));
                return list;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                return exempt?.Invoke(path) == true
                    ? JsonValue.Create(exemptRedact is null ? text : exemptRedact(text))
                    : JsonValue.Create(redact(text));
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>A deep copy of <paramref name="node"/> without any sensitive member, at any depth.</summary>
    public static JsonNode? WithoutSensitiveMembers(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (k, v) in obj)
                    if (!IsSensitiveMember(k, v)) copy[k] = WithoutSensitiveMembers(v);
                return copy;
            case JsonArray arr:
                var list = new JsonArray();
                foreach (var item in arr) list.Add(WithoutSensitiveMembers(item));
                return list;
            default:
                return node?.DeepClone();
        }
    }
}

/// <summary>The config is unparseable or not a JSON object, so no writer may replace it.</summary>
internal sealed class ConfigNotUpdatableException(string message) : InvalidOperationException(message);

/// <summary>Every read-modify-write of config.json: under the lock, never over an unusable file.</summary>
internal static class ConfigFile
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Reads the config under the lock, hands it to <paramref name="mutate"/>, and writes it back
    /// through <see cref="CredentialFile"/> when <paramref name="mutate"/> asks for it. A missing or
    /// whitespace-only file starts as an empty object; anything else must parse to an object.
    /// </summary>
    public static T Update<T>(string configPath, Func<JsonObject, (bool Write, T Result)> mutate)
    {
        // The owner-only temporary file is made before the lock (restricting it is the slow part),
        // so the lock is held only for the read, the write and the rename.
        using var prepared = TryPrepare(configPath);
        using var _ = ConfigFileLock.Acquire(configPath);
        var root = ReadObject(configPath);
        var (write, result) = mutate(root);
        if (write)
        {
            Write(configPath, root.ToJsonString(Indented), prepared);
        }
        return result;
    }

    /// <summary>Creates the config with <paramref name="contents"/> only if no file exists yet.</summary>
    public static bool CreateIfMissing(string configPath, string contents)
    {
        using var prepared = TryPrepare(configPath);
        using var _ = ConfigFileLock.Acquire(configPath);
        if (File.Exists(configPath)) return false;
        Write(configPath, contents, prepared);
        return true;
    }

    /// <summary>
    /// The prepared temporary file, or null when it cannot be made: then the lock attempt and the
    /// write report the problem exactly as they would have without the preparation.
    /// </summary>
    private static CredentialFile.PreparedFile? TryPrepare(string configPath)
    {
        try
        {
            return CredentialFile.Prepare(configPath);
        }
        catch (CredentialWriteException)
        {
            return null;
        }
    }

    private static void Write(string configPath, string contents, CredentialFile.PreparedFile? prepared)
    {
        if (prepared == null) CredentialFile.Write(configPath, contents);
        else CredentialFile.Write(configPath, contents, prepared);
    }

    private static JsonObject ReadObject(string configPath)
    {
        if (!File.Exists(configPath)) return new JsonObject();
        var text = File.ReadAllText(configPath);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new ConfigNotUpdatableException(
                $"The config file {configPath} is not valid JSON, so it was not changed. A person can fix or move it.");
        }
        return parsed as JsonObject
               ?? throw new ConfigNotUpdatableException(
                   $"The config file {configPath} is valid JSON but not an object, so it was not changed. "
                   + "A person can fix or move it.");
    }
}

/// <summary>Where a key is to go: <c>config</c> (the primary slot) or <c>key_file</c>.</summary>
internal sealed record KeyTarget(string Location, string Path);

/// <summary>Where a key went. <see cref="Written"/> only after the write, permissions and read-back.</summary>
/// <param name="ConfigFallbackReason">
/// Set when the config slot was free (or held this same account's key) but the config file could
/// not be written, so the key went to a key file instead (contract <c>configFallback</c>): the
/// reason, scrubbed. Null when a key file was used because another key really is configured.
/// </param>
internal sealed record KeyStorage(bool Written, string Location, string? Path, bool Active, string? Error,
    bool ReplacedRotatedKey = false, string? ConfigFallbackReason = null);

/// <summary>
/// The one key-location rule for both key-creating tools (contract "Key location"): the primary
/// config slot when it is empty or already holds this key; otherwise a separate key file beside
/// the config. A key in <c>LIGHTNING_ENABLE_API_KEY</c> counts as another account's key. Nothing
/// ever overwrites a different key; the slot is re-checked under the config lock.
/// </summary>
internal static class MerchantKeyStore
{
    public const string ConfigKey = "lightningEnableApiKey";
    public const string Host = "mcp_server";
    public const string LocationConfig = "config";
    public const string LocationKeyFile = "key_file";
    public const string LocationNone = "none";

    /// <summary>Contract <c>keyFiles.maxIdLength</c>.</summary>
    public const int MaxIdLength = 64;

    /// <summary>
    /// Lowercased; anything but <c>a-z0-9-</c> becomes <c>-</c> (as for verification files); cut to
    /// <see cref="MaxIdLength"/> characters.
    /// </summary>
    public static string SafeId(string id)
    {
        var safe = new string(id.Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? char.ToLowerInvariant(c) : '-').ToArray());
        return safe.Length > MaxIdLength ? safe[..MaxIdLength] : safe;
    }

    /// <summary>16 lowercase hex characters from the CSPRNG (Python: <c>secrets.token_hex(8)</c>).</summary>
    public static string RandomSuffix() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private static string KeyFile(string configPath, string prefix, string? id) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!,
            string.IsNullOrWhiteSpace(id)
                ? $"{prefix}-unknown-{RandomSuffix()}.key"
                : $"{prefix}-{SafeId(id.Trim())}.key");

    /// <summary><c>claim-&lt;proxyId&gt;.key</c>; without a proxy id a unique name, never a shared one.</summary>
    public static string ClaimKeyFile(string configPath, string? proxyId) => KeyFile(configPath, "claim", proxyId);

    /// <summary><c>account-&lt;merchantId&gt;.key</c>; without a merchant id a unique name, never a shared one.</summary>
    public static string AccountKeyFile(string configPath, string? merchantId) => KeyFile(configPath, "account", merchantId);

    /// <summary>
    /// The key file to write (contract <c>keyFiles</c>): <paramref name="keyFilePath"/> when nothing
    /// is there, when it holds this same key, or when it holds this claim's own earlier key (a
    /// rotated key replaces it in place: <c>Replaced</c>). Anything else at the name (a different
    /// key, a directory, an unreadable file) gets <c>{name}-{random}.key</c> beside it.
    /// </summary>
    private static (string Path, bool Replaced) KeyFileFor(string keyFilePath, string apiKey, string?[] replaceable)
    {
        var full = Path.GetFullPath(keyFilePath);
        if (!File.Exists(full) && !Directory.Exists(full)) return (full, false);
        string? existing = null;
        if (File.Exists(full))
        {
            try { existing = ReadKeyFileText(full); }
            catch { existing = null; } // unreadable: never replace what cannot be checked
        }
        if (existing != null && MayTakeSlot(existing, apiKey, replaceable))
            return (full, !string.IsNullOrWhiteSpace(existing) && !string.Equals(existing, apiKey, StringComparison.Ordinal));
        var directory = Path.GetDirectoryName(full)!;
        var name = Path.GetFileNameWithoutExtension(full);
        return (Path.Combine(directory, $"{name}-{RandomSuffix()}.key"), false);
    }

    /// <summary>Lowercase hex SHA-256 of a key, kept only in owner-only local state, never in a result.</summary>
    public static string? KeySha256(string? apiKey) =>
        string.IsNullOrEmpty(apiKey)
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey))).ToLowerInvariant();

    private static bool MayTakeSlot(string? existing, string apiKey, string?[] replaceable)
    {
        if (string.IsNullOrWhiteSpace(existing) || string.Equals(existing, apiKey, StringComparison.Ordinal)) return true;
        var hash = KeySha256(existing);
        return replaceable.Any(r => r != null && string.Equals(hash, r, StringComparison.Ordinal));
    }

    /// <param name="replaceableKeySha256">
    /// The hash of this same account's earlier key, which a rotated key may replace (sell_url replay).
    /// </param>
    /// <param name="alsoReplaceableKeySha256">A second such hash (the last key this claim stored).</param>
    public static KeyTarget Plan(string configPath, string keyFilePath, string apiKey, string? environmentKey,
        string? replaceableKeySha256 = null, string? alsoReplaceableKeySha256 = null)
    {
        var replaceable = new[] { replaceableKeySha256, alsoReplaceableKeySha256 };
        var env = CredentialEnvironment.UsableValue(environmentKey);
        if (env != null && !MayTakeSlot(env, apiKey, replaceable))
            return new KeyTarget(LocationKeyFile, keyFilePath);

        return MayTakeSlot(ReadConfigKey(configPath), apiKey, replaceable)
            ? new KeyTarget(LocationConfig, configPath)
            : new KeyTarget(LocationKeyFile, keyFilePath);
    }

    /// <summary>
    /// Stores the key where <paramref name="plan"/> says, falling back to the key file when the
    /// config cannot take it (unparseable, another key appeared, write failed). Never throws.
    /// </summary>
    public static KeyStorage Store(KeyTarget plan, string configPath, string keyFilePath, string apiKey,
        string? environmentKey, string? replaceableKeySha256 = null, string? alsoReplaceableKeySha256 = null)
    {
        var replaceable = new[] { replaceableKeySha256, alsoReplaceableKeySha256 };
        var env = CredentialEnvironment.UsableValue(environmentKey);
        var active = env == null || string.Equals(env, apiKey, StringComparison.Ordinal);
        string? configError = null;
        string? fallbackReason = null;
        if (plan.Location == LocationConfig)
        {
            try
            {
                var outcome = ConfigFile.Update(configPath, root =>
                {
                    var existing = root[ConfigKey] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
                    if (!MayTakeSlot(existing, apiKey, replaceable))
                        return (false, (Stored: false, Replaced: false));
                    var replaced = !string.IsNullOrWhiteSpace(existing)
                                   && !string.Equals(existing, apiKey, StringComparison.Ordinal);
                    root[ConfigKey] = apiKey;
                    return (true, (Stored: true, Replaced: replaced));
                });
                if (outcome.Stored)
                {
                    return new KeyStorage(true, LocationConfig, Path.GetFullPath(configPath), active, null,
                        ReplacedRotatedKey: outcome.Replaced);
                }
                configError = "another account's key is configured in the config file";
            }
            catch (Exception ex)
            {
                configError = CreateAccountTool.Scrub(ex.Message, 300);
                fallbackReason = configError;
            }
        }

        // A key file is read by nothing in this server: it is active only when the environment
        // key (which outranks config.json) is this very key.
        var keyFileActive = env != null && string.Equals(env, apiKey, StringComparison.Ordinal);
        try
        {
            (keyFilePath, var replacedKeyFile) = KeyFileFor(keyFilePath, apiKey, replaceable);
            CredentialFile.Write(keyFilePath, apiKey + "\n");
            return new KeyStorage(true, LocationKeyFile, Path.GetFullPath(keyFilePath), keyFileActive, null,
                ReplacedRotatedKey: replacedKeyFile, ConfigFallbackReason: fallbackReason);
        }
        catch (Exception ex)
        {
            // Each attempt's scrubbed reason, in order: "config: ...; key file: ..." (as in the Python port).
            var keyFileError = $"key file: {CreateAccountTool.Scrub(ex.Message, 300)} ({Path.GetFullPath(keyFilePath)})";
            var error = configError == null
                ? keyFileError
                : $"config: {configError} ({Path.GetFullPath(configPath)}); {keyFileError}";
            return new KeyStorage(false, LocationNone, null, false, error);
        }
    }

    /// <summary>The key in the primary config slot, or null (missing, unreadable or unparseable file).</summary>
    public static string? ReadConfigKey(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            return JsonNode.Parse(File.ReadAllText(configPath)) is JsonObject root
                   && root[ConfigKey] is JsonValue v && v.TryGetValue<string>(out var s)
                ? s
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Contract <c>keyFiles.bom</c>: a key file's text with a leading BOM and surrounding whitespace
    /// removed, the form its fingerprint is taken from. Throws like <see cref="File.ReadAllText(string)"/>.
    /// </summary>
    public static string ReadKeyFileText(string path)
    {
        // ReadAllText already drops a byte-order mark it detects; a BOM character left in the text
        // (a file saved twice with a BOM, or written as text with one) is removed here too.
        var text = File.ReadAllText(path).Trim();
        while (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..].Trim();
        return text;
    }

    /// <summary>The <c>apiKeyStorage</c> block: exactly the contract's fields.</summary>
    public static JsonObject ToJson(KeyStorage storage, bool includeReplacedRotatedKey)
    {
        var json = new JsonObject
        {
            ["written"] = storage.Written,
            ["location"] = storage.Location,
            ["path"] = storage.Path,
            ["active"] = storage.Active,
            ["host"] = Host,
            ["error"] = storage.Written ? null : storage.Error,
        };
        if (includeReplacedRotatedKey)
            json["replacedRotatedKey"] = storage.ReplacedRotatedKey;
        return json;
    }
}

/// <summary>A storage refusal before anything is paid or requested.</summary>
internal sealed record PreflightRefusal(string Error, string Message, string Directory);

/// <summary>
/// Decides, before any payment or invoice request, whether a new key could be stored durably
/// (contract "Refusals before payment"). A writable probe is evidence, not proof: a later write
/// can still fail, and the after-payment paths handle that.
/// </summary>
internal static class CredentialPreflight
{
    public const string Stage = "preflight";
    public const string NotDurable = "storage_not_durable";
    public const string NotWritable = "storage_not_writable";

    /// <summary>"1" or "true", the same reading as <c>LIGHTNING_ENABLE_HOSTED</c> everywhere else.</summary>
    private static bool IsSet(Func<string, string?> environment, string name) =>
        ConfirmationChannelResolver.IsHosted(environment(name));

    public static PreflightRefusal? Check(Func<string, string?> environment, params string[] directories)
    {
        var configDirectory = directories.Length > 0 ? Path.GetFullPath(directories[0]) : ".";
        if ((IsSet(environment, CredentialEnvironment.Container) || IsSet(environment, CredentialEnvironment.Hosted))
            && !IsSet(environment, CredentialEnvironment.PersistentStorage))
        {
            return new PreflightRefusal(NotDurable,
                $"This MCP server runs in a container or a hosted deployment ({CredentialEnvironment.Container} or "
                + $"{CredentialEnvironment.Hosted} is set), where a saved API key can be lost on restart or be out of "
                + "your reach, so nothing was paid or requested. A person can fix this outside this chat: mount a "
                + $"persistent volume at the config directory ({configDirectory}) or point it at persistent storage, "
                + $"set {CredentialEnvironment.PersistentStorage}=1 in the server's environment, restart the server, "
                + "and call again.",
                configDirectory);
        }

        return CheckWritable(directories);
    }

    /// <summary>
    /// Only the writability half of <see cref="Check"/>. A saved PAID state is not refused for
    /// durability (it finishes), but it IS refused, token not sent, when the directory cannot be
    /// written (contract signupState.resultParity.paidStateStorage): redeeming would issue a key
    /// nothing can store.
    /// </summary>
    public static PreflightRefusal? CheckWritable(params string[] directories)
    {
        foreach (var raw in directories)
        {
            var directory = Path.GetFullPath(raw);
            try
            {
                CredentialFile.ProbeDirectory(directory);
            }
            catch (Exception ex)
            {
                return new PreflightRefusal(NotWritable,
                    $"The MCP server cannot create an owner-only file in {directory} "
                    + $"({CreateAccountTool.Scrub(ex.Message, 200)}), so a new API key could not be saved. Nothing "
                    + "was paid or requested. A person can fix that directory's permissions on the machine running "
                    + "the MCP server, then call again.",
                    directory);
            }
        }
        return null;
    }

    /// <summary>
    /// The refusal message for a state already in phase <c>paying</c> (its saved invoice may have
    /// reached the wallet): this call paid and sent nothing, and the next call decides from the
    /// wallet or the ledger, never paying a second time. Never "nothing was paid", never a promise
    /// that a retry finishes for free.
    /// </summary>
    public static string PayingStateMessage(PreflightRefusal refusal, string subject, string callAgain)
    {
        var (cause, fix) = refusal.Error == NotDurable
            ? ($"runs in a container or a hosted deployment ({CredentialEnvironment.Container} or "
               + $"{CredentialEnvironment.Hosted} is set) without {CredentialEnvironment.PersistentStorage}=1, where a "
               + "saved API key can be lost on restart",
               $"mount persistent storage at the config directory ({refusal.Directory}), set "
               + $"{CredentialEnvironment.PersistentStorage}=1 and restart the server")
            : ($"cannot create an owner-only file in {refusal.Directory}, so a new API key could not be saved",
               "fix that directory's permissions on the machine running the MCP server");
        return $"The MCP server {cause}. This call paid nothing and sent nothing, but this {subject} was already at the "
               + "payment step, so its saved invoice may have reached the wallet. Do not pay again. A person can "
               + $"{fix}; then {callAgain}. The next call asks the wallet (when the wallet can answer) or the operation "
               + $"ledger about this payment. " + PayingRule("It", subject);
    }

    /// <summary>
    /// Contract <c>signupState.wording</c>: the one sentence results use for what a later call does
    /// with a signup or claim whose payment may be in flight. Never "never pays again" unqualified:
    /// no new invoice is ever requested or paid; the saved invoice is submitted again only under the
    /// paying rule; a settled invoice cannot be paid twice.
    /// </summary>
    public static string PayingRule(string who, string subject) =>
        $"{who} never requests or pays a new invoice for this {subject}. It submits the saved invoice again only "
        + "when the operation ledger shows that invoice never reached the wallet and it has not expired (a settled "
        + $"invoice cannot be paid twice), and it finishes the {subject} only if the payment can be confirmed.";

    public static JsonObject ToJson(PreflightRefusal refusal, string? action)
    {
        var json = new JsonObject { ["success"] = false };
        if (action != null) json["action"] = action;
        json["stage"] = Stage;
        json["error"] = refusal.Error;
        json["message"] = refusal.Message;
        json["paid"] = false;
        json["retryable"] = true;
        json["directory"] = refusal.Directory;
        json["host"] = MerchantKeyStore.Host;
        return json;
    }
}

/// <summary>
/// Replaces the literal value of each registered secret, and its JSON-escaped spellings, in any
/// text. Runs on every result built on the key-creating paths, after the pattern scrub, so a key
/// that matches no known pattern still never reaches a tool result.
/// </summary>
internal sealed class SecretRedactor
{
    public const string Marker = "[REDACTED]";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly List<string> _forms = new();
    private readonly List<System.Text.RegularExpressions.Regex> _anyCase = new();
    private readonly List<System.Text.RegularExpressions.Regex> _variants = new();

    /// <summary>
    /// Registers a value matched in any letter case (a hex secret a parser or relay may echo
    /// upper-cased), as well as its exact forms.
    /// </summary>
    public void AddAnyCase(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return;
        Add(secret);
        lock (_forms)
        {
            _anyCase.Add(new System.Text.RegularExpressions.Regex(
                System.Text.RegularExpressions.Regex.Escape(secret),
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));
        }
    }

    /// <summary>
    /// The connection string (trimmed and as given) and its <c>secret=</c> value on its own, raw
    /// and unescaped, in any case: what setup_wallet and configure_receive keep out of results.
    /// </summary>
    public void AddNwcConnectionString(string? connection)
    {
        if (string.IsNullOrEmpty(connection)) return;
        Add(connection.Trim());
        Add(connection);
        var match = System.Text.RegularExpressions.Regex.Match(
            connection, @"[?&]secret=([^&#\s]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success) return;
        AddAnyCase(match.Groups[1].Value);
        string? unescaped;
        try { unescaped = Uri.UnescapeDataString(match.Groups[1].Value); } catch { unescaped = null; }
        AddAnyCase(unescaped);
    }

    /// <summary>
    /// The merchant key the server issued: registered as a literal (contract
    /// <c>redaction.scope</c> (A)) with and without its trailing '=' padding, each in every
    /// spelling <see cref="Add"/> covers. Literal removal of one known value, not a pattern, so
    /// no verification token or other unpadded value is touched.
    /// </summary>
    public void AddIssuedKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        Add(key);
        var unpadded = key.TrimEnd('=');
        if (unpadded.Length >= 12 && unpadded.Length != key.Length) Add(unpadded);
    }

    public void Add(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return;
        lock (_forms)
        {
            foreach (var form in new[]
                     {
                         secret,
                         JsonSerializer.Serialize(secret).Trim('"'),
                         JsonSerializer.Serialize(secret, Relaxed).Trim('"'),
                     })
            {
                if (form.Length > 0 && !_forms.Contains(form)) _forms.Add(form);
            }
            string? urlEncoded;
            try { urlEncoded = Uri.EscapeDataString(secret); } catch (UriFormatException) { urlEncoded = null; }
            if (!string.IsNullOrEmpty(urlEncoded) && !_forms.Contains(urlEncoded)) _forms.Add(urlEncoded);
            // Longest first, so a form never leaves a fragment of a longer one behind.
            _forms.Sort((a, b) => b.Length.CompareTo(a.Length));
            if (secret.IndexOfAny(EscapedChars) >= 0) _variants.Add(VariantPattern(secret));
        }
    }

    private static readonly char[] EscapedChars = { '+', '/', '=' };

    /// <summary>
    /// Contract <c>redaction.scope</c> (A): every spelling of '+', '/' and '=' a JSON encoder or a
    /// URL encoder produces (<c>\u002B</c>, <c>\u002b</c>, <c>\u002F</c>, <c>\/</c>, <c>\u003D</c>,
    /// <c>%2B</c>, <c>%2F</c>, <c>%3D</c>), in any mix, around the value's other characters.
    /// </summary>
    private static System.Text.RegularExpressions.Regex VariantPattern(string secret)
    {
        var pattern = new StringBuilder();
        foreach (var c in secret)
        {
            pattern.Append(c switch
            {
                '+' => @"(?:\+|\\u002[Bb]|%2[Bb])",
                '/' => @"(?:/|\\/|\\u002[Ff]|%2[Ff])",
                '=' => @"(?:=|\\u003[Dd]|%3[Dd])",
                _ => System.Text.RegularExpressions.Regex.Escape(c.ToString()),
            });
        }
        return new System.Text.RegularExpressions.Regex(pattern.ToString(), System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Contract <c>redaction.scope</c> (A) only: the registered values in all their spellings,
    /// without the key-shape patterns. Used for the ownership-verification block, which is never
    /// pattern-redacted (it is removed only if it equals a registered value such as the key).
    /// </summary>
    public string RedactLiterals(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        lock (_forms)
        {
            foreach (var form in _forms)
                text = text.Replace(form, Marker, StringComparison.Ordinal);
            foreach (var pattern in _variants)
                text = pattern.Replace(text, Marker);
            foreach (var pattern in _anyCase)
                text = pattern.Replace(text, Marker);
        }
        return text;
    }

    /// <summary>
    /// Shorter values are not registered: a merchant key is 44 characters, and registering short
    /// words (a "&lt;token&gt;" placeholder, "none") would deface unrelated text.
    /// </summary>
    public const int MinSensitiveLength = 12;

    /// <summary>
    /// Contract <c>redaction</c> (1): registers every string value under a member whose name looks
    /// sensitive (<see cref="CredentialRedaction.IsSensitiveName"/>), at any depth.
    /// </summary>
    public void RegisterSensitive(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    if (CredentialRedaction.IsSensitiveMember(name, value)) RegisterAllStrings(value);
                    else RegisterSensitive(value);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) RegisterSensitive(item);
                break;
        }
    }

    /// <summary>Parses <paramref name="body"/> (when it is JSON) and registers its sensitive values.</summary>
    public void RegisterSensitive(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return;
        try { RegisterSensitive(JsonNode.Parse(body)); }
        catch (JsonException) { /* not JSON: the pattern scrub still applies */ }
    }

    private void RegisterAllStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s):
                if (s.Trim().Length >= MinSensitiveLength) Add(s);
                break;
            case JsonObject obj:
                foreach (var (_, value) in obj) RegisterAllStrings(value);
                break;
            case JsonArray arr:
                foreach (var item in arr) RegisterAllStrings(item);
                break;
        }
    }

    /// <summary>Replaces every registered value, then anything shaped like a merchant key.</summary>
    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return CredentialRedaction.ScrubKeys(RedactLiterals(text));
    }
}
