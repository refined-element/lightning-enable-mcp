using System.Text;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;
using FluentAssertions;
using Moq;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// Round 7, contract <c>operationLedger</c>: the paying rule rests on the ledger's 'submitted'
/// record, so the ledger must fail CLOSED. A read that fails is not "never submitted"
/// (<c>read</c>), every reader and writer shares the file with other processes (<c>sharing</c>), a
/// 'submitted' append that fails stops the wallet call (<c>write</c>), and a failed rotation keeps
/// the previous generation (<c>rotation</c>).
/// </summary>
public class OperationLedgerRound7Tests
{
    private const string Id = "ln:fixture-string-round7-operation";
    private const string Invoice = "lnbc1000n1p3fixturestringround7";

    private static string TempPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "op-ledger-r7-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "operations.jsonl");
    }

    /// <summary>
    /// A REAL write failure the OS enforces on both platforms (round 9): the file is made read-only
    /// (Windows: the read-only attribute; POSIX: mode 0400). Holding the file with FileShare.Read
    /// does not do it on Linux: .NET maps every FileShare other than None to an advisory
    /// flock(LOCK_SH), which neither another LOCK_SH nor the ledger's open(O_APPEND) respects.
    /// The constructor proves the refusal is in force (it is not under root, which ignores the
    /// mode), so a test can never pass on a simulation that did not happen.
    /// </summary>
    internal sealed class ReadOnlyFile : IDisposable
    {
        private readonly string _path;
        private readonly FileAttributes _attributes;
        private readonly UnixFileMode _mode;

        public ReadOnlyFile(string path)
        {
            _path = path;
            if (OperatingSystem.IsWindows())
            {
                _attributes = File.GetAttributes(path);
                File.SetAttributes(path, _attributes | FileAttributes.ReadOnly);
            }
            else
            {
                _mode = File.GetUnixFileMode(path);
                File.SetUnixFileMode(path, UnixFileMode.UserRead);
            }

            try
            {
                using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { }
            }
            catch (UnauthorizedAccessException)
            {
                return; // the OS refuses a write: the simulation is real
            }
            Dispose();
            throw new InvalidOperationException(
                "The read-only file was still writable (running as root?): this test needs an OS-enforced write refusal.");
        }

        public void Dispose()
        {
            if (OperatingSystem.IsWindows())
                File.SetAttributes(_path, _attributes);
            else
                File.SetUnixFileMode(_path, _mode);
        }
    }

    private static string PythonLine(string id, string state = "submitted") =>
        "{\"type\":\"operation\",\"operationId\":\"" + id + "\",\"state\":\"" + state
        + "\",\"amountSats\":100,\"timestamp\":\"2026-12-23T00:00:00.000Z\"}\n";

    // ── read / sharing ──────────────────────────────────────────────────────────────

    [Fact]
    public void R7_H1_DurableLookup_WhileAnotherProcessHoldsTheFileOpenForAppend_FindsTheRecord()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine(Id));
        // Another process holds the ledger open for append (Python's open('a') shares read+write).
        using var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        var during = new OperationLedger(path).LookupDurable(Id);

        during.Should().NotBeNull("a concurrent appender must never make a submitted invoice look unsubmitted");
        during!.State.Should().Be(OperationState.Submitted);
    }

    [Fact]
    public void R7_H1_DurableLookup_FileThatCannotBeOpened_IsUnreadable_NotNeverSubmitted()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        var ledger = new OperationLedger(path);
        ledger.Lookup("ln:fixture-string-warm").Should().BeNull(); // the cache loaded while readable
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var act = () => ledger.LookupDurable(Id);

        act.Should().Throw<OperationLedgerUnreadableException>()
            .Which.LedgerPath.Should().Be(path);
    }

    [Fact]
    public void R7_H1_DurableLookup_RotatedFileThatCannotBeOpened_IsUnreadable()
    {
        var path = TempPath();
        File.WriteAllText(path + ".1", PythonLine("ln:fixture-string-other"));
        using var exclusive = new FileStream(path + ".1", FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var act = () => new OperationLedger(path).LookupDurable(Id);

        act.Should().Throw<OperationLedgerUnreadableException>();
    }

    [Fact]
    public void R7_H1_DurableLookup_NoLedgerFile_IsAnEmptyLedger()
    {
        new OperationLedger(TempPath()).LookupDurable(Id).Should().BeNull();
    }

    [Fact]
    public void R7_H1_DurableLookup_UndecodableLineThatMayHoldTheRecord_IsUnreadable()
    {
        var path = TempPath();
        // A complete (newline-terminated) line naming the id that is not valid JSON.
        File.WriteAllText(path, "{\"operationId\":\"" + Id + "\",\"state\":\"subm\n" + PythonLine("ln:fixture-string-other"));

        var act = () => new OperationLedger(path).LookupDurable(Id);

        act.Should().Throw<OperationLedgerUnreadableException>();
    }

    [Fact]
    public void R7_H1_DurableLookup_InvalidUtf8LineThatMayHoldTheRecord_IsUnreadable()
    {
        var path = TempPath();
        var bytes = new List<byte>(Encoding.UTF8.GetBytes("{\"operationId\":\"" + Id + "\",\"state\":\"submitted\",\"x\":\""));
        bytes.AddRange(new byte[] { 0xC3, 0x28 }); // an invalid UTF-8 sequence
        bytes.AddRange(Encoding.UTF8.GetBytes("\"}\n"));
        bytes.AddRange(Encoding.UTF8.GetBytes(PythonLine("ln:fixture-string-other")));
        File.WriteAllBytes(path, bytes.ToArray());

        var act = () => new OperationLedger(path).LookupDurable(Id);

        act.Should().Throw<OperationLedgerUnreadableException>();
    }

    [Fact]
    public void R7_H1_DurableLookup_PartialLastLine_IsSkipped()
    {
        var path = TempPath();
        // A writer is mid-append: the last line has no newline yet and does not parse.
        File.WriteAllText(path, PythonLine("ln:fixture-string-other") + "{\"operationId\":\"" + Id + "\",\"sta");

        new OperationLedger(path).LookupDurable(Id).Should().BeNull();
    }

    // Smoke 6 ruling (5): a torn last line and a missing file both count as "no record"; only a
    // failed read is unreadable.

    [Fact]
    public void R7_S6_TornLastLineNamingTheOperation_IsNoRecord_AndTryBeginSubmissionProceeds()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine(Id)[..40]); // a writer stopped mid-line before the newline
        var ledger = new OperationLedger(path);

        ledger.LookupDurable(Id).Should().BeNull();
        ledger.TryBeginSubmission(Id, 100, "nwc", out _).Should().BeTrue();
        new OperationLedger(path).LookupDurable(Id)!.State.Should().Be(OperationState.Submitted,
            "the append after a torn fragment is read back, so the next reader sees the submission");
    }

    [Fact]
    public void R7_S6_TornFragmentCompletedByAnotherOperationsLine_IsNoRecord_ForTheTornOperation()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine(Id)[..40] + PythonLine("ln:fixture-string-other"));

        var ledger = new OperationLedger(path);
        ledger.LookupDurable(Id).Should().BeNull();
        ledger.LookupDurable("ln:fixture-string-other")!.State.Should().Be(OperationState.Submitted);
    }

    [Fact]
    public void R7_S6_MissingFile_IsNoRecord_AndTryBeginSubmissionProceeds()
    {
        var path = TempPath();
        var ledger = new OperationLedger(path);
        ledger.LookupDurable(Id).Should().BeNull();
        ledger.TryBeginSubmission(Id, 100, "nwc", out _).Should().BeTrue();
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void R7_H1_DurableLookup_UndecodableLineForAnotherOperation_IsSkipped()
    {
        var path = TempPath();
        File.WriteAllText(path, "{\"operationId\":\"ln:fixture-string-other\",\"sta\n" + PythonLine(Id));

        new OperationLedger(path).LookupDurable(Id)!.State.Should().Be(OperationState.Submitted);
    }

    // ── write ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void R7_H2_Append_WhileAnotherProcessHoldsTheFileOpenForAppend_Succeeds()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        using (new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            new OperationLedger(path).RecordSubmitted(Id, 100, "nwc");

        new OperationLedger(path).LookupDurable(Id)!.State.Should().Be(OperationState.Submitted);
    }

    [Fact]
    public void R7_H2_RecordSubmitted_AppendFails_Throws_AndKeepsNoRecord()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        var ledger = new OperationLedger(path);
        using (new ReadOnlyFile(path)) // a real write failure on every platform
        {
            var act = () => ledger.RecordSubmitted(Id, 100, "nwc");
            act.Should().Throw<OperationLedgerWriteException>().Which.LedgerPath.Should().Be(path);
        }

        ledger.Lookup(Id).Should().BeNull("a 'submitted' record that was not written stops the wallet call, so nothing was submitted");
        ledger.LookupDurable(Id).Should().BeNull();
    }

    [Fact]
    public void R7_H2_TryBeginSubmission_AppendFails_Throws_AndKeepsNoRecord()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        var ledger = new OperationLedger(path);
        using (new ReadOnlyFile(path))
        {
            var act = () => ledger.TryBeginSubmission("onchain:fixture-string-r7", 5000, "strike", out _);
            act.Should().Throw<OperationLedgerWriteException>();
        }

        ledger.TryBeginSubmission("onchain:fixture-string-r7", 5000, "strike", out _).Should().BeTrue();
    }

    [Fact]
    public void R7_H1_TryBeginSubmission_UnreadableLedger_Throws()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        var ledger = new OperationLedger(path);
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var act = () => ledger.TryBeginSubmission("onchain:fixture-string-r7", 5000, "strike", out _);

        act.Should().Throw<OperationLedgerUnreadableException>();
    }

    // ── rotation ────────────────────────────────────────────────────────────────────

    [Fact]
    public void R7_L8_Rotation_MoveFails_KeepsThePreviousGeneration()
    {
        var path = TempPath();
        // The rotated name is a directory holding the previous generation: the move fails on every
        // platform (Linux rename(2) answers EISDIR, Windows MoveFileEx access denied). Holding the
        // current file without delete sharing fails the move on Windows only: rename(2) ignores
        // open handles.
        var previous = Path.Combine(path + ".1", "previous-generation");
        Directory.CreateDirectory(path + ".1");
        File.WriteAllText(previous, PythonLine("ln:fixture-string-previous-generation"));
        File.WriteAllText(path, PythonLine("ln:fixture-string-current") + new string(' ', 200) + "\n");
        var ledger = new OperationLedger(path, maxBytes: 100);

        ledger.RecordSubmitted(Id, 100, "nwc");

        File.ReadAllText(previous).Should().Contain("ln:fixture-string-previous-generation",
            "a failed move deletes nothing");
        var current = File.ReadAllText(path);
        current.Should().Contain("ln:fixture-string-current", "the current file was not moved away");
        current.Should().Contain(Id, "the record is appended to the current file when the move fails");
        File.Exists(path + ".lock").Should().BeFalse("the rotation lock is released");
    }

    [Fact]
    public void R7_L8_Rotation_MoveSucceeds_CurrentBecomesTheRotatedFile()
    {
        var path = TempPath();
        File.WriteAllText(path + ".1", PythonLine("ln:fixture-string-oldest"));
        File.WriteAllText(path, PythonLine("ln:fixture-string-current") + new string(' ', 200) + "\n");

        new OperationLedger(path, maxBytes: 100).RecordSubmitted(Id, 100, "nwc");

        File.ReadAllText(path + ".1").Should().Contain("ln:fixture-string-current");
        File.ReadAllText(path).Should().Contain(Id);
    }

    // ── the idempotent wallet: no wallet call unless the ledger says so ──────────────

    [Fact]
    public async Task R7_H2_IdempotentWallet_SubmittedAppendFails_WalletNotCalled_RefusedNamingTheLedger()
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.RecordSubmitted(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>()))
            .Throws(new OperationLedgerWriteException("fixture-ledger-path.jsonl", "disk full"));
        var inner = new CountingWallet();

        var result = await new IdempotentWalletService(inner, ledger.Object).PayInvoiceAsync(Invoice);

        inner.PayCount.Should().Be(0, "the wallet is never asked when the 'submitted' record could not be written");
        result.Success.Should().BeFalse();
        result.IsPending.Should().BeFalse();
        result.ErrorCode.Should().Be(IdempotentWalletService.LedgerWriteFailedCode);
        result.ErrorMessage.Should().StartWith(IdempotentWalletService.NotSentPrefix);
        result.ErrorMessage.Should().Contain("fixture-ledger-path.jsonl");
        ledger.Verify(l => l.RecordOutcome(It.IsAny<string>(), It.IsAny<OperationState>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task R7_H1_IdempotentWallet_UnreadableLedger_WalletNotCalled()
    {
        var ledger = new Mock<IOperationLedger>();
        ledger.Setup(l => l.LookupDurable(It.IsAny<string>()))
            .Throws(new OperationLedgerUnreadableException("fixture-ledger-path.jsonl", "sharing violation"));
        var inner = new CountingWallet();

        var result = await new IdempotentWalletService(inner, ledger.Object).PayInvoiceAsync(Invoice);

        inner.PayCount.Should().Be(0);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(IdempotentWalletService.LedgerUnreadableCode);
        result.ErrorMessage.Should().Contain("fixture-ledger-path.jsonl");
        ledger.Verify(l => l.RecordSubmitted(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task R7_H2_IdempotentWallet_OnChain_LedgerWriteFails_NotSent()
    {
        var ledger = new Mock<IOperationLedger>();
        OperationRecord? none = null;
        ledger.Setup(l => l.TryBeginSubmission(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), out none))
            .Throws(new OperationLedgerWriteException("fixture-ledger-path.jsonl", "disk full"));
        var inner = new CountingWallet();

        var result = await new IdempotentWalletService(inner, ledger.Object).SendOnChainAsync("bc1qfixturestringaddress", 5000);

        inner.SendCount.Should().Be(0);
        result.Success.Should().BeFalse();
        result.Submitted.Should().BeFalse("nothing reached the provider");
        result.ErrorCode.Should().Be(IdempotentWalletService.LedgerWriteFailedCode);
    }

    [Fact]
    public async Task R7_H1_IdempotentWallet_OnChain_UnreadableLedger_NotSent()
    {
        var ledger = new Mock<IOperationLedger>();
        OperationRecord? none = null;
        ledger.Setup(l => l.TryBeginSubmission(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), out none))
            .Throws(new OperationLedgerUnreadableException("fixture-ledger-path.jsonl", "sharing violation"));
        var inner = new CountingWallet();

        var result = await new IdempotentWalletService(inner, ledger.Object).SendOnChainAsync("bc1qfixturestringaddress", 5000);

        inner.SendCount.Should().Be(0);
        result.Success.Should().BeFalse();
        result.Submitted.Should().BeFalse();
        result.ErrorCode.Should().Be(IdempotentWalletService.LedgerUnreadableCode);
    }

    [Fact]
    public async Task R7_H1_IdempotentWallet_RealLedgerHeldForAppendByAnotherProcess_SubmittedInvoiceNotPaidAgain()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine(IdempotentWalletService.DeriveOperationId(Invoice)));
        var inner = new CountingWallet();
        using var other = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        var result = await new IdempotentWalletService(inner, new OperationLedger(path)).PayInvoiceAsync(Invoice);

        inner.PayCount.Should().Be(0);
        result.ErrorCode.Should().Be("ALREADY_SUBMITTED");
    }

    /// <summary>
    /// The real chain the payment tools use (L402 client → idempotent wallet → wallet): a failed
    /// 'submitted' append reaches the caller as the "Payment failed: " + ledger-write prefix the
    /// signup and claim match, the budget reservation is released, and the wallet is never asked.
    /// </summary>
    [Fact]
    public async Task R7_H2_RealChain_PayChallenge_LedgerWriteFails_ReleasesTheReservation_WalletNotAsked()
    {
        var path = TempPath();
        File.WriteAllText(path, PythonLine("ln:fixture-string-other"));
        var inner = new CountingWallet();
        var budget = new Mock<IBudgetService>();
        budget.Setup(b => b.TryReserveAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long amt, CancellationToken _) => SpendReservationResult.Reserved("fixture-res", amt));
        var client = new L402HttpClient(new HttpClient(), new IdempotentWalletService(inner, new OperationLedger(path)),
            budget.Object, new Mock<IPaymentHistoryService>().Object);
        var invoice = TestInvoices.Build("lnbc1000n");

        Exception? thrown;
        using (new ReadOnlyFile(path)) // the append cannot open the file, on every platform
            thrown = await Record.ExceptionAsync(() => client.PayChallengeAsync("fixture-string-macaroon", invoice, 1000));

        thrown.Should().BeOfType<InvalidOperationException>();
        thrown!.Message.Should().StartWith("Payment failed: " + IdempotentWalletService.LedgerWriteRefusalPrefix)
            .And.Contain(path);
        inner.PayCount.Should().Be(0);
        budget.Verify(b => b.ReleaseReservation("fixture-res"), Times.Once);
        budget.Verify(b => b.CommitReservation(It.IsAny<string>(), It.IsAny<long>()), Times.Never);
    }

    private sealed class CountingWallet : IWalletService
    {
        public int PayCount { get; private set; }
        public int SendCount { get; private set; }
        public bool IsConfigured => true;
        public string ProviderName => "Counting";

        public Task<NwcPaymentResult> PayInvoiceAsync(string bolt11, CancellationToken cancellationToken = default)
        {
            PayCount++;
            return Task.FromResult(NwcPaymentResult.Failed("NO_ROUTE", "no route"));
        }

        public Task<OnChainPaymentResult> SendOnChainAsync(string address, long amountSats, CancellationToken cancellationToken = default)
        {
            SendCount++;
            return Task.FromResult(new OnChainPaymentResult { Success = false, Submitted = false, ErrorCode = "X" });
        }

        public Task<NwcBalanceInfo> GetBalanceAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WalletInvoiceResult> CreateInvoiceAsync(long amountSats, string? memo = null, int expirySecs = 3600, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WalletInvoiceStatus> GetInvoiceStatusAsync(string invoiceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<WalletTickerResult> GetTickerAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public NwcConfig? GetConfig() => null;
        public Task<CurrencyExchangeResult> ExchangeCurrencyAsync(string sourceCurrency, string targetCurrency, decimal amount, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<MultiCurrencyBalance> GetAllBalancesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
