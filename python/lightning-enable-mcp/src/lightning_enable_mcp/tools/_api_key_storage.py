"""Where a new merchant API key goes, and how that is reported. Shared by
``create_lightning_enable_account`` and ``l402_producer(action="sell_url")``.

Contract (``shared/credential-boundary.json``): neither tool returns the key. Each stores it
and returns ``apiKeyStorage {written, location, path, active, host, error}``.

Key location, one rule for both tools: the primary config slot (``lightningEnableApiKey``)
when it is empty or already holds this same key; otherwise a separate owner-only key file
beside the config (``claim-<proxyId>.key`` or ``account-<merchantId>.key``). A
``LIGHTNING_ENABLE_API_KEY`` environment value counts as another account's key. Nothing ever
overwrites a different key: the check is repeated under the config lock at write time.
"""

from __future__ import annotations

import hashlib
import json
import logging
import os
import re
import secrets
from pathlib import Path
from typing import Any, Callable, Collection, Optional

from ..credential_store import (
    CredentialFileExists,
    CredentialWriteError,
    parse_config_text,
    read_config_text,
    write_credential_file,
)
from . import sanitize_error

logger = logging.getLogger("lightning-enable-mcp.tools.api_key_storage")

CONFIG_KEY = "lightningEnableApiKey"
API_KEY_ENV = "LIGHTNING_ENABLE_API_KEY"
HOST = "mcp_server"

LOCATION_CONFIG = "config"
LOCATION_KEY_FILE = "key_file"
LOCATION_NONE = "none"


def env_api_key() -> Optional[str]:
    """The key in this server's environment, when set and actually expanded."""
    value = os.getenv(API_KEY_ENV)
    if not value or value.startswith("${"):
        return None
    return value


def read_config_key(config_path: str | Path) -> Optional[str]:
    try:
        path = Path(config_path)
        if not path.exists():
            return None
        data = parse_config_text(read_config_text(path))
        value = data.get(CONFIG_KEY) if isinstance(data, dict) else None
        return value if isinstance(value, str) and value else None
    except Exception:  # noqa: BLE001
        return None


def fingerprint(value: str) -> str:
    """SHA-256 of a key, kept only in owner-only local state to recognise the key later."""
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


#: Pinned against ``shared/credential-boundary.json`` ``keyFiles.maxIdLength``.
MAX_KEY_FILE_ID_LENGTH = 64


def _random_suffix() -> str:
    return secrets.token_hex(8)


def key_file_path(config_path: str | Path, kind: str, ident: Any) -> Path:
    """``<kind>-<id>.key`` beside the config (``shared/credential-boundary.json``
    ``keyFiles``): the id lowercased, anything but ``a-z0-9-`` replaced by ``-``, cut to
    :data:`MAX_KEY_FILE_ID_LENGTH`. A missing id (``None`` or blank) gives
    ``<kind>-unknown-<random>.key``, so it can never collide with another file."""
    text = "" if ident is None else str(ident)
    if not text.strip():
        return Path(config_path).parent / f"{kind}-unknown-{_random_suffix()}.key"
    safe_id = re.sub(r"[^a-z0-9-]", "-", text.lower())[:MAX_KEY_FILE_ID_LENGTH]
    return Path(config_path).parent / f"{kind}-{safe_id}.key"


def read_key_file_text(path: Path) -> str:
    """A key file's value (``keyFiles.bom``): a leading BOM and surrounding whitespace
    removed, in both ports. Raises OSError / UnicodeDecodeError like ``read_text``."""
    return path.read_text(encoding="utf-8").lstrip("\ufeff").strip()


def _holds_key(path: Path, api_key: str) -> bool:
    try:
        return path.is_file() and read_key_file_text(path) == api_key
    except (OSError, UnicodeDecodeError):
        return False


def holds_fingerprint(path: Path, key_fingerprint: str) -> bool:
    try:
        return path.is_file() and fingerprint(read_key_file_text(path)) == key_fingerprint
    except (OSError, UnicodeDecodeError):
        return False


