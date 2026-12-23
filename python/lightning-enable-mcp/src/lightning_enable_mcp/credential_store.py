"""One writer for every file that can hold a credential, and one lock around ``config.json``.

The contract (``shared/credential-boundary.json``, mirrored by the .NET port):

* **Writing.** :func:`write_credential_file` writes a temporary file in the target's own
  directory, restricts it to the owner BEFORE any content goes in (POSIX 0600; Windows
  ``icacls``), writes, flushes and fsyncs, renames it over the target, then reads the target
  back and compares. It returns only after the read-back matched; any failure, including a
  permission change that could not be applied, raises :class:`CredentialWriteError`.
* **Locking.** Every read-modify-write of ``config.json`` runs under :func:`config_lock`:
  exclusive creation of ``config.json.lock`` beside the config, retried for up to 10 seconds,
  taken over when older than 30 seconds, removed on release. The .NET port uses the same file
  and the same rule, so a Python and a .NET server sharing one config do not race.
* **Never overwrite** a config that is unparseable, or valid JSON that is not an object.
* **Preflight** (:func:`storage_preflight`): before any payment, refuse when storage is
  declared not durable, or when a restricted probe file cannot be created.

This keeps credentials out of tool results and off world-readable disk. It is not a sandbox:
anything running as the same OS user can still read these files.
"""

from __future__ import annotations

import contextlib
import datetime as _dt
import functools
import json
import logging
import os
import random
import re
import secrets as _secrets_mod
import stat
import threading
import time
from contextvars import ContextVar
from pathlib import Path
from typing import Any, Callable, Iterator, Optional, Sequence
from urllib.parse import quote

logger = logging.getLogger("lightning-enable-mcp.credential_store")

#: Pinned against ``shared/credential-boundary.json`` ``lock``.
LOCK_SUFFIX = ".lock"
LOCK_ACQUIRE_TIMEOUT_SECONDS = 10.0
LOCK_STALE_AFTER_SECONDS = 30.0
#: Wait between attempts: a short base plus random jitter, so a waiter does not lose every
#: race to a faster-polling process (fairness with the .NET port).
_LOCK_POLL_SECONDS = 0.01
_LOCK_POLL_JITTER_SECONDS = 0.02
#: Windows answers "access denied" for a lock file its holder is deleting. That many denials
#: in a row with no lock file present mean the file cannot be created at all.
_LOCK_DENIED_LIMIT = 5

#: Pinned against ``shared/credential-boundary.json`` ``claimLock``.
CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS = 10.0
CLAIM_LOCK_STALE_AFTER_SECONDS = 600.0
#: ``claimLock.heartbeatSeconds``: a holder refreshes the claim lock's modification time at
#: least this often, so a live holder is never judged stale.
CLAIM_LOCK_HEARTBEAT_SECONDS = 60.0
#: The name of the heartbeat's thread (tests look for it).
HEARTBEAT_THREAD_NAME = "le-claim-lock-heartbeat"

#: Pinned against ``shared/credential-boundary.json`` ``environment``.
CONTAINER_ENV = "LIGHTNING_ENABLE_CONTAINER"
HOSTED_ENV = "LIGHTNING_ENABLE_HOSTED"
PERSISTENT_STORAGE_ENV = "LIGHTNING_ENABLE_PERSISTENT_STORAGE"

STORAGE_NOT_DURABLE = "storage_not_durable"
STORAGE_NOT_WRITABLE = "storage_not_writable"
PREFLIGHT_STAGE = "preflight"


class CredentialWriteError(OSError):
    """A credential file was not written, restricted and verified. Its message never carries
    the content."""


class ConfigNotUpdatable(CredentialWriteError):
    """``config.json`` exists but is unparseable or not a JSON object: never overwritten."""


class ConfigLockTimeout(CredentialWriteError):
    """A lock file (``config.json.lock`` or a claim lock) could not be acquired in time."""


# ── Permissions ───────────────────────────────────────────────────────────────────────


def restrict_permissions(path: Path) -> None:
    """Restrict ``path`` to the current user, or raise. Strict, unlike the best-effort
    ``config._restrict_file_permissions``: a credential file whose permissions could not be
    applied is a failed write, not a success with a warning."""
    if os.name == "posix":
        os.chmod(path, stat.S_IRUSR | stat.S_IWUSR)
        mode = stat.S_IMODE(os.stat(path).st_mode)
        if mode & 0o077:
            raise CredentialWriteError(f"permissions on {path} are still {oct(mode)} after chmod")
        return

    _icacls_owner_only(path, "F")


_SID_CACHE: list[str] = []


def current_user_sid() -> str:
    """The current process user's SID (``S-1-5-...``), read from the process token. Granting
    by SID, not by the ``USERNAME`` text, cannot resolve to another account of the same name
    (a domain user versus a local one)."""
    if _SID_CACHE:
        return _SID_CACHE[0]
    import ctypes
    from ctypes import wintypes

    advapi32 = ctypes.WinDLL("advapi32", use_last_error=True)
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.GetCurrentProcess.restype = wintypes.HANDLE
    advapi32.OpenProcessToken.argtypes = [
        wintypes.HANDLE, wintypes.DWORD, ctypes.POINTER(wintypes.HANDLE)
    ]
    advapi32.GetTokenInformation.argtypes = [
        wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
    ]
    advapi32.ConvertSidToStringSidW.argtypes = [ctypes.c_void_p, ctypes.POINTER(wintypes.LPWSTR)]
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]

    token_query, token_user = 0x0008, 1
    token = wintypes.HANDLE()
    if not advapi32.OpenProcessToken(kernel32.GetCurrentProcess(), token_query, ctypes.byref(token)):
        raise CredentialWriteError("could not read the current user's SID (OpenProcessToken)")
    try:
        needed = wintypes.DWORD(0)
        advapi32.GetTokenInformation(token, token_user, None, 0, ctypes.byref(needed))
        buffer = ctypes.create_string_buffer(needed.value)
        if not advapi32.GetTokenInformation(
            token, token_user, buffer, needed, ctypes.byref(needed)
        ):
            raise CredentialWriteError("could not read the current user's SID (GetTokenInformation)")
        # TOKEN_USER starts with SID_AND_ATTRIBUTES, whose first member is the PSID.
        sid_pointer = ctypes.cast(buffer, ctypes.POINTER(ctypes.c_void_p))[0]
        text = wintypes.LPWSTR()
        if not advapi32.ConvertSidToStringSidW(sid_pointer, ctypes.byref(text)):
            raise CredentialWriteError("could not read the current user's SID (ConvertSidToStringSid)")
        try:
            sid = text.value or ""
        finally:
            kernel32.LocalFree(text)
    finally:
        kernel32.CloseHandle(token)
    if not sid.startswith("S-1-"):
        raise CredentialWriteError("could not read the current user's SID")
    _SID_CACHE.append(sid)
    return sid


