"""``l402_producer(action="sell_url")``: a URL plus a Lightning Address becomes a paid endpoint.

One call against the producer claim endpoint (``GET``/``POST {api}/api/producer/claim``):

1. **Quote** (free). Without ``accept_terms`` equal to the quote's ``terms.version`` the tool
   returns the quote and stops; nothing is posted.
2. **Phase 1**: POST the body, get a 402 with an invoice and a macaroon.
3. **Pay** through ``pay_l402_challenge`` itself, so the budget check, the out-of-band
   confirmation (``BudgetService.request_confirmation``), the spend reservation, receipts and
   history are exactly what every other paying tool runs. The 402's ``priceSats`` is the
   ceiling.
4. **Phase 2**: POST the byte-identical body with ``Authorization: L402 <macaroon>:<preimage>``,
   retrying transient failures a bounded number of times.

State: one file per exact body, ``<config dir>/claim/sell-<sha256(body)[:16]>.json`` (0600),
whose phase only moves forward: ``challenge`` (saved before paying) -> ``paying`` (the wallet
may be asked) -> ``paid`` (preimage saved) -> ``redeemed`` (a secret-free marker, written only
once the returned API key is stored; if storing it fails the claim stays ``paid`` with its
token, and the next call replays it without paying and stores the rotated key). The only
step back is ``paying`` -> ``challenge``, and only when the pay path refused before the wallet
was asked and the operation ledger has no record of the invoice. Only a ``challenge`` file may
expire. Calls for the same body are serialized by a per-file lock, and every save re-reads the
file and refuses to move it backwards.

Money safety: "Nothing was charged" is said only for refusals known to happen before the
wallet. Any other failure after the wallet may have been asked is ``payment_state_unknown``
with ``paid: "unknown"``, and this tool never pays that claim again.

Secrets: the macaroon, the preimage and the new merchant API key never enter a tool result.
The key is stored (the config slot when free, else ``claim-<proxyId>.key``, see
``_api_key_storage``) and reported in ``apiKeyStorage``; its literal value is redacted from
every result and log record on this path. Storage is checked before anything is minted or
paid (``storage_not_durable`` / ``storage_not_writable``); a paid claim always finishes.

Mirrors ``dotnet/src/LightningEnable.Mcp/Tools/ProducerSellUrl.cs``; both are pinned to
``shared/l402-producer-sell-url.json``, including one canonical body serialization.
"""

from __future__ import annotations

import asyncio
import hashlib
import ipaddress
import json
import logging
import os
import re
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import TYPE_CHECKING, Any, Callable, Optional
from urllib.parse import urlsplit

import httpx

from .._version import USER_AGENT_PYTHON
from ._signup_state import normalize_timestamp
from ..credential_store import (
    parse_timestamp,
    CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS,
    CLAIM_LOCK_HEARTBEAT_SECONDS,
    CLAIM_LOCK_STALE_AFTER_SECONDS,
    ConfigLockTimeout,
    CredentialWriteError,
    LockHeartbeat,
    finish_in_thread,
    acquire_lock_file,
    ensure_private_directory,
    redact_secrets,
    register_issued_key,
    register_scoped_secret,
    register_sensitive_members,
    release_lock_file,
    secret_scope,
    server_copy,
    not_writable_refusal,
    scrub_server_text,
    storage_preflight,
    writability_refusal,
    write_credential_file,
)
from ..idempotent_wallet import _derive_operation_id
from . import _api_key_storage as keys
from . import sanitize_error
from .pay_challenge import pay_l402_challenge

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..operation_ledger import OperationLedger
    from ..payment_history_service import PaymentHistoryService

logger = logging.getLogger("lightning-enable-mcp.tools.sell_url")

_DEFAULT_BASE_URL = "https://api.lightningenable.com"
_CLAIM_PATH = "/api/producer/claim"
_CONFIG_KEY = "lightningEnableApiKey"

#: Phase-2 attempts before giving up (the first try plus three retries).
MAX_REDEEM_ATTEMPTS = 4
_MAX_RETRY_DELAY_SECONDS = 10

#: Waits between phase-2 attempts. Module level so tests can replace it.
_sleep: Callable[[float], Any] = asyncio.sleep

FEATURE_NOT_ENABLED = "feature_not_enabled"
RATE_LIMITED = "rate_limited"
NETWORK_ERROR = "network_error"

#: code -> (operator-facing message, retryable). Pinned against the shared fixture.
ERROR_TABLE: dict[str, tuple[str, bool]] = {
    "invalid_target_url": (
        "The target URL must be https on a public hostname, at most 500 characters, with no IP "
        "address, credentials, or #fragment. A private or internal address is refused on purpose.",
        False,
    ),
    "invalid_price": (
        "The price per call is outside the allowed range: see minProxyPriceSats and maxProxyPriceSats.",
        False,
    ),
    "invalid_lightning_address": (
        "The Lightning Address did not resolve, or the price per call is outside what it accepts "
        "(minSendableSats to maxSendableSats). Check the spelling and that the wallet provider "
        "supports Lightning Addresses.",
        False,
    ),
    "invalid_recovery": (
        "Recovery must be an email or a 64-hex-character Nostr public key, not both. Disposable "
        "email, and a Nostr key already bound to another account, are refused.",
        False,
    ),
    "terms_required": (
        "acceptTerms must equal the quote's terms.version exactly. Show the operator the terms and "
        "ask again.",
        False,
    ),
    "invalid_name": ("The name is required, 1 to 100 characters.", False),
    "invalid_description": ("The description can be at most 500 characters.", False),
    "invalid_receive": ("Only a Lightning Address receive lane is accepted here.", False),
    "connect_not_available": (
        "The wallet-connect hand-off for Strike, OpenNode, and NWC is not available on this server. "
        "Use a Lightning Address, or l402_producer configure_receive on an existing account.",
        False,
    ),
    "claim_body_mismatch": (
        "The payment was made for a different claim body. This tool always resends the saved body, "
        "so contact support with the payment hash.",
        False,
    ),
    "invalid_l402_token": (
        "The payment token is invalid, expired, or not for a claim. A new claim is a new payment.",
        False,
    ),
    "invalid_authorization": ("The Authorization header was malformed.", False),
    "plan_limit_reached": (
        "That account's plan is at its proxy limit. Claim without an API key, or upgrade the plan.",
        False,
    ),
    "receive_lane_already_configured": (
        "That account already has a different receive wallet, and a claim never replaces it.",
        False,
    ),
    "merchant_exists": (
        "An account already uses that recovery email. Sign in to the dashboard, then claim with "
        "that account's API key, or use a different recovery.",
        False,
    ),
    "payment_provider_busy": (
        "The platform's payment provider did not return an invoice in time. Nothing was invoiced "
        "or charged.",
        True,
    ),
    "payment_provider_rejected": (
        "The platform's payment provider refused to create the invoice. Nothing was charged; a "
        "retry repeats the refusal until the provider side changes.",
        False,
    ),
    "upstream_unavailable": ("A transient upstream failure. Nothing was invoiced.", True),
    "challenge_persist_failed": ("The challenge could not be recorded. Nothing was invoiced.", True),
    "claim_contended": ("A unique proxy id could not be allocated. Nothing was created.", True),
    "claim_unavailable": (
        "Claims are not available on this deployment right now. Check the quote again later.",
        False,
    ),
    "claim_failed": ("The server hit an unexpected claim state.", True),
    FEATURE_NOT_ENABLED: ("Claims are not enabled on this Lightning Enable server.", False),
    RATE_LIMITED: ("Too many claim requests from this address. Wait, then try again.", True),
    NETWORK_ERROR: ("The Lightning Enable API could not be reached.", True),
}

#: ``merchant_exists`` after payment: the server checks the recovery email only in phase 2
#: (spec §17.3). Changing the arguments would be a new claim and a new payment.
MERCHANT_EXISTS_AFTER_PAYMENT = (
    "The claim payment is spent, and an account already uses that recovery email. Do not change "
    "the arguments or claim again: a different body is a new claim and a new payment. Contact "
    "support@lightningenable.com with the payment hash."
)

#: Permanent before payment, but can clear on a phase-2 retry: phase 2 re-runs the DNS check
#: and the Lightning Address lookup, so a briefly-down provider or resolver recovers.
RETRY_AFTER_PAYMENT_ALSO = frozenset({"invalid_lightning_address", "invalid_target_url"})

#: Used only when the server's quote carries no ``bodyRule`` of its own.
_FALLBACK_BODY_RULE = (
    "The claim body is written once and sent twice: the payment is bound to the target URL, the "
    "Lightning Address, and the recovery binding. Changing any of them after paying makes the "
    "payment unusable, so call sell_url again with exactly the same arguments."
)

#: Added to the quote and the success result when the claim has no recovery contact
#: (``shared/credential-boundary.json`` ``recoveryWarningField``).
RECOVERY_WARNING_FIELD = "recoveryWarning"
RECOVERY_WARNING = (
    "This claim has no recovery contact (no recovery_email and no recovery_nostr_pubkey). Its "
    "API key will be the account's only credential: it is saved on the machine running the MCP "
    "server and is never shown in this conversation, so if that file is lost the account can "
    "be recovered only through support@lightningenable.com. Add a recovery contact unless "
    "you are sure the MCP server's storage is kept."
)

RECOVERY_EMAIL_WARNING = (
    "An email that already belongs to a Lightning Enable account is refused only after payment "
    "(merchant_exists), and the paid claim cannot be reused for a different body. Use an email "
    "that is not registered yet, a Nostr public key, or no recovery."
)

#: A claim this call moved from challenge and that was refused before the wallet was asked
#: goes back to challenge (``phases.paying``): its invoice is reused while valid, then replaced.
STEPPED_BACK_NOTE = (
    " The next call reuses the saved invoice while it is valid; the wallet never saw it, so "
    "once it expires the tool requests a new one."
)

REPLAY_ROTATED_NOTE = (
    "This claim was replayed, so the server rotated the account's API key: the newly stored key "
    "is now the only valid one, and any earlier key for this account no longer works."
)

#: Recovery results of a paid claim: the retry is not open-ended. The server checks a claim
#: token's expiry before it looks for a receipt, and claim tokens live about an hour from the
#: challenge (server-set). The 402's ``expiresAt`` (``tokenExpiresAt``) is the INVOICE expiry.
def retry_deadline_note(
    challenged_at: Optional[str], token_expires_at: Optional[str] = None
) -> str:
    """``retryDeadlineNote``: the same words in every recovery block of a paid claim. The
    deadline is the server's own ``tokenExpiresAt`` from the 402 when it sent one; an older
    server sends none, and then no timestamp is printed (the invoice's ``expiresAt`` is never
    this deadline)."""
    from ._signup_state import deadline_passed

    if token_expires_at and deadline_passed(token_expires_at):
        return (
            f"This claim's paid token expired at {token_expires_at} (the tokenExpiresAt the "
            "server stated with the challenge). The invoice's expiry is not this deadline. A "
            "replay with the same arguments is most likely refused now (invalid_l402_token): "
            "the payment is not lost and the account may already exist, but the API key can no "
            "longer be re-issued through this tool. Recovery is the dashboard: sign in with the "
            "claim's recovery email and regenerate the API key; with no recovery email, write "
            "to support@lightningenable.com with the payment hash. Never pay again for the "
            "same claim."
        )
    from ._signup_state import normalize_timestamp

    issued = normalize_timestamp(challenged_at) if challenged_at else None
    when = f"; the challenge was issued at {issued}" if issued else ""
    window = (
        f"until {token_expires_at} (the tokenExpiresAt the server stated with the challenge)"
        if token_expires_at
        else "only for a limited time after the challenge (about an hour on current servers, "
        "set by the server"
        f"{when})"
    )
    return (
        f"The server accepts this claim's paid token {window}. The invoice's expiry is not "
        "this deadline. Fix the problem and call sell_url again with exactly the same "
        "arguments before then. After that the server refuses the replay "
        "(invalid_l402_token): the payment is not lost and the account may already exist, but "
        "the API key can no longer be re-issued through this tool. Recovery is then the "
        "dashboard: sign in with the claim's recovery email and regenerate the API key; with no "
        "recovery email, write to support@lightningenable.com with the payment hash. Never pay "
        "again for the same claim."
    )