def write_key_file(
    key_file: Path,
    api_key: str,
    replace_fingerprint: "Optional[str | Collection[str]]" = None,
    replaced: Optional[list] = None,
) -> Path:
    """Write ``api_key`` to ``key_file`` without ever replacing a file that holds a
    different key: such a name gets ``-<random>`` before ``.key`` instead
    (``keyFiles.onDifferentExistingKey``). The one exception (``keyFiles._rule``): when
    ``replace_fingerprint`` is given and ``key_file`` still holds the key with that
    fingerprint (this claim's own earlier key, which a rotation has killed), it is replaced
    in place and the path is appended to ``replaced``. Returns the path written. Raises
    :class:`CredentialWriteError`."""
    target = Path(key_file)
    fingerprints = (
        {replace_fingerprint} if isinstance(replace_fingerprint, str)
        else set(replace_fingerprint or ())
    )
    for _ in range(5):
        try:
            write_credential_file(target, api_key + "\n", replace=False)
            return target
        except CredentialFileExists:
            if _holds_key(target, api_key):
                return target
            if target == Path(key_file) and any(
                holds_fingerprint(target, f) for f in fingerprints
            ):
                write_credential_file(target, api_key + "\n", replace=True)
                if replaced is not None:
                    replaced.append(target)
                return target
            target = target.with_name(f"{Path(key_file).stem}-{_random_suffix()}.key")
    raise CredentialWriteError(f"could not find a free key file name beside {key_file}")


def plan_key_target(
    config_path: str | Path, key_file: Path, api_key: str, replace_config: bool
) -> tuple[str, str]:
    """``("config", config_path)`` when the slot is free for this key, else the key file."""
    if replace_config:
        return LOCATION_CONFIG, str(config_path)
    existing = env_api_key() or read_config_key(config_path)
    if not existing or existing == api_key:
        return LOCATION_CONFIG, str(config_path)
    return LOCATION_KEY_FILE, str(key_file)


def is_active(location: str, written: bool, api_key_fingerprint: Optional[str],
              config_path: str | Path) -> bool:
    """True when the running server will use this key after a restart.

    An environment ``LIGHTNING_ENABLE_API_KEY`` wins over the config: equal to the stored key
    it overrides nothing (active, wherever the key was stored); different, it makes the stored
    key inactive. Without one, the key is active only in the config slot, still holding it."""
    if not written:
        return False
    env = env_api_key()
    if api_key_fingerprint is None:
        # No fingerprint recorded (older state files): only a config slot can be judged, by
        # what it holds now. Active unless a DIFFERENT key is in the environment.
        if location != LOCATION_CONFIG:
            return False
        if env is None:
            return True
        current = read_config_key(config_path)
        return current is not None and current == env
    if env is not None:
        return fingerprint(env) == api_key_fingerprint
    if location != LOCATION_CONFIG:
        return False
    current = read_config_key(config_path)
    return current is not None and fingerprint(current) == api_key_fingerprint


def storage_result(
    written: bool, location: str, path: Optional[str], active: bool, error: Optional[str]
) -> dict:
    return {
        "written": written,
        "location": location,
        "path": path,
        "active": active,
        "host": HOST,
        "error": error,
    }


def store_api_key(
    config_path: str | Path,
    key_file: Path,
    api_key: str,
    location: str,
    may_replace: Optional[Callable[[str], bool]] = None,
    attempt_errors: Optional[list] = None,
    replace_key_file_fingerprint: "Optional[str | Collection[str]]" = None,
    replaced_key_files: Optional[list] = None,
) -> dict:
    """Write the key where planned, falling back to the key file, and report truthfully.

    ``may_replace`` decides (under the config lock) whether a DIFFERENT key already in the
    slot may be replaced; without it a different key is never replaced. Scrubbed reasons for
    each failed attempt are appended to ``attempt_errors`` when given (``config: ...`` and
    ``key file: ...``). ``replace_key_file_fingerprint`` lets the key file be replaced in
    place when it still holds that key (see :func:`write_key_file`)."""
    from .create_account import _merge_api_key_into_config

    errors: list[str] = []
    if location == LOCATION_CONFIG:
        ok, written_path, error = _merge_api_key_into_config(
            api_key, str(config_path), may_replace=may_replace or (lambda current: False)
        )
        if ok:
            return storage_result(
                True, LOCATION_CONFIG, written_path,
                is_active(LOCATION_CONFIG, True, fingerprint(api_key), config_path), None,
            )
        errors.append(f"config: {error}")
    try:
        if replace_key_file_fingerprint:
            written_file = write_key_file(
                key_file, api_key, replace_key_file_fingerprint, replaced_key_files
            )
        else:
            written_file = write_key_file(key_file, api_key)
        if attempt_errors is not None:
            attempt_errors.extend(errors)
        return storage_result(
            True, LOCATION_KEY_FILE, str(written_file),
            is_active(LOCATION_KEY_FILE, True, fingerprint(api_key), config_path), None,
        )
    except CredentialWriteError as ex:
        errors.append(f"key file: {ex}")
    except Exception as ex:  # noqa: BLE001
        errors.append(f"key file: {type(ex).__name__}")
    if attempt_errors is not None:
        attempt_errors.extend(errors)
    logger.warning("A new API key could not be stored (%d attempts failed)", len(errors))
    return storage_result(False, LOCATION_NONE, None, False, sanitize_error("; ".join(errors), 400))