def _icacls_owner_only(path: Path, rights: str) -> None:
    """Windows: remove inherited entries and grant only the current user's SID."""
    import subprocess

    sid = current_user_sid()
    try:
        result = subprocess.run(
            ["icacls", str(path), "/inheritance:r", "/grant", f"*{sid}:{rights}"],
            check=False,
            capture_output=True,
            text=True,
            timeout=10,
        )
    except Exception as ex:  # noqa: BLE001
        raise CredentialWriteError(
            f"could not restrict permissions on {path}: {type(ex).__name__}"
        ) from None
    if result.returncode != 0:
        raise CredentialWriteError(
            f"could not restrict permissions on {path} (icacls exit {result.returncode})"
        )


def ensure_private_directory(directory: Path) -> list[Path]:
    """Create ``directory`` and any missing parents owner-only (POSIX 0700; Windows the
    current user's SID, inherited by new files). Directories that already exist are left
    exactly as they are. Returns the directories it created, outermost first.

    Raises :class:`CredentialWriteError` when a directory cannot be created or restricted."""
    directory = Path(directory)
    missing: list[Path] = []
    current = directory
    while not current.exists() and current.parent != current:
        missing.append(current)
        current = current.parent
    created: list[Path] = []
    for d in reversed(missing):
        try:
            d.mkdir(mode=0o700)
        except FileExistsError:
            continue  # another process created it meanwhile: not ours to restrict
        except OSError as ex:
            raise CredentialWriteError(
                f"cannot create the directory {d}: {ex.strerror or type(ex).__name__}"
            ) from None
        created.append(d)
        try:
            if os.name == "posix":
                os.chmod(d, stat.S_IRWXU)
            else:
                _icacls_owner_only(d, "(OI)(CI)F")
        except CredentialWriteError:
            raise
        except OSError as ex:
            raise CredentialWriteError(
                f"cannot restrict the directory {d}: {ex.strerror or type(ex).__name__}"
            ) from None
    return created


# ── The one writer ────────────────────────────────────────────────────────────────────


def _fsync_directory(directory: Path) -> None:
    if os.name != "posix":
        return
    try:
        fd = os.open(directory, os.O_RDONLY)
    except OSError:
        return
    try:
        os.fsync(fd)
    except OSError:
        pass
    finally:
        os.close(fd)


def _replace(source: Path, target: Path) -> None:
    """``os.replace``; on Windows retried briefly while another process has the target open."""
    for attempt in range(20):
        try:
            os.replace(source, target)
            return
        except PermissionError:
            if os.name == "posix" or attempt == 19:
                raise
            time.sleep(0.05)


def _read_back(path: Path) -> str:
    with open(path, "r", encoding="utf-8", newline="") as f:
        return f.read()


class CredentialFileExists(CredentialWriteError):
    """``write_credential_file(..., replace=False)``: the target already exists. Nothing was
    changed."""


def _place_new(source: Path, target: Path) -> None:
    """Move ``source`` to ``target`` only if ``target`` does not exist (atomic either way):
    a hard link on POSIX (``os.rename`` there would replace), ``os.rename`` on Windows (which
    refuses an existing target)."""
    if os.name == "posix":
        try:
            os.link(source, target)
        except FileExistsError:
            raise CredentialFileExists(f"{target} already exists") from None
        _discard(source)
        return
    try:
        os.rename(source, target)
    except FileExistsError:
        raise CredentialFileExists(f"{target} already exists") from None


class PreparedCredentialFile:
    """An empty temporary file beside ``target``, already restricted to the current user.

    Preparing it is the slow part of a write on Windows (the permission change). Doing it
    BEFORE taking ``config.json.lock`` keeps the lock held only for the read, the write and
    the rename, so a holder that writes again at once still leaves the lock free long enough
    for a waiter to get it (round 3, item 4b: lock starvation)."""

    def __init__(self, target: str | Path) -> None:
        self.target = Path(target)
        directory = self.target.parent
        ensure_private_directory(directory)
        self.tmp = directory / f".{self.target.name}.{os.getpid()}.{_secrets_mod.token_hex(4)}.tmp"
        self._fd: Optional[int] = None
        try:
            # O_EXCL: a fresh file, never an existing one. Mode 0600 on POSIX from creation.
            flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
            self._fd = os.open(self.tmp, flags, 0o600)
            # Restricted while still empty: no window in which the secret sits under
            # default permissions.
            restrict_permissions(self.tmp)
        except CredentialWriteError:
            self.discard()
            raise
        except OSError as ex:
            self.discard()
            raise CredentialWriteError(
                f"could not write {self.target}: {ex.strerror or type(ex).__name__}"
            ) from None

    def commit(self, contents: str, replace: bool = True) -> None:
        """Write ``contents``, fsync, rename onto the target and read it back. Raises
        :class:`CredentialWriteError` (the target is then exactly as it was)."""
        target, tmp = self.target, self.tmp
        data = contents.encode("utf-8")
        try:
            if self._fd is None:
                raise CredentialWriteError(f"could not write {target}: already used")
            fd, self._fd = self._fd, None
            try:
                view = memoryview(data)
                while view:
                    written = os.write(fd, view)
                    view = view[written:]
                os.fsync(fd)
            finally:
                os.close(fd)
            if replace:
                _replace(tmp, target)
            else:
                _place_new(tmp, target)
        except CredentialWriteError:
            _discard(tmp)
            raise
        except OSError as ex:
            _discard(tmp)
            raise CredentialWriteError(
                f"could not write {target}: {ex.strerror or type(ex).__name__}"
            ) from None
        _fsync_directory(target.parent)
        try:
            if _read_back(target) != contents:
                raise CredentialWriteError(f"{target} did not read back as written")
        except CredentialWriteError:
            raise
        except OSError as ex:
            raise CredentialWriteError(
                f"could not read back {target}: {ex.strerror or type(ex).__name__}"
            ) from None

    def discard(self) -> None:
        """Remove the temporary file if it was never committed (safe to call twice)."""
        if self._fd is not None:
            try:
                os.close(self._fd)
            except OSError:
                pass
            self._fd = None
        _discard(self.tmp)


