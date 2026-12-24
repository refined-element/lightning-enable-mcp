"""
Operation Ledger

Durable, append-only idempotency/restart-safety record at
``~/.lightning-enable/operations.jsonl`` — one JSON object per line.

It records that a payment intent was submitted / settled / failed so a retry — even
one that spans a process restart — cannot cause a blind duplicate payment: the
idempotency guard (see ``idempotent_wallet``) consults ``lookup`` before paying and
refuses to re-submit an operation already in a money-moving state. Stores NO secrets
(no preimage, macaroon, invoice, or connection string) — only an opaque operation id,
amount, provider, and a public payment hash. Mirrors the .NET ``OperationLedger``.

This is distinct from the receipt log (which proves an observed outcome); the ledger
governs execution/idempotency.
"""

import json
import re
import logging
import os
from dataclasses import dataclass
from datetime import datetime, timezone
from enum import Enum
from pathlib import Path
from typing import Optional

logger = logging.getLogger("lightning-enable-mcp.operation-ledger")

OPERATIONS_FILENAME = "operations.jsonl"
MAX_OPERATIONS_BYTES = 5 * 1024 * 1024  # 5 MB, rotate to ".1"

#: Rotation is serialized across processes (either port) by ``operations.jsonl.lock``, the
#: shared lock-file helper. A busy lock skips rotation this time: never a reason to refuse.
ROTATION_LOCK_TIMEOUT_SECONDS = 2.0
ROTATION_LOCK_STALE_SECONDS = 30.0
#: A read is repeated while the live file's identity changes under it (a rotation).
READ_ATTEMPTS = 5

_IS_WINDOWS = os.name == "nt"
_FILE_APPEND_DATA = 0x0004
_SYNCHRONIZE = 0x00100000
_GENERIC_READ = 0x80000000
_FILE_SHARE_READ_WRITE_DELETE = 0x7
_OPEN_EXISTING = 3
_OPEN_ALWAYS = 4
_FILE_ATTRIBUTE_NORMAL = 0x80
_kernel32_dll = None


def _kernel32():
    """kernel32 with ``CreateFileW`` typed (Windows only)."""
    global _kernel32_dll
    if _kernel32_dll is None:
        import ctypes
        from ctypes import wintypes

        dll = ctypes.WinDLL("kernel32", use_last_error=True)
        dll.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                    wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD,
                                    wintypes.HANDLE]
        dll.CreateFileW.restype = wintypes.HANDLE
        dll.CloseHandle.argtypes = [wintypes.HANDLE]
        _kernel32_dll = dll
    return _kernel32_dll


def _win_fd(path: Path, access: int, disposition: int, crt_flags: int) -> int:
    """A CRT file descriptor over ``CreateFileW`` with read|write|delete sharing."""
    import ctypes
    import msvcrt

    kernel32 = _kernel32()
    handle = kernel32.CreateFileW(str(path), access, _FILE_SHARE_READ_WRITE_DELETE, None,
                                  disposition, _FILE_ATTRIBUTE_NORMAL, None)
    if handle in (None, ctypes.c_void_p(-1).value):
        error = ctypes.get_last_error()
        raise OSError(None, ctypes.FormatError(error), str(path), error)
    try:
        return msvcrt.open_osfhandle(handle, crt_flags)
    except Exception:
        kernel32.CloseHandle(handle)
        raise


def _open_append_fd(path: Path) -> int:
    """A descriptor whose every write lands at the end of the file, atomically, across
    processes of either port: on Windows a handle with FILE_APPEND_DATA | SYNCHRONIZE (no
    FILE_WRITE_DATA, so the system appends; the CRT never seeks), as the .NET port opens it;
    on POSIX O_APPEND."""
    if _IS_WINDOWS:
        return _win_fd(path, _FILE_APPEND_DATA | _SYNCHRONIZE, _OPEN_ALWAYS, 0)
    return os.open(path, os.O_WRONLY | os.O_APPEND | os.O_CREAT | getattr(os, "O_CLOEXEC", 0),
                   0o600)


