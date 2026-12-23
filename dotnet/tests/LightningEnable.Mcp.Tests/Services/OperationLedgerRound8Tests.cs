using System.Text.Json.Nodes;
using FluentAssertions;
using LightningEnable.Mcp.Models;
using LightningEnable.Mcp.Services;

namespace LightningEnable.Mcp.Tests.Services;

/// <summary>
/// Round 8 (seventh review), contract <c>operationLedger</c>: H1 appends are atomic across
/// processes of either port (an append-only handle on Windows, O_APPEND on POSIX, one write per
/// line, flushed); rotation is serialized by the cross-port lock-file helper on
/// <c>operations.jsonl.lock</c>; readers read the live file first, then <c>.1</c>, again if the live
/// file changed meanwhile. M4: in strict mode a line naming the operation with a state that is not
/// one of the defined names is unreadable.
/// </summary>
public class OperationLedgerRound8Tests
{
    private static string TempPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "op-ledger-r8-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "operations.jsonl");
    }

    private static string Line(string id, string state = "submitted") =>
        "{\"type\":\"operation\",\"operationId\":\"" + id + "\",\"state\":\"" + state
        + "\",\"amountSats\":100,\"timestamp\":\"2026-12-23T00:00:00.000Z\"}\n";

    private static (int Ok, int Bad, HashSet<string> Ids) Count(string path)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var bad = 0;
        foreach (var f in new[] { path + ".1", path })
        {
            if (!File.Exists(f)) continue;
            foreach (var l in File.ReadAllText(f).Split('\n'))
            {
                if (l.Trim().Length == 0) continue;
                try { ids.Add(JsonNode.Parse(l)!["operationId"]!.GetValue<string>()); }
                catch { bad++; }
            }
        }
        return (ids.Count, bad, ids);
    }

    // ── H1: concurrent appends lose nothing ─────────────────────────────────────────

    [Fact]
    public void R8_H1_EightWritersFourHundredEach_SeparateHandles_NoneLost_NoneUndecodable()
    {
        var path = TempPath();
        const int writers = 8, each = 400;
        using var go = new ManualResetEventSlim();
        var errors = 0;
        var threads = Enumerable.Range(0, writers).Select(w => new Thread(() =>
        {
            go.Wait();
            for (var i = 0; i < each; i++)
            {
                // No in-process lock: each append opens its own OS handle, like a separate process.
                try { OperationLedger.AppendLineToFile(path, Line($"ln:w{w}-{i:D6}").TrimEnd('\n')); }
                catch { Interlocked.Increment(ref errors); }
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        go.Set();
        threads.ForEach(t => t.Join());

        var (ok, bad, _) = Count(path);
        errors.Should().Be(0);
        bad.Should().Be(0, "no line is torn or interleaved");
        ok.Should().Be(writers * each, "no append is lost");
    }

    // ── H1.3 / M3: live first, then .1, again if the live file changed (reviewer probe P1) ──

    [Fact]
    public void R8_P1_RotationBetweenTheReads_TheRecordIsStillFound()
    {
        var path = TempPath();
        File.WriteAllText(path, Line("ln:fixture-string-p1"));
        var rotated = false;
        using (OperationLedger.InjectBetweenReads(() =>
               {
                   if (rotated) return;
                   rotated = true;
                   File.Move(path, path + ".1", overwrite: true); // another process rotates now
               }))
        {
            new OperationLedger(path).LookupDurable("ln:fixture-string-p1")!.State
                .Should().Be(OperationState.Submitted);
        }
        rotated.Should().BeTrue();
    }

    [Fact]
    public void R8_H1_ARecordInTheLiveFileWins_OverTheRotatedFile()
    {
        var path = TempPath();
        File.WriteAllText(path + ".1", Line("ln:fixture-string-w", "failed_no_funds"));
        File.WriteAllText(path, Line("ln:fixture-string-w", "submitted"));

        new OperationLedger(path).LookupDurable("ln:fixture-string-w")!.State.Should().Be(OperationState.Submitted);
    }

    [Fact]
    public void R8_H1_ALiveFileThatKeepsChanging_IsUnreadable()
    {
        var path = TempPath();
        File.WriteAllText(path, Line("ln:fixture-string-0"));
        var n = 0;
        using (OperationLedger.InjectBetweenReads(() =>
               {
                   n++;
                   File.Move(path, path + ".1", overwrite: true);
                   File.WriteAllText(path, Line($"ln:fixture-string-{n}"));
               }))
        {
            var act = () => new OperationLedger(path).LookupDurable("ln:absent");
            act.Should().Throw<OperationLedgerUnreadableException>();
        }
    }

    // ── H1.2: rotation is serialized by the lock helper, and never refuses an append ──

    [Fact]
    public void R8_H1_Rotation_TakesTheLock_AndLeavesNoLockBehind()
    {
        var path = TempPath();
        var ledger = new OperationLedger(path, maxBytes: 300);
        for (var i = 0; i < 5; i++) ledger.RecordSubmitted($"ln:fixture-string-r{i}", 1, "nwc");

        File.Exists(path + ".1").Should().BeTrue("the file passed maxBytes and was rotated");
        File.Exists(path + ".lock").Should().BeFalse("the rotation lock is released");
        Count(path).Ok.Should().Be(5);
    }

    [Fact]
    public void R8_H1_RotationLockHeldElsewhere_SkipsRotation_AndStillAppends()
    {
        var path = TempPath();
        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 10).Select(i => Line($"ln:fixture-string-old{i}"))));
        File.WriteAllText(path + ".lock", "{\"pid\":1,\"token\":\"fixture-string-other-process\"}"); // fresh: held
        var ledger = new OperationLedger(path, maxBytes: 300) { RotationLockTimeout = TimeSpan.FromMilliseconds(100) };

        ledger.RecordSubmitted("ln:fixture-string-new", 1, "nwc");

        File.Exists(path + ".1").Should().BeFalse("rotation waits for the lock; it is skipped this time");
        new OperationLedger(path).LookupDurable("ln:fixture-string-new")!.State.Should().Be(OperationState.Submitted);
        File.ReadAllText(path + ".lock").Should().Contain("fixture-string-other-process", "another process's lock is untouched");
    }

    [Fact]
    public void R8_H1_RotationRechecksTheSizeUnderTheLock()
    {
        var path = TempPath();
        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 10).Select(i => Line($"ln:fixture-string-old{i}"))));
        var ledger = new OperationLedger(path, maxBytes: 300);
        // Between the size check and the lock, another process rotated: the live file is small again.
        using (OperationLedger.InjectBeforeRotationRecheck(() =>
               {
                   File.Move(path, path + ".1", overwrite: true);
                   File.WriteAllText(path, Line("ln:fixture-string-after-other-rotation"));
               }))
        {
            ledger.RecordSubmitted("ln:fixture-string-mine", 1, "nwc");
        }

        Count(path).Ids.Should().Contain(new[]
        {
            "ln:fixture-string-old0", "ln:fixture-string-after-other-rotation", "ln:fixture-string-mine",
        }, "no second rotation dropped the generation the other process just rotated");
    }

    // ── M4: an undefined state on a line naming the operation is unreadable ──────────

    [Theory]
    [InlineData("in_flight")]
    [InlineData("InFlight")]
    [InlineData("refunded")]
    [InlineData("")]
    [InlineData("4")]
    [InlineData("99")]
    public void R8_M4_UndefinedState_OnALineNamingTheOperation_IsUnreadable(string state)
    {
        var path = TempPath();
        File.WriteAllText(path, Line("ln:fixture-string-m4", state));

        var act = () => new OperationLedger(path).LookupDurable("ln:fixture-string-m4");

        act.Should().Throw<OperationLedgerUnreadableException>();
    }

    [Theory]
    [InlineData("in_flight")]
    [InlineData("4")]
    public void R8_M4_UndefinedState_OnAnotherOperationsLine_IsSkipped(string state)
    {
        var path = TempPath();
        File.WriteAllText(path, Line("ln:fixture-string-other", state) + Line("ln:fixture-string-m4"));

        new OperationLedger(path).LookupDurable("ln:fixture-string-m4")!.State.Should().Be(OperationState.Submitted);
    }

    [Theory]
    [InlineData("submitted", OperationState.Submitted)]
    [InlineData("Submitted", OperationState.Submitted)]
    [InlineData("failed_no_funds", OperationState.FailedNoFunds)]
    [InlineData("FailedNoFunds", OperationState.FailedNoFunds)]
    [InlineData("failed", OperationState.FailedNoFunds)]
    [InlineData("unknown", OperationState.Unknown)]
    [InlineData("settled", OperationState.Settled)]
    [InlineData("pending", OperationState.Pending)]
    public void R8_M4_DefinedStates_FromEitherPort_StillParse(string state, OperationState expected)
    {
        var path = TempPath();
        File.WriteAllText(path, Line("ln:fixture-string-ok", state));
        new OperationLedger(path).LookupDurable("ln:fixture-string-ok")!.State.Should().Be(expected);
    }
}
