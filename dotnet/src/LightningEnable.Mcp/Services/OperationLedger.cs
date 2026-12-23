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
        if (Enum.TryParse<OperationState>(s, ignoreCase: true, out state)) return true;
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
    private OperationRecord? ReadFromDisk(string operationId)
    {
        OperationRecord? latest = null;
        foreach (var p in new[] { _path + ".1", _path })
        {
            byte[]? bytes;
            try
            {
                bytes = ReadShared(p);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new OperationLedgerUnreadableException(p, ex.GetType().Name, ex);
            }
            if (bytes == null) continue; // no such file: an empty ledger
            ParseLines(bytes, operationId, strictPath: p, rec => latest = rec);
        }
        return latest;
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
            if (!TryParseSegment(segment, out var rec, out var blank))
            {
                if (complete && strictPath != null && onlyId != null
                    && System.Text.Encoding.UTF8.GetString(segment).Contains(onlyId, StringComparison.Ordinal))
                    throw new OperationLedgerUnreadableException(strictPath, "a line naming this operation cannot be decoded");
                continue; // a torn last line, or one for another operation
            }
            if (blank) continue;
            if (rec == null) continue;
            if (onlyId != null && !string.Equals(rec.OperationId, onlyId, StringComparison.Ordinal)) continue;
            // Last line wins — the file is append-only in chronological order.
            onRecord(rec);
        }
    }

    /// <summary>
    /// A line's record: the whole line, else the first suffix starting at a '{' that decodes (a torn
    /// fragment followed by a complete line). False when no part of it decodes.
    /// </summary>
    private static bool TryParseSegment(ReadOnlySpan<byte> segment, out OperationRecord? rec, out bool blank)
    {
        rec = null;
        blank = false;
        for (var from = 0; from < segment.Length || from == 0; )
        {
            try
            {
                var text = StrictUtf8.GetString(segment[from..]).Trim();
                if (from == 0 && text.Length == 0) { blank = true; return true; }
                rec = ParseRecord(text);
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

    private static OperationRecord? ParseRecord(string line)
    {
        if (JsonNode.Parse(line) is not JsonObject obj) return null;
        var id = obj["operationId"]?.GetValue<string>();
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
        // Contract operationLedger.sharing + write: shared with other appenders, flushed to disk.
        using (var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        if (isNew) RestrictPerms();
    }

    /// <summary>
    /// Contract <c>operationLedger.rotation</c>: the current file replaces the rotated one in ONE
    /// move, so a move that fails (another process holds the file) leaves the previous generation
    /// in place and the record goes to the current file.
    /// </summary>
    private void RotateIfNeeded()
    {
        try
        {
            var fi = new FileInfo(_path);
            if (fi.Exists && fi.Length > _maxBytes)
                File.Move(_path, _path + ".1", overwrite: true);
        }
        catch { /* rotation is best-effort; nothing was deleted */ }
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