def write_credential_file(path: str | Path, contents: str, replace: bool = True) -> None:
    """Atomically write ``contents`` to ``path`` (see the module docstring), or raise
    :class:`CredentialWriteError`. The target is never left half-written: a failure before the
    rename leaves it exactly as it was, and the temporary file is removed.

    ``replace=False`` never replaces an existing target: it raises
    :class:`CredentialFileExists` instead, atomically (no check-then-write window)."""
    PreparedCredentialFile(path).commit(contents, replace)


def _discard_lock(path: Path) -> None:
    """Delete a lock file this process holds. On Windows a waiter reading it at that instant
    makes the delete fail for a moment, so it is retried briefly."""
    for attempt in range(40):
        try:
            path.unlink()
            return
        except FileNotFoundError:
            return
        except PermissionError:
            if os.name == "posix" or attempt == 39:
                logger.warning("A lock file could not be removed: %s", path.name)
                return
            time.sleep(0.005)
        except OSError:
            return


def _discard(path: Path) -> None:
    try:
        path.unlink()
    except OSError:
        pass


# ── Lock files (config.json.lock and the claim locks) ─────────────────────────────────
#
# Protocol, shared with the .NET port (``shared/credential-boundary.json`` ``lock`` and
# ``claimLock``):
#
# * Acquire: create the lock file with O_CREAT|O_EXCL (O_BINARY on Windows), mode 0600, and
#   write this holder's token, ``"{pid} {unix time, 3 decimals} {16 hex}\n"`` in ASCII.
#   Holders compare only against their own token, so the format is free-form.
# * Wait: every unsuccessful attempt checks the deadline, then sleeps a short, jittered
#   interval. Past the deadline: :class:`ConfigLockTimeout`.
# * Stale: a lock file whose mtime is older than the stale limit is taken over only by the
#   holder of ``{lock name}.takeover`` (``lock.takeoverGuard``): under that guard it judges
#   again, renames the lock to ``{lock name}.stale.{16 hex}``, checks the renamed bytes (else
#   puts it back, see :func:`_take_over_stale`), deletes it, and creates its own lock as above
#   (where it can still lose to another creator). A missing lock is never stale.
# * Release: remove the lock only while it still holds this holder's token.


def lock_path_for(config_path: str | Path) -> Path:
    config = Path(config_path)
    return config.with_name(config.name + LOCK_SUFFIX)


def _new_token() -> bytes:
    return f"{os.getpid()} {time.time():.3f} {_secrets_mod.token_hex(8)}\n".encode("ascii")


def _poll_sleep() -> None:
    time.sleep(_LOCK_POLL_SECONDS + random.uniform(0.0, _LOCK_POLL_JITTER_SECONDS))


#: ``lock.takeoverGuard``: a takeover guard older than this is abandoned.
TAKEOVER_GUARD_STALE_SECONDS = 10


def _takeover_pause(stage: str) -> None:
    """A delay seam for tests (``judged``, ``guarded``, ``guard_judged``); does nothing."""


def _create_exclusive(path: Path, data: bytes) -> bool:
    """Create ``path`` holding ``data`` only if it does not exist; False when it exists or
    cannot be created (nothing is left behind)."""
    try:
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0),
                     0o600)
    except OSError:
        return False
    try:
        os.write(fd, data)
    except OSError:
        os.close(fd)
        _discard(path)
        return False
    os.close(fd)
    return True


def _remove_if_holds(path: Path, expected: bytes) -> bool:
    """Remove ``path`` only if it holds ``expected``: rename it to a unique name (atomic),
    compare the renamed bytes, and discard it, or put it back (never over a new file) when
    they differ. True when it was removed."""
    moved = path.with_name(f"{path.name}.stale.{_secrets_mod.token_hex(8)}")
    try:
        os.rename(path, moved)
    except OSError:
        return False
    try:
        same = moved.read_bytes() == expected
    except OSError:
        same = False
    if same:
        _discard(moved)
        return True
    try:
        _place_new(moved, path)
    except (OSError, CredentialWriteError):
        _discard(moved)
    return False


def _clear_abandoned_guard(guard: Path) -> None:
    """A guard older than :data:`TAKEOVER_GUARD_STALE_SECONDS` is removed, but only if it
    still holds the bytes judged abandoned (else it is put back)."""
    try:
        age = time.time() - os.stat(guard).st_mtime
    except OSError:
        return
    if age <= TAKEOVER_GUARD_STALE_SECONDS:
        return
    try:
        judged = guard.read_bytes()
    except OSError:
        return
    _takeover_pause("guard_judged")
    if _remove_if_holds(guard, judged):
        logger.warning("Removed an abandoned lock takeover guard (%.0f s old)", age)