def _open_shared_read(path: Path):
    """A binary reader that does not stop another process renaming or deleting the file
    (Windows: read|write|delete sharing), so a reader never blocks a rotation."""
    if _IS_WINDOWS:
        return os.fdopen(_win_fd(path, _GENERIC_READ, _OPEN_EXISTING, os.O_RDONLY), "rb")
    return open(path, "rb")


def _read_bytes(path: Path) -> bytes:
    with _open_shared_read(path) as f:
        return f.read()


def _identity(path: Path):
    """The file at ``path`` (device and file id), or None when there is none."""
    try:
        st = os.stat(path)
    except (FileNotFoundError, NotADirectoryError):
        return None
    return (st.st_dev, st.st_ino)


def _acquire_rotation_lock(lock: Path) -> bytes:
    from .credential_store import acquire_lock_file

    return acquire_lock_file(lock, ROTATION_LOCK_TIMEOUT_SECONDS, ROTATION_LOCK_STALE_SECONDS)


class LedgerWriteError(Exception):
    """The 'submitted' record could not be appended (``operationLedger.write``): the wallet
    is NOT asked. Carries the ledger file's path, never a secret."""

    def __init__(self, path: Path, reason: str):
        self.path = path
        super().__init__(
            f"Nothing was paid: the operation ledger ({path}) could not record this payment "
            f"before the wallet call ({reason}), so the wallet was not asked. Make that file "
            "writable by the user the MCP server runs as, then try again."
        )


class LedgerReadError(Exception):
    """The ledger could not be read (``operationLedger.read``), so whether this payment was
    already submitted cannot be told: the wallet is NOT asked. Carries the ledger file's
    path, never a secret."""

    def __init__(self, path: Path, reason: str):
        self.path = path
        super().__init__(
            f"Not sent to the wallet (the payment records could not be read): the operation "
            f"ledger ({path}) could not be read ({reason}). Whether this invoice was already "
            "submitted cannot be told, so it was not paid. Fix the file's access (another "
            "program may hold it open) and try again; check the wallet's payment history for "
            "this invoice first."
        )


#: Error codes of a payment tool refused by the ledger (the .NET port's names).
LEDGER_WRITE_FAILED = "LEDGER_WRITE_FAILED"
LEDGER_UNREADABLE = "LEDGER_UNREADABLE"

#: ``ledger_verdict`` answers.
NO_LEDGER = "no_ledger"
LEDGER_READ_FAILED = "unreadable"
SUBMITTED_ON_DISK = "submitted"
NEVER_SUBMITTED = "never_submitted"


def ledger_verdict(ledger: "Optional[OperationLedger]", operation_id: Optional[str]) -> str:
    """The ledger rule's reading for one operation, from disk (``phases.paying`` and
    ``operationLedger.read``)."""
    if not isinstance(ledger, OperationLedger) or not operation_id:
        return NO_LEDGER
    try:
        record = ledger.lookup_durable(operation_id)
    except LedgerReadError:
        return LEDGER_READ_FAILED
    return SUBMITTED_ON_DISK if record is not None else NEVER_SUBMITTED


def ledger_unreadable_refusal(error: LedgerReadError) -> dict:
    """The answer of a payment tool whose ledger could not be read: this call paid nothing
    and the wallet was not asked; whether an earlier attempt submitted the invoice is not
    known (``operationLedger.read``)."""
    return {
        "success": False,
        "errorCode": LEDGER_UNREADABLE,
        "reason": "ledger_unreadable",
        "error": str(error),
        "paidThisCall": False,
        "retryable": True,
        "ledgerFile": str(error.path),
        "receipt_written": None,
    }


def ledger_refusal(error: LedgerWriteError) -> dict:
    """The answer of a payment tool whose 'submitted' append failed: nothing was paid and
    the wallet was not asked (``operationLedger.write``)."""
    return {
        "success": False,
        "errorCode": LEDGER_WRITE_FAILED,
        "reason": "ledger_write_failed",
        "error": str(error),
        "paid": False,
        "paidThisCall": False,
        "retryable": True,
        "ledgerFile": str(error.path),
        "receipt_written": None,
    }


def _utc_now_iso() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f")[:-3] + "Z"