def retry_window_sentence(state: "ClaimState") -> str:
    """The retry promise in a paid claim's messages, with the same deadline as the note."""
    from ._signup_state import deadline_passed

    if state.token_expires_at and deadline_passed(state.token_expires_at):
        return (
            f" The paid token expired at {state.token_expires_at} (the server's "
            "tokenExpiresAt), so a retry is most likely refused now; see "
            "keyRecovery.retryDeadlineNote."
        )
    window = (
        f"until {state.token_expires_at} (the server's tokenExpiresAt)"
        if state.token_expires_at
        else "only for a limited time after the challenge (about an hour on current servers, "
        "set by the server)"
    )
    return (
        f" The retry works {window}, so fix the location and call again promptly; after that, "
        "see keyRecovery.retryDeadlineNote."
    )


#: ``invalid_l402_token`` on a claim already in phase ``paid``: the token is no longer accepted.
PAID_TOKEN_REFUSED_MESSAGE = (
    "The claim payment was made, and if an earlier call reported success or api_key_not_saved, "
    "the account and endpoint exist. The paid token is no longer accepted by the server (it is "
    "accepted only for a limited time after the challenge), so the API key cannot be re-issued through "
    "this tool. Recover as described in recovery.instructions. Do not pay again and do not "
    "start a new claim for the same URL."
)

#: A paid claim whose API key could not be stored (``shared/l402-producer-sell-url.json``
#: ``keyNotSaved``): the claim stays ``paid`` and retryable, never ``redeemed``.
KEY_NOT_SAVED = "api_key_not_saved"
KEY_NOT_SAVED_STAGE = "key_storage"

_PROBLEM_CORE = frozenset(
    {
        "type", "title", "status", "detail", "error", "message", "instance", "traceId",
        # Never echo a challenge's secrets, should a 402 body ever reach this path.
        "macaroon", "invoice", "preimage", "apiKey",
    }
)


def describe(code: str, status: int) -> tuple[str, bool]:
    """Message and retry flag for a claim code (unknown codes: retryable when 5xx)."""
    if code in ERROR_TABLE:
        return ERROR_TABLE[code]
    return f"The claim endpoint answered HTTP {status}.", status >= 500


# ── HTTP ─────────────────────────────────────────────────────────────────────────────


@dataclass
class ClaimHttpResponse:
    status: int
    body: str
    retry_after_seconds: Optional[int] = None


def _api_base_url() -> str:
    from ._signup_state import resolve_api_base

    return resolve_api_base(os.getenv("LIGHTNING_ENABLE_API_URL"))


class ProducerClaimClient:
    """The claim endpoint on the operator-configured Lightning Enable origin.

    Deliberately not ``L402Client`` (it pays a 402 on its own, and the claim needs the 402 in
    hand to save the body and macaroon before paying) and not ``LightningEnableApiClient``
    (it sends the configured merchant key, and an unauthenticated claim must create a NEW
    account). Redirects are not followed, so the paid Authorization header never leaves
    this origin.
    """

    #: Whether claims carry an ``X-API-Key`` (an authenticated claim onto an existing account,
    #: which returns no new key). This client never sends one: every claim is unauthenticated.
    sends_api_key = False

    def __init__(self) -> None:
        self.claim_url = _api_base_url() + _CLAIM_PATH
        self._client = httpx.AsyncClient(
            timeout=30.0,
            follow_redirects=False,
            headers={"Accept": "application/json", "User-Agent": USER_AGENT_PYTHON},
        )

    async def get_quote(self) -> ClaimHttpResponse:
        return self._wrap(await self._client.get(self.claim_url))

    async def post(self, body: str, authorization: Optional[str]) -> ClaimHttpResponse:
        headers = {"Content-Type": "application/json"}
        if authorization:
            headers["Authorization"] = authorization
        # Bytes, not a re-serialized object: the paid token is bound to this body.
        return self._wrap(
            await self._client.post(self.claim_url, content=body.encode("utf-8"), headers=headers)
        )

    @staticmethod
    def _wrap(response: httpx.Response) -> ClaimHttpResponse:
        retry_after = None
        raw = response.headers.get("Retry-After")
        if raw and raw.strip().isdigit():
            retry_after = int(raw.strip())
        return ClaimHttpResponse(response.status_code, response.text, retry_after)

    async def close(self) -> None:
        await self._client.aclose()


# ── Scratch state ────────────────────────────────────────────────────────────────────

CHALLENGE = "challenge"
PAYING = "paying"
PAID = "paid"
REDEEMED = "redeemed"
_RANK = {CHALLENGE: 0, PAYING: 1, PAID: 2, REDEEMED: 3}


class ClaimStateConflict(RuntimeError):
    """A save would move the state file backwards."""


def _write_restricted(path: Path, contents: str) -> None:
    """The one credential writer: a temp file beside ``path``, owner-only while empty, then
    the content, fsync, an atomic rename and a read-back. Raises on any failure."""
    write_credential_file(path, contents)


def state_file_name(body: str) -> str:
    return f"sell-{hashlib.sha256(body.encode('utf-8')).hexdigest()[:16]}.json"


_STATE_FIELDS = {
    "claimUrl": "claim_url",
    "invoice": "invoice",
    "macaroon": "macaroon",
    "paymentHash": "payment_hash",
    "expiresAt": "expires_at",
    "tokenExpiresAt": "token_expires_at",
    "preimage": "preimage",
    "proxyId": "proxy_id",
    "proxyUrl": "proxy_url",
    "manifestUrl": "manifest_url",
    "keyLocation": "key_location",
    "keyPath": "key_path",
    "keySha256": "key_sha256",
    "pendingKeySha256": "pending_key_sha256",
    "challengedAt": "challenged_at",
    "redeemedAt": "redeemed_at",
}


@dataclass
class ClaimState:
    """The claim, one 0600 file per exact body. The phase only moves forward."""

    directory: Path
    body: str
    claim_url: Optional[str] = None
    invoice: Optional[str] = field(default=None, repr=False)
    macaroon: Optional[str] = field(default=None, repr=False)
    payment_hash: Optional[str] = None
    expires_at: Optional[str] = None
    price_sats: int = 0
    phase: str = CHALLENGE
    preimage: Optional[str] = field(default=None, repr=False)
    proxy_id: Optional[str] = None
    proxy_url: Optional[str] = None
    manifest_url: Optional[str] = None
    key_location: Optional[str] = None
    key_path: Optional[str] = None
    #: ``claimState``: keyLocation, keyPath and keySha256 describe ONLY the last key actually
    #: written for this claim (never a plan or a failed write). The fingerprint lets a rotated
    #: key replace only this claim's own key, never another account's.
    key_sha256: Optional[str] = None
    #: SHA-256 of a key the server returned that could not be stored yet.
    pending_key_sha256: Optional[str] = None
    #: When the 402 challenge arrived (UTC, whole seconds, ``Z``): the claim token's validity
    #: (about an hour, server-set) runs from about then.
    challenged_at: Optional[str] = None
    redeemed_at: Optional[str] = None
    #: The paid token's deadline as the server stated it in the 402 (``tokenExpiresAt``);
    #: None from a server that does not send it. Never derived from the invoice's expiry.
    token_expires_at: Optional[str] = None
    _file: Path = field(init=False)

    def __post_init__(self) -> None:
        self._file = Path(self.directory) / state_file_name(self.body)

    @property
    def file_path(self) -> str:
        return str(self._file)

    def is_expired(self, now: datetime) -> bool:
        """Only a ``challenge`` the wallet never saw can expire."""
        if self.phase != CHALLENGE:
            return False
        return self.invoice_expired(now, unknown=False)

    def invoice_expired(self, now: datetime, unknown: bool = True) -> bool:
        """Whether the saved invoice's own deadline has passed. ``unknown`` is the answer
        when there is no readable deadline: by default passed, so an invoice of unknown age
        is never paid (a ``challenge`` keeps its old rule: kept)."""
        if not self.expires_at:
            return unknown
        # Any fractional length (.NET writes 7), the same on every supported Python.
        expires = parse_timestamp(self.expires_at)
        if expires is None:
            return unknown
        return expires <= now

    @classmethod
    def load(cls, directory: Path, body: str) -> Optional["ClaimState"]:
        path = Path(directory) / state_file_name(body)
        if not path.exists():
            return None
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except Exception:  # noqa: BLE001
            return None
        # Same file name but a different body would be a hash collision; refuse it.
        if not isinstance(data, dict) or data.get("body") != body:
            return None
        state = cls(directory=Path(directory), body=body)
        for key, attr in _STATE_FIELDS.items():
            setattr(state, attr, data.get(key))
        if "storedKeySha256" in data:
            # Written by the .NET port before round 3: there ``key*`` was the PLANNED target
            # and ``storedKey*`` the last key written. Only the latter is the last stored key.
            state.key_location = data.get("storedKeyLocation")
            state.key_path = data.get("storedKeyPath")
            state.key_sha256 = data.get("storedKeySha256")
        state.token_expires_at = normalize_timestamp(data.get("tokenExpiresAt"))
        state.price_sats = int(data.get("priceSats") or 0)
        state.phase = data.get("phase") or CHALLENGE
        state.register_token()
        return state

    def register_token(self) -> None:
        """The saved macaroon and preimage are literal secrets for the rest of this call."""
        register_scoped_secret(self.macaroon if isinstance(self.macaroon, str) else None)
        register_scoped_secret(self.preimage if isinstance(self.preimage, str) else None)

    def mark_redeemed(
        self,
        proxy_id: str,
        proxy_url: Optional[str],
        manifest_url: Optional[str],
        key_location: Optional[str],
        key_path: Optional[str],
        now: datetime,
    ) -> None:
        """Replace the token with a secret-free marker of the finished claim."""
        self.phase = REDEEMED
        self.invoice = self.macaroon = self.preimage = None
        self.proxy_id, self.proxy_url, self.manifest_url = proxy_id, proxy_url, manifest_url
        self.key_location, self.key_path = key_location, key_path
        self.redeemed_at = now.astimezone(timezone.utc).isoformat()
        self.save()

    def save(self, allow_downgrade_from_paying: bool = False) -> None:
        """Write the state, re-reading the file first: never move the phase backwards, except
        ``paying`` -> ``challenge`` when allowed AND the file still says ``paying``."""
        self.register_token()
        directory = self._file.parent
        ensure_private_directory(directory)

        on_disk = ClaimState.load(directory, self.body)
        if on_disk is not None and _RANK.get(on_disk.phase, 0) > _RANK.get(self.phase, 0):
            permitted = (
                allow_downgrade_from_paying and on_disk.phase == PAYING and self.phase == CHALLENGE
            )
            if not permitted:
                raise ClaimStateConflict(
                    f"The claim state moved to '{on_disk.phase}' elsewhere; not overwriting it "
                    f"with '{self.phase}'."
                )

        data: dict[str, Any] = {
            "version": 1,
            "claimUrl": self.claim_url,
            "body": self.body,
            "paymentHash": self.payment_hash,
            "expiresAt": self.expires_at,
            "priceSats": self.price_sats,
            "phase": self.phase,
        }
        for key, attr in _STATE_FIELDS.items():
            value = getattr(self, attr)
            if key not in data and value is not None:
                data[key] = value
        # Write-then-rename through the one writer; restricted before the secrets go in.
        _write_restricted(self._file, json.dumps(data, indent=2))

    def delete(self) -> None:
        try:
            self._file.unlink()
        except OSError:
            pass