def _take_over_stale(lock: Path, stale_after_seconds: float) -> None:
    """Take a stale lock over; a no-op for anyone who does not hold the takeover guard.

    ``lock.takeoverGuard`` (shared with the .NET port): only the process that creates
    ``{lock}.takeover`` exclusively may take over. Under the guard it judges again (still
    stale by mtime, still the exact bytes it read before), then renames the lock to a unique
    name, compares the renamed bytes and discards it (or puts it back, never over a new
    lock). Without the guard, a delayed taker could rename a FRESH lock another taker had
    just created, and a third waiter could get in while the path was empty. The guard is
    released only while it holds this taker's bytes. A guard older than its stale limit is
    removed (rename and compare); that attempt does not take the lock."""
    # Age first, by stat (which does not hold the file open): opening a live lock on Windows
    # would make its holder's delete fail.
    try:
        age = time.time() - os.stat(lock).st_mtime
    except OSError:
        return  # gone, or being deleted: the next attempt sees
    if age <= stale_after_seconds:
        return
    try:
        judged = lock.read_bytes()
    except OSError:
        return
    _takeover_pause("judged")
    guard = lock.with_name(lock.name + ".takeover")
    mine = _new_token()
    if not _create_exclusive(guard, mine):
        _clear_abandoned_guard(guard)
        return
    try:
        _takeover_pause("guarded")
        try:
            still_stale = time.time() - os.stat(lock).st_mtime > stale_after_seconds
            still_judged = still_stale and lock.read_bytes() == judged
        except OSError:
            return
        if not still_judged:
            return
        if _remove_if_holds(lock, judged):
            logger.warning("Took over a stale lock file (%.0f s old)", age)
    finally:
        _remove_if_holds(guard, mine)


def _refuse_directory(lock: Path) -> None:
    """A directory in the lock file's place never goes away by itself: the lock cannot be
    created (``claimLock``), answered at once rather than waited out as a held lock."""
    if lock.is_dir():
        raise CredentialWriteError(
            f"cannot create the lock file in {lock.parent}: a directory is in the lock "
            "file's place"
        )


def acquire_lock_file(
    lock: Path,
    timeout_seconds: float,
    stale_after_seconds: float,
) -> bytes:
    """Acquire ``lock`` (see the protocol above) and return this holder's token."""
    lock = Path(lock)
    ensure_private_directory(lock.parent)
    _refuse_directory(lock)
    token = _new_token()
    deadline = time.monotonic() + timeout_seconds
    denied_without_lock = 0
    while True:
        try:
            # O_BINARY: Windows text mode would turn the token's newline into CRLF.
            fd = os.open(
                lock, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0), 0o600
            )
        except FileExistsError:
            _refuse_directory(lock)
            denied_without_lock = 0
            _take_over_stale(lock, stale_after_seconds)
        except PermissionError:
            # Windows answers access-denied for a directory at the path.
            _refuse_directory(lock)
            if os.name == "posix":
                raise CredentialWriteError(
                    f"cannot create the lock file in {lock.parent}: permission denied"
                ) from None
            # Windows answers access-denied for a lock file its holder is deleting. With no
            # lock file there, repeatedly, the directory does not let us create it.
            if lock.exists():
                denied_without_lock = 0
            else:
                denied_without_lock += 1
                if denied_without_lock >= _LOCK_DENIED_LIMIT:
                    raise CredentialWriteError(
                        f"cannot create the lock file in {lock.parent}: permission denied"
                    ) from None
        except OSError as ex:
            raise CredentialWriteError(
                f"cannot create the lock file in {lock.parent}: "
                f"{ex.strerror or type(ex).__name__}"
            ) from None
        else:
            try:
                os.write(fd, token)
            except OSError as ex:
                os.close(fd)
                _discard(lock)  # never leave a lock behind that nobody holds
                raise CredentialWriteError(
                    f"cannot write the lock file {lock}: {ex.strerror or type(ex).__name__}"
                ) from None
            os.close(fd)
            return token

        if time.monotonic() >= deadline:
            raise ConfigLockTimeout(
                f"another process held {lock} for more than {timeout_seconds:.0f} seconds"
            )
        _poll_sleep()


@contextlib.contextmanager
def lock_file(
    lock: str | Path,
    timeout_seconds: float,
    stale_after_seconds: float,
) -> Iterator[None]:
    """Hold ``lock`` for the duration of the block."""
    path = Path(lock)
    token = acquire_lock_file(path, timeout_seconds, stale_after_seconds)
    try:
        yield
    finally:
        release_lock_file(path, token)


@contextlib.contextmanager
def config_lock(
    config_path: str | Path,
    timeout_seconds: Optional[float] = None,
    stale_after_seconds: Optional[float] = None,
) -> Iterator[None]:
    """Hold ``config.json.lock`` for one read-modify-write of ``config.json``. The timings
    default to the module's values, read at call time."""
    with lock_file(
        lock_path_for(config_path),
        LOCK_ACQUIRE_TIMEOUT_SECONDS if timeout_seconds is None else timeout_seconds,
        LOCK_STALE_AFTER_SECONDS if stale_after_seconds is None else stale_after_seconds,
    ):
        yield


class LockHeartbeat:
    """Refreshes a held lock file's modification time every ``interval`` seconds, from a
    daemon thread, so a holder that runs longer than the stale limit is not taken over
    (``claimLock.heartbeatSeconds``). It touches the file only while the file still holds
    this holder's token, and stops for good on :meth:`stop` (called on release, on error and
    on cancellation, from a ``finally``), when the file is gone, or when another holder has
    taken it over. Any other I/O error is retried on the next beat."""

    def __init__(self, lock: str | Path, token: bytes, interval: float) -> None:
        self._lock = Path(lock)
        self._token = token
        self._interval = interval
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, name=HEARTBEAT_THREAD_NAME, daemon=True)

    def start(self) -> "LockHeartbeat":
        self._thread.start()
        return self

    def _run(self) -> None:
        while not self._stop.wait(self._interval):
            try:
                if self._lock.read_bytes() != self._token:
                    return  # taken over: never refresh another holder's lock
                os.utime(self._lock, None)
            except FileNotFoundError:
                return  # gone: nothing left to keep alive
            except OSError:
                # ``lock.heartbeatErrors``: a sharing violation or another transient I/O
                # error is retried on the next beat; the heartbeat never stops for good.
                continue

    def stop(self) -> None:
        self._stop.set()
        if self._thread.is_alive() and self._thread is not threading.current_thread():
            self._thread.join(timeout=5)

    def is_alive(self) -> bool:
        return self._thread.is_alive()


