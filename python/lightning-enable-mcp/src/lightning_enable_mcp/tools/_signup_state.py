"""The signup's pending-payment record (``shared/credential-boundary.json`` ``signupState``).

One owner-only file per API URL and email, ``signup/signup-<hash>.json`` beside the config,
written through the one credential writer and never returned or redacted. The phase only
moves forward (challenge, paying, paid, done), so no sequence of calls for the same API URL
and email pays a second fee once the wallet may have been asked.

The file has the same field names and formats as the .NET port's, so a signup started by one
port can be finished by the other.
"""

from __future__ import annotations

import hashlib
import json
import re
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Optional

from ..credential_store import (
    ensure_private_directory,
    register_scoped_secret,
    write_credential_file,
)

CHALLENGE = "challenge"
PAYING = "paying"
PAID = "paid"
DONE = "done"
_RANK = {CHALLENGE: 0, PAYING: 1, PAID: 2, DONE: 3}

STATE_DIRECTORY = "signup"
VERSION = 1


class SignupStateConflict(Exception):
    """The file moved to a later phase elsewhere; never overwritten with an earlier one."""


class SignupStateUnreadable(OSError):
    """A state file exists but cannot be read as this signup's state: never treated as
    nothing paid, so the caller pays nothing on top of it."""


#: ``signupState.hash``: only these are trimmed (never NBSP, the U+001C..U+001F separators
#: Python's ``str.strip`` would remove, or any other Unicode space).
_ASCII_WHITESPACE = " \t\r\n"
#: Lowercase A-Z only (never a Unicode case mapping: ``"\u0130".lower()`` is two characters).
_ASCII_LOWER = str.maketrans("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz")

#: The default API base URL when ``LIGHTNING_ENABLE_API_URL`` is unset, blank or a placeholder.
DEFAULT_API_BASE = "https://api.lightningenable.com"


def ascii_trim(value: str) -> str:
    return (value or "").strip(_ASCII_WHITESPACE)


def ascii_lower(value: str) -> str:
    return value.translate(_ASCII_LOWER)


def resolve_api_base(raw: Optional[str]) -> str:
    """The ``LIGHTNING_ENABLE_API_URL`` value as the tool uses it: trimmed (ASCII whitespace)
    BEFORE the placeholder check, the default when blank or a ``${...}`` placeholder, and
    no trailing ``/``. The same handling in both ports."""
    base = ascii_trim(raw or "")
    if not base or base.startswith("${"):
        base = DEFAULT_API_BASE
    return base.rstrip("/")


def normalize_api_url(api_url: str) -> str:
    """The API base URL as hashed (``signupState.hash``): ASCII whitespace trimmed, trailing
    ``/`` removed, the scheme and the authority lowercased (A-Z only), the path as given."""
    url = ascii_trim(api_url or "").rstrip("/")
    scheme_end = url.find("://")
    if scheme_end < 0:
        return url
    authority_start = scheme_end + 3
    path_start = url.find("/", authority_start)
    authority = url[authority_start:] if path_start < 0 else url[authority_start:path_start]
    rest = "" if path_start < 0 else url[path_start:]
    return ascii_lower(url[:scheme_end]) + "://" + ascii_lower(authority) + rest


def normalize_email(email: str) -> str:
    """The email as hashed: ASCII whitespace trimmed, A-Z lowercased, nothing else."""
    return ascii_lower(ascii_trim(email or ""))


def signup_hash(api_url: str, email: str) -> str:
    """``signupState.hash``: first 16 hex of SHA-256 over ``<api url>|<email>`` (UTF-8)."""
    material = f"{normalize_api_url(api_url)}|{normalize_email(email)}"
    return hashlib.sha256(material.encode("utf-8")).hexdigest()[:16]


def state_file_name(api_url: str, email: str) -> str:
    return f"signup-{signup_hash(api_url, email)}.json"


def state_directory(config_path: str | Path) -> Path:
    return Path(config_path).parent / STATE_DIRECTORY


def lock_path(directory: Path, api_url: str, email: str) -> Path:
    return Path(directory) / (state_file_name(api_url, email) + ".lock")


def utc_now_z(now: Optional[datetime] = None) -> str:
    """UTC, whole seconds, ``Z`` (the claim state's timestamp format)."""
    return (now or datetime.now(timezone.utc)).astimezone(timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%SZ"
    )


def parse_utc(value: Optional[str]) -> Optional[datetime]:
    """An ISO 8601 timestamp, including .NET's seven fractional digits; None if unreadable."""
    if not value:
        return None
    text = value.strip().replace("Z", "+00:00").replace("z", "+00:00")
    m = re.match(r"^(.*?\.\d{6})\d*(.*)$", text)
    if m:
        text = m.group(1) + m.group(2)
    try:
        parsed = datetime.fromisoformat(text)
    except ValueError:
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def deadline_passed(value: Optional[str], now: Optional[datetime] = None) -> bool:
    """``retryDeadline``: whether a stated ``tokenExpiresAt`` is already in the past (then it
    is worded "expired at X", never "until X"). Unreadable: False."""
    parsed = parse_utc(value)
    return parsed is not None and parsed <= (now or datetime.now(timezone.utc))


def normalize_timestamp(value: Optional[str]) -> Optional[str]:
    """``signupState.timestamps``: any ISO 8601 UTC form (whole or fractional seconds, ``Z``
    or ``+00:00``) as ``yyyy-MM-ddTHH:mm:ssZ``; None when it cannot be read."""
    if not isinstance(value, str):
        return None
    parsed = parse_utc(value)
    return utc_now_z(parsed) if parsed is not None else None


