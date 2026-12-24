"""Round 8 (final review): the operation ledger under concurrency, and the paying answers.

H1: appends are atomic across processes (Windows: a handle with FILE_APPEND_DATA only and
read|write|delete sharing; POSIX: O_APPEND), one write per complete line, flushed to disk;
rotation is serialized by ``operations.jsonl.lock`` (skipped, never refused, when the lock
is busy) and re-checks the size under the lock; readers read the live file first, then
``.1``, and read again when the live file's identity changed meanwhile.
H2 (both-ports half): a fresh pre-wallet refusal goes back to ``challenge`` with
``payment_refused`` and never becomes ``payment_state_unknown`` because the ledger is
unreadable.
M5: ``lookup_durable`` trusts the disk first. M7: a resumed paying signup refused by the
budget gate answers ``payment_refused``.

Temporary storage only; worker processes get a temporary HOME; no network, no payment.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
from pathlib import Path

import pytest

from lightning_enable_mcp import operation_ledger as ol
from lightning_enable_mcp.config import ApprovalLevel
from lightning_enable_mcp.idempotent_wallet import IdempotentWallet, _derive_operation_id
from lightning_enable_mcp.operation_ledger import (
    LedgerReadError,
    OperationLedger,
    OperationState,
)
from lightning_enable_mcp.tools import _signup_state as ss
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_producer_sell_url import INVOICE as CLAIM_INVOICE
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    call,
    env,
    make_budget,
    queue_quote_and_challenge,
)
from tests.test_signup_result_parity import API, EMAIL, Server, make_client, run, write_state

SRC = Path(__file__).resolve().parents[1] / "src"


def _line(op: str, state: str = "submitted") -> str:
    return json.dumps({"type": "operation", "operationId": op, "state": state,
                       "amountSats": 1}) + "\n"


# ── H1: atomic appends across processes ─────────────────────────────────────────────────

_WORKER = r"""
import sys, time
from pathlib import Path
from lightning_enable_mcp.operation_ledger import OperationLedger
path, tag, count, start = Path(sys.argv[1]), sys.argv[2], int(sys.argv[3]), float(sys.argv[4])
while time.time() < start:
    time.sleep(0.001)
written = 0
for i in range(count):
    OperationLedger(path).record_submitted(f"ln:{tag}-{i:06d}", 1, "p" * int(sys.argv[5]))
    written += 1