# ── Body: one canonical serialization, shared with the .NET port ─────────────────────

#: What .NET's ``string.Trim()`` removes (``char.IsWhiteSpace``): Python's ``str.isspace``
#: set minus the information separators U+001C-U+001F, which .NET keeps. Every input that
#: reaches the body is trimmed with it, so both ports hash the same claim the same way.
_NET_WHITESPACE = "".join(
    chr(c) for c in range(0x3001) if chr(c).isspace() and not 0x1C <= c <= 0x1F
)


def net_trim(value: str) -> str:
    """``value.Trim()`` as the .NET port does it."""
    return value.strip(_NET_WHITESPACE)


def _blank(value: Optional[str]) -> bool:
    """``string.IsNullOrWhiteSpace``."""
    return not value or not net_trim(value)


def default_service_name(target_url: str) -> str:
    """The name sent when none is given: the target's host, as .NET's ``Uri.Host`` gives it
    (lower case; an IPv6 literal compressed and in brackets)."""
    host = urlsplit(target_url).hostname or ""
    if ":" in host:
        try:
            host = ipaddress.IPv6Address(host.split("%", 1)[0]).compressed
        except ValueError:
            pass
        return f"[{host}]"
    return host


def build_body(
    target_url: str,
    name: str,
    description: Optional[str],
    default_price_sats: Optional[int],
    lightning_address: str,
    email: Optional[str],
    pubkey: Optional[str],
    list_publicly: bool,
    accept_terms: str,
) -> str:
    """The claim body, serialized ONCE, canonically (``shared/l402-producer-sell-url.json``
    ``canonicalBody``): fixed key order, compact separators, UTF-8, no HTML escaping, only the
    quote, backslash and control characters escaped. Both ports produce identical bytes, so the
    body sent and the state file name agree across ports."""
    body: dict[str, Any] = {"targetUrl": target_url, "name": name}
    if not _blank(description):
        body["description"] = net_trim(description)
    if default_price_sats and default_price_sats > 0:
        body["defaultPriceSats"] = int(default_price_sats)
    body["receive"] = {"lightningAddress": lightning_address}
    if email:
        body["recovery"] = {"email": email}
    elif pubkey:
        body["recovery"] = {"nostrPubkey": pubkey}
    body["listPublicly"] = bool(list_publicly)
    body["acceptTerms"] = accept_terms
    return json.dumps(body, separators=(",", ":"), ensure_ascii=False)


def _parse_object(text: Optional[str]) -> Optional[dict]:
    if not text or not text.strip():
        return None
    try:
        value = json.loads(text)
    except ValueError:
        return None
    return value if isinstance(value, dict) else None


def _as_int(value: Any) -> int:
    try:
        return int(value)
    except (TypeError, ValueError):
        return 0


def _dumps(obj: dict) -> str:
    return json.dumps(obj, indent=2)


# ── Results ──────────────────────────────────────────────────────────────────────────


def _local_refusal(code: str, message: str) -> str:
    return _dumps(
        {
            "success": False,
            "action": "sell_url",
            "stage": "input",
            "error": code,
            "message": message + " Nothing was sent or charged.",
            "retryable": False,
            "paid": False,
        }
    )


def _failure(code: str, message: str, stage: str, **extra: Any) -> str:
    result = {
        "success": False,
        "action": "sell_url",
        "stage": stage,
        "error": code,
        "message": message,
        "retryable": False,
        "paid": False,
    }
    result.update(extra)
    return _dumps(result)


def _no_wallet(stage: str) -> str:
    return _failure(
        "no_wallet",
        "No spending wallet is configured, so the claim cannot be paid. Configure LND, NWC, or "
        "Strike (setup_wallet), then call sell_url again with the same arguments. Nothing was "
        "minted or charged.",
        stage=stage,
    )


def _recovery_block(state: ClaimState) -> dict:
    if state.preimage:
        instructions = (
            "The claim payment is spent; do not pay again. The saved claim state lets this tool "
            "finish the claim without paying: do not open, edit or share it. To retry, call "
            "l402_producer(action=\"sell_url\") again with exactly the same arguments promptly "
            "(see retryDeadlineNote for how long the server accepts the paid claim). The tool skips the payment and finishes the paid claim. If it "
            "keeps failing, contact support@lightningenable.com with the payment hash only."
        )
    else:
        instructions = (
            "No proof of payment was saved, and the wallet may have paid. Do not pay again and do "
            "not change the arguments; calling sell_url again with the same arguments answers "
            "from the saved file and requests no new invoice (the saved invoice is submitted again "
            "only when the operation ledger shows it was never submitted, and a settled invoice "
            "cannot be paid twice). Check the wallet's payment "
            "history for the payment hash, then contact support@lightningenable.com with the "
            "payment hash only. Keep the saved claim state: do not open, edit or share it."
        )
    note = retry_deadline_note(state.challenged_at, state.token_expires_at)
    return {
        "paymentSpent": True if state.preimage else "unknown",
        "paymentHash": state.payment_hash,
        "stateFile": state.file_path,
        "tokenExpiresAt": state.token_expires_at,
        "instructions": instructions,
        "retryDeadlineNote": note,
    }


def _final_recovery(state: ClaimState) -> dict:
    """The recovery block of a FINAL paid answer (``retryable: false``): who to contact, with
    the payment hash. A same-argument retry cannot make progress, so no retry block
    (``paymentSpent``/``stateFile``/``retryDeadlineNote``) is given."""
    if state.preimage:
        instructions = (
            "The claim payment is spent; do not pay again and do not change the arguments or "
            "claim again (a different body is a new claim and a new payment). Write to "
            f"support@lightningenable.com with the payment hash ({state.payment_hash}), never "
            "the saved claim state's contents."
        )
    else:
        instructions = (
            f"Check the wallet's payment history for the payment hash ({state.payment_hash}), "
            "then write to support@lightningenable.com with it (never the saved claim state's "
            "contents). Do not pay again. Calling sell_url again with the same arguments never "
            "pays again: it answers from the saved claim, and finishes the claim only if the "
            "wallet can confirm the payment (an LND node reporting it settled). Keep the saved "
            "claim state."
        )
    return {"method": "support", "paymentHash": state.payment_hash, "instructions": instructions}


def _paid_recovery(state: ClaimState, retryable: bool) -> dict:
    """The block that matches ``retryable``: the retry block exactly when a same-argument
    call can make progress, else the final block."""
    return _recovery_block(state) if retryable else _final_recovery(state)


def _claim_recovery_email(state: ClaimState) -> Optional[str]:
    """The recovery email in the saved claim body, if it has one."""
    try:
        recovery = json.loads(state.body).get("recovery")
    except (ValueError, AttributeError):
        return None
    email = recovery.get("email") if isinstance(recovery, dict) else None
    return email if isinstance(email, str) and email else None


def _paid_token_refused_recovery(state: ClaimState) -> dict:
    """Where to go when a paid claim's token is no longer accepted: never a payment."""
    email = _claim_recovery_email(state)
    if email:
        dashboard = f"{_api_base_url()}/dashboard"
        return {
            "method": "dashboard",
            "dashboardUrl": dashboard,
            "paymentHash": state.payment_hash,
            "instructions": (
                f"The claim is paid; do not pay again and do not start a new claim for the same "
                f"URL. A person signs in at {dashboard} with the claim's recovery email "
                f"({email}) using the emailed sign-in link, opens Settings, and regenerates the "
                "API key, then sets it as LIGHTNING_ENABLE_API_KEY in the MCP server's "
                "environment themselves and restarts the server. If no account exists for that "
                "email, write to support@lightningenable.com with the payment hash "
                f"({state.payment_hash})."
            ),
        }
    return {
        "method": "support",
        "paymentHash": state.payment_hash,
        "instructions": (
            "The claim is paid; do not pay again and do not start a new claim for the same URL. "
            "The claim has no recovery email, so the API key can be re-issued only by support: "
            f"write to support@lightningenable.com with the payment hash ({state.payment_hash}), "
            "never the saved state file's contents."
        ),
    }


def _unknown(state: ClaimState, detail: Optional[str], paid_this_call: Any = False) -> str:
    """``paidThisCall`` is 'unknown' only on the call that asked the wallet (the signup's
    rule); ``detail`` is never wallet-supplied text."""
    result: dict[str, Any] = {
        "success": False,
        "action": "sell_url",
        "stage": "payment",
        "error": "payment_state_unknown",
        "message": (
            "The claim payment may have been made: the attempt did not finish cleanly after the "
            "wallet may have been asked. Do NOT pay again and do not change the arguments. Check "
            "the wallet's payment history for the payment hash, then contact "
            "support@lightningenable.com with it."
        ),
        "retryable": False,
        "paid": "unknown",
        "paidThisCall": paid_this_call,
        "recovery": _final_recovery(state),
    }
    if detail:
        result["detail"] = detail
    return _dumps(result)


def _paid(
    state: ClaimState,
    code: str,
    message: str,
    detail: Optional[str] = None,
    retryable: bool = False,
) -> str:
    result: dict[str, Any] = {
        "success": False,
        "action": "sell_url",
        "stage": "phase2" if state.phase == PAID else "payment",
        "error": code,
        "message": message,
        "retryable": retryable,
        "paid": True,
        "recovery": _paid_recovery(state, retryable),
    }
    if detail:
        result["detail"] = detail
    return _dumps(result)


def _stored_storage(s: ClaimState, config_path: str) -> dict:
    """``apiKeyStorage`` for a claim whose key was stored by an earlier call."""
    if s.key_location in (keys.LOCATION_CONFIG, keys.LOCATION_KEY_FILE) and s.key_path:
        storage = keys.storage_result(
            True,
            s.key_location,
            s.key_path,
            keys.is_active(s.key_location, True, s.key_sha256, config_path),
            None,
        )
    else:
        storage = keys.storage_result(
            False, keys.LOCATION_NONE, None, False, "no API key was stored for this claim"
        )
    storage["replacedRotatedKey"] = False
    return storage