#: In a config error, the words that mean the slot really holds another account's key.
_SLOT_TAKEN = "another account's API key"


def config_error_from(attempt_errors: Optional[list]) -> Optional[str]:
    """The reason the config slot was not written, from ``store_api_key``'s attempt list."""
    for entry in attempt_errors or []:
        if isinstance(entry, str) and entry.startswith("config: "):
            return entry[len("config: "):]
    return None


#: Why a key went to a key file although the config slot holds no different key.
SEPARATE_OWN_KEY_FILE = "own_key_file"
SEPARATE_EARLIER_UNRECOGNISED = "earlier_key_unrecognised"


def storage_note(
    storage: dict, config_error: Optional[str] = None, separate: Optional[str] = None
) -> str:
    """Where the key is, in words: never the key, never "read the file".

    ``config_error`` is why the config slot could not be written when it was the planned
    target (``configFallback``): the note then says so, never that another key is
    configured. "Another API key is already configured" is said only when the slot (or the
    environment) really holds a different key; ``separate`` (sell_url) says why the key went
    to a key file while the slot holds none."""
    if not storage.get("written"):
        return (
            "The new API key could not be saved on the machine running the MCP server "
            f"({storage.get('error')}). It is not shown here."
        )
    path = storage.get("path")
    if storage.get("location") == LOCATION_CONFIG:
        if storage.get("active"):
            return (
                f"The new API key is saved on the machine running the MCP server, in {path} "
                f"(field {CONFIG_KEY}), and is not shown here. Restart the MCP server to start "
                "using it."
            )
        return (
            f"The new API key is saved on the machine running the MCP server, in {path} "
            f"(field {CONFIG_KEY}), and is not shown here. It is not active: "
            f"{API_KEY_ENV} in the server's environment overrides it."
        )
    if storage.get("active"):
        return (
            f"The new API key is saved on the machine running the MCP server, in {path} "
            f"(readable only by its user), and is not shown here. It is active: {API_KEY_ENV} "
            "in the server's environment already holds the same key."
        )
    use_it = (
        f"To use it, a person opens that file and sets the value as {API_KEY_ENV} (or "
        f"{CONFIG_KEY} in config.json) themselves."
    )
    if separate == SEPARATE_EARLIER_UNRECOGNISED and not config_error:
        # A claim state with no fingerprint of its earlier key: nothing may be replaced.
        return (
            "This claim's earlier key cannot be recognised (its saved state records no "
            "fingerprint of it), so nothing on this server was replaced: the new key was saved "
            f"separately on the machine running the MCP server, in {path} (readable only by "
            f"its user), and is not shown here. It is not active. {use_it}"
        )
    if separate == SEPARATE_OWN_KEY_FILE and not config_error:
        # The key replaced this claim's earlier key in the claim's own key file; the config
        # slot holds no other key, so nothing may say it does.
        return (
            "The new key was saved in this claim's own key file, where its earlier key was, "
            f"on the machine running the MCP server, in {path} (readable only by its user), "
            f"and is not shown here. It is not active. {use_it}"
        )
    if config_error and _SLOT_TAKEN not in config_error:
        return (
            f"The config file could not be updated ({config_error}), so the new key was saved "
            f"separately on the machine running the MCP server, in {path} (readable only by "
            f"its user), and is not shown here. It is not active. {use_it}"
        )
    return (
        "Another API key is already configured on this MCP server, so the new key was saved "
        f"separately on the machine running the MCP server, in {path} (readable only by its "
        f"user), and is not shown here. It is not active. {use_it}"
    )


#: Appended to every note: the person handles the key, never the agent.
HUMAN_ONLY = (
    " If a person needs the key itself, for an app setting or a shell variable, they open "
    "that file on the MCP server's machine themselves; do not read it into this conversation."
)