async def finish_in_thread(func: Callable[..., Any], *args: Any) -> Any:
    """Run ``func`` in a worker thread and wait for it, even through a cancellation.

    Used for storing a received key and saving the claim state: if the calling task is
    cancelled, it still waits for the worker to finish (and is cancelled afterwards), so the
    locks it holds are not released while the key is half stored. A second process could
    otherwise replay the claim and rotate the key under it."""
    import asyncio

    task = asyncio.ensure_future(asyncio.to_thread(func, *args))
    try:
        return await asyncio.shield(task)
    except asyncio.CancelledError:
        while not task.done():
            try:
                await asyncio.shield(task)
            except asyncio.CancelledError:
                continue
            except Exception:  # noqa: BLE001 — the cancellation is what is reported
                break
        raise


def release_lock_file(lock: Path, token: bytes) -> None:
    """Remove ``lock`` only if it still holds ``token``."""
    try:
        current = Path(lock).read_bytes()
    except OSError:
        return  # already gone (taken over and released, or removed by hand)
    if current == token:
        _discard_lock(Path(lock))
    else:
        logger.warning("A lock file was taken over by another process; leaving its lock")


#: Kept for callers and tests of the earlier name.
_release_lock = release_lock_file


def read_config_text(path: str | Path) -> str:
    """The config file's text (``shared/credential-boundary.json`` ``config``): a leading
    UTF-8 byte-order mark is accepted and dropped. Writers never write one."""
    return Path(path).read_text(encoding="utf-8-sig")


def parse_config_text(raw: str) -> Any:
    """``{}`` for empty or whitespace-only content, else the parsed JSON (may raise)."""
    if not raw.strip():
        return {}
    return json.loads(raw)


def read_config_object(config_path: str | Path) -> dict:
    """The config as a dict: ``{}`` when missing or blank. Raises :class:`ConfigNotUpdatable`
    when it does not parse, or parses to something other than an object."""
    path = Path(config_path)
    if not path.exists():
        return {}
    try:
        raw = read_config_text(path)
    except UnicodeDecodeError:
        raise ConfigNotUpdatable(
            f"existing config {path} is not UTF-8 text; it was not overwritten"
        ) from None
    except OSError as ex:
        raise CredentialWriteError(
            f"cannot read {path}: {ex.strerror or type(ex).__name__}"
        ) from None
    if not raw.strip():
        return {}
    try:
        loaded = json.loads(raw)
    except ValueError:
        raise ConfigNotUpdatable(
            f"existing config {path} is unparseable; it was not overwritten"
        ) from None
    if not isinstance(loaded, dict):
        raise ConfigNotUpdatable(
            f"existing config {path} is not a JSON object; it was not overwritten"
        )
    return loaded


def update_config(config_path: str | Path, mutate: Callable[[dict], Any]) -> Any:
    """Read-modify-write ``config.json`` under the lock, through the one writer.

    ``mutate`` changes the dict in place and returns a value handed back to the caller; it
    may raise to abandon the write (nothing is written)."""
    path = Path(config_path)
    # The temporary file is created and restricted BEFORE the lock (the slow part on
    # Windows), so the lock is held only for read, mutate, write, rename and read-back.
    prepared = PreparedCredentialFile(path)
    try:
        with config_lock(path):
            data = read_config_object(path)
            outcome = mutate(data)
            prepared.commit(json.dumps(data, indent=2))
            return outcome
    finally:
        prepared.discard()


def create_config_if_missing(config_path: str | Path, contents: str) -> bool:
    """Write a first-run config only when none exists (checked under the lock)."""
    path = Path(config_path)
    with config_lock(path):
        if path.exists():
            return False
        write_credential_file(path, contents)
        return True


# ── Preflight ─────────────────────────────────────────────────────────────────────────


def _flag(name: str) -> bool:
    return (os.getenv(name) or "").strip().lower() in ("1", "true")


def storage_is_durable() -> bool:
    """False in a container or hosted deployment unless persistent storage is declared."""
    if _flag(PERSISTENT_STORAGE_ENV):
        return True
    return not (_flag(CONTAINER_ENV) or _flag(HOSTED_ENV))


_PROBE_BYTES = b"lightning-enable write probe\n"


def probe_writable(directory: Path) -> Optional[str]:
    """Create, restrict, write, read back and remove a fresh probe file in ``directory``.

    Never touches an existing file. Directories it had to create are created owner-only and
    removed again; it removes only the probe file and the directories it created itself
    (one that another process created meanwhile is left alone). Returns ``None`` when
    writable, else a short reason."""
    directory = Path(directory)
    created: list[Path] = []
    try:
        created = ensure_private_directory(directory)
        probe = directory / f".write-probe-{os.getpid()}-{_secrets_mod.token_hex(6)}.tmp"
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
        fd = os.open(probe, flags, 0o600)
        try:
            try:
                restrict_permissions(probe)
                view = memoryview(_PROBE_BYTES)
                while view:
                    view = view[os.write(fd, view):]
                os.fsync(fd)
            finally:
                os.close(fd)
            with open(probe, "rb") as f:
                if f.read() != _PROBE_BYTES:
                    return f"a file written in {directory} did not read back as written"
        finally:
            _discard(probe)
        return None
    except CredentialWriteError as ex:
        return str(ex)
    except OSError as ex:
        return f"cannot create a file in {directory}: {ex.strerror or type(ex).__name__}"
    finally:
        for d in reversed(created):
            try:
                d.rmdir()
            except OSError:
                pass


#: Where the checked directory is: the MCP server's machine, never the agent's.
PREFLIGHT_HOST = "mcp_server"