def _already_claimed(s: ClaimState, config_path: str) -> str:
    key_sentence = (
        f"The API key was stored on the machine running the MCP server, in {s.key_path}, and "
        "is never shown."
        if s.key_path
        else "No API key was stored for this claim."
    )
    return _dumps(
        {
            "success": True,
            "action": "sell_url",
            "stage": "already_claimed",
            "alreadyClaimed": True,
            "paidThisCall": False,
            "proxyId": s.proxy_id,
            "proxyUrl": s.proxy_url,
            "manifestUrl": s.manifest_url,
            "paymentHash": s.payment_hash,
            "apiKeyStorage": _stored_storage(s, config_path),
            "redeemedAt": s.redeemed_at,
            "message": (
                f"This exact claim was already completed at {s.redeemed_at}. Nothing was paid "
                f"again. {key_sentence} Selling a different URL or changing the details is a new "
                "claim and a new payment."
            ),
        }
    )


def _code_for(status: int, problem: Optional[dict]) -> str:
    code = problem.get("error") if problem else None
    if isinstance(code, str) and code:
        # The server's own code is server text (``redaction.scope.serverDetailText``): the
        # registered values and the glued pass apply; a known table code is unchanged.
        return code if code in ERROR_TABLE else sanitize_error(scrub_server_text(code), 200)
    if status == 404:
        return FEATURE_NOT_ENABLED
    if status == 429:
        return RATE_LIMITED
    if status == 0:
        return NETWORK_ERROR
    return f"http_{status}"


#: Appended to a phase-2 failure of a PAID claim, whose table message may say "Nothing was
#: invoiced" (true before payment, false after it).
PAID_RETRY_SENTENCE = (
    "The claim payment was made; do not pay again. Call sell_url again with exactly the same "
    "arguments promptly to redeem it (see recovery.retryDeadlineNote)."
)
PAID_FINAL_SENTENCE = (
    "The claim payment was made; do not pay again. See recovery.instructions."
)
_NOTHING_WAS = re.compile(r"\s*Nothing was [^.]*\.")


def _problem_result(
    code: str,
    status: int,
    problem: Optional[dict],
    retry_after: Optional[int],
    state: Optional[ClaimState],
    stage: str,
    paid: bool,
    attempts: Optional[int] = None,
) -> str:
    # Before anything is built from the body: every string under a sensitive member name is
    # redacted from the result (``shared/credential-boundary.json`` ``redaction``).
    register_sensitive_members(problem)
    message, retryable = describe(code, status)
    token_refused = (
        paid and code == "invalid_l402_token" and state is not None and state.phase == PAID
    )
    if paid and code == "merchant_exists":
        message = MERCHANT_EXISTS_AFTER_PAYMENT
    elif token_refused:
        message, retryable = PAID_TOKEN_REFUSED_MESSAGE, False
    elif paid:
        retry = retryable or code in RETRY_AFTER_PAYMENT_ALSO
        # ``retryable`` is true exactly when a same-argument call can make progress.
        retryable = retry
        message = (
            _NOTHING_WAS.sub("", message).strip() + " "
            + (PAID_RETRY_SENTENCE if retry else PAID_FINAL_SENTENCE)
        )
    result: dict[str, Any] = {
        "success": False,
        "action": "sell_url",
        "stage": stage,
        "error": code,
        "message": message,
        "retryable": retryable,
        "paid": paid,
    }
    if status > 0:
        result["httpStatus"] = status
    detail = None
    if problem:
        detail = problem.get("detail") or problem.get("message")
    if isinstance(detail, str) and detail:
        # sanitize_error redacts before it truncates.
        result["detail"] = sanitize_error(scrub_server_text(detail), 300)
    # The final answer for an expired paid token carries no retry hint and no pass-through
    # extras: nothing there for the caller to act on.
    if retry_after is not None and not token_refused:
        result["retryAfterSeconds"] = retry_after
    if attempts is not None:
        result["redeemAttempts"] = attempts
    if problem and not token_refused:
        extras = {
            k: _scrub_problem_value(v)
            for k, v in problem.items()
            if k not in _PROBLEM_CORE and v is not None and not _is_sensitive(k, v)
        }
        if extras:
            result["problem"] = extras
    if token_refused:
        result["recovery"] = _paid_token_refused_recovery(state)
    elif paid and state is not None:
        result["recovery"] = _paid_recovery(state, bool(result["retryable"]))
    elif not paid:
        result["note"] = (
            "A refusal before payment costs nothing. Fix the named field and call sell_url again."
        )
    return _dumps(result)


def _is_sensitive(name: Any, value: Any = None) -> bool:
    from ..credential_store import is_sensitive_member

    return is_sensitive_member(name, value)


def _scrub_problem_value(value: Any) -> Any:
    """Every string copied from a server problem body, nested ones included: members with a
    sensitive name dropped, registered values and merchant-key-shaped text redacted, THEN
    capped at 500 characters."""
    if isinstance(value, str):
        return sanitize_error(scrub_server_text(value), 500)
    if isinstance(value, list):
        return [_scrub_problem_value(v) for v in value]
    if isinstance(value, dict):
        return {k: _scrub_problem_value(v) for k, v in value.items() if not _is_sensitive(k, v)}
    return value


def _http_problem(response: ClaimHttpResponse, stage: str) -> str:
    problem = _parse_object(response.body)
    return _problem_result(
        _code_for(response.status, problem),
        response.status,
        problem,
        response.retry_after_seconds,
        None,
        stage,
        paid=False,
    )


def _quote_result(
    quote: dict,
    terms_version: str,
    accept_terms: Optional[str],
    name: str,
    has_recovery_email: bool,
    has_recovery: bool = False,
) -> str:
    mismatch = bool(accept_terms and net_trim(accept_terms))
    prefix = (
        f'acceptTerms "{net_trim(accept_terms)}" is not the current terms version. ' if mismatch else ""
    )
    result: dict[str, Any] = {
        "success": True,
        "action": "sell_url",
        "stage": "quote",
        "requiresTermsAcceptance": True,
        "paid": False,
        "price": quote.get("price"),
        "covers": quote.get("covers"),
        "renewal": quote.get("renewal"),
        "limits": quote.get("limits"),
        "terms": quote.get("terms"),
        "listing": quote.get("listing"),
        # The server's own wording, verbatim, so the agent can show it without another call.
        "pricingNote": quote.get("pricingNote"),
        "bodyRule": quote.get("bodyRule") or _FALLBACK_BODY_RULE,
        "name": name,
        "message": prefix
        + "Nothing was sent or charged. Show the operator the claim price, what it covers, the "
        "renewal, and the terms link, and get an explicit yes before paying.",
        "nextStep": (
            'Call l402_producer(action="sell_url") again with the same arguments plus '
            f'accept_terms="{terms_version}".'
        ),
    }
    if has_recovery_email:
        result["recoveryEmailWarning"] = RECOVERY_EMAIL_WARNING
    if not has_recovery:
        result[RECOVERY_WARNING_FIELD] = RECOVERY_WARNING
    return _dumps(result)


# ── API key storage ──────────────────────────────────────────────────────────────────


def _key_file_path(config_path: str, proxy_id: Optional[str]) -> Path:
    """``claim-<proxyId>.key``; no proxy id gives ``claim-unknown-<random>.key``."""
    return keys.key_file_path(config_path, "claim", proxy_id)


def plan_key_target(
    config_path: str, proxy_id: Optional[str], api_key: str, replace_config: bool
) -> tuple[str, str]:
    """Where the key goes: the config slot when it is empty (and no key is in the environment),
    already holds this key, or holds this claim's own key that a replay just rotated.
    Otherwise another account owns the slot, so ``claim-<proxyId>.key`` beside it."""
    return keys.plan_key_target(
        config_path, _key_file_path(config_path, proxy_id), api_key, replace_config
    )


def write_key(
    location: str,
    config_path: str,
    proxy_id: Optional[str],
    api_key: str,
    may_replace: Optional[Callable[[str], bool]] = None,
    key_file: Optional[Path] = None,
) -> dict:
    """Write the key where planned (falling back to the claim's key file) and return the
    ``apiKeyStorage`` block. ``may_replace`` is consulted, under the config lock, before a
    DIFFERENT key in the config slot is replaced; without it, it never is."""
    return keys.store_api_key(
        config_path, key_file or _key_file_path(config_path, proxy_id), api_key, location,
        may_replace,
    )


def store_api_key(config_path: str, proxy_id: Optional[str], api_key: str) -> dict:
    """Plan, then write (kept for callers that do not track a claim state)."""
    key_file = _key_file_path(config_path, proxy_id)
    location, _ = keys.plan_key_target(config_path, key_file, api_key, replace_config=False)
    return write_key(location, config_path, proxy_id, api_key, key_file=key_file)


#: Said when the claim carried a verification block without its token (a replay).
NO_VERIFICATION_TOKEN_NOTE = "The claim response carried no token (a replay does not return it). If you never saved the token from the first response, call l402_producer action=verification_token proxy_id={proxyId}."


def _verification_block(raw: Any, config_path: str, proxy_id: str) -> Optional[dict]:
    """The claim's ``verification`` block: the ownership token (shown once, stored owner-only
    beside config.json so ``verify`` finds it), the instructions, and the verify route."""
    if not isinstance(raw, dict):
        return None
    from .producer_verify import methods_from, storage_note, store_token

    instructions = raw.get("instructions")
    block: dict[str, Any] = {}
    token = raw.get("token")
    if isinstance(token, str) and token:
        storage = store_token(config_path, proxy_id, token, "sell_url")
        block["token"] = token
        block["tokenNote"] = (
            "This ownership-verification token is shown once, here. " + storage_note(storage)
            + " Publish it by one method below, replacing <token>, then call l402_producer "
            f"action=verify proxy_id={proxy_id}. Only a verified proxy can be listed."
        )
        block["tokenStorage"] = storage
    else:
        block["tokenNote"] = NO_VERIFICATION_TOKEN_NOTE.replace("{proxyId}", proxy_id)
    if isinstance(instructions, dict) and isinstance(instructions.get("tokenPlaceholder"), str):
        block["tokenPlaceholder"] = instructions["tokenPlaceholder"]
    block["methods"] = methods_from(instructions)
    verify_endpoint = raw.get("verifyEndpoint") or (
        instructions.get("verifyEndpoint") if isinstance(instructions, dict) else None
    )
    if verify_endpoint:
        block["verifyEndpoint"] = verify_endpoint
    return block


def keys_store(
    location: str,
    config_path: str,
    proxy_id: Optional[str],
    api_key: str,
    may_replace: Optional[Callable[[str], bool]],
    key_file: Optional[Path] = None,
) -> dict:
    """``write_key`` through the shared storage module (looked up at call time)."""
    return write_key(location, config_path, proxy_id, api_key, may_replace, key_file)


