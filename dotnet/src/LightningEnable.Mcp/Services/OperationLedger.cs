using System.Text.Json.Nodes;

namespace LightningEnable.Mcp.Services;

/// <summary>Lifecycle state of a payment operation in the durable ledger.</summary>
public enum OperationState
{
    /// <summary>Submitted to the wallet; outcome not yet known. Blocks a re-pay.</summary>
    Submitted,
    /// <summary>Accepted but not settled. Blocks a re-pay (funds may still move).</summary>
    Pending,
    /// <summary>Settled — money moved. Blocks a re-pay.</summary>
    Settled,
    /// <summary>Proven no funds moved. Does NOT block a retry.</summary>
    FailedNoFunds,
    /// <summary>Submitted, then the outcome was lost (timeout, cancellation, transport
    /// error after the money-moving call was issued). Funds MAY have moved. Blocks a re-send.</summary>
    Unknown,
}

/// <summary>A single durable operation record (the latest known state for an operation id).</summary>
public sealed record OperationRecord(
    string OperationId,
    OperationState State,
    long AmountSats,
    string? PaymentHash,
    string? PaymentId = null,
    string? QuoteId = null,
    string? TxId = null);

/// <summary>
/// Contract <c>operationLedger.read</c>: the ledger files could not be read from disk (sharing
/// violation, permissions, I/O error, or an undecodable line that may hold the record asked for).
/// This is NOT "never submitted": a caller deciding whether to pay must treat it as unknown.
/// Carries the ledger path only, never a ledger line.
/// </summary>
public sealed class OperationLedgerUnreadableException : IOException
{
    public OperationLedgerUnreadableException(string path, string reason, Exception? inner = null)
        : base($"The operation ledger {path} could not be read ({reason}).", inner)
    {
        LedgerPath = path;
    }

    public string LedgerPath { get; }
}

/// <summary>
/// Contract <c>operationLedger.write</c>: the 'submitted' record could not be appended and flushed,
/// so the wallet must NOT be asked. Carries the ledger path only.
/// </summary>
public sealed class OperationLedgerWriteException : IOException
{
    public OperationLedgerWriteException(string path, string reason, Exception? inner = null)
        : base($"The operation ledger {path} could not be written ({reason}).", inner)
    {
        LedgerPath = path;
    }

    public string LedgerPath { get; }
}

/// <summary>
/// Durable, append-only idempotency ledger at <c>~/.lightning-enable/operations.jsonl</c>.
///
/// It records that a payment intent was submitted / settled / failed so a retry — even one
/// that spans a process restart — cannot cause a blind duplicate payment: the idempotency
/// guard consults <see cref="Lookup"/> before paying and refuses to re-submit an operation
/// already in a money-moving state. Stores NO secrets (no preimage, macaroon, invoice, or
/// connection string) — only an opaque operation id, amount, provider, and a public payment
/// hash. This is distinct from the receipt log (which proves an observed outcome); the
/// ledger governs execution/idempotency.
/// </summary>
public interface IOperationLedger
{
    /// <summary>Latest known state for the operation id, or null if never seen. Reads
    /// through to disk so it is correct after a restart.</summary>
    OperationRecord? Lookup(string operationId);

    /// <summary>
    /// Latest known state for the operation id, read FROM DISK now (the current and the rotated
    /// file), never from a per-process cache, so a line another process wrote since this one
    /// loaded is seen. A record this process holds whose append failed counts too. Used where a
    /// decision must not rest on a stale cache (contract <c>signupState.phases.paying</c>).
    /// Contract <c>operationLedger.read</c>: null only after a successful read (a missing file is an
    /// empty ledger); a read that fails throws <see cref="OperationLedgerUnreadableException"/>,
    /// which is never "never submitted".
    /// </summary>
    OperationRecord? LookupDurable(string operationId);

    /// <summary>Records that an operation was submitted to the wallet, BEFORE the wallet
    /// call — so a crash immediately after submission still leaves a durable record.
    /// Contract <c>operationLedger.write</c>: throws <see cref="OperationLedgerWriteException"/>
    /// when the line could not be appended and flushed; the caller must then not call the wallet.</summary>
    void RecordSubmitted(string operationId, long amountSats, string provider);

