"""Round 7 (contract ``operationLedger``): the ledger fails closed.

H1: only a ledger file that does not exist reads as empty; any other read failure proves
nothing. Readers and appenders work while another process (either port) holds the file open
for append with read+write sharing (Windows).
H2: when the 'submitted' append fails the wallet is NOT called; the in-process index is left
as it was, so fixing the file lets the same invoice be paid once.
L8: rotation never loses the previous generation when the move fails.
"""

from __future__ import annotations

import sys
import uuid
from pathlib import Path

import pytest

from lightning_enable_mcp import operation_ledger as ol
from lightning_enable_mcp.idempotent_wallet import IdempotentWallet, _derive_operation_id
from lightning_enable_mcp.operation_ledger import LedgerReadError, LedgerWriteError, OperationLedger

INVOICE = "lnbc1000n1p3fixturestringledger"
PREIMAGE = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20"
OP = _derive_operation_id(INVOICE)


class _Wallet:
    def __init__(self):
        self.pay_count = 0

    async def pay_invoice(self, bolt11, *args, **kwargs):
        self.pay_count += 1
        return PREIMAGE


def _blocked(tmp_path: Path) -> Path:
    """A ledger path whose parent is a file: nothing can be appended there."""
    blocker = tmp_path / f"blk-{uuid.uuid4().hex}"
    blocker.write_text("fixture-string", encoding="utf-8")
    return blocker / "operations.jsonl"


# ── H2: fail closed on a failed 'submitted' append ──────────────────────────────────────


def test_record_submitted_raises_and_leaves_the_index_as_it_was(tmp_path):
    ledger = OperationLedger(_blocked(tmp_path))
    with pytest.raises(LedgerWriteError) as caught:
        ledger.record_submitted(OP, 100, "fixture")
    assert str(ledger.path) in str(caught.value) and caught.value.path == ledger.path
    assert ledger.lookup(OP) is None


@pytest.mark.asyncio
async def test_the_wallet_is_not_called_when_the_append_fails(tmp_path):
    path = _blocked(tmp_path)
    ledger = OperationLedger(path)
    wallet = _Wallet()
    guarded = IdempotentWallet(wallet, ledger)

    with pytest.raises(LedgerWriteError):
        await guarded.pay_invoice(INVOICE)
    assert wallet.pay_count == 0

    # Fixed: the same invoice is paid exactly once, by the same process.
    path.parent.unlink()
    assert await guarded.pay_invoice(INVOICE) == PREIMAGE
    assert wallet.pay_count == 1


def test_outcome_appends_stay_best_effort(tmp_path):
    """Only the 'submitted' record gates the wallet; an outcome record that cannot be
    written is logged (the wallet already answered)."""
    ledger = OperationLedger(_blocked(tmp_path))
    ledger.record_outcome(OP, ol.OperationState.SETTLED, None)  # no raise


# ── H1: reads ───────────────────────────────────────────────────────────────────────────


def test_only_a_missing_file_reads_as_empty(tmp_path):
    assert OperationLedger(tmp_path / "missing.jsonl").never_submitted_on_disk(OP) is True
    directory = tmp_path / "is-a-directory.jsonl"
    directory.mkdir()
    assert OperationLedger(directory).never_submitted_on_disk(OP) is False


def test_a_torn_last_line_is_tolerated_a_bad_middle_line_is_not(tmp_path):
    good = '{"type":"operation","operationId":"ln:other","state":"settled","amountSats":1}'
    torn = tmp_path / "torn.jsonl"
    torn.write_text(good + "\n" + '{"type":"operation","operationId":"ln:x', encoding="utf-8")
    assert OperationLedger(torn).never_submitted_on_disk(OP) is True

    # Round 7 ruling: a complete bad line counts only when it names this operation.
    middle = tmp_path / "middle.jsonl"
    middle.write_text(good + "\nfixture-string-not-json " + OP + "\n" + good + "\n",
                      encoding="utf-8")
    assert OperationLedger(middle).never_submitted_on_disk(OP) is False
    other = tmp_path / "other.jsonl"
    other.write_text(good + "\nfixture-string-not-json\n" + good + "\n", encoding="utf-8")
    assert OperationLedger(other).never_submitted_on_disk(OP) is True

    undecodable = tmp_path / "undecodable.jsonl"
    undecodable.write_bytes(
        good.encode() + b"\n" + OP.encode() + b"\xff\xfe\xfd\n" + good.encode() + b"\n"
    )
    assert OperationLedger(undecodable).never_submitted_on_disk(OP) is False


windows_only = pytest.mark.skipif(sys.platform != "win32", reason="Windows sharing modes")


def _hold(path: Path, share: int):
    """Open ``path`` for append the way another process would (CreateFileW)."""
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateFileW.restype = wintypes.HANDLE
    kernel32.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                     wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD,
                                     wintypes.HANDLE]
    FILE_APPEND_DATA, OPEN_ALWAYS = 0x0004, 4
    handle = kernel32.CreateFileW(str(path), FILE_APPEND_DATA, share, None, OPEN_ALWAYS, 0x80, None)
    assert handle not in (None, wintypes.HANDLE(-1).value), ctypes.get_last_error()
    return lambda: kernel32.CloseHandle(handle)


@windows_only
@pytest.mark.asyncio
async def test_read_and_append_work_while_another_process_holds_the_file(tmp_path):
    path = tmp_path / "operations.jsonl"
    path.write_text("", encoding="utf-8")
    close = _hold(path, share=0x1 | 0x2)  # FILE_SHARE_READ | FILE_SHARE_WRITE
    try:
        ledger = OperationLedger(path)
        assert ledger.never_submitted_on_disk(OP) is True
        wallet = _Wallet()
        assert await IdempotentWallet(wallet, ledger).pay_invoice(INVOICE) == PREIMAGE
        assert OperationLedger(path).never_submitted_on_disk(OP) is False
    finally:
        close()


@windows_only
@pytest.mark.asyncio
async def test_an_exclusive_holder_proves_nothing_and_blocks_the_payment(tmp_path):
    path = tmp_path / "operations.jsonl"
    path.write_text("", encoding="utf-8")
    close = _hold(path, share=0)
    try:
        ledger = OperationLedger(path)
        assert ledger.never_submitted_on_disk(OP) is False  # unreadable, not "never"
        wallet = _Wallet()
        # Round 7 (.NET match): the read fails first (LEDGER_UNREADABLE), before any write.
        with pytest.raises(LedgerReadError):
            await IdempotentWallet(wallet, OperationLedger(path)).pay_invoice(INVOICE)
        assert wallet.pay_count == 0
    finally:
        close()


# ── L8: rotation ────────────────────────────────────────────────────────────────────────


def test_a_failed_rotation_keeps_both_generations(tmp_path, monkeypatch):
    path = tmp_path / "operations.jsonl"
    backup = tmp_path / "operations.jsonl.1"
    backup.write_text('{"type":"operation","operationId":"ln:old","state":"settled","amountSats":1}\n',
                      encoding="utf-8")
    path.write_text('{"type":"operation","operationId":"ln:live","state":"submitted","amountSats":1}\n',
                    encoding="utf-8")
    monkeypatch.setattr(ol, "MAX_OPERATIONS_BYTES", 1)

    def refuse(*a, **k):
        raise PermissionError("fixture-string in use")

    monkeypatch.setattr(ol.os, "replace", refuse)
    ledger = OperationLedger(path)
    ledger.record_submitted(OP, 1, "fixture")
    fresh = OperationLedger(path)
    assert {"ln:old", "ln:live", OP} <= set(fresh._read_files(strict=True))