def _store_claim_key(
    state: ClaimState, config_path: str, proxy_id: Optional[str], api_key: str, key_rotated: bool
) -> tuple[dict, bool, Optional[str], Optional[str]]:
    """Store a key the server returned, before anything else can fail, and record it in the
    state's last-stored fields only once it is on disk (``claimState``). A key that could not
    be stored stays recorded as ``pendingKeySha256`` only (written before the attempt).

    A rotated key replaces this claim's earlier key where that one was stored (the old key is
    dead): in the config slot only while the slot still holds a key of THIS claim, and in this
    claim's own key file only while the file still holds one (recognised by ``keySha256`` or
    ``pendingKeySha256``), never another account's key.

    Returns ``(apiKeyStorage, replacedRotatedKey, config error, separate)``: the config error
    is why a planned config write failed (``configFallback``); separate says why the key went
    to a key file although the config slot holds no different key (so no note may say it
    does): :data:`keys.SEPARATE_OWN_KEY_FILE` or :data:`keys.SEPARATE_EARLIER_UNRECOGNISED`."""
    # This claim's own keys (``claimState``): the last one recorded as written, and one that
    # was being written when a run stopped (it may be on disk). Only these may be replaced.
    own = frozenset(f for f in (state.key_sha256, state.pending_key_sha256) if f)
    # ``claimState``: a state with neither fingerprint (2.6.1 recorded keyLocation as a PLAN,
    # before the write) authorizes replacing NOTHING. A rotated key then goes to the claim's
    # key file, so a slot that now holds another account's key is never overwritten.
    unrecognised_earlier = key_rotated and not own
    current = keys.read_config_key(config_path) if own else None
    replace_config = current is not None and keys.fingerprint(current) in own
    default_file = _key_file_path(config_path, proxy_id)
    own_key_file: Optional[Path] = None
    if not replace_config and own:
        if state.key_location == keys.LOCATION_KEY_FILE and state.key_path:
            own_key_file = Path(state.key_path)
        elif any(keys.holds_fingerprint(default_file, f) for f in own):
            own_key_file = default_file
    key_file = own_key_file or default_file
    if own_key_file is not None or unrecognised_earlier:
        location = keys.LOCATION_KEY_FILE
    else:
        location, _ = keys.plan_key_target(config_path, key_file, api_key, replace_config)
    replaced_config: list = []
    may_replace: Optional[Callable[[str], bool]] = None
    if replace_config:
        def may_replace(slot_key: str) -> bool:
            # Asked under the config lock, only when the slot holds a DIFFERENT key.
            allowed = keys.fingerprint(slot_key) in own
            if allowed:
                replaced_config.append(True)
            return allowed

    # Recorded BEFORE the write: a crash between the write and the state save leaves a key
    # on disk this claim can still recognise as its own.
    state.pending_key_sha256 = keys.fingerprint(api_key)
    _save_quietly(state)
    attempts: list = []
    replaced_files: list = []
    try:
        stored = keys.store_api_key(
            config_path, key_file, api_key, location, may_replace, attempts,
            replace_key_file_fingerprint=own if own_key_file else None,
            replaced_key_files=replaced_files,
        )
    except Exception as ex:  # noqa: BLE001 — reported, never raised past a received key
        stored = keys.storage_result(
            False, keys.LOCATION_NONE, None, False, sanitize_error(type(ex).__name__)
        )
    replaced = bool(
        stored["written"]
        and (
            (replaced_config and stored["location"] == keys.LOCATION_CONFIG)
            or bool(replaced_files)
        )
    )
    if stored["written"]:
        # The last SUCCESSFULLY stored key, never an attempted one.
        state.key_location, state.key_path = stored["location"], stored["path"]
        state.key_sha256 = keys.fingerprint(api_key)
        state.pending_key_sha256 = None
    config_error = keys.config_error_from(attempts) if location == keys.LOCATION_CONFIG else None
    slot = keys.env_api_key() or keys.read_config_key(config_path)
    separate: Optional[str] = None
    if (
        stored["written"] and stored["location"] == keys.LOCATION_KEY_FILE
        and (slot is None or slot == api_key)
    ):
        if own_key_file is not None:
            separate = keys.SEPARATE_OWN_KEY_FILE
        elif unrecognised_earlier:
            separate = keys.SEPARATE_EARLIER_UNRECOGNISED
    return stored, replaced, config_error, separate


def _save_quietly(state: ClaimState) -> Optional[str]:
    """Save the state; on any failure return a short reason instead of raising (used after a
    key is on disk, where nothing may hide it)."""
    try:
        state.save()
        return None
    except Exception as ex:  # noqa: BLE001
        logger.warning("The claim state could not be updated: %s", type(ex).__name__)
        return type(ex).__name__


def _stored_key_on_disk(state: ClaimState) -> bool:
    """True when the key this claim last stored is still where the state says
    (``keylessReplayAfterStore``: its fingerprint matches ``keySha256``)."""
    if state.key_location not in (keys.LOCATION_CONFIG, keys.LOCATION_KEY_FILE) or not state.key_path:
        return False
    # ``keylessReplayAfterStore``: a fingerprint to compare and no key still pending (one
    # that may have reached disk and replaced the recorded one).
    if not state.key_sha256 or state.pending_key_sha256:
        return False
    try:
        if state.key_location == keys.LOCATION_CONFIG:
            current = keys.read_config_key(state.key_path)
        else:
            current = keys.read_key_file_text(Path(state.key_path)) or None
    except (OSError, UnicodeDecodeError):
        return False
    return current is not None and keys.fingerprint(current) == state.key_sha256


#: ``keyNotReturned``: an unauthenticated claim answered 200 without a key.
KEY_NOT_RETURNED = "api_key_not_returned"

AUTHENTICATED_NO_KEY_NOTE = (
    "This claim was made with an existing account's API key, so no new key was issued and "
    "nothing was stored. The existing account's key applies."
)

STORED_EARLIER_NOTE = (
    "The server answered this replay without an API key. The key this claim stored earlier is "
    "still on the machine running the MCP server, where apiKeyStorage says, and is still the "
    "account's key; it is not shown here."
)


def _key_not_returned_recovery(state: ClaimState) -> dict:
    email = _claim_recovery_email(state)
    dashboard = f"{_api_base_url()}/dashboard"
    if email:
        return {
            "method": "dashboard",
            "dashboardUrl": dashboard,
            "paymentHash": state.payment_hash,
            "instructions": (
                "The claim is paid; do not pay again and do not start a new claim for the same "
                f"URL. A person signs in at {dashboard} with the claim's recovery email "
                f"({email}) using the emailed sign-in link, opens Settings, and regenerates the "
                "API key, then sets it as LIGHTNING_ENABLE_API_KEY in the MCP server's "
                "environment themselves and restarts the server. If no account exists for that "
                "email, write to support@lightningenable.com with the payment hash "
                f"({state.payment_hash})."
            ),
        }
    return {
        "method": "support",
        "paymentHash": state.payment_hash,
        "instructions": (
            "The claim is paid; do not pay again and do not start a new claim for the same URL. "
            "The server returned no API key and the claim has no recovery email, so the key can "
            "be issued only by support: write to support@lightningenable.com with the payment "
            f"hash ({state.payment_hash}), never the saved state file's contents."
        ),
    }


def _key_not_returned(result: dict, state: ClaimState) -> str:
    """A 200 for an unauthenticated claim with no key, and no key ever stored for it: never a
    success and never finalized (the state stays ``paid`` with its token)."""
    result.update(
        success=False,
        stage=KEY_NOT_SAVED_STAGE,
        error=KEY_NOT_RETURNED,
        paid=True,
        accountCreated=True,
        retryable=False,
        phase=PAID,
        recovery=_key_not_returned_recovery(state),
        message=(
            "Paid, and the server answered that the claim succeeded, but it returned no API key "
            "and none was stored for this claim before, so the account cannot be used from this "
            "MCP server. Do not pay again and do not change the arguments. Recover the key as "
            "described in recovery.instructions."
        ),
    )
    result.pop("apiKeyNote", None)
    return _dumps(result)