    /// <summary>
    /// ATOMIC check-and-record: if the operation is already in a money-moving state
    /// (Submitted, Pending, Unknown, Settled) returns false with that record in
    /// <paramref name="existing"/> and writes nothing; otherwise records Submitted and returns
    /// true. Two concurrent callers for the same id can never both get true. Throws
    /// <see cref="OperationLedgerUnreadableException"/> or <see cref="OperationLedgerWriteException"/>
    /// like <see cref="LookupDurable"/> and <see cref="RecordSubmitted"/>.
    /// </summary>
    bool TryBeginSubmission(string operationId, long amountSats, string provider, out OperationRecord? existing);

    /// <summary>Records the resolved outcome of an operation. Provider ids (payment id, quote
    /// id, txid) are public references, never credentials; a null id keeps the one already
    /// recorded.</summary>
    void RecordOutcome(string operationId, OperationState state, string? paymentHash,
        string? paymentId = null, string? quoteId = null, string? txId = null);
}

public sealed class OperationLedger : IOperationLedger
{
    private const long DefaultMaxBytes = 5 * 1024 * 1024; // 5 MB, rotate to ".1"

    private static readonly object _lock = new();
    private readonly string _path;
    private readonly long _maxBytes;

    // Latest state per operation id, rebuilt from disk on first use (covers restart).
    private Dictionary<string, OperationRecord>? _index;

    public OperationLedger(IBudgetConfigurationService? configService = null)
    {
        var dir = TryGetConfigDir(configService)
            ?? HomePaths.LightningEnableDirectory();
        _path = System.IO.Path.Combine(dir, "operations.jsonl");
        _maxBytes = DefaultMaxBytes;
    }

    // Test-only: explicit path.
    internal OperationLedger(string path, long maxBytes = DefaultMaxBytes)
    {
        _path = path;
        _maxBytes = maxBytes;
    }

    public string Path => _path;

    /// <summary>How long an append waits for the rotation lock before skipping rotation this time.</summary>
    internal TimeSpan RotationLockTimeout { get; init; } = TimeSpan.FromSeconds(2);

    private static readonly AsyncLocal<Action?> BetweenReads = new();
    private static readonly AsyncLocal<Action?> BeforeRotationRecheck = new();

    /// <summary>Test seam: runs between reading the first and the second ledger file.</summary>
    internal static IDisposable InjectBetweenReads(Action hook) => Seam(BetweenReads, hook);

    /// <summary>Test seam: runs after the rotation lock is taken, before the size is checked again.</summary>
    internal static IDisposable InjectBeforeRotationRecheck(Action hook) => Seam(BeforeRotationRecheck, hook);

    private static IDisposable Seam(AsyncLocal<Action?> slot, Action hook)
    {
        var previous = slot.Value;
        slot.Value = hook;
        return new SeamReset(() => slot.Value = previous);
    }

    private sealed class SeamReset(Action undo) : IDisposable
    {
        private Action? _undo = undo;
        public void Dispose() => Interlocked.Exchange(ref _undo, null)?.Invoke();
    }

    public OperationRecord? Lookup(string operationId)
    {
        if (string.IsNullOrEmpty(operationId)) return null;
        lock (_lock)
        {
            EnsureLoaded();
            return _index!.TryGetValue(operationId, out var rec) ? rec : null;
        }
    }

    public OperationRecord? LookupDurable(string operationId)
    {
        if (string.IsNullOrEmpty(operationId)) return null;
        lock (_lock)
        {
            EnsureLoaded();
            var onDisk = ReadFromDisk(operationId);
            if (onDisk != null)
            {
                _index![operationId] = onDisk; // the cache catches up with the file
                return onDisk;
            }
            // Not on disk: this process may still hold a record whose append failed.
            return _index!.TryGetValue(operationId, out var rec) ? rec : null;
        }
    }