def storage_preflight(directories: Sequence[Path], config_dir: Path) -> Optional[dict]:
    """The refusal fields when storage is not fit to receive a new API key, else ``None``.

    Run before any invoice is requested: a refusal costs nothing."""
    if not storage_is_durable():
        return {
            "error": STORAGE_NOT_DURABLE,
            "stage": PREFLIGHT_STAGE,
            "paid": False,
            "retryable": True,
            "directory": str(config_dir),
            "host": PREFLIGHT_HOST,
            "message": (
                "This MCP server runs in a container or a hosted deployment, where a newly "
                "saved API key can be lost on restart or end up out of your reach, so nothing "
                "was requested or paid. Mount persistent storage at the config directory "
                f"({config_dir}), for example docker run -v "
                "lightning-enable-config:/home/mcpuser/.lightning-enable, then set "
                f"{PERSISTENT_STORAGE_ENV}=1 in the server's environment and try again."
            ),
        }
    for directory in directories:
        reason = probe_writable(Path(directory))
        if reason is not None:
            return not_writable_refusal(Path(directory), reason)
    return None


def writability_refusal(directories: Sequence[Path]) -> Optional[dict]:
    """``signupState.resultParity.paidStateStorage``: the ``storage_not_writable`` refusal for
    the first directory that cannot be written, else ``None``. Durability is not checked: a
    saved paid state finishes in a non-durable deployment, but is never redeemed into a
    directory where the key it would issue cannot be stored."""
    for directory in directories:
        reason = probe_writable(Path(directory))
        if reason is not None:
            return not_writable_refusal(Path(directory), reason)
    return None


def not_writable_refusal(directory: Path, reason: str) -> dict:
    """The ``storage_not_writable`` preflight refusal for ``directory``."""
    return {
        "error": STORAGE_NOT_WRITABLE,
        "stage": PREFLIGHT_STAGE,
        "paid": False,
        "retryable": True,
        "directory": str(directory),
        "host": PREFLIGHT_HOST,
        "message": (
            f"This MCP server cannot save a new API key in {directory} ({reason}), so "
            "nothing was requested or paid. Make that directory writable by the user "
            "the MCP server runs as, then try again."
        ),
    }


# ── Redaction ─────────────────────────────────────────────────────────────────────────
#
# ``shared/credential-boundary.json`` ``redaction``. Real merchant keys are base64 of 32
# random bytes (43 characters and one '='), with no prefix, so they are matched by shape as
# well as by literal value. Hex payment hashes, BOLT11 invoices, URLs and proxy ids do not
# match the shape.

REDACTED = "[REDACTED]"

MERCHANT_KEY_PATTERN = re.compile(r"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{43}=(?![A-Za-z0-9+/=])")
SENSITIVE_MEMBER_NAME_PATTERN = re.compile(
    r"api.?key|secret|token|macaroon|preimage|password|credential", re.IGNORECASE
)

_secret_values: ContextVar[Any] = ContextVar("le_secret_values", default=())
_in_secret_scope: ContextVar[bool] = ContextVar("le_in_secret_scope", default=False)

#: ``redaction.exemptions``: shorter values are not registered for literal redaction (a
#: short value such as ``"none"`` would redact ordinary words).
MIN_REGISTERED_SECRET_LENGTH = 12


def register_secret(value: Optional[str]) -> None:
    """Redact ``value`` from every result and log record for the rest of this scope.

    Inside :func:`secret_scope` the scope's one list is extended in place, so a value
    registered in a worker thread (``asyncio.to_thread`` copies the context) is redacted by
    the caller too. Values shorter than :data:`MIN_REGISTERED_SECRET_LENGTH` are ignored."""
    if not isinstance(value, str) or len(value) < MIN_REGISTERED_SECRET_LENGTH:
        return
    current = _secret_values.get()
    if value in current:
        return
    if isinstance(current, list):
        current.append(value)
    else:
        _secret_values.set(tuple(current) + (value,))


def register_scoped_secret(value: Optional[str]) -> None:
    """:func:`register_secret`, but only inside a tool call's :func:`secret_scope` (a state
    file loaded or saved outside one, as a test or a helper does, registers nothing that could
    outlive the call)."""
    if _in_secret_scope.get():
        register_secret(value)


def register_issued_key(api_key: Optional[str]) -> None:
    """Register the issued merchant key for literal redaction, with and without its trailing
    '=' padding (a key written without its padding is still that key)."""
    register_secret(api_key)
    if isinstance(api_key, str) and api_key.endswith("="):
        register_secret(api_key.rstrip("="))


def is_sensitive_member_name(name: Any) -> bool:
    return isinstance(name, str) and SENSITIVE_MEMBER_NAME_PATTERN.search(name) is not None


#: An ISO 8601 date-time (``redaction.scope.timestampsAreNotSecrets``): whole or fractional
#: seconds, ``Z`` or an offset.
#: ``redaction.scope.timestampsAreNotSecrets``, exactly: YYYY-MM-DDTHH:MM:SS, optional
#: fractional seconds, then 'Z' or +hh:mm/-hh:mm; ASCII digits only; no surrounding
#: whitespace (``[0-9]``, not ``\d``, which matches any Unicode digit; ``\Z``, not ``$``,
#: which also matches before a trailing newline).
_ISO_TIMESTAMP = re.compile(
    r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?(?:Z|[+-][0-9]{2}:[0-9]{2})\Z"
)


def is_timestamp(value: Any) -> bool:
    return isinstance(value, str) and _ISO_TIMESTAMP.match(value) is not None


_TIMESTAMP_PARTS = re.compile(
    r"([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})"
    r"(?:\.([0-9]+))?(Z|[+-][0-9]{2}:[0-9]{2})?\Z"
)