def _success_result(
    claimed: dict,
    state: ClaimState,
    config_path: str,
    now: datetime,
    has_recovery: bool = False,
    authenticated: bool = False,
) -> str:
    # Before anything is built from the body: every string under a sensitive member name is
    # redacted from the result and from log records. The verification block is the one
    # exception: its ownership token is shown once on purpose, and its placeholder is not a
    # secret (strings there are still pattern-scrubbed).
    register_sensitive_members({k: v for k, v in claimed.items() if k != "verification"})
    api_key = claimed.get("apiKey")
    has_key = isinstance(api_key, str) and bool(api_key)
    if has_key:
        register_issued_key(api_key)

    raw_proxy = claimed.get("proxy")
    proxy = server_copy(raw_proxy) if isinstance(raw_proxy, dict) else {}
    real_proxy_id = proxy.get("proxyId") if isinstance(proxy.get("proxyId"), str) else None
    proxy_id = real_proxy_id or "claim"
    replayed = claimed.get("replayed") is True
    key_rotated = claimed.get("keyRotated") is True
    recovery = server_copy(claimed.get("recovery"))

    # The key goes to disk FIRST: nothing after the 200 (verification token, state file,
    # another process's state) may lose a key the server already rotated to.
    stored: Optional[dict] = None
    replaced = False
    config_error: Optional[str] = None
    state_error: Optional[str] = None
    if has_key:
        stored, replaced, config_error, separate = _store_claim_key(
            state, config_path, real_proxy_id, api_key, key_rotated
        )
        # Written: the last-stored fields. Not written: only pendingKeySha256.
        state_error = _save_quietly(state)

    result: dict[str, Any] = {
        "success": True,
        "action": "sell_url",
        "replayed": replayed,
        "keyRotated": key_rotated,
        "proxyUrl": proxy.get("url"),
        "manifestUrl": proxy.get("manifest"),
        "openapiUrl": proxy.get("openapi"),
        "proxyId": proxy_id,
        "proxyActive": proxy.get("active"),
        "receive": server_copy(claimed.get("receive")),
        "paidThrough": server_copy(claimed.get("paidThrough")),
        "renew": server_copy(claimed.get("renew")),
        "recovery": recovery,
        "listing": server_copy(claimed.get("listing")),
        "warnings": server_copy(claimed.get("warnings")) or [],
        "claimPaidSats": state.price_sats,
    }

    # ``redaction.scope.neverRedacted``: the verification block is shown and stored as the
    # server sent it (a scrub here corrupted about one ownership token in four, on screen and
    # in the file ``verify`` reads). The one exception: a token equal to the API key is
    # neither shown nor stored.
    raw_verification = claimed.get("verification")
    if (
        has_key and isinstance(raw_verification, dict)
        and raw_verification.get("token") == api_key
    ):
        raw_verification = {k: v for k, v in raw_verification.items() if k != "token"}
    try:
        verification = _verification_block(raw_verification, config_path, proxy_id)
    except Exception as ex:  # noqa: BLE001 — never hides the key outcome
        logger.warning("The verification block could not be handled: %s", type(ex).__name__)
        verification = {"tokenNote": NO_VERIFICATION_TOKEN_NOTE.replace("{proxyId}", proxy_id)}
    if verification is not None:
        result["verification"] = verification

    if has_key:
        assert stored is not None  # noqa: S101
        result["apiKeyStorage"] = dict(stored, replacedRotatedKey=replaced)
        lead = REPLAY_ROTATED_NOTE + " " if (replayed or key_rotated) else ""
        if not stored["written"]:
            note = (
                "The new API key could not be saved on the machine running the MCP server "
                f"({stored['error']}) and is not shown here. The claim stays open: make the "
                "location writable, then call sell_url again with exactly the same arguments. "
                "That replays the paid claim without paying, the server rotates the key, and the "
                "new key is stored." + retry_window_sentence(state)
            )
        else:
            note = keys.storage_note(stored, config_error, separate=separate)
            if replaced:
                note += " It replaced this claim's earlier key, which no longer works."
            note += keys.HUMAN_ONLY
        only = (
            " With no recovery contact, the stored file is the account's only copy of its "
            "credential."
            if recovery == "none" or not has_recovery
            else ""
        )
        result["apiKeyNote"] = lead + note + only
    elif authenticated:
        result["apiKeyStorage"] = dict(
            keys.storage_result(False, keys.LOCATION_NONE, None, False, None),
            replacedRotatedKey=False,
        )
        result["apiKeyNote"] = AUTHENTICATED_NO_KEY_NOTE
    elif _stored_key_on_disk(state):
        # ``keylessReplayAfterStore``: this claim's key is on disk from an earlier call (its
        # fingerprint matches), so it still applies.
        result["apiKeyStorage"] = _stored_storage(state, config_path)
        result["apiKeyNote"] = STORED_EARLIER_NOTE
    else:
        result["apiKeyStorage"] = dict(
            keys.storage_result(
                False, keys.LOCATION_NONE, None, False,
                "the server returned no API key for this claim, so there was nothing to store",
            ),
            replacedRotatedKey=False,
        )
        if not has_recovery:
            result[RECOVERY_WARNING_FIELD] = RECOVERY_WARNING
        return _key_not_returned(result, state)

    if not has_recovery:
        result[RECOVERY_WARNING_FIELD] = RECOVERY_WARNING

    if stored is not None and not stored["written"]:
        # The key is not on disk, so the claim is NOT finalized: the state stays 'paid' with the
        # paid token, and the next call replays it (no second payment) and stores the rotated key.
        result.update(
            success=False,
            stage=KEY_NOT_SAVED_STAGE,
            error=KEY_NOT_SAVED,
            paid=True,
            accountCreated=True,
            retryable=True,
            keyRecovery=_recovery_block(state),
            message=(
                "Paid, and the account and endpoint were created, but the API key was not saved, "
                "so the claim is not finished. Do not pay again and do not change the arguments. "
                "Make the key location writable, then call sell_url again with exactly the same "
                "arguments: it replays the paid claim without paying and stores the new key."
                + retry_window_sentence(state)
            ),
        )
        return _dumps(result)

    # Replace the token with a secret-free marker, so a re-call answers "already claimed"
    # instead of buying a second claim. Reached only once the key (if any) is stored.
    if state_error is None:
        try:
            state.mark_redeemed(
                proxy_id, proxy.get("url"), proxy.get("manifest"),
                state.key_location, state.key_path, now,
            )
        except Exception as ex:  # noqa: BLE001 — the key is stored; report, never hide it
            state_error = type(ex).__name__
            logger.warning("The claim state could not be finalized: %s", state_error)
    result["message"] = (
        "The URL is now a paid L402 endpoint. Share proxyUrl; buyers pay per call to the "
        "Lightning Address, and agents find the price at manifestUrl."
    )
    if state_error is not None:
        # ``finalizeFailedAfterStore``.
        result["stateNote"] = (
            "The API key is stored as apiKeyStorage says, but the local claim state could not "
            f"be marked finished ({state_error}). Do NOT call sell_url again for this claim "
            "unless the stored key is lost: another call would replay the claim, and the server "
            "may rotate the key, so the key stored now would stop working. It pays nothing: the "
            "claim is paid."
        )
    return _dumps(result)


# ── Phase 2 ──────────────────────────────────────────────────────────────────────────


def _backoff(attempt: int, retry_after: Optional[int]) -> float:
    if retry_after is not None:
        return float(min(max(retry_after, 1), _MAX_RETRY_DELAY_SECONDS))
    return float(min(1 << (attempt - 1), _MAX_RETRY_DELAY_SECONDS))


async def _redeem(state: ClaimState, ctx: "_Ctx") -> str:
    authorization = f"L402 {state.macaroon}:{state.preimage}"
    code, status, problem, retry_after = NETWORK_ERROR, 0, None, None

    for attempt in range(1, MAX_REDEEM_ATTEMPTS + 1):
        response: Optional[ClaimHttpResponse] = None
        try:
            response = await ctx.claim_client.post(state.body, authorization)
        except (httpx.HTTPError, asyncio.TimeoutError):
            code, status, problem, retry_after = NETWORK_ERROR, 0, None, None

        if response is not None:
            if response.status == 200:
                claimed = _parse_object(response.body)
                if claimed is not None:
                    # Off the event loop: storing the key can wait for the config lock and
                    # run the permission change (a subprocess on Windows).
                    # Finished even if this call is cancelled, before the claim lock is
                    # released (``finish_in_thread``).
                    return await finish_in_thread(
                        _success_result,
                        claimed, state, ctx.config_path, ctx.clock(), ctx.has_recovery,
                        bool(getattr(ctx.claim_client, "sends_api_key", False)),
                    )
            status = response.status
            problem = _parse_object(response.body)
            code = "claim_failed" if response.status == 200 else _code_for(response.status, problem)
            retry_after = response.retry_after_seconds

        retry = describe(code, status)[1] or code in RETRY_AFTER_PAYMENT_ALSO
        if not retry or attempt == MAX_REDEEM_ATTEMPTS:
            return _problem_result(
                code, status, problem, retry_after, state, "phase2", paid=True, attempts=attempt
            )
        await _sleep(_backoff(attempt, retry_after))

    return _problem_result(  # pragma: no cover — the loop always returns
        code, status, problem, retry_after, state, "phase2", paid=True, attempts=MAX_REDEEM_ATTEMPTS
    )


# ── Pay ──────────────────────────────────────────────────────────────────────────────

#: Error prefixes ``pay_l402_challenge`` returns only BEFORE the wallet is asked.
_PRE_WALLET_PREFIXES = (
    "Payment denied by budget policy",  # budget deny and the reservation refusal
    "Confirmation code is invalid",
    "Invoice has no amount",
    "Invoice is required",
    "Wallet not initialized",
)


def is_known_pre_wallet_refusal(pay: dict) -> bool:
    """The pay results returned only before the wallet is asked: budget deny or reservation
    refusal, confirmation required or refused by the channel, an invalid or expired code, an
    amountless or invalid invoice, the ``max_sats`` ceiling, and no wallet."""
    if "requiresConfirmation" in pay:
        return True
    error = str(pay.get("error") or "")
    if error.startswith(_PRE_WALLET_PREFIXES):
        return True
    return error.startswith("Invoice amount ") and " exceeds maximum " in error


def _ledger_knows(ledger: "OperationLedger | None", invoice: Optional[str]) -> bool:
    """Whether the ledger (this process's view or the file) records the invoice."""
    from ..operation_ledger import OperationLedger

    if ledger is None or not invoice:
        return False
    if isinstance(ledger, OperationLedger):
        return not ledger.never_submitted_on_disk(_derive_operation_id(invoice))
    return bool(ledger.lookup(_derive_operation_id(invoice)))


def _claim_paying_detail(ctx: "_Ctx", saved: ClaimState) -> Optional[str]:
    """``phases.paying`` (2) for the claim: None when the ledger, read from disk, proves the
    saved invoice was never submitted and it has not expired (the same invoice may be paid);
    otherwise the fixed ``detail`` of the payment-state-unknown answer."""
    from ..operation_ledger import NEVER_SUBMITTED
    from .create_account import SAVED_INVOICE_EXPIRED, ledger_detail, ledger_verdict_for

    verdict = ledger_verdict_for(ctx.ledger, saved.invoice)
    if verdict != NEVER_SUBMITTED:
        return ledger_detail(verdict)
    if saved.invoice_expired(ctx.clock()):
        return SAVED_INVOICE_EXPIRED
    return None


async def _pay_then_redeem(state: ClaimState, ctx: "_Ctx") -> str:
    if not ctx.wallet:
        return _no_wallet("payment")

    # A claim that was already ``paying`` when this call began (an earlier call may have
    # asked the wallet) is never stepped back, whatever this call is refused for.
    resumed_paying = state.phase == PAYING
    state.phase = PAYING
    await asyncio.to_thread(state.save)

    # The SAME path pay_l402_challenge runs: budget check, out-of-band confirmation through
    # request_confirmation, the spend reservation, receipts and history. The 402's priceSats
    # is the ceiling, so the budget is checked against it.
    ctx.wallet_asked = True
    pay_json = await pay_l402_challenge(
        invoice=state.invoice or "",
        macaroon=state.macaroon,
        max_sats=state.price_sats,
        confirmation_nonce=ctx.confirmation_nonce,
        wallet=ctx.wallet,
        budget_service=ctx.budget_service,
        payment_history_service=ctx.payment_history_service,
    )
    pay = _parse_object(pay_json) or {}

    if pay.get("success") is True and pay.get("preimage"):
        state.preimage = str(pay["preimage"])
        state.phase = PAID
        await asyncio.to_thread(state.save)  # the preimage first, before anything else can fail
        return await _redeem(state, ctx)

    detail = sanitize_error(str(pay.get("error") or ""), 300)

    if pay.get("reason") == "ledger_write_failed":
        # ``operationLedger.write``: the wallet was not asked. This call's own step to paying
        # is undone (back to challenge); a resumed paying claim stays paying.
        if not resumed_paying:
            state.phase = CHALLENGE
            await asyncio.to_thread(state.save, True)
        return _dumps({
            "success": False,
            "action": "sell_url",
            "stage": "payment",
            "error": "payment_refused",
            "message": f"The claim was not paid: {detail}",
            "paid": False,
            "paidThisCall": False,
            "retryable": True,
            "ledgerFile": pay.get("ledgerFile"),
            "priceSats": state.price_sats,
            "nextStep": (
                "Make the operation ledger file writable, then call sell_url again with exactly "
                "the same arguments."
            ) + (STEPPED_BACK_NOTE if not resumed_paying else (
                " It pays the same saved invoice while it is valid and never requests a new one; "
                "if that invoice expires first, the tool does not start over on its own."
            )),
        })

    # Money left the wallet (or is in flight) without a proof.
    if pay.get("status") in ("pending", "paid_no_preimage") or pay.get("receipt_written") is not None:
        return _paid(
            state,
            "payment_unproven",
            "The claim payment left the wallet (or is in flight), but the wallet returned no "
            "proof of payment, so the claim cannot be redeemed yet. Do NOT pay again.",
            detail,
        )

    # Anything not provably refused before the wallet is ambiguous: keep 'paying'.
    from ..operation_ledger import LEDGER_UNREADABLE

    if resumed_paying:
        refused_before_wallet = is_known_pre_wallet_refusal(pay) and not _ledger_knows(
            ctx.ledger, state.invoice
        )
    else:
        # THIS call moved the claim from challenge: a pre-wallet refusal (an unreadable
        # ledger included) proves the invoice unpaid without consulting the ledger, and the
        # claim goes back to challenge.
        refused_before_wallet = (
            is_known_pre_wallet_refusal(pay) or pay.get("errorCode") == LEDGER_UNREADABLE
        )
    if not refused_before_wallet:
        from .create_account import after_pay_detail

        known = is_known_pre_wallet_refusal(pay) or pay.get("errorCode") == "ALREADY_SUBMITTED"
        fixed = after_pay_detail(pay.get("errorCode") == LEDGER_UNREADABLE, known)
        return _unknown(state, fixed, "unknown")
    if resumed_paying and pay.get("requiresConfirmation") is not True:
        # ``phases.paying``: refused before the wallet was asked (the budget): nothing paid
        # this call, the state stays paying, and the next call pays the same saved invoice.
        return _dumps({
            "success": False,
            "action": "sell_url",
            "stage": "payment",
            "error": "payment_refused",
            "message": "The claim was not paid by this call: " + (detail or "refused") + " "
            "Nothing was charged by this call.",
            "paid": False,
            "paidThisCall": False,
            "retryable": True,
            "priceSats": state.price_sats,
            "nextStep": (
                "Fix what refused the payment (for example the budget), then call sell_url "
                "again with exactly the same arguments: it pays the same saved invoice, never "
                "a new one."
            ),
        })

    if not resumed_paying:
        # This call moved the claim to 'paying' and was refused before the wallet: the
        # challenge is unpaid and stays reusable.
        state.phase = CHALLENGE
        await asyncio.to_thread(state.save, True)

    if pay.get("requiresConfirmation") is True:
        return _dumps(
            {
                "success": False,
                "action": "sell_url",
                "stage": "payment",
                "requiresConfirmation": True,
                "confirmationChannel": pay.get("confirmationChannel"),
                "confirmationReason": pay.get("confirmationReason"),
                "error": "The claim payment requires human confirmation",
                "message": pay.get("message"),
                "howToConfirm": (
                    "Ask the human operator for the confirmation code, then call "
                    'l402_producer(action="sell_url") again with exactly the same arguments '
                    'plus confirmation_nonce="<code-from-human>".'
                ),
                "expiresInSeconds": pay.get("expiresInSeconds"),
                "amount": pay.get("amount"),
                "paid": False,
            }
        )

    refused: dict[str, Any] = {
        "success": False,
        "action": "sell_url",
        "stage": "payment",
        "error": "payment_refused",
        "message": "The claim was not paid: " + (detail or "unknown error") + " Nothing was charged.",
        "retryable": True,
        "paid": False,
        "paidThisCall": False,
        "priceSats": state.price_sats,
        "nextStep": (
            "If a confirmation code was rejected, call sell_url again with the same arguments and "
            "no confirmation_nonce to request a new one."
        ) + STEPPED_BACK_NOTE,
    }
    if pay.get("errorCode") == LEDGER_UNREADABLE:
        refused["ledgerFile"] = pay.get("ledgerFile")
        refused["nextStep"] = (
            "The operation ledger could not be read, so the wallet was not asked. Fix the file's "
            "access (another program may hold it open), then call sell_url again with the same "
            "arguments."
        ) + STEPPED_BACK_NOTE
    if "confirmationChannel" in pay:
        refused["confirmationChannel"] = pay["confirmationChannel"]
    return _dumps(refused)