    public void RecordSubmitted(string operationId, long amountSats, string provider)
        => Write(operationId, OperationState.Submitted, amountSats, paymentHash: null, provider);

    public bool TryBeginSubmission(string operationId, long amountSats, string provider, out OperationRecord? existing)
    {
        existing = null;
        if (string.IsNullOrEmpty(operationId)) return false;
        // Check and record under ONE lock hold so two concurrent callers for the same id can
        // never both observe "not in flight" (the lock is re-entrant for the nested Write).
        lock (_lock)
        {
            EnsureLoaded();
            // Another process may have written a line since this one loaded the file.
            var rec = LookupDurable(operationId);
            if (rec != null && BlocksResubmission(rec.State))
            {
                existing = rec;
                return false;
            }
            Write(operationId, OperationState.Submitted, amountSats, paymentHash: null, provider);
            return true;
        }
    }

    /// <summary>Whether a recorded state means funds may have moved (so a re-send is refused).
    /// Only a proven <see cref="OperationState.FailedNoFunds"/> allows a fresh submission.</summary>
    public static bool BlocksResubmission(OperationState state) =>
        state is OperationState.Submitted or OperationState.Pending
            or OperationState.Settled or OperationState.Unknown;

    public void RecordOutcome(string operationId, OperationState state, string? paymentHash,
        string? paymentId = null, string? quoteId = null, string? txId = null)
    {
        lock (_lock)
        {
            // Preserve what is already recorded for this operation (the outcome line need not
            // repeat it): amount, and any provider id the new outcome does not supply.
            var prior = Lookup(operationId);
            Write(operationId, state, prior?.AmountSats ?? 0, paymentHash ?? prior?.PaymentHash, provider: null,
                paymentId ?? prior?.PaymentId, quoteId ?? prior?.QuoteId, txId ?? prior?.TxId);
        }
    }


    /// <summary>
    /// Parses a persisted state name from EITHER port. This file is shared with the Python
    /// port, which writes lower-case values (<c>submitted</c>, <c>failed_no_funds</c>) where
    /// .NET writes enum names (<c>Submitted</c>, <c>FailedNoFunds</c>). A line the other
    /// flavor wrote must never be dropped, or a submitted send becomes re-sendable.
    /// </summary>
    internal static bool TryParseState(string? raw, out OperationState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim().Replace("_", string.Empty);
        // Names only (round 8 M4): Enum.TryParse also accepts "4" and "99", which name no state.
        if (s.Length > 0 && (char.IsDigit(s[0]) || s[0] is '-' or '+')) return false;
        if (Enum.TryParse<OperationState>(s, ignoreCase: true, out state) && Enum.IsDefined(state)) return true;
        if (s.Equals("failed", StringComparison.OrdinalIgnoreCase)) { state = OperationState.FailedNoFunds; return true; }
        return false;
    }

    private void Write(string operationId, OperationState state, long amountSats, string? paymentHash, string? provider,
        string? paymentId = null, string? quoteId = null, string? txId = null)
    {
        if (string.IsNullOrEmpty(operationId)) return;
        lock (_lock)
        {
            EnsureLoaded();
            var record = new OperationRecord(operationId, state, amountSats, paymentHash, paymentId, quoteId, txId);
            var hadPrior = _index!.TryGetValue(operationId, out var prior);
            _index![operationId] = record;

            if (state == OperationState.Submitted)
            {
                // Contract operationLedger.write: the 'submitted' record must be on disk before the
                // wallet is asked. A failed append is thrown so the caller does not call the wallet,
                // and this process does not pretend it was submitted.
                try
                {
                    Append(BuildLine(operationId, state, amountSats, paymentHash, provider, paymentId, quoteId, txId));
                }
                catch (Exception ex)
                {
                    if (hadPrior) _index[operationId] = prior!;
                    else _index.Remove(operationId);
                    throw new OperationLedgerWriteException(_path, ex.GetType().Name, ex);
                }
                return;
            }

            try
            {
                Append(BuildLine(operationId, state, amountSats, paymentHash, provider, paymentId, quoteId, txId));
            }
            catch (Exception ex)
            {
                // An OUTCOME line (the wallet already answered): the in-memory index is updated so
                // idempotency holds for THIS process even if the durable write fails; surface it,
                // never throw (the wallet's answer must still reach the caller).
                Console.Error.WriteLine($"[Lightning Enable] Failed to write operation ledger: {ex.GetType().Name}");
            }
        }
    }