def parse_timestamp(value: Any, *, naive_utc: bool = False) -> "Optional[_dt.datetime]":
    """``value`` as an aware datetime when it has the contract's shape (see ``_ISO_TIMESTAMP``:
    any number of fractional digits, kept to microseconds, never rounded up; ``Z`` or an
    offset), else None. Built from the regex groups, never ``datetime.fromisoformat``, so it
    reads the same on every supported Python (before 3.11 fromisoformat takes only 3 or 6
    fractional digits and no ``Z``, and .NET writes 7). ``naive_utc``: a value with no offset
    is read as UTC (for files this package wrote without one); otherwise it is refused."""
    if not isinstance(value, str):
        return None
    m = _TIMESTAMP_PARTS.match(value)
    if m is None:
        return None
    year, month, day, hour, minute, second, fraction, offset = m.groups()
    if offset is None:
        if not naive_utc:
            return None
        tz = _dt.timezone.utc
    elif offset == "Z":
        tz = _dt.timezone.utc
    else:
        hours, minutes = int(offset[1:3]), int(offset[4:6])
        if hours > 23 or minutes > 59:
            return None
        delta = _dt.timedelta(hours=hours, minutes=minutes)
        tz = _dt.timezone(-delta if offset[0] == "-" else delta)
    micro = int((fraction or "")[:6].ljust(6, "0"))
    try:
        return _dt.datetime(int(year), int(month), int(day), int(hour), int(minute),
                            int(second), micro, tzinfo=tz)
    except ValueError:
        return None


def is_sensitive_member(name: Any, value: Any) -> bool:
    """A member to treat as sensitive: its name matches the pattern and its value is not an
    ISO 8601 timestamp (``tokenExpiresAt`` holds a deadline, not a credential)."""
    return is_sensitive_member_name(name) and not is_timestamp(value)


def register_sensitive_members(value: Any, _under_sensitive: bool = False) -> None:
    """Walk a parsed server body and register, for literal redaction, every string found
    under a member whose name matches :data:`SENSITIVE_MEMBER_NAME_PATTERN`, at any depth."""
    if isinstance(value, str):
        if _under_sensitive and not is_timestamp(value):
            register_secret(value)
    elif isinstance(value, dict):
        for k, v in value.items():
            register_sensitive_members(v, _under_sensitive or is_sensitive_member(k, v))
    elif isinstance(value, (list, tuple)):
        for v in value:
            register_sensitive_members(v, _under_sensitive)


# ``redaction.scope`` (final, identical in both ports): exactly three mechanisms.
#   (A) literal: every registered value, raw, JSON-escaped (\u002B, \u002b, \u002F, \/,
#       \u003D) or URL-encoded (:func:`redact_secrets`);
#   (B) pattern: the padded key shape on decoded text, plus the same shape written with JSON
#       escapes or URL encoding INCLUDING its padding (:data:`MERCHANT_KEY_FORMS_PATTERN`);
#   (C) sensitive members dropped from copied server error bodies (:func:`server_copy`).
# Nothing else: no rule for a key without its '=', glued to other base64 characters, or
# written with HTML entities (those matched ownership tokens, path segments and ids).

_B_CHAR = r"(?:[A-Za-z0-9+/]|\\u002[BbFf]|\\/|%2[BbFf])"
_B_PAD = r"(?:=|\\u003[Dd]|%3[Dd])"
#: (B): :data:`MERCHANT_KEY_PATTERN` and its JSON-escaped and URL-encoded forms, padding
#: required. Not preceded by a base64 character (the same lookbehind as the contract
#: pattern, so a key after ``\`` or ``%`` is caught as in the .NET port) unless that character
#: ends a JSON escape such as ``\u0022`` (an escaped quote: what decoded text would see), and
#: not followed by another base64 character, padding, or an escaped one.
MERCHANT_KEY_FORMS_PATTERN = re.compile(
    r"(?:(?<![A-Za-z0-9+/])|(?<=\\u[0-9A-Fa-f]{4})(?<!\\u002[BbFf]))"
    rf"{_B_CHAR}{{43}}{_B_PAD}"
    r"(?![A-Za-z0-9+/=]|%2[BbFf]|%3[Dd]|\\u002[BbFf]|\\u003[Dd]|\\/)"
)


def _hex_class(digit: str) -> str:
    return f"[{digit.upper()}{digit.lower()}]" if digit.isalpha() else digit


def _char_forms(ch: str) -> str:
    """A regex alternation for one character of a registered value: the character, its JSON
    escapes and its URL encoding."""
    forms = {re.escape(ch)}
    if ch == "+":
        forms |= {r"\\u002[Bb]"}
    elif ch == "/":
        forms |= {r"\\u002[Ff]", r"\\/"}
    elif ch == "=":
        forms |= {r"\\u003[Dd]"}
    for escaped in (json.dumps(ch)[1:-1], json.dumps(ch, ensure_ascii=False)[1:-1]):
        if escaped != ch:
            forms.add(re.escape(escaped))
    # ``\uXXXX`` in either hex case for ANY character (ASP.NET writes ``\u003C``,
    # ``\u0026``, ``\u00E9``; Python writes lower case); a surrogate pair beyond the BMP.
    code = ord(ch)
    units = (
        [code] if code <= 0xFFFF
        else [0xD800 + ((code - 0x10000) >> 10), 0xDC00 + ((code - 0x10000) & 0x3FF)]
    )
    forms.add("".join(
        r"\\u" + "".join(_hex_class(d) for d in f"{unit:04x}") for unit in units
    ))
    encoded = quote(ch, safe="")
    if encoded != ch:
        forms.add("".join(
            "%" + _hex_class(part[0]) + _hex_class(part[1])
            for part in encoded.split("%")[1:]
        ))
    return forms.pop() if len(forms) == 1 else "(?:" + "|".join(sorted(forms)) + ")"


@functools.lru_cache(maxsize=256)
def _literal_pattern(value: str) -> "re.Pattern[str]":
    return re.compile("".join(_char_forms(ch) for ch in value))


def scrub_text(text: Any) -> Any:
    """(A) then (B) on one string. No truncation."""
    if not isinstance(text, str):
        return text
    text = MERCHANT_KEY_PATTERN.sub(REDACTED, redact_secrets(text))
    return MERCHANT_KEY_FORMS_PATTERN.sub(REDACTED, text)