#: JSON member -> attribute, in the file's order (``signupState.fields``).
_FIELDS = {
    "apiUrl": "api_url",
    "email": "email",
    "paymentHash": "payment_hash",
    "expiresAt": "expires_at",
    "tokenExpiresAt": "token_expires_at",
    "priceSats": "price_sats",
    "phase": "phase",
    "invoice": "invoice",
    "macaroon": "macaroon",
    "preimage": "preimage",
    "keyLocation": "key_location",
    "keyPath": "key_path",
    "keySha256": "key_sha256",
    "pendingKeySha256": "pending_key_sha256",
    "challengedAt": "challenged_at",
    "completedAt": "completed_at",
}
#: Written even when null, like the claim state's leading members.
_ALWAYS = ("apiUrl", "email", "paymentHash", "expiresAt", "priceSats", "phase")


@dataclass
class SignupState:
    directory: Path
    api_url: str
    email: str
    payment_hash: Optional[str] = None
    expires_at: Optional[str] = None
    #: The paid token's deadline as the server stated it in the 402 (``tokenExpiresAt``,
    #: same meaning as the claim state's); None from a server that does not send it. Never
    #: derived from the invoice's expiry.
    token_expires_at: Optional[str] = None
    price_sats: int = 0
    phase: str = CHALLENGE
    invoice: Optional[str] = field(default=None, repr=False)
    macaroon: Optional[str] = field(default=None, repr=False)
    preimage: Optional[str] = field(default=None, repr=False)
    key_location: Optional[str] = None
    key_path: Optional[str] = None
    key_sha256: Optional[str] = None
    pending_key_sha256: Optional[str] = None
    challenged_at: Optional[str] = None
    completed_at: Optional[str] = None
    _file: Path = field(init=False)

    def __post_init__(self) -> None:
        self.api_url = normalize_api_url(self.api_url)
        self.email = normalize_email(self.email)
        self._file = Path(self.directory) / state_file_name(self.api_url, self.email)

    @property
    def file_path(self) -> Path:
        return self._file

    def is_expired(self, now: datetime) -> bool:
        """A ``challenge`` whose invoice expired (or has no readable expiry: asking for a new
        challenge costs nothing, paying a dead invoice could)."""
        expires = parse_utc(self.expires_at)
        return expires is None or expires <= now

    @classmethod
    def load(cls, directory: Path, api_url: str, email: str) -> Optional["SignupState"]:
        """The saved state, or None when there is no file. A file that cannot be parsed, is
        for another API URL or email (a hash collision), or has a phase this version does not
        know raises :class:`SignupStateUnreadable` (as the .NET port refuses it): money may
        have moved, so it is never treated as no state."""
        path = Path(directory) / state_file_name(api_url, email)
        try:
            text = path.read_text(encoding="utf-8-sig")
        except (FileNotFoundError, NotADirectoryError):
            # No file. ENOTDIR is how POSIX says a component of the path is a regular file
            # (Windows says FileNotFoundError): no state file can exist there either.
            return None
        except OSError:
            raise
        try:
            data = json.loads(text)
        except ValueError:
            raise SignupStateUnreadable("the signup state file is not valid JSON") from None
        if not isinstance(data, dict):
            raise SignupStateUnreadable("the signup state file is not a JSON object")
        if normalize_api_url(str(data.get("apiUrl") or "")) != normalize_api_url(api_url):
            raise SignupStateUnreadable("the signup state file is for another API URL")
        if normalize_email(str(data.get("email") or "")) != normalize_email(email):
            raise SignupStateUnreadable("the signup state file is for another email")
        if (data.get("phase") or CHALLENGE) not in _RANK:
            raise SignupStateUnreadable("the signup state file has an unknown phase")
        state = cls(directory=Path(directory), api_url=api_url, email=email)
        for key, attr in _FIELDS.items():
            if key in ("apiUrl", "email"):
                continue
            value = data.get(key)
            if key == "priceSats":
                try:
                    value = int(value or 0)
                except (TypeError, ValueError):
                    value = 0
            elif value is not None and not isinstance(value, str):
                value = str(value)
            if key == "tokenExpiresAt":
                value = normalize_timestamp(value)
            setattr(state, attr, value)
        state.register_token()
        return state

    def register_token(self) -> None:
        """``signupState.secrets``: the saved macaroon and preimage are literal secrets for
        the rest of this tool call (a server echoing the token is redacted too)."""
        register_scoped_secret(self.macaroon)
        register_scoped_secret(self.preimage)

    def save(self, allow_downgrade_from_paying: bool = False) -> None:
        """Write the state, re-reading the file first: the phase never moves backwards, except
        ``paying`` -> ``challenge`` when allowed AND the file still says ``paying``."""
        self.register_token()
        ensure_private_directory(self._file.parent)
        on_disk = SignupState.load(self._file.parent, self.api_url, self.email)
        if on_disk is not None and _RANK[on_disk.phase] > _RANK[self.phase]:
            permitted = (
                allow_downgrade_from_paying and on_disk.phase == PAYING and self.phase == CHALLENGE
            )
            if not permitted:
                raise SignupStateConflict(
                    f"The signup state moved to '{on_disk.phase}' elsewhere; not overwriting it "
                    f"with '{self.phase}'."
                )
        data: dict[str, Any] = {"version": VERSION}
        for key, attr in _FIELDS.items():
            value = getattr(self, attr)
            if key in _ALWAYS or value is not None:
                data[key] = value
        write_credential_file(self._file, json.dumps(data, indent=2))

    def mark_done(self, now: Optional[datetime] = None) -> None:
        """``done``: the secrets go (invoice, macaroon, preimage); the record stays."""
        self.phase = DONE
        self.invoice = self.macaroon = self.preimage = None
        # ``signupState.phases.done``: a done state never keeps pendingKeySha256.
        self.pending_key_sha256 = None
        self.completed_at = utc_now_z(now)
        self.save()