class OperationState(str, Enum):
    """Lifecycle state of a payment operation."""
    SUBMITTED = "submitted"      # sent to the wallet, outcome unknown — blocks a re-pay
    PENDING = "pending"          # accepted, not settled — blocks a re-pay (funds may move)
    SETTLED = "settled"          # money moved — blocks a re-pay
    UNKNOWN = "unknown"          # submitted, outcome ambiguous (timeout/cancel after execute) — blocks a re-pay
    FAILED_NO_FUNDS = "failed_no_funds"  # proven no funds moved — does NOT block a retry
    # Contract name shared with the .NET port. Alias of FAILED_NO_FUNDS (same persisted
    # value), so existing ledgers keep loading.
    FAILED = "failed_no_funds"



def parse_state(raw) -> "OperationState | None":
    """Parse a persisted state from EITHER port. This file is shared with the .NET port,
    which writes enum names (``Submitted``, ``FailedNoFunds``) where Python writes
    ``submitted`` / ``failed_no_funds``. A line the other flavor wrote must never be
    dropped, or a submitted send becomes re-sendable."""
    if not isinstance(raw, str) or not raw.strip():
        return None
    try:
        return OperationState(raw)
    except ValueError:
        pass
    # CamelCase -> snake_case, then lower-case; also accept the bare "failed" alias.
    snake = re.sub(r"(?<=[a-z0-9])(?=[A-Z])", "_", raw.strip()).lower()
    if snake == "failed":
        snake = "failed_no_funds"
    try:
        return OperationState(snake)
    except ValueError:
        return None

# The states in which re-submitting an operation could cause a double-payment.
MONEY_MOVING_STATES = frozenset(
    {
        OperationState.SUBMITTED,
        OperationState.PENDING,
        OperationState.SETTLED,
        OperationState.UNKNOWN,
    }
)


@dataclass(frozen=True)
class OperationRecord:
    operation_id: str
    state: OperationState
    amount_sats: int
    payment_hash: Optional[str] = None
    # On-chain operations: provider identifiers (public, non-secret) so a retry can look
    # up status instead of re-sending. Never credentials.
    kind: Optional[str] = None
    provider: Optional[str] = None
    payment_id: Optional[str] = None
    quote_id: Optional[str] = None
    tx_id: Optional[str] = None