print(written)
"""


def run_writers(tmp_path: Path, procs: int, count: int, pad: int) -> tuple[int, int, int]:
    """``procs`` processes append ``count`` records each; (written, distinct found, bad)."""
    ledger = tmp_path / "operations.jsonl"
    child_env = {k: v for k, v in os.environ.items() if k not in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_HOSTED",
        "LIGHTNING_ENABLE_CONTAINER", "LIGHTNING_ENABLE_PERSISTENT_STORAGE")}
    child_env.update(HOME=str(tmp_path), USERPROFILE=str(tmp_path), PYTHONPATH=str(SRC),
               PYTHONDONTWRITEBYTECODE="1")
    start = time.time() + 2
    workers = [
        subprocess.Popen([sys.executable, "-c", _WORKER, str(ledger), f"w{i}", str(count),
                          str(start), str(pad)],
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=child_env, cwd=str(tmp_path))
        for i in range(procs)
    ]
    written = 0
    for worker in workers:
        out, err = worker.communicate(timeout=600)
        assert worker.returncode == 0, err.decode()[-800:]
        written += int(out.decode().strip())
    found: set = set()
    bad = 0
    for f in (ledger.with_name(ledger.name + ".1"), ledger):
        if not f.exists():
            continue
        for raw in f.read_bytes().split(b"\n"):
            if not raw.strip():
                continue
            try:
                found.add(json.loads(raw)["operationId"])
            except ValueError:
                bad += 1
    return written, len(found), bad


def test_concurrent_writers_lose_no_line(tmp_path):
    written, found, bad = run_writers(tmp_path, 8, 400, 10)
    assert written == 3200
    assert (written - found, bad) == (0, 0)


def test_long_lines_are_not_torn_by_concurrent_writers(tmp_path):
    written, found, bad = run_writers(tmp_path, 4, 100, 10000)
    assert (written - found, bad) == (0, 0)


def test_every_append_is_one_write_and_flushed_to_disk(tmp_path, monkeypatch):
    writes: list[bytes] = []
    synced: list[int] = []
    real_write, real_fsync = os.write, os.fsync

    def write(fd, data):
        writes.append(bytes(data))
        return real_write(fd, data)

    def fsync(fd):
        synced.append(fd)
        return real_fsync(fd)

    monkeypatch.setattr(ol.os, "write", write)
    monkeypatch.setattr(ol.os, "fsync", fsync)
    OperationLedger(tmp_path / "operations.jsonl").record_submitted("ln:one", 1, "fixture")
    assert b"\r" not in (tmp_path / "operations.jsonl").read_bytes(), "binary: LF only"
    lines = [w for w in writes if b"ln:one" in w]
    assert len(lines) == 1 and lines[0].endswith(b"\n") and lines[0].count(b"\n") == 1
    assert synced, "the append is flushed to disk"


@pytest.mark.skipif(sys.platform != "win32", reason="Windows access rights")
def test_the_windows_append_handle_has_append_data_only(tmp_path, monkeypatch):
    import ctypes

    seen: list[tuple[int, int]] = []
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    real = kernel32.CreateFileW

    class Spy:
        def __getattr__(self, name):
            return getattr(kernel32, name)

        @property
        def CreateFileW(self):  # noqa: N802 — the Win32 name
            def create(path, access, share, *rest):
                seen.append((access, share))
                return real(path, access, share, *rest)

            create.argtypes = real.argtypes
            create.restype = real.restype
            return create

    monkeypatch.setattr(ol, "_kernel32", lambda: Spy())
    OperationLedger(tmp_path / "operations.jsonl").record_submitted("ln:one", 1, "fixture")
    FILE_APPEND_DATA, FILE_WRITE_DATA = 0x0004, 0x0002
    appends = [(a, s) for a, s in seen if a & FILE_APPEND_DATA]
    assert appends, seen
    for access, share in appends:
        assert not access & FILE_WRITE_DATA
        assert access == FILE_APPEND_DATA | 0x100000  # | SYNCHRONIZE, exactly as .NET
        assert share == 0x7  # read | write | delete


# ── H1: rotation is serialized and re-checked ───────────────────────────────────────────


def test_rotation_is_skipped_while_the_lock_is_held_and_the_append_still_lands(
    tmp_path, monkeypatch
):
    from lightning_enable_mcp.credential_store import acquire_lock_file, release_lock_file

    path = tmp_path / "operations.jsonl"
    path.write_text(_line("ln:old") * 50, encoding="utf-8")
    monkeypatch.setattr(ol, "MAX_OPERATIONS_BYTES", 100)
    monkeypatch.setattr(ol, "ROTATION_LOCK_TIMEOUT_SECONDS", 0.2)
    lock = path.with_name(path.name + ".lock")
    token = acquire_lock_file(lock, 1, 600)
    try:
        OperationLedger(path).record_submitted("ln:new", 1, "fixture")
    finally:
        release_lock_file(lock, token)
    assert not path.with_name(path.name + ".1").exists(), "not rotated without the lock"
    assert "ln:new" in path.read_text(encoding="utf-8")


def test_rotation_lock_timings_match_the_contract():
    assert (ol.ROTATION_LOCK_TIMEOUT_SECONDS, ol.ROTATION_LOCK_STALE_SECONDS) == (2, 30)


def test_rotation_takes_the_lock_and_rechecks_the_size(tmp_path, monkeypatch):
    path = tmp_path / "operations.jsonl"
    path.write_text(_line("ln:old") * 50, encoding="utf-8")
    monkeypatch.setattr(ol, "MAX_OPERATIONS_BYTES", 100)
    taken: list[Path] = []
    real = ol._acquire_rotation_lock

    def acquire(lock):
        taken.append(lock)
        token = real(lock)
        # Another process rotated while this one waited for the lock.
        os.replace(path, path.with_name(path.name + ".1"))
        return token

    monkeypatch.setattr(ol, "_acquire_rotation_lock", acquire)
    OperationLedger(path).record_submitted("ln:new", 1, "fixture")
    assert taken == [path.with_name(path.name + ".lock")]
    older = path.with_name(path.name + ".1").read_text(encoding="utf-8")
    assert "ln:old" in older, "the size re-check under the lock does not rotate twice"
    assert "ln:new" in path.read_text(encoding="utf-8")


# ── H1/M3: live-first reads with an identity re-check (reviewer probe P1) ───────────────


def test_a_rotation_during_a_read_never_hides_a_record(tmp_path, monkeypatch):
    path = tmp_path / "operations.jsonl"
    older = path.with_name(path.name + ".1")
    path.write_text(_line("ln:target"), encoding="utf-8")
    older.write_text(_line("ln:older"), encoding="utf-8")
    real = ol._read_bytes
    rotated = []

    def read(p):
        data = real(p)
        if not rotated:
            rotated.append(p)
            # Another process rotates right after this read, then appends to a new live file.
            os.replace(path, older)
            path.write_text(_line("ln:after"), encoding="utf-8")
        return data

    monkeypatch.setattr(ol, "_read_bytes", read)
    record = OperationLedger(path).lookup_durable("ln:target")
    assert rotated[0] == path, "the live file is read first"
    assert record is not None and record.state == OperationState.SUBMITTED


def test_a_live_file_that_keeps_changing_is_unreadable(tmp_path, monkeypatch):
    path = tmp_path / "operations.jsonl"
    path.write_text(_line("ln:x"), encoding="utf-8")
    real = ol._read_bytes

    def read(p):
        data = real(p)
        if p == path:
            os.replace(path, path.with_name(path.name + ".1"))
            path.write_text(_line("ln:x"), encoding="utf-8")
        return data

    monkeypatch.setattr(ol, "_read_bytes", read)
    with pytest.raises(LedgerReadError):
        OperationLedger(path).lookup_durable("ln:y")


def test_a_record_in_the_live_file_wins(tmp_path):
    path = tmp_path / "operations.jsonl"
    path.with_name(path.name + ".1").write_text(_line("ln:x", "submitted"), encoding="utf-8")
    path.write_text(_line("ln:x", "failed_no_funds"), encoding="utf-8")
    assert OperationLedger(path).lookup_durable("ln:x").state == OperationState.FAILED_NO_FUNDS


@pytest.mark.skipif(sys.platform != "win32", reason="Windows sharing modes")
def test_a_reader_does_not_block_rotation(tmp_path):
    path = tmp_path / "operations.jsonl"
    path.write_text(_line("ln:x"), encoding="utf-8")
    handle = ol._open_shared_read(path)
    try:
        os.replace(path, path.with_name(path.name + ".1"))
    finally:
        handle.close()


# ── M5: the disk first (reviewer probe P7) ──────────────────────────────────────────────


def test_lookup_durable_prefers_the_disk_over_a_stale_index(tmp_path):
    path = tmp_path / "operations.jsonl"
    path.write_text(_line("ln:x", "failed_no_funds"), encoding="utf-8")
    mine = OperationLedger(path)
    assert mine.lookup("ln:x").state == OperationState.FAILED_NO_FUNDS  # index loaded
    OperationLedger(path).record_submitted("ln:x", 1, "fixture")  # another process
    assert mine.lookup_durable("ln:x").state == OperationState.SUBMITTED


def test_lookup_durable_keeps_a_record_only_this_process_knows(tmp_path):
    path = tmp_path / "operations.jsonl"
    mine = OperationLedger(path)
    mine.lookup("ln:warm")
    mine._index["ln:mem"] = ol.OperationRecord("ln:mem", OperationState.SUBMITTED, 1)
    assert mine.lookup_durable("ln:mem").state == OperationState.SUBMITTED


# ── M7: a resumed paying signup refused by the budget gate (reviewer probe P10) ─────────


async def test_resumed_paying_signup_refused_by_the_budget_gate(tmp_path):
    path = write_state(tmp_path, "paying")
    client, wallet = make_client(Server())
    answer = await run(
        tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"),
        budget_service=make_budget(level=ApprovalLevel.DENY, denial="fixture-string over budget"),
    )
    assert answer["error"] == "payment_refused", answer
    assert answer["paid"] is False and answer["paidThisCall"] is False
    assert answer["retryable"] is True
    assert wallet.pay_invoice.await_count == 0
    assert ss.SignupState.load(path.parent, API, EMAIL).phase == ss.PAYING


# ── H2: a fresh pre-wallet refusal goes back to challenge ───────────────────────────────


def _unreadable(path: Path, invoice: str) -> OperationLedger:
    op = _derive_operation_id(invoice).encode()
    path.write_bytes(b'{"operationId":"' + op + b'",\xff}\n')
    return OperationLedger(path)


async def test_fresh_signup_with_an_unreadable_ledger_is_payment_refused(tmp_path):
    from tests.test_signup_result_parity import INVOICE

    client, inner = make_client(Server())
    client.wallet = IdempotentWallet(inner, _unreadable(tmp_path / "ops.jsonl", INVOICE))
    answer = await run(tmp_path, client)
    assert answer["error"] == "payment_refused", answer
    assert answer["paid"] is False and answer["paidThisCall"] is False
    assert answer["retryable"] is True
    inner.pay_invoice.assert_not_called()
    state = ss.SignupState.load(tmp_path / "signup", API, EMAIL)
    assert state.phase == ss.CHALLENGE


async def test_fresh_claim_with_an_unreadable_ledger_is_payment_refused(env):
    queue_quote_and_challenge(env)
    inner = env["wallet"]
    env["ledger"] = _unreadable(env["dir"] / "ops.jsonl", CLAIM_INVOICE)
    env["wallet"] = IdempotentWallet(inner, env["ledger"])
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert answer["paid"] is False and answer["paidThisCall"] is False
    assert answer["retryable"] is True
    inner.pay_invoice.assert_not_called()
    states = list((env["dir"] / "claim").glob("sell-*.json"))
    assert [json.loads(p.read_text(encoding="utf-8"))["phase"] for p in states] == [sell.CHALLENGE]


async def test_fresh_claim_budget_refusal_never_reads_the_ledger(env):
    queue_quote_and_challenge(env)
    env["ledger"] = _unreadable(env["dir"] / "ops.jsonl", CLAIM_INVOICE)
    env["budget"] = make_budget(level=ApprovalLevel.DENY, denial="fixture-string over budget")
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert answer["paidThisCall"] is False and answer["retryable"] is True
    env["wallet"].pay_invoice.assert_not_called()


async def test_resumed_claim_with_an_unreadable_ledger_stays_unknown(env):
    from tests.test_producer_sell_url import save_state

    path = save_state(env, sell.PAYING)
    env["ledger"] = _unreadable(env["dir"] / "ops.jsonl", CLAIM_INVOICE)
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert json.loads(path.read_text(encoding="utf-8"))["phase"] == sell.PAYING



# ── Docs: the MPP expiry reads through the strict parser on every Python ────────────────


@pytest.mark.parametrize("text", ["2099-12-23T10:00:00+0000", "2099-12-23 10:00:00Z",
                                  "2099-12-23T10:00:00z"])
def test_mpp_expiry_outside_the_contract_forms_fails_closed_on_every_python(text):
    from lightning_enable_mcp.l402_client import MppChallenge

    # Some Pythons' fromisoformat read these; the strict parser does not, so the challenge
    # is treated as expired (never paid) the same way on 3.10 and on newer versions.
    assert MppChallenge(invoice="fixture-string-inv", expires=text).is_expired() is True


def test_mpp_expiry_without_an_offset_is_utc():
    from lightning_enable_mcp.l402_client import MppChallenge

    assert MppChallenge(invoice="fixture-string-inv", expires="2099-12-23T10:00:00").is_expired() \
        is False


@pytest.mark.parametrize("state", ["fixture-string-state", "", 7, "7", None])
def test_an_undefined_state_on_a_line_naming_the_payment_is_unreadable(tmp_path, state):
    path = tmp_path / "operations.jsonl"
    path.write_text(json.dumps({"type": "operation", "operationId": "ln:x", "state": state,
                                "amountSats": 1}) + "\n", encoding="utf-8")
    with pytest.raises(LedgerReadError):
        OperationLedger(path).lookup_durable("ln:x")
    assert OperationLedger(path).lookup_durable("ln:other") is None