# ── Entry point ──────────────────────────────────────────────────────────────────────


@dataclass
class _Ctx:
    claim_client: ProducerClaimClient
    wallet: Any
    ledger: "OperationLedger | None"
    budget_service: "BudgetService | None"
    payment_history_service: "PaymentHistoryService | None"
    config_path: str
    confirmation_nonce: Optional[str]
    has_recovery_email: bool
    clock: Callable[[], datetime]
    has_recovery: bool = False
    #: Set just before this call hands the claim invoice to the wallet.
    wallet_asked: bool = False


#: Serializes calls for the same claim body within this process.
_locks: dict[str, asyncio.Lock] = {}

#: ``shared/credential-boundary.json`` ``claimBusy``.
CLAIM_BUSY = "claim_busy"
CLAIM_LOCK_STAGE = "claim_lock"


def claim_lock_path(state_dir: Path, body: str) -> Path:
    """``sell-<hash>.json.lock`` beside the claim's state file (``claimLock.file``)."""
    return Path(state_dir) / (state_file_name(body) + ".lock")


async def _acquire_claim_lock(path: Path) -> bytes:
    """The claim lock, waited for off the event loop. A cancelled wait that still acquires
    the lock releases it at once."""
    task = asyncio.ensure_future(
        asyncio.to_thread(
            acquire_lock_file,
            path,
            CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS,
            CLAIM_LOCK_STALE_AFTER_SECONDS,
        )
    )
    try:
        return await asyncio.shield(task)
    except asyncio.CancelledError:
        def _release_late(t: "asyncio.Future[bytes]") -> None:
            if not t.cancelled() and t.exception() is None:
                release_lock_file(path, t.result())

        task.add_done_callback(_release_late)
        raise


def _claim_busy() -> str:
    """``claimBusy``: no lock file path, and the ten-minute expiry of an abandoned lock."""
    return _dumps(
        {
            "success": False,
            "action": "sell_url",
            "stage": CLAIM_LOCK_STAGE,
            "error": CLAIM_BUSY,
            "retryable": True,
            "paid": "unknown",
            "paidThisCall": False,
            "message": (
                "Another sell_url call for exactly this claim is still running (in another MCP "
                "server process on this machine, or another session), so this call did "
                "nothing: it requested and paid nothing. Whether the claim is paid is up to "
                "that other call. Wait for it to finish, then call sell_url again with exactly "
                "the same arguments: it answers from the saved claim and requests no new invoice "
                "while a payment may be in flight. "
                "A lock left by a stopped process expires after ten minutes."
            ),
        }
    )


CLAIM_LOCK_FAILED = "claim_lock_failed"


def _claim_lock_failed(ctx: "_Ctx", state_dir: Path, body: str, error: Exception) -> str:
    """The claim lock could not be created at all (not a timeout): ``claimLock`` answers by
    the saved state. Redeemed: the already-claimed answer. No saved state: the
    ``storage_not_writable`` refusal. Otherwise ``claim_lock_failed`` with ``paid`` from the
    saved state, and the paid-claim recovery block when it is paid. Nothing is requested or
    paid by this call."""
    reason = sanitize_error(str(error), 300)
    saved = ClaimState.load(state_dir, body)
    if saved is not None and saved.phase == REDEEMED:
        return _already_claimed(saved, ctx.config_path)
    if saved is None:
        refusal = _preflight(ctx)
        if refusal is not None:
            return refusal
        return _dumps(
            {"success": False, "action": "sell_url", **not_writable_refusal(state_dir, reason)}
        )
    paid: Any = {PAID: True, PAYING: "unknown"}.get(saved.phase, False)
    result: dict[str, Any] = {
        "success": False,
        "action": "sell_url",
        "stage": CLAIM_LOCK_STAGE,
        "error": CLAIM_LOCK_FAILED,
        "retryable": True,
        "paid": paid,
        "paidThisCall": False,
        "detail": reason,
        "message": (
            "The claim's lock file could not be created, so this call requested and paid "
            "nothing. "
            + (
                "The claim is paid; do not pay again. Make the claim directory writable, then "
                "call sell_url again with exactly the same arguments promptly (see "
                "recovery.retryDeadlineNote)."
                if paid is True
                else "The claim payment may have been made; do not pay again. Make the claim "
                "directory writable, then call sell_url again with exactly the same arguments: "
                "it answers from the saved claim."
                if paid == "unknown"
                else "Make the claim directory writable, then call sell_url again with exactly "
                "the same arguments."
            )
        ),
    }
    if paid is True:
        result["recovery"] = _recovery_block(saved)
    return _dumps(result)


def _default_config_path() -> str:
    try:
        from ..config import get_config_service

        return get_config_service().config_file_path
    except Exception:  # noqa: BLE001
        return str(Path.home() / ".lightning-enable" / "config.json")


def _preflight(ctx: "_Ctx") -> Optional[str]:
    """Refuse before minting or paying when storage cannot keep the new key."""
    config_dir = Path(ctx.config_path).parent
    refusal = storage_preflight([config_dir, config_dir / "claim"], config_dir)
    if refusal is None:
        return None
    return _dumps({"success": False, "action": "sell_url", **refusal})


def _paying_storage_refusal(refusal: str) -> str:
    """The storage preflight refused a claim in phase ``paying``: same shape and wording as the
    signup's (``create_account.paying_storage_refusal``), no recovery block."""
    from .create_account import paying_storage_refusal

    result = json.loads(refusal)
    result.pop("success", None)
    return _dumps({
        **paying_storage_refusal(
            result, "claim", "call sell_url again with exactly the same arguments"
        ),
        "action": result.get("action", "sell_url"),
    })


def _paid_claim_not_writable(state: "ClaimState", ctx: "_Ctx") -> Optional[str]:
    """The token is not sent when the key it would issue could not be stored; the claim
    stays paid and the retryable recovery block says until when it can be finished."""
    config_dir = Path(ctx.config_path).parent
    refusal = writability_refusal([config_dir, config_dir / "claim"])
    if refusal is None:
        return None
    result = {"success": False, "action": "sell_url", **refusal}
    result.update({
        "paid": True,
        "paidThisCall": False,
        "retryable": True,
        "message": (
            f"The claim is already paid, but the MCP server cannot write to "
            f"{refusal['directory']}, so the paid token was not sent: the API key it would issue "
            "could not be stored. Do not pay again and do not change the arguments. A person can "
            "fix that directory's permissions on the machine running the MCP server; then call "
            "sell_url again with exactly the same arguments promptly (see "
            "recovery.retryDeadlineNote)."
        ),
        "recovery": _recovery_block(state),
    })
    return _dumps(result)