    private static string BuildLine(string operationId, OperationState state, long amountSats, string? paymentHash,
        string? provider, string? paymentId, string? quoteId, string? txId)
    {
        var line = new JsonObject
        {
            ["type"] = "operation",
            ["operationId"] = operationId,
            ["state"] = state.ToString(),
            ["amountSats"] = amountSats,
            ["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
        };
        if (!string.IsNullOrEmpty(provider)) line["provider"] = provider;
        // Payment hash is public routing data (safe to persist); it links the
        // operation to its receipt. Secrets are never written.
        if (!string.IsNullOrEmpty(paymentHash)) line["paymentHash"] = paymentHash;
        // Provider references (Strike payment/quote id, on-chain txid) are public
        // lookup handles, not credentials — they let a retry refresh status.
        if (!string.IsNullOrEmpty(paymentId)) line["paymentId"] = paymentId;
        if (!string.IsNullOrEmpty(quoteId)) line["quoteId"] = quoteId;
        if (!string.IsNullOrEmpty(txId)) line["txId"] = txId;
        return line.ToJsonString();
    }

    private void EnsureLoaded()
    {
        if (_index != null) return;
        _index = new Dictionary<string, OperationRecord>(StringComparer.Ordinal);
        ReadLines(null, rec => _index[rec.OperationId] = rec);
    }

    /// <summary>
    /// The latest record for one id in the files as they are now, or null when a successful read
    /// finds none. Contract <c>operationLedger.read</c>: any failure to read throws
    /// <see cref="OperationLedgerUnreadableException"/>; only a missing file counts as empty.
    /// </summary>
    private const int MaxReadAttempts = 5;

    private OperationRecord? ReadFromDisk(string operationId)
    {
        // Round 8 H1.3: the LIVE file first, then .1. A rotation between the two reads moves the
        // live file to .1, so its records are still read; the live file's identity (its first line,
        // or its absence) is checked again at the end, and a changed file is read again.
        var rotated = _path + ".1";
        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            var live = StrictRead(_path);
            BetweenReads.Value?.Invoke();
            var previous = StrictRead(rotated);
            if (!SameLiveFile(live, StrictPrefix(_path, IdentityLength(live)))) continue;

            OperationRecord? latest = null;
            if (previous != null) ParseLines(previous, operationId, strictPath: rotated, rec => latest = rec);
            if (live != null) ParseLines(live, operationId, strictPath: _path, rec => latest = rec); // the live file wins
            return latest;
        }
        throw new OperationLedgerUnreadableException(_path, "the file kept changing while it was read", null);
    }

    private static byte[]? StrictRead(string path)
    {
        try
        {
            return ReadShared(path); // null: no such file, an empty ledger
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new OperationLedgerUnreadableException(path, ex.GetType().Name, ex);
        }
    }

    /// <summary>The bytes that identify the live file: its first line, newline included (all of it when none).</summary>
    private static int IdentityLength(byte[]? live)
    {
        if (live == null) return 0;
        var nl = Array.IndexOf(live, (byte)'\n');
        return nl >= 0 ? nl + 1 : live.Length;
    }

