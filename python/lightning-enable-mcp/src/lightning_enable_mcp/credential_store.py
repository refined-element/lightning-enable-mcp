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
import json
import logging
import os
import secrets as _secrets_mod
import stat
import time
from contextvars import ContextVar
from pathlib import Path
from typing import Any, Callable, Iterator, Optional, Sequence

logger = logging.getLogger("lightning-enable-mcp.credential_store")

#: Pinned against ``shared/credential-boundary.json`` ``lock``.
LOCK_SUFFIX = ".lock"
LOCK_ACQUIRE_TIMEOUT_SECONDS = 10.0
LOCK_STALE_AFTER_SECONDS = 30.0
_LOCK_POLL_SECONDS = 0.05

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
    """``config.json.lock`` could not be acquired in time."""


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

    import getpass
    import subprocess

    user = os.environ.get("USERNAME") or getpass.getuser()
    try:
        result = subprocess.run(
            ["icacls", str(path), "/inheritance:r", "/grant", f"{user}:F"],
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


def write_credential_file(path: str | Path, contents: str) -> None:
    """Atomically write ``contents`` to ``path`` (see the module docstring), or raise
    :class:`CredentialWriteError`. The target is never left half-written: a failure before the
    rename leaves it exactly as it was, and the temporary file is removed."""
    target = Path(path)
    directory = target.parent
    try:
        directory.mkdir(parents=True, exist_ok=True)
    except OSError as ex:
        raise CredentialWriteError(
            f"cannot create the directory {directory}: {ex.strerror or type(ex).__name__}"
        ) from None

    tmp = directory / f".{target.name}.{os.getpid()}.{_secrets_mod.token_hex(4)}.tmp"
    data = contents.encode("utf-8")
    try:
        # O_EXCL: a fresh file, never an existing one. Mode 0600 on POSIX from creation.
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
        fd = os.open(tmp, flags, 0o600)
        try:
            # Restricted while still empty: no window in which the secret sits under
            # default permissions.
            restrict_permissions(tmp)
            view = memoryview(data)
            while view:
                written = os.write(fd, view)
                view = view[written:]
            os.fsync(fd)
        finally:
            os.close(fd)
        _replace(tmp, target)
    except CredentialWriteError:
        _discard(tmp)
        raise
    except OSError as ex:
        _discard(tmp)
        raise CredentialWriteError(
            f"could not write {target}: {ex.strerror or type(ex).__name__}"
        ) from None

    _fsync_directory(directory)
    try:
        if _read_back(target) != contents:
            raise CredentialWriteError(f"{target} did not read back as written")
    except CredentialWriteError:
        raise
    except OSError as ex:
        raise CredentialWriteError(
            f"could not read back {target}: {ex.strerror or type(ex).__name__}"
        ) from None


def _discard(path: Path) -> None:
    try:
        path.unlink()
    except OSError:
        pass


# ── The config lock ───────────────────────────────────────────────────────────────────


def lock_path_for(config_path: str | Path) -> Path:
    config = Path(config_path)
    return config.with_name(config.name + LOCK_SUFFIX)


@contextlib.contextmanager
def config_lock(
    config_path: str | Path,
    timeout_seconds: float = LOCK_ACQUIRE_TIMEOUT_SECONDS,
    stale_after_seconds: float = LOCK_STALE_AFTER_SECONDS,
) -> Iterator[None]:
    """Hold ``config.json.lock`` (exclusive creation) for one read-modify-write.

    Retried for ``timeout_seconds``; a lock file older than ``stale_after_seconds`` is left by
    a process that died and is removed so the next attempt can take it. On release the file is
    removed only while it still holds the token this process wrote, so a holder that was taken
    over as stale never deletes the new holder's lock."""
    lock = lock_path_for(config_path)
    try:
        lock.parent.mkdir(parents=True, exist_ok=True)
    except OSError as ex:
        raise CredentialWriteError(
            f"cannot create the directory {lock.parent}: {ex.strerror or type(ex).__name__}"
        ) from None

    # Free-form contents: each holder compares only against what it wrote itself.
    token = f"{os.getpid()} {time.time():.3f} {_secrets_mod.token_hex(8)}\n".encode("ascii")
    deadline = time.monotonic() + timeout_seconds
    while True:
        try:
            # O_BINARY: Windows text mode would turn the token's newline into CRLF.
            fd = os.open(
                lock, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0), 0o600
            )
        except FileExistsError:
            pass
        except PermissionError:
            # Windows: a lock file being deleted by its holder answers access-denied.
            if os.name == "posix":
                raise CredentialWriteError(f"cannot create {lock}: permission denied") from None
        except OSError as ex:
            raise CredentialWriteError(
                f"cannot create {lock}: {ex.strerror or type(ex).__name__}"
            ) from None
        else:
            try:
                os.write(fd, token)
            except OSError as ex:
                os.close(fd)
                _discard(lock)  # never leave a lock behind that nobody holds
                raise CredentialWriteError(
                    f"cannot write {lock}: {ex.strerror or type(ex).__name__}"
                ) from None
            os.close(fd)
            break

        try:
            age = time.time() - os.stat(lock).st_mtime
        except OSError:
            continue  # released between the attempt and the stat: try again now
        if age > stale_after_seconds:
            logger.warning("Taking over a stale config lock (%.0f s old)", age)
            _discard(lock)
            continue
        if time.monotonic() >= deadline:
            raise ConfigLockTimeout(
                f"another process held {lock} for more than {timeout_seconds:.0f} seconds"
            )
        time.sleep(_LOCK_POLL_SECONDS)

    try:
        yield
    finally:
        _release_lock(lock, token)