async def _run(
    ctx: _Ctx,
    state_dir: Path,
    body: Optional[str],
    accept_terms: Optional[str],
    service_name: str,
) -> str:
    # ── Resume: the saved state for this exact body decides. ─────────────────────────
    if body is not None:
        saved = ClaimState.load(state_dir, body)
        if saved is not None:
            if saved.phase == REDEEMED:
                return _already_claimed(saved, ctx.config_path)
            if saved.phase == PAID:
                # Paid: allowed to finish in a non-durable deployment, but never redeemed into
                # a directory that cannot be written (``paidStateStorage``).
                not_writable = _paid_claim_not_writable(saved, ctx)
                if not_writable is not None:
                    return not_writable
                return await _redeem(saved, ctx)
            if saved.phase == PAYING:
                # The wallet may have been asked. The claim is never deleted, replaced,
                # expired or stepped back, and no new invoice is requested for it. A wallet
                # that can report on the payment hash is asked first (settled with its
                # preimage -> paid, redeemed without paying; anything not certain -> unknown).
                # Otherwise only THE SAME unexpired saved invoice is paid, and only when a
                # fresh read of the ledger proves it was never submitted
                # (signupState.phases.paying's rule).
                from ..wallet_errors import PaymentLookup
                from .create_account import WALLET_LOOKUP_UNCLEAR, ask_wallet_about_payment

                if not ctx.wallet:
                    # Nothing can be asked or paid: the paying rule's answer, not "no wallet".
                    return _unknown(saved, _claim_paying_detail(ctx, saved))
                outcome = await ask_wallet_about_payment(ctx.wallet, saved.payment_hash)
                if outcome is not None and outcome.status == PaymentLookup.SETTLED:
                    register_scoped_secret(outcome.preimage)
                    saved.preimage = outcome.preimage
                    saved.phase = PAID
                    await asyncio.to_thread(saved.save)
                    not_writable = _paid_claim_not_writable(saved, ctx)
                    if not_writable is not None:
                        return not_writable
                    return await _redeem(saved, ctx)
                if outcome is not None and outcome.status == PaymentLookup.UNKNOWN:
                    return _unknown(saved, WALLET_LOOKUP_UNCLEAR)
                # FAILED, NOT_FOUND, UNSUPPORTED or no lookup: the ledger rule, from disk.
                paying_detail = _claim_paying_detail(ctx, saved)
                if paying_detail is None:
                    refusal = _preflight(ctx)
                    if refusal is not None:
                        return _paying_storage_refusal(refusal)
                    return await _pay_then_redeem(saved, ctx)
                return _unknown(saved, paying_detail)
            if not saved.is_expired(ctx.clock()):
                refusal = _preflight(ctx)
                if refusal is not None:
                    return refusal
                return await _pay_then_redeem(saved, ctx)
            saved.delete()  # a challenge the wallet never saw, and expired: worth nothing

    # ── 1. The quote (free). ─────────────────────────────────────────────────────────
    try:
        quote_response = await ctx.claim_client.get_quote()
    except (httpx.HTTPError, asyncio.TimeoutError):
        return _problem_result(NETWORK_ERROR, 0, None, None, None, "quote", paid=False)
    if quote_response.status != 200:
        return _http_problem(quote_response, "quote")

    quote = _parse_object(quote_response.body)
    if quote is None:
        return _failure("invalid_quote", "The claim quote was not valid JSON.", stage="quote")
    if quote.get("enabled") is False:
        return _problem_result("claim_unavailable", 200, None, None, None, "quote", paid=False)

    terms_version = (quote.get("terms") or {}).get("version")
    quoted_sats = _as_int((quote.get("price") or {}).get("sats"))
    if not terms_version or quoted_sats <= 0:
        return _failure(
            "invalid_quote", "The claim quote has no terms version or price.", stage="quote"
        )

    if body is None or not accept_terms or net_trim(accept_terms) != terms_version:
        return _quote_result(
            quote, terms_version, accept_terms, service_name, ctx.has_recovery_email,
            ctx.has_recovery,
        )

    # ── 2. Phase 1: the 402. ─────────────────────────────────────────────────────────
    if not ctx.wallet:
        return _no_wallet("phase1")

    # Storage first: the key is never printed, so storage that cannot keep it must refuse
    # before an invoice exists.
    refusal = _preflight(ctx)
    if refusal is not None:
        return refusal

    try:
        challenge_response = await ctx.claim_client.post(body, None)
    except (httpx.HTTPError, asyncio.TimeoutError):
        return _problem_result(NETWORK_ERROR, 0, None, None, None, "phase1", paid=False)

    challenge = _parse_object(challenge_response.body) if challenge_response.status == 402 else None
    invoice = challenge.get("invoice") if challenge else None
    macaroon = challenge.get("macaroon") if challenge else None
    if challenge_response.status != 402 or not invoice or not macaroon:
        return _http_problem(challenge_response, "phase1")

    challenge_sats = _as_int(challenge.get("priceSats"))
    if challenge_sats <= 0 or challenge_sats > quoted_sats:
        return _failure(
            "price_changed",
            f"The claim invoice asks for {challenge_sats:,} sats but the quote said "
            f"{quoted_sats:,}. Nothing was paid. Show the operator the new figure and call "
            "sell_url again if they agree.",
            stage="phase1",
            quotedSats=quoted_sats,
            invoiceSats=challenge_sats,
        )

    state = ClaimState(
        directory=state_dir,
        body=body,
        claim_url=ctx.claim_client.claim_url,
        invoice=invoice,
        macaroon=macaroon,
        payment_hash=challenge.get("paymentHash"),
        expires_at=str(challenge.get("expiresAt")) if challenge.get("expiresAt") else None,
        token_expires_at=normalize_timestamp(challenge.get("tokenExpiresAt")),
        price_sats=challenge_sats,
        phase=CHALLENGE,
        challenged_at=ctx.clock().astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    )
    await asyncio.to_thread(state.save)  # before paying: a crash from here on is recoverable
    return await _pay_then_redeem(state, ctx)


async def sell_url(
    target_url: Optional[str],
    lightning_address: Optional[str],
    default_price_sats: Optional[int] = None,
    name: Optional[str] = None,
    description: Optional[str] = None,
    recovery_email: Optional[str] = None,
    recovery_nostr_pubkey: Optional[str] = None,
    list_publicly: bool = False,
    accept_terms: Optional[str] = None,
    confirmation_nonce: Optional[str] = None,
    claim_client: Optional[ProducerClaimClient] = None,
    wallet: Any = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
    operation_ledger: "OperationLedger | None" = None,
    config_path: Optional[str] = None,
    now: Optional[Callable[[], datetime]] = None,
) -> str:
    """Turn ``target_url`` plus ``lightning_address`` into a paid L402 endpoint.

    The new merchant API key is stored on the MCP server's machine and never returned; every
    result and log record on this path has its literal value redacted."""
    with secret_scope():
        return redact_secrets(
            await _sell_url(
                target_url, lightning_address, default_price_sats, name, description,
                recovery_email, recovery_nostr_pubkey, list_publicly, accept_terms,
                confirmation_nonce, claim_client, wallet, budget_service,
                payment_history_service, operation_ledger, config_path, now,
            )
        )


async def _sell_url(
    target_url: Optional[str],
    lightning_address: Optional[str],
    default_price_sats: Optional[int],
    name: Optional[str],
    description: Optional[str],
    recovery_email: Optional[str],
    recovery_nostr_pubkey: Optional[str],
    list_publicly: bool,
    accept_terms: Optional[str],
    confirmation_nonce: Optional[str],
    claim_client: Optional[ProducerClaimClient],
    wallet: Any,
    budget_service: "BudgetService | None",
    payment_history_service: "PaymentHistoryService | None",
    operation_ledger: "OperationLedger | None",
    config_path: Optional[str],
    now: Optional[Callable[[], datetime]],
) -> str:
    # ── Local checks: nothing is sent, nothing is minted. ────────────────────────────
    target_url = net_trim(target_url or "")
    lightning_address = net_trim(lightning_address or "")
    if not target_url:
        return _local_refusal(
            "invalid_target_url", "target_url is required: the https URL of the API to sell."
        )
    parts = urlsplit(target_url)
    if parts.scheme != "https" or not parts.hostname:
        return _local_refusal(
            "invalid_target_url",
            "target_url must be an absolute https URL, like https://api.example.com.",
        )
    if not lightning_address or "@" not in lightning_address:
        return _local_refusal(
            "invalid_lightning_address",
            "lightning_address is required, as name@domain from a wallet provider that supports "
            "Lightning Addresses.",
        )
    email = None if _blank(recovery_email) else net_trim(recovery_email)
    pubkey = None if _blank(recovery_nostr_pubkey) else net_trim(recovery_nostr_pubkey)
    if email and pubkey:
        return _local_refusal(
            "invalid_recovery", "Give recovery_email or recovery_nostr_pubkey, not both."
        )
    if default_price_sats is not None and (
        default_price_sats < 0 or int(default_price_sats) != default_price_sats
    ):
        return _local_refusal(
            "invalid_price",
            "default_price_sats must be a positive whole number of sats; omit it for the server default.",
        )
    if claim_client is None:
        return _failure(
            "not_available",
            "The producer claim client is not available on this server.",
            stage="setup",
        )

    service_name = default_service_name(target_url) if _blank(name) else net_trim(name)
    config_path = config_path or _default_config_path()
    state_dir = Path(config_path).parent / "claim"
    ctx = _Ctx(
        claim_client=claim_client,
        wallet=wallet,
        ledger=operation_ledger,
        budget_service=budget_service,
        payment_history_service=payment_history_service,
        config_path=config_path,
        confirmation_nonce=confirmation_nonce,
        has_recovery_email=email is not None,
        clock=now or (lambda: datetime.now(timezone.utc)),
        has_recovery=email is not None or pubkey is not None,
    )

    body: Optional[str] = None
    lock: Optional[asyncio.Lock] = None
    try:
        if not _blank(accept_terms):
            body = build_body(
                target_url, service_name, description, default_price_sats, lightning_address,
                email, pubkey, list_publicly, net_trim(accept_terms),
            )
            key = os.path.normcase(os.path.abspath(state_dir / state_file_name(body)))
            lock = _locks.setdefault(key, asyncio.Lock())
            await lock.acquire()
        claim_lock: Optional[Path] = None
        claim_token: Optional[bytes] = None
        heartbeat: Optional[LockHeartbeat] = None
        try:
            if body is not None:
                # Across processes too (another MCP server on the same config): one call per
                # claim at a time, around the whole resume, pay, redeem and store sequence. Two
                # replays would each rotate the key, leaving one stored key dead.
                claim_lock = claim_lock_path(state_dir, body)
                try:
                    claim_token = await _acquire_claim_lock(claim_lock)
                except ConfigLockTimeout:
                    return _claim_busy()
                except CredentialWriteError as ex:
                    return _claim_lock_failed(ctx, state_dir, body, ex)
                # A live holder refreshes the lock, so it is never judged stale however long
                # the payment and redeem take; stopped in the finally below (release, error,
                # cancellation).
                heartbeat = LockHeartbeat(
                    claim_lock, claim_token, CLAIM_LOCK_HEARTBEAT_SECONDS
                ).start()
            return await _run(ctx, state_dir, body, accept_terms, service_name)
        finally:
            if heartbeat is not None:
                heartbeat.stop()
            if claim_lock is not None and claim_token is not None:
                release_lock_file(claim_lock, claim_token)
            if lock is not None and lock.locked():
                lock.release()
    except Exception as e:  # noqa: BLE001
        # Whatever escaped, the file says whether money may have moved.
        logger.warning("sell_url stopped: %s", type(e).__name__)  # never the message
        saved = ClaimState.load(state_dir, body) if body is not None else None
        if saved is not None and saved.phase == PAID:
            # The proof is saved: a same-argument call redeems it without paying.
            return _paid(
                saved,
                "sell_url_failed",
                f"sell_url stopped after the claim was paid: {sanitize_error(str(e))}. Do not "
                "pay again: call sell_url again with exactly the same arguments promptly (see "
                "recovery.retryDeadlineNote); it redeems the paid claim without paying.",
                retryable=True,
            )
        if saved is not None and saved.phase == PAYING:
            from .create_account import STOPPED_AT_PAYMENT_STEP

            return _unknown(
                saved,
                STOPPED_AT_PAYMENT_STEP,
                "unknown" if ctx.wallet_asked else False,
            )
        if saved is not None and saved.phase == REDEEMED:
            return _already_claimed(saved, config_path)
        return _failure("sell_url_failed", f"sell_url failed: {sanitize_error(str(e))}", "unknown")