    /// <summary>The first <paramref name="length"/> bytes of the file now, or null when it does not exist.</summary>
    private static byte[]? StrictPrefix(string path, int length)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[length];
            var read = 0;
            while (read < length)
            {
                var n = fs.Read(buffer, read, length - read);
                if (n == 0) break;
                read += n;
            }
            return read == length ? buffer : buffer[..read];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new OperationLedgerUnreadableException(path, ex.GetType().Name, ex);
        }
    }

    /// <summary>
    /// Whether the live file is still the one read: both absent, or the file now starts with the
    /// first line that was read (a rotated-in file starts with a different line).
    /// </summary>
    private static bool SameLiveFile(byte[]? live, byte[]? prefixNow)
    {
        if (live == null || prefixNow == null) return live == null && prefixNow == null;
        var length = IdentityLength(live);
        return prefixNow.Length == length && live.AsSpan(0, length).SequenceEqual(prefixNow);
    }

    /// <summary>Every parseable line (only <paramref name="onlyId"/>'s when given), oldest first.
    /// Tolerant: used only to warm the per-process cache, never for a decision to pay.</summary>
    private void ReadLines(string? onlyId, Action<OperationRecord> onRecord)
    {
        try
        {
            foreach (var p in new[] { _path + ".1", _path })
            {
                var bytes = ReadShared(p);
                if (bytes != null) ParseLines(bytes, onlyId, strictPath: null, onRecord);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Lightning Enable] Failed to load operation ledger: {ex.GetType().Name}");
        }
    }

    /// <summary>The file's bytes, opened so other processes of either port can read and append at
    /// the same time (contract <c>operationLedger.sharing</c>); null when it does not exist.</summary>
    private static byte[]? ReadShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Parses newline-separated records. A last line with no newline is a writer mid-append and is
    /// skipped. With <paramref name="strictPath"/> set, any other line that cannot be decoded and
    /// still names <paramref name="onlyId"/> makes the read fail (it may be the record asked for); a
    /// broken line that does not name it cannot hold its record and is skipped.
    /// </summary>
    private static void ParseLines(byte[] bytes, string? onlyId, string? strictPath, Action<OperationRecord> onRecord)
    {
        var start = 0;
        // Skip a UTF-8 BOM if a tool added one.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3;
        while (start < bytes.Length)
        {
            var nl = Array.IndexOf(bytes, (byte)'\n', start);
            var complete = nl >= 0;
            var end = complete ? nl : bytes.Length;
            var segment = new ReadOnlySpan<byte>(bytes, start, end - start);
            start = end + 1;

            // Smoke 6 ruling: a torn line counts as no record (the 'submitted' line is flushed before
            // the wallet is asked, so a torn one means the wallet never was). A writer that stopped
            // mid-line leaves a fragment the next append completes with ITS line: the record after
            // the fragment is read, the fragment is not. Only content that yields no record at all,
            // on a complete line naming this operation, is undecodable (operationLedger.read).
            if (!TryParseSegment(segment, out var rec, out var blank, out var namedId))
            {
                if (complete && strictPath != null && onlyId != null
                    && System.Text.Encoding.UTF8.GetString(segment).Contains(onlyId, StringComparison.Ordinal))
                    throw new OperationLedgerUnreadableException(strictPath, "a line naming this operation cannot be decoded");
                continue; // a torn last line, or one for another operation
            }
            if (blank) continue;
            if (rec == null)
            {
                // Round 8 M4: a complete line naming this operation whose state is not a defined name
                // (unknown, empty, numeric) may be its record: unreadable, never "no record".
                if (complete && strictPath != null && onlyId != null
                    && string.Equals(namedId, onlyId, StringComparison.Ordinal))
                    throw new OperationLedgerUnreadableException(strictPath, "a line naming this operation has no recognized state");
                continue;
            }
            if (onlyId != null && !string.Equals(rec.OperationId, onlyId, StringComparison.Ordinal)) continue;
            // Last line wins — the file is append-only in chronological order.
            onRecord(rec);
        }
    }

    /// <summary>
    /// A line's record: the whole line, else the first suffix starting at a '{' that decodes (a torn
    /// fragment followed by a complete line). False when no part of it decodes.
    /// </summary>
    private static bool TryParseSegment(ReadOnlySpan<byte> segment, out OperationRecord? rec, out bool blank,
        out string? namedId)
    {
        rec = null;
        blank = false;
        namedId = null;
        for (var from = 0; from < segment.Length || from == 0; )
        {
            try
            {
                var text = StrictUtf8.GetString(segment[from..]).Trim();
                if (from == 0 && text.Length == 0) { blank = true; return true; }
                rec = ParseRecord(text, out namedId);
                return true;
            }
            catch (Exception ex) when (ex is System.Text.DecoderFallbackException or System.Text.Json.JsonException
                                           or InvalidOperationException or FormatException)
            {
                // try the next candidate start
            }
            if (from >= segment.Length) break;
            var next = segment[(from + 1)..].IndexOf((byte)'{');
            if (next < 0) break;
            from = from + 1 + next;
        }
        return false;
    }

    private static OperationRecord? ParseRecord(string line, out string? namedId)
    {
        namedId = null;
        if (JsonNode.Parse(line) is not JsonObject obj) return null;
        var id = obj["operationId"] is JsonValue idValue && idValue.TryGetValue<string>(out var idText) ? idText : null;
        namedId = id;
        var stateStr = obj["state"]?.GetValue<string>();
        if (string.IsNullOrEmpty(id) || !TryParseState(stateStr, out var state)) return null;
        return new OperationRecord(id, state,
            obj["amountSats"]?.GetValue<long>() ?? 0,
            obj["paymentHash"]?.GetValue<string>(),
            obj["paymentId"]?.GetValue<string>(),
            obj["quoteId"]?.GetValue<string>(),
            obj["txId"]?.GetValue<string>());
    }

    private void Append(string line)
    {
        var dir = System.IO.Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        RotateIfNeeded();
        var isNew = !File.Exists(_path);
        AppendLineToFile(_path, line);
        if (isNew) RestrictPerms();
    }

    /// <summary>
    /// One line appended to <paramref name="path"/> with no in-process lock (round 8 H1.1): the OS
    /// makes it atomic across processes of either port. Windows: a handle opened with
    /// FILE_APPEND_DATA only (no FILE_WRITE_DATA), sharing read|write|delete, written at the
    /// end-of-file offset. POSIX: open(2) with O_APPEND (.NET's FileMode.Append is not O_APPEND on
    /// Unix: it opens O_WRONLY|O_CREAT and seeks to the end once). One write call with the complete
    /// line and its newline, then flushed to disk. Internal so tests can drive it from many threads
    /// the way separate processes would.
    /// </summary>
    internal static void AppendLineToFile(string path, string line)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
        if (OperatingSystem.IsWindows())
            AtomicAppend.Windows(path, bytes);
        else
            AtomicAppend.Posix(path, bytes);
    }

    /// <summary>
    /// Round 8 H1.2: rotation is serialized across processes by the cross-port lock-file helper on
    /// <c>operations.jsonl.lock</c>, and the size is checked again under the lock (another process
    /// may have rotated meanwhile). A lock that cannot be taken in <see cref="RotationLockTimeout"/>
    /// skips rotation this time: rotation is never a reason to refuse an append. The current file
    /// replaces the rotated one in ONE move, so a failed move leaves the previous generation.
    /// </summary>
    private void RotateIfNeeded()
    {
        if (!Oversized()) return;
        IDisposable held;
        try
        {
            held = FileLock.Acquire(_path + ".lock", RotationLockTimeout, RotationLockStaleAfter,
                () => $"Another process is rotating {_path}.");
        }
        catch
        {
            return; // held elsewhere or not creatable: append without rotating
        }
        using (held)
        {
            BeforeRotationRecheck.Value?.Invoke();
            if (!Oversized()) return;
            try
            {
                File.Move(_path, _path + ".1", overwrite: true);
            }
            catch
            {
                // Best effort; nothing was deleted.
            }
        }
    }

    /// <summary>Same stale limit as the config lock: a rotation holds the lock for one move.</summary>
    private static readonly TimeSpan RotationLockStaleAfter = TimeSpan.FromSeconds(30);

    private bool Oversized()
    {
        try
        {
            var fi = new FileInfo(_path);
            return fi.Exists && fi.Length > _maxBytes;
        }
        catch
        {
            return false;
        }
    }

    private void RestrictPerms()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite); // 0600
        }
        catch { /* best effort, mirrors receipts.jsonl / config.json */ }
    }

    private static string? TryGetConfigDir(IBudgetConfigurationService? cs)
    {
        try
        {
            var p = cs?.ConfigFilePath;
            return string.IsNullOrWhiteSpace(p) ? null : System.IO.Path.GetDirectoryName(p);
        }
        catch { return null; }
    }
}