def server_copy(value: Any, drop_sensitive: bool = False) -> Any:
    """A value copied from a server body into a result: every string through
    :func:`scrub_text`; with ``drop_sensitive`` (error and problem bodies), members whose name
    matches :data:`SENSITIVE_MEMBER_NAME_PATTERN` removed at any depth. Never truncated."""
    if isinstance(value, str):
        return scrub_text(value)
    if isinstance(value, dict):
        return {
            k: server_copy(v, drop_sensitive)
            for k, v in value.items()
            if not (drop_sensitive and is_sensitive_member(k, v))
        }
    if isinstance(value, (list, tuple)):
        return [server_copy(v, drop_sensitive) for v in value]
    return value


_GLUED_KEY_SHAPE = re.compile(r"[A-Za-z0-9+/]{43}=")

#: Credential-shaped tokens redacted from model-visible error text (the same set as .NET's
#: ``CreateAccountTool.CredentialPatterns``); ``sanitize_error`` uses this list too.
CREDENTIAL_PREFIX_PATTERNS = [
    re.compile(r"Bearer\s+\S+", re.IGNORECASE),
    re.compile(r"shpat_\S+", re.IGNORECASE),
    re.compile(r"sk_live_\S+", re.IGNORECASE),
    re.compile(r"sk_test_\S+", re.IGNORECASE),
    # Lightning Enable merchant API keys (an older key format).
    re.compile(r"le_(?:live|test)_\S+", re.IGNORECASE),
]


def scrub_server_text(text: Any) -> Any:
    """``redaction.scope.serverDetailText``: free text copied from a server error into a
    result's ``detail`` or ``message``. Registered values and anchored key shapes are
    redacted (``scrub_text``), then an UNANCHORED key-shape pass catches a key glued to other
    characters on either side, then the credential-prefix patterns (as .NET). Only for server error text, which is never a verification
    block, path, id or hash (a hex hash, a BOLT11, a path or an id has no '=' after 43
    base64 characters). Cut the result only after this."""
    if not isinstance(text, str) or not text:
        return text
    text = _GLUED_KEY_SHAPE.sub(REDACTED, scrub_text(text))
    for pattern in CREDENTIAL_PREFIX_PATTERNS:
        text = pattern.sub(REDACTED, text)
    return text


def describe_response_body(text: Any, limit: int = 200, server_text: bool = False) -> str:
    """A server response body made safe for an error message (``redaction`` rule 5).

    The whole body is parsed first: every string under a sensitive member name is registered
    for literal redaction and those members are dropped; every other string is scrubbed on
    its JSON-DECODED text (a key containing '+' arrives as ``\\u002B``). Text that is not
    JSON is scrubbed as it is. Only then is the result cut to ``limit`` characters, so a cut
    can never leave a fragment of a key the scrub would have caught whole."""
    if not isinstance(text, str) or not text:
        return ""
    try:
        parsed = json.loads(text)
    except ValueError:
        parsed = None
    if isinstance(parsed, (dict, list)):
        register_sensitive_members(parsed)
        shown = json.dumps(server_copy(parsed, drop_sensitive=True), ensure_ascii=False)
    else:
        shown = scrub_text(text)
    # No unanchored glued-key pass here: ``redaction.scope.serverDetailText`` applies it to
    # create_lightning_enable_account and sell_url only (another tool's third-party body may
    # legitimately hold such a value). Those tools ask for it with ``server_text=True``,
    # which applies it BEFORE the cut.
    if server_text:
        shown = scrub_server_text(shown)
    return shown if len(shown) <= limit else shown[:limit] + "..."


@contextlib.contextmanager
def secret_scope() -> Iterator[None]:
    """A fresh set of values to redact, dropped when the tool call ends. While a scope is
    open, log records whose text is shaped like a merchant key are redacted too."""
    token = _secret_values.set([])
    scope = _in_secret_scope.set(True)
    try:
        yield
    finally:
        _in_secret_scope.reset(scope)
        _secret_values.reset(token)


def redact_secrets(text: Any) -> Any:
    """(A): replace every registered value, raw, JSON-escaped or URL-encoded, in ``text``."""
    if not isinstance(text, str):
        return text
    for value in tuple(_secret_values.get()):
        text = _literal_pattern(value).sub(REDACTED, text)
    return text


def _needs_redaction(text: Optional[str]) -> bool:
    if not text:
        return False
    if any(_literal_pattern(value).search(text) for value in tuple(_secret_values.get())):
        return True
    return (
        MERCHANT_KEY_PATTERN.search(text) is not None
        or MERCHANT_KEY_FORMS_PATTERN.search(text) is not None
    )


def _install_log_redaction() -> None:
    """Wrap the log record factory once. While a tool's secret scope is open, a record whose
    formatted text (message, exception or stack) contains a registered value or a
    merchant-key-shaped string is rewritten with those redacted; every other record is left
    exactly as created, ``args`` and ``exc_info`` included."""
    previous = logging.getLogRecordFactory()
    if getattr(previous, "_le_redacting", False):
        return

    def factory(*args: Any, **kwargs: Any) -> logging.LogRecord:
        record = previous(*args, **kwargs)
        if not _in_secret_scope.get():
            return record
        try:
            message = record.getMessage()
        except Exception:  # noqa: BLE001 — a bad format string must not break logging
            message = str(record.msg)
        exc_text = None
        if record.exc_info:
            try:
                exc_text = logging.Formatter().formatException(record.exc_info)
            except Exception:  # noqa: BLE001
                exc_text = None
        if not (
            _needs_redaction(message)
            or _needs_redaction(exc_text)
            or _needs_redaction(record.stack_info)
        ):
            return record
        record.msg = scrub_text(message)
        record.args = None
        if record.exc_info:
            record.exc_text = scrub_text(exc_text or "")
            record.exc_info = None
        if record.stack_info:
            record.stack_info = scrub_text(record.stack_info)
        return record

    factory._le_redacting = True  # type: ignore[attr-defined]
    logging.setLogRecordFactory(factory)


_install_log_redaction()