class OperationLedger:
    """Durable, append-only idempotency ledger. Reads through to disk so idempotency
    holds across a process restart."""

    def __init__(self, path: Optional[Path] = None):
        self._path = path or (Path.home() / ".lightning-enable" / OPERATIONS_FILENAME)
        # Latest state per operation id, rebuilt from disk on first use (covers restart).
        self._index: Optional[dict[str, OperationRecord]] = None

    @property
    def path(self) -> Path:
        return self._path

    def lookup(self, operation_id: str) -> Optional[OperationRecord]:
        """Latest known state for the operation id, or None if never seen."""
        if not operation_id:
            return None
        self._ensure_loaded()
        return self._index.get(operation_id)  # type: ignore[union-attr]

    def lookup_durable(self, operation_id: str) -> Optional[OperationRecord]:
        """The operation's record from a fresh read of the ledger files, else this process's
        own record (a submission whose durable append failed is still known here), else
        None. Raises :class:`LedgerReadError` when a file that exists cannot be
        read, or a complete line naming this operation cannot be decoded into a record
        (``operationLedger.read``)."""
        if not operation_id:
            return None
        try:
            fresh = self._read_files(strict=True, operation_id=operation_id)
        except Exception as e:  # noqa: BLE001 — unreadable: nothing is proven
            logger.warning("Operation ledger could not be read: %s", type(e).__name__)
            raise LedgerReadError(self._path, type(e).__name__) from None
        # The disk first (another process may have written since this index was loaded);
        # this process's own record only when the disk has none.
        record = fresh.get(operation_id)
        if record is None and self._index is not None:
            record = self._index.get(operation_id)
        return record

    def never_submitted_on_disk(self, operation_id: str) -> bool:
        """True only when it is PROVEN that this operation was never submitted: no record in
        this process (a submission whose durable append failed is still known here) AND none
        in a fresh read of the ledger files (not the per-process index, which another server
        process sharing the file cannot update). A file that cannot be read proves nothing:
        False. Rotation drops the oldest lines, so callers also bound the question by the
        invoice's own expiry."""
        if not operation_id:
            return False
        try:
            return self.lookup_durable(operation_id) is None
        except LedgerReadError:
            return False

    def record_submitted(
        self, operation_id: str, amount_sats: int, provider: str, kind: Optional[str] = None
    ) -> None:
        """Record submission BEFORE the wallet call, so a crash right after submission
        still leaves a durable record that blocks a blind re-pay on restart. A fresh
        submission starts with no provider ids (a prior FAILED attempt's ids are dropped).

        ``operationLedger.write``: fails closed. When the record cannot be appended this
        raises :class:`LedgerWriteError` and the in-process index is left as it was, so the
        caller does not ask the wallet and a later attempt is not refused as a duplicate."""
        self._write(
            OperationRecord(operation_id, OperationState.SUBMITTED, amount_sats, None,
                            kind=kind, provider=provider),
            required=True,
        )

    def record_outcome(
        self,
        operation_id: str,
        state: OperationState,
        payment_hash: Optional[str],
        *,
        payment_id: Optional[str] = None,
        quote_id: Optional[str] = None,
        tx_id: Optional[str] = None,
    ) -> None:
        """Record the resolved outcome of an operation. Ids not supplied keep their
        previously recorded values (a status refresh must not erase the payment id)."""
        existing = self.lookup(operation_id)
        self._write(
            OperationRecord(
                operation_id,
                state,
                existing.amount_sats if existing else 0,
                payment_hash or (existing.payment_hash if existing else None),
                kind=existing.kind if existing else None,
                provider=existing.provider if existing else None,
                payment_id=payment_id or (existing.payment_id if existing else None),
                quote_id=quote_id or (existing.quote_id if existing else None),
                tx_id=tx_id or (existing.tx_id if existing else None),
            )
        )

    # ---- internals ----

    def _write(self, record: OperationRecord, required: bool = False) -> None:
        if not record.operation_id:
            return
        self._ensure_loaded()
        previous = self._index.get(record.operation_id)  # type: ignore[union-attr]
        # Update the in-memory index first so idempotency holds for THIS process even if
        # an outcome's durable write below fails (a required write puts it back).
        self._index[record.operation_id] = record  # type: ignore[index]

        line = {
            "type": "operation",
            "operationId": record.operation_id,
            "state": record.state.value,
            "amountSats": record.amount_sats,
            "timestamp": _utc_now_iso(),
        }
        # Public identifiers only (payment hash, provider payment/quote ids, txid) — they
        # link the operation to its receipt / provider record. Secrets are never written.
        for key, value in (
            ("kind", record.kind),
            ("provider", record.provider),
            ("paymentHash", record.payment_hash),
            ("paymentId", record.payment_id),
            ("quoteId", record.quote_id),
            ("txId", record.tx_id),
        ):
            if value:
                line[key] = value

        try:
            self._append(json.dumps(line))
        except Exception as e:
            if required:
                if previous is None:
                    self._index.pop(record.operation_id, None)  # type: ignore[union-attr]
                else:
                    self._index[record.operation_id] = previous  # type: ignore[index]
                logger.warning("Operation ledger could not be written: %s", type(e).__name__)
                raise LedgerWriteError(self._path, type(e).__name__) from None
            logger.warning("Failed to write operation ledger: %s", e)

    def _ensure_loaded(self) -> None:
        if self._index is not None:
            return
        self._index = self._read_files(strict=False)

    def _read_files(self, strict: bool, operation_id: Optional[str] = None) -> dict:
        """Every record in the ledger files, last line winning. ``strict`` raises when a file
        that exists cannot be read (instead of logging and skipping it), and when a COMPLETE
        line (one ending in a newline) cannot be decoded into a record and names
        ``operation_id`` (every such line when no id is given). A complete line naming another
        operation is skipped, and so is a torn last line (no newline after it): the
        'submitted' line is flushed before the wallet is called, so a torn line means the
        wallet was never asked."""
        needle = operation_id.encode("utf-8") if operation_id else None
        live = self._path
        older = self._path.with_name(self._path.name + ".1")

        def read(p: Path) -> Optional[bytes]:
            # ``operationLedger.read``: only a file that does not exist is empty.
            try:
                return _read_bytes(p)
            except (FileNotFoundError, NotADirectoryError):
                return None
            except Exception as e:
                if strict:
                    raise
                logger.warning("Failed to load operation ledger from %s: %s", p, e)
                return None

        # The LIVE file first, then ".1"; if the live file changed identity meanwhile (a
        # rotation moved it), read both again. A record in the live file wins.
        for _ in range(READ_ATTEMPTS):
            before = _identity(live)
            live_data = read(live)
            older_data = read(older)
            if _identity(live) == before:
                break
        else:
            if strict:
                raise ValueError("the ledger kept changing while it was read")

        index: dict = {}
        for data in (older_data, live_data):
            if data is not None:
                self._parse_into(index, data, strict, needle)
        return index

    @staticmethod
    def _parse_into(index: dict, data: bytes, strict: bool, needle: Optional[bytes]) -> None:
        segments = data.split(b"\n")
        # The segment after the last newline is torn unless empty.
        lines = [(raw.strip(), i < len(segments) - 1) for i, raw in enumerate(segments)]
        for raw, complete in lines:
            if not raw:
                continue

            def undecodable() -> None:
                if strict and complete and (needle is None or needle in raw):
                    raise ValueError("undecodable ledger line naming the operation")

            try:
                obj = json.loads(raw.decode("utf-8"))
            except Exception:
                undecodable()
                continue  # a torn last line, or another operation's line
            if not isinstance(obj, dict):
                undecodable()
                continue
            op_id = obj.get("operationId")
            state_str = obj.get("state")
            state = parse_state(state_str) if isinstance(state_str, str) else None
            if not op_id or not isinstance(op_id, str) or state is None:
                undecodable()
                continue
            try:
                amount = int(obj.get("amountSats", 0) or 0)
            except (TypeError, ValueError):
                undecodable()
                continue
            # Last line wins — append-only file is in chronological order.
            index[op_id] = OperationRecord(
                op_id,
                state,
                amount,
                obj.get("paymentHash"),
                kind=obj.get("kind"),
                provider=obj.get("provider"),
                payment_id=obj.get("paymentId"),
                quote_id=obj.get("quoteId"),
                tx_id=obj.get("txId"),
            )

    def _append(self, line: str) -> None:
        """One write of the complete line, at the end of the file by the system (atomic
        across processes of either port), then flushed to disk. No lock: appends need none."""
        self._path.parent.mkdir(parents=True, exist_ok=True)
        self._rotate_if_needed()
        is_new = not self._path.exists()
        data = (line + "\n").encode("utf-8")
        fd = _open_append_fd(self._path)
        try:
            written = os.write(fd, data)
            if written != len(data):
                raise OSError(f"short write to the operation ledger ({written} of {len(data)})")
            os.fsync(fd)
        finally:
            os.close(fd)
        if is_new:
            self._restrict_perms()

    def _rotate_if_needed(self) -> None:
        """Move a full live file to ".1" under ``operations.jsonl.lock``, re-checking the
        size once the lock is held (another process may have rotated meanwhile). A busy or
        unusable lock skips rotation this time; the append goes ahead either way."""
        try:
            if os.stat(self._path).st_size <= MAX_OPERATIONS_BYTES:
                return
        except OSError:
            return
        lock = self._path.with_name(self._path.name + ".lock")
        try:
            token = _acquire_rotation_lock(lock)
        except Exception as e:  # noqa: BLE001 — rotation is never a reason to refuse
            logger.info("Operation ledger rotation skipped this time: %s", type(e).__name__)
            return
        try:
            try:
                size = os.stat(self._path).st_size
            except FileNotFoundError:
                return
            if size > MAX_OPERATIONS_BYTES:
                # One rename over the previous generation; never deleted first.
                os.replace(self._path, self._path.with_name(self._path.name + ".1"))
        except Exception as e:  # noqa: BLE001
            logger.warning("Operation ledger rotation failed: %s", type(e).__name__)
        finally:
            from .credential_store import release_lock_file

            release_lock_file(lock, token)

    def _restrict_perms(self) -> None:
        try:
            from .config import _restrict_file_permissions
            _restrict_file_permissions(self._path)
        except Exception:  # pragma: no cover - best effort, mirrors receipts.jsonl
            pass