def _release_lock(lock: Path, token: bytes) -> None:
    """Remove ``lock`` only if it still holds ``token``."""
    try:
        current = lock.read_bytes()
    except OSError:
        return  # already gone (taken over and released, or removed by hand)
    if current == token:
        _discard(lock)
    else:
        logger.warning("The config lock was taken over by another process; leaving its lock")


def read_config_object(config_path: str | Path) -> dict:
    """The config as a dict: ``{}`` when missing or blank. Raises :class:`ConfigNotUpdatable`
    when it does not parse, or parses to something other than an object."""
    path = Path(config_path)
    if not path.exists():
        return {}
    try:
        raw = path.read_text(encoding="utf-8")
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
    with config_lock(path):
        data = read_config_object(path)
        outcome = mutate(data)
        write_credential_file(path, json.dumps(data, indent=2))
        return outcome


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


def probe_writable(directory: Path) -> Optional[str]:
    """Create, restrict, write and remove a fresh probe file in ``directory``.

    Never touches an existing file and leaves nothing behind (directories it had to create
    are removed again). Returns ``None`` when writable, else a short reason."""
    created: list[Path] = []
    missing = []
    current = directory
    while not current.exists() and current.parent != current:
        missing.append(current)
        current = current.parent
    try:
        for d in reversed(missing):
            d.mkdir()
            created.append(d)
        probe = directory / f".write-probe-{os.getpid()}-{_secrets_mod.token_hex(6)}.tmp"
        fd = os.open(probe, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        try:
            try:
                restrict_permissions(probe)
                os.write(fd, b"probe")
                os.fsync(fd)
            finally:
                os.close(fd)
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
    return None


# ── Literal-value redaction ──────────────────────────────────────────────────────────

REDACTED = "[REDACTED]"

_secret_values: ContextVar[tuple[str, ...]] = ContextVar("le_secret_values", default=())


def register_secret(value: Optional[str]) -> None:
    """Redact ``value`` from every result and log record for the rest of this scope."""
    if isinstance(value, str) and value:
        current = _secret_values.get()
        if value not in current:
            _secret_values.set(current + (value,))


@contextlib.contextmanager
def secret_scope() -> Iterator[None]:
    """A fresh set of values to redact, dropped when the tool call ends."""
    token = _secret_values.set(())
    try:
        yield
    finally:
        _secret_values.reset(token)


def redact_secrets(text: Any) -> Any:
    """Replace every registered value (and its JSON-escaped form) in ``text``."""
    if not isinstance(text, str):
        return text
    for value in _secret_values.get():
        text = text.replace(value, REDACTED)
        escaped = json.dumps(value)[1:-1]
        if escaped != value:
            text = text.replace(escaped, REDACTED)
    return text


def _install_log_redaction() -> None:
    """Wrap the log record factory once: while a tool has registered a value, every record
    created in that context (any logger) carries the value redacted, exception text too."""
    previous = logging.getLogRecordFactory()
    if getattr(previous, "_le_redacting", False):
        return

    def factory(*args: Any, **kwargs: Any) -> logging.LogRecord:
        record = previous(*args, **kwargs)
        if not _secret_values.get():
            return record
        try:
            message = record.getMessage()
        except Exception:  # noqa: BLE001 — a bad format string must not break logging
            message = str(record.msg)
        record.msg = redact_secrets(message)
        record.args = None
        if record.exc_info:
            text = logging.Formatter().formatException(record.exc_info)
            record.exc_text = redact_secrets(text)
            record.exc_info = None
        if record.stack_info:
            record.stack_info = redact_secrets(record.stack_info)
        return record

    factory._le_redacting = True  # type: ignore[attr-defined]
    logging.setLogRecordFactory(factory)


_install_log_redaction()