/// <summary>Round 8 H1.1: an append the OS makes atomic across processes (see <see cref="OperationLedger.AppendLineToFile"/>).</summary>
internal static class AtomicAppend
{
    private const uint FileAppendData = 0x0004;
    private const uint Synchronize = 0x00100000;
    private const uint ShareReadWriteDelete = 0x1 | 0x2 | 0x4;
    private const uint OpenAlways = 4;
    private const uint FileAttributeNormal = 0x80;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Overlapped
    {
        public UIntPtr Internal;
        public UIntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr EventHandle;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] buffer, uint count,
        out uint written, ref Overlapped overlapped);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    /// <summary>
    /// CreateFileW(path, FILE_APPEND_DATA | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE |
    /// FILE_SHARE_DELETE, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL); one WriteFile at offset
    /// 0xFFFFFFFF:0xFFFFFFFF (end of file); FlushFileBuffers.
    /// </summary>
    public static void Windows(string path, byte[] bytes)
    {
        using var handle = CreateFileW(path, FileAppendData | Synchronize, ShareReadWriteDelete, IntPtr.Zero,
            OpenAlways, FileAttributeNormal, IntPtr.Zero);
        if (handle.IsInvalid) throw WindowsError(path);
        var at = new Overlapped { Offset = 0xFFFFFFFF, OffsetHigh = 0xFFFFFFFF };
        if (!WriteFile(handle, bytes, (uint)bytes.Length, out var written, ref at)) throw WindowsError(path);
        if (written != bytes.Length) throw new IOException($"short write to {path}: {written} of {bytes.Length} bytes");
        if (!FlushFileBuffers(handle)) throw WindowsError(path);
    }

    private static Exception WindowsError(string path)
    {
        var code = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return code == 5 // ERROR_ACCESS_DENIED
            ? new UnauthorizedAccessException($"access to {path} was denied (Win32 error 5)")
            : new IOException($"{path}: Win32 error {code}", code);
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int PosixOpen([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path,
        int flags, int mode);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "write")]
    private static extern nint PosixWrite(int fd, byte[] buffer, nuint count);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int PosixFsync(int fd);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int PosixClose(int fd);

    /// <summary>open(path, O_WRONLY | O_CREAT | O_APPEND | O_CLOEXEC, 0600); write; fsync; close.</summary>
    public static void Posix(string path, byte[] bytes)
    {
        int flags;
        if (OperatingSystem.IsLinux()) flags = 0x1 | 0x40 | 0x400 | 0x80000;                                      // Linux
        else if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS()) flags = 0x1 | 0x200 | 0x8 | 0x1000000;    // Darwin
        else if (OperatingSystem.IsFreeBSD()) flags = 0x1 | 0x200 | 0x8 | 0x100000;                              // FreeBSD
        else throw new PlatformNotSupportedException("no O_APPEND mapping for this platform");

        var fd = PosixOpen(path, flags, Convert.ToInt32("600", 8));
        if (fd < 0) throw PosixError(path);
        try
        {
            var pending = bytes;
            while (pending.Length > 0)
            {
                var n = PosixWrite(fd, pending, (nuint)pending.Length);
                if (n < 0)
                {
                    if (System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == 4) continue; // EINTR
                    throw PosixError(path);
                }
                pending = pending[(int)n..]; // a regular file takes the whole line in one write
            }
            if (PosixFsync(fd) != 0) throw PosixError(path);
        }
        finally
        {
            PosixClose(fd);
        }
    }

    private static Exception PosixError(string path)
    {
        var errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        return errno is 1 or 13 // EPERM, EACCES
            ? new UnauthorizedAccessException($"access to {path} was denied (errno {errno})")
            : new IOException($"{path}: errno {errno}", errno);
    }
}
