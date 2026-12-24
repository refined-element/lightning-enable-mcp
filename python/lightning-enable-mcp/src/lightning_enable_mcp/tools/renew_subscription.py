"""
Renew Lightning Enable Subscription Tool (pay for your own plan over L402)

Buys or extends one period of the Agentic Commerce plan for the account behind the
configured merchant API key. Needs the API key (it pays for an EXISTING account) AND
a preimage-capable wallet. Python port of the .NET RenewSubscriptionTool — the result
shapes and field names match.

Flow (reuses the existing L402 machinery):
  1. POST {} to /api/merchant/subscription/renew via L402Client.fetch, with X-Api-Key
  2. The server replies 402 with a fixed-sats L402 challenge
  3. L402Client pays it and retries the SAME POST (X-Api-Key merged into the retry)
     with `Authorization: L402 <macaroon>:<preimage>`
  4. The server returns { success, alreadyCredited, planTier, currentPeriodEnd,
     paidSats, paymentHash }

The price is set by the server; ``max_sats`` is only the ceiling this call may pay.

Funds-safety: gated through BudgetService exactly like create_lightning_enable_account
— above the auto-approve threshold the tool returns ``requiresConfirmation`` and the
code goes to the human on the configured approval channel, never into the result. The
confirmation is bound to the amount, this tool's name, and the renew URL.

The merchant API key must never appear in a result or a log line: every model-visible
string is redacted for the exact configured key as well as for credential-shaped
tokens, and the final result is checked once more before it is returned.

Every call starts a fresh challenge (L402Client keeps no token cache for this POST, so a
second call buys a second period) with ONE exception: when the server answered a paid
credential with a temporary 503 (``renewal_unavailable`` or ``renewal_contended``:
nothing credited, the same credential is credited at most once on a retry), the
credential is saved to disk and the next call resends it instead of paying. That resend
goes through ``LightningEnableApiClient.redeem_subscription_renewal``, which has no
wallet, so it can never pay. There is no automatic retry inside a call: one request per
call, and the agent decides when to call again.
"""

import hashlib
import json
import logging
import os
import re
import secrets
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import TYPE_CHECKING, Any

from mcp.types import Tool

from ..confirmation_channel import ConfirmationRequest
from ..lightning_enable_api import PRODUCER_API_KEY_REQUIRED
from ..receipt_seam import PaymentReceiptScope, policy_label
from . import sanitize_error
from .consolidated import CONFIRMATION_NONCE_DESCRIPTION

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..l402_client import L402Client
    from ..lightning_enable_api import LightningEnableApiClient

logger = logging.getLogger("lightning-enable-mcp.tools.renew_subscription")

TOOL_NAME = "renew_lightning_enable_subscription"

_DEFAULT_BASE_URL = "https://api.lightningenable.com"
_RENEW_PATH = "/api/merchant/subscription/renew"
_REDACTED = "[REDACTED]"

# Server error codes are snake_case identifiers; anything else is not surfaced as a code.
_ERROR_CODE_SHAPE = re.compile(r"^[a-z0-9_]{1,64}$")
# Tolerant fallback: L402Client caps the echoed body at 200 chars, so the JSON can
# arrive truncated and unparseable while the leading "error" member is intact.
_ERROR_CODE_FIELD = re.compile(r'"error"\s*:\s*"([^"]{1,64})"')
# "Request failed: 409 {...}" / "Request failed after payment: 409 {...}"
_STATUS_CODE = re.compile(r"Request failed(?: after payment)?: (\d{3})\b")
_PREIMAGE_SHAPE = re.compile(r"^[0-9a-fA-F]{64}$")

# Test seam: where pending paid credentials are kept (None = ~/.lightning-enable/renewal).
_PENDING_DIR_OVERRIDE: "Path | None" = None

SUPPORT_EMAIL = "support@lightningenable.com"

# 503 codes the API answers AFTER verifying a paid token, where nothing was credited and
# the same Authorization header is credited at most once on a retry.
RETRYABLE_AFTER_PAYMENT = frozenset({"renewal_unavailable", "renewal_contended"})
# 503 codes that, before any payment, mean "try again shortly; nothing was invoiced".
TRANSIENT_BEFORE_PAYMENT = frozenset({
    "renewal_unavailable", "renewal_contended", "challenge_persist_failed", "upstream_unavailable",
})
# The wait suggested when the answer carried no usable Retry-After (the API sends 5).
DEFAULT_RETRY_AFTER_SECONDS = 5
_MAX_RETRY_AFTER_SECONDS = 60

# A saved credential lives until its macaroon's ``expires`` caveat (read by
# _macaroon_expiry). When none can be read: the server's maximum renewal-token validity (its
# TokenValiditySeconds is validated to at most 30 days), so the tool never gives up on a
# credential the server would still take. It is expired an hour after that (a late resend
# only gets a refusal, while giving up early could strand a creditable payment).
FALLBACK_LIFETIME = timedelta(days=30)
_EXPIRY_MARGIN = timedelta(hours=1)
_ISO_FORMAT = "%Y-%m-%dT%H:%M:%SZ"

# The caveat the API's L402Service mints: "expires = <unix seconds>".
_EXPIRES_CAVEAT_PREFIX = "expires = "
_PACKET_LENGTH_SHAPE = re.compile(r"^[0-9a-fA-F]{4}$")
_UNIX_SECONDS_SHAPE = re.compile(r"^[0-9]{1,19}$")
_MAX_UNIX_SECONDS = 253402300799  # 9999-12-31T23:59:59Z, the .NET DateTimeOffset maximum
_EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)

# How the API answers a RESEND (Authorization: L402 ...) on /api/merchant/subscription/renew,
# keyed by (status, error code) exactly as SubscriptionRenewalController and
# ApiKeyAuthenticationMiddleware send them. Decided by the code, never the status alone:
# an unrecognised 4xx keeps the credential (fail safe).
#   Terminal: this credential can never be credited; the file is removed.
_RESEND_TERMINAL = frozenset({
    (400, "invalid_authorization"),
    (409, "business_plan_contact_support"),
    (409, "not_eligible"),
})
#   Refused for now: the API answers 401 invalid_l402_token for an expired or already-used
#   token, AND when the price owed rose after the token was paid (the account's plan
#   changed, or an operator raised the fixed price); then the same token is creditable again
#   once the price owed is back at or below what was paid. The file is kept until it expires.
_RESEND_REFUSED_FOR_NOW = frozenset({
    (401, "invalid_l402_token"),
})
#   Action required: the credential is still good, but a person must fix something first.
_RESEND_ACTION_REQUIRED = {
    (409, "stripe_subscription_active"): "cancel_card_subscription",
    (403, "account_disabled"): "contact_support",
    (401, "Invalid API key"): "check_api_key",
    (401, "API key required"): "check_api_key",
    (401, "Authentication required"): "check_api_key",
}
#   Transient 4xx: request timeout, too early, and the three rate limiters on this path.
_RESEND_TRANSIENT_4XX = frozenset({408, 425, 429})


# ── Pending paid credential ─────────────────────────────────────────────────────
#
# After a temporary 503 on a PAID credential, the credential is kept on disk so the next
# call resends it instead of paying a new invoice. One file per (API key, renew URL):
# ~/.lightning-enable/renewal/renew-<sha256[:16]>.json, 0600, directory 0700. The key
# itself is never written, only hashed into the name. A file holding a DIFFERENT payment is
# never overwritten: the new one goes beside it as renew-<sha256[:16]>-<payment hash[:16]>.json
# and is resent once the first is gone. Same layout and field names as the .NET
# PendingRenewalStore.


def _pending_dir() -> Path:
    if _PENDING_DIR_OVERRIDE is not None:
        return Path(_PENDING_DIR_OVERRIDE)
    return Path.home() / ".lightning-enable" / "renewal"


def _pending_stem(api_key: str, renew_url: str) -> str:
    digest = hashlib.sha256(f"{api_key}\n{renew_url}".encode()).hexdigest()
    return f"renew-{digest[:16]}"


def _pending_path(api_key: str, renew_url: str) -> Path:
    return _pending_dir() / f"{_pending_stem(api_key, renew_url)}.json"


def _list_dir(directory: Path) -> list[str]:
    """The renewal directory's entry names. Raises like os.listdir (test seam)."""
    return os.listdir(directory)


def _pending_candidates(api_key: str, renew_url: str, names: "list[str]") -> list[Path]:
    """The primary file, then any credential saved beside a different one, in name order,
    taken from ONE listing of the directory (the caller handled a listing that failed)."""
    directory = _pending_dir()
    stem = _pending_stem(api_key, renew_url)
    candidates = [directory / f"{stem}.json"] if f"{stem}.json" in names else []
    candidates += [
        directory / name
        for name in sorted(n for n in names if n.startswith(f"{stem}-") and n.endswith(".json"))
    ]
    return candidates


def _format_iso(value: datetime) -> str:
    return value.astimezone(timezone.utc).strftime(_ISO_FORMAT)


def _macaroon_expiry(macaroon: "str | None") -> "datetime | None":
    """Read the ``expires = <unix seconds>`` first-party caveat out of a serialized V1
    macaroon (the format the API's Macaroons.Net library writes): base64 or base64url,
    padding optional; then packets of a 4-hex-digit total length, ``key value`` and a
    newline, walked by length (the binary identifier may contain newline bytes). Several
    ``expires`` caveats: the earliest. None when the macaroon cannot be decoded, a packet is
    malformed, an ``expires`` value is not whole seconds in range, or there is none. Never
    logs or returns any part of the macaroon. Same rules as the .NET MacaroonExpiry."""
    import base64
    import binascii

    if not isinstance(macaroon, str) or not macaroon.strip():
        return None
    text = macaroon.strip().replace("-", "+").replace("_", "/").rstrip("=")
    text += "=" * ((4 - len(text) % 4) % 4)
    try:
        raw = base64.b64decode(text, validate=True)
    except (binascii.Error, ValueError):
        return None

    earliest: "int | None" = None
    pos = 0
    while pos < len(raw):
        if pos + 4 > len(raw):
            return None
        length_text = raw[pos:pos + 4].decode("ascii", errors="replace")
        if not _PACKET_LENGTH_SHAPE.match(length_text):
            return None
        length = int(length_text, 16)
        # 4 length digits + at least "k " + newline.
        if length < 7 or pos + length > len(raw) or raw[pos + length - 1] != 0x0A:
            return None
        body = raw[pos + 4:pos + length - 1]
        space = body.find(b" ")
        if space <= 0:
            return None
        if body[:space] == b"cid":
            value = body[space + 1:].decode("utf-8", errors="replace")
            if value.startswith(_EXPIRES_CAVEAT_PREFIX):
                seconds = value[len(_EXPIRES_CAVEAT_PREFIX):]
                if not _UNIX_SECONDS_SHAPE.match(seconds) or int(seconds) > _MAX_UNIX_SECONDS:
                    return None
                earliest = int(seconds) if earliest is None else min(earliest, int(seconds))
        pos += length
    return _EPOCH + timedelta(seconds=earliest) if earliest is not None else None


def _derive_expiry(macaroon: str, saved_at: datetime) -> datetime:
    """When the credential stops being accepted: the macaroon's ``expires`` caveat when it
    carries one, else ``saved_at`` + FALLBACK_LIFETIME."""
    return _macaroon_expiry(macaroon) or saved_at + FALLBACK_LIFETIME


def _parse_saved_at(value: Any) -> "datetime | None":
    if not isinstance(value, str) or not value.strip():
        return None
    from ..credential_store import parse_timestamp

    # Any fractional length (.NET writes 7), the same on every supported Python; a value
    # without an offset is read as UTC, as before.
    return parse_timestamp(value.strip(), naive_utc=True)


def _load_pending(api_key: str, renew_url: str) -> "tuple[str, Any]":
    """``("absent", None)``, ``("unusable", (path, reason))``,
    ``("unreadable_dir", (directory, reason))`` or ``("found", pending)``.

    A file that exists but cannot be read or does not hold a usable credential is NOT
    treated as absent, nor is a renewal directory that exists but cannot be listed: the
    caller must refuse to pay, because either may hold a payment that has not been credited
    yet. Absent means the directory truly does not exist (or a non-directory sits at its
    path, which cannot hold a credential), or it was listed and holds no matching file."""
    directory = _pending_dir()
    try:
        names = list(_list_dir(directory))
    except (FileNotFoundError, NotADirectoryError):
        return "absent", None
    except OSError as e:
        if os.path.isfile(directory):
            # A regular file where the directory should be: no credential can be inside it.
            return "absent", None
        reason = "permission denied" if isinstance(e, PermissionError) else "listing it failed"
        return "unreadable_dir", (directory, reason)

    for path in _pending_candidates(api_key, renew_url, names):
        try:
            raw = path.read_text(encoding="utf-8")
        except (FileNotFoundError, NotADirectoryError):
            continue  # removed between the listing and the read
        except Exception:
            return "unusable", (path, "could not be read")
        try:
            data = json.loads(raw)
        except Exception:
            return "unusable", (path, "is not valid JSON")
        if not isinstance(data, dict):
            return "unusable", (path, "does not hold a usable credential")
        macaroon = data.get("macaroon")
        preimage = data.get("preimage")
        if (
            not isinstance(macaroon, str) or not macaroon or ":" in macaroon
            or not isinstance(preimage, str) or not _PREIMAGE_SHAPE.match(preimage)
        ):
            return "unusable", (path, "does not hold a usable credential")
        # Same file name for a different URL would be a hash collision or a hand edit.
        if data.get("renewUrl") != renew_url:
            return "unusable", (path, "was saved for a different Lightning Enable URL")
        saved_at = _parse_saved_at(data.get("savedAt"))
        if saved_at is None:
            try:
                saved_at = datetime.fromtimestamp(path.stat().st_mtime, tz=timezone.utc)
            except OSError:
                return "unusable", (path, "could not be read")
        # Stored when saved; a file from the previous format (no expiresAt) derives it the same way.
        expires_at = _parse_saved_at(data.get("expiresAt")) or _derive_expiry(macaroon, saved_at)
        return "found", {
            "path": path,
            "macaroon": macaroon,
            "preimage": preimage,
            "paymentHash": hashlib.sha256(bytes.fromhex(preimage)).hexdigest(),
            "paidSats": _int_or_none(data.get("paidSats")) or 0,
            "savedAt": saved_at,
            "expiresAt": expires_at,
        }
    return "absent", None


def _existing_payment_hash(path: Path) -> "str | None":
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
        preimage = data.get("preimage") if isinstance(data, dict) else None
        if isinstance(preimage, str) and _PREIMAGE_SHAPE.match(preimage):
            return hashlib.sha256(bytes.fromhex(preimage)).hexdigest()
    except Exception:
        pass
    return None


def _save_pending(api_key: str, renew_url: str, token: "str | None", paid_sats: int) -> "dict | None":
    """Save an L402 ``macaroon:preimage`` credential. Returns ``{"path", "other"}`` (``other``
    is a different credential's file that was kept, or None), or None on ANY failure: the
    caller must then treat the credential as lost to this tool (a re-run would pay again)."""
    tmp: Path | None = None
    try:
        if not token or not isinstance(token, str) or ":" not in token:
            return None
        macaroon, preimage = token.rsplit(":", 1)
        if not macaroon or ":" in macaroon or not _PREIMAGE_SHAPE.match(preimage):
            return None
        payment_hash = hashlib.sha256(bytes.fromhex(preimage)).hexdigest()
        directory = _pending_dir()
        directory.mkdir(mode=0o700, parents=True, exist_ok=True)
        if os.name != "nt":
            os.chmod(directory, 0o700)  # tighten a directory that already existed

        target = _pending_path(api_key, renew_url)
        other: Path | None = None
        if os.path.lexists(target) and _existing_payment_hash(target) != payment_hash:
            # Never replace a file holding a different (or unreadable) payment.
            other = target
            target = directory / f"{_pending_stem(api_key, renew_url)}-{payment_hash[:16]}.json"

        # Whole seconds, so the stored savedAt and the fallback expiry agree exactly.
        now = datetime.now(timezone.utc).replace(microsecond=0)
        payload = json.dumps({
            "version": 1,
            "renewUrl": renew_url,
            "macaroon": macaroon,
            "preimage": preimage,
            "paymentHash": payment_hash,
            "paidSats": paid_sats,
            "savedAt": _format_iso(now),
            "expiresAt": _format_iso(_derive_expiry(macaroon, now)),
        })
        # A unique temp name per write, created 0600 BEFORE the credential goes in, then
        # renamed into place so a crash never leaves a torn file.
        tmp = target.with_name(f"{target.name}.{secrets.token_hex(8)}.tmp")
        fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            f.write(payload)
        os.replace(tmp, target)
        tmp = None
        return {"path": target, "other": other}
    except Exception:
        return None
    finally:
        if tmp is not None:
            try:
                tmp.unlink(missing_ok=True)
            except Exception:
                pass


def _delete_pending(path: Path) -> bool:
    try:
        path.unlink(missing_ok=True)
        return True
    except Exception:
        return False


def _expire_pending(path: Path) -> "Path | None":
    """Move an expired credential aside (``*.expired``), never delete it silently."""
    try:
        target = path.with_name(path.name + ".expired")
        if os.path.lexists(target):
            target = path.with_name(f"{path.name}.{int(datetime.now(timezone.utc).timestamp())}.expired")
        os.replace(path, target)
        return target
    except Exception:
        return None


def _remaining_hours(expires_at: datetime) -> int:
    """Whole hours left in the credential's life (floored, never negative)."""
    remaining = expires_at - datetime.now(timezone.utc)
    return max(0, int(remaining.total_seconds() // 3600))


def _is_expired(expires_at: datetime, now: "datetime | None" = None) -> bool:
    """Expired once ``now`` is more than an hour past ``expires_at``."""
    return (now or datetime.now(timezone.utc)) > expires_at + _EXPIRY_MARGIN


def _renew_url() -> str:
    """Renew endpoint URL. Base is overridable via LIGHTNING_ENABLE_API_URL. Normalized
    exactly like the .NET FirstPartyOrigin.ResolveApiBaseUrl (trim whitespace, trim
    trailing slashes, an unexpanded ``${...}`` placeholder means the production default),
    so both ports compute the same URL and the same pending-file name."""
    base = (os.getenv("LIGHTNING_ENABLE_API_URL") or "").strip().rstrip("/")
    if not base or base.startswith("${"):
        base = _DEFAULT_BASE_URL
    return f"{base}{_RENEW_PATH}"


def _redact_key(message: str, api_key: str | None) -> str:
    """Remove every occurrence of the configured API key from a model-visible string."""
    if not api_key or not message:
        return message
    return message.replace(api_key, _REDACTED)


def _safe(message: str, api_key: str | None) -> str:
    """Redact the configured key FIRST (before truncation can split it), then scrub
    credential-shaped tokens and cap the length."""
    return sanitize_error(_redact_key(message, api_key))


def _extract_error_code(message: str) -> str | None:
    """Pull the server's ``error`` code out of the client's failure text. Only a
    snake_case identifier is returned; anything else is None."""
    if not message:
        return None
    start = message.find("{")
    if start < 0:
        return None
    code: Any = None
    try:
        parsed = json.loads(message[start:])
        if isinstance(parsed, dict):
            code = parsed.get("error")
    except Exception:
        match = _ERROR_CODE_FIELD.search(message[start:])
        code = match.group(1) if match else None
    return code if isinstance(code, str) and _ERROR_CODE_SHAPE.match(code) else None


def _extract_status_code(message: str) -> int | None:
    match = _STATUS_CODE.search(message or "")
    return int(match.group(1)) if match else None


def _derive_payment_hash(token: str | None) -> str | None:
    """SHA256(preimage) — public, and what support needs to find the payment. Derived
    from the paid credential so the preimage itself never leaves this function."""
    if not token or not isinstance(token, str):
        return None
    preimage = token.rsplit(":", 1)[-1]
    if not _PREIMAGE_SHAPE.match(preimage):
        return None
    return hashlib.sha256(bytes.fromhex(preimage)).hexdigest()


def _paid_but_failed_warning(paid_sats: int, payment_hash: str | None) -> str:
    return (
        f"A payment of {paid_sats:,} sats was taken from your wallet but the renewal did not "
        "complete. Do NOT re-run this tool or you may pay again — the server credits each "
        "payment once, and this tool cannot resend the same credential. Contact "
        "support@lightningenable.com with the payment hash"
        + (f" ({payment_hash})." if payment_hash else " from your wallet's payment record.")
    )


def _paid_activation(paid_sats: int) -> dict:
    # Amount unknown (0) when only the receipt seam saw the payment: then none is claimed.
    return {"paid": True, "amountSats": paid_sats} if paid_sats > 0 else {"paid": True}


def _sats_phrase(paid_sats: int) -> str:
    return f"{paid_sats:,} sats, " if paid_sats > 0 else ""


def _expiry_phrase(hours: int) -> str:
    if hours < 1:
        return "less than an hour"
    return "about 1 hour" if hours == 1 else f"about {hours} hours"


def _saved_sentence(pending: dict) -> str:
    return (
        f"Your renewal payment ({_sats_phrase(pending['paidSats'])}payment hash "
        f"{pending['paymentHash']}) is saved at {pending['path']}."
    )


def _way_out_sentence(pending: dict, hours: int) -> str:
    return (
        f"The saved credential stays usable for {_expiry_phrase(hours)}. If you would rather "
        f"start over, you can move {pending['path']} aside and call {TOOL_NAME} again to pay "
        "for a new renewal, at your own risk: that pays a new invoice while this payment may "
        "still be uncredited."
    )


def _paid_retryable_result(
    error: str,
    error_code: str,
    paid_sats: int,
    receipt_written: bool,
    payment_hash: str | None,
    saved: dict,
) -> str:
    went_through = (
        f"The renewal payment of {paid_sats:,} sats went through" if paid_sats > 0
        else "The renewal payment went through"
    )
    other = saved.get("other")
    message = (
        f"{went_through}, but Lightning Enable could not credit it right now. This is "
        "temporary: nothing was credited yet and your payment is safe. Call "
        f"{TOOL_NAME} again in about {DEFAULT_RETRY_AFTER_SECONDS} seconds: it resends this "
        "same paid credential and does not pay a new invoice. The server credits a payment "
        f"at most once. The paid credential is saved at {saved['path']}."
    )
    if other is not None:
        message += (
            f" Another saved renewal credential already exists at {other}; it was kept, not "
            "overwritten, and each saved credential is resent in turn."
        )
    result = {
        "success": False,
        "error": error,
        "errorCode": error_code,
        "statusCode": 503,
        "retryable": True,
        "retryAfterSeconds": DEFAULT_RETRY_AFTER_SECONDS,
        "credentialSaved": True,
        "credentialFile": str(saved["path"]),
        "receipt_written": receipt_written,
        "paymentHash": payment_hash,
        "activation": _paid_activation(paid_sats),
        "message": message,
        "hint": (
            "Temporary server condition after payment. Wait retryAfterSeconds, then call this "
            "tool once more; it resends the saved credential and does not pay again."
        ),
    }
    if other is not None:
        result["otherCredentialFile"] = str(other)
    return json.dumps(result, indent=2)


_NO_PAYMENT_THIS_CALL = {"paid": False, "amountSats": 0}


def _unusable_result(path: Path, reason: str) -> str:
    """A pending-credential file exists but cannot be used: refuse to pay."""
    return json.dumps({
        "success": False,
        "retryable": False,
        "credentialFile": str(path),
        "activation": dict(_NO_PAYMENT_THIS_CALL),
        "error": (
            f"A saved renewal credential file exists at {path} but {reason}. This call did not "
            "pay anything and did not start a new renewal, because the file may hold a payment "
            f"that has not been credited yet. Inspect the file, or contact {SUPPORT_EMAIL}. If "
            f"you are sure no payment is pending, move the file aside, then call {TOOL_NAME} "
            "again to renew."
        ),
    }, indent=2)


def _unreadable_dir_result(directory: Path, reason: str) -> str:
    """The renewal directory exists but cannot be listed: it may hold an uncredited
    payment's credential this tool cannot see, so refuse to pay."""
    return json.dumps({
        "success": False,
        "retryable": False,
        "credentialDirectory": str(directory),
        "activation": dict(_NO_PAYMENT_THIS_CALL),
        "error": (
            f"The renewal credential directory {directory} exists but cannot be read ({reason}). "
            "This call did not pay anything and did not start a new renewal, because that "
            "directory may hold a saved payment that has not been credited yet, and this tool "
            "cannot tell. Fix the directory's permissions so your user can list and read it, "
            f"then call {TOOL_NAME} again; or contact {SUPPORT_EMAIL}."
        ),
    }, indent=2)


def _expired_result(pending: dict) -> str:
    """A saved credential outlived its macaroon: move it aside, never resend it, never pay
    in this call. The NEXT call renews normally."""
    moved = _expire_pending(pending["path"])
    head = (
        f"A renewal payment saved on this machine ({_sats_phrase(pending['paidSats'])}payment "
        f"hash {pending['paymentHash']}) was never credited, and its credential expired at "
        f"{_format_iso(pending['expiresAt'])}, so this tool no longer resends it."
    )
    if moved is None:
        return json.dumps({
            "success": False,
            "retryable": False,
            "credentialExpired": True,
            "credentialFile": str(pending["path"]),
            "paymentHash": pending["paymentHash"],
            "activation": dict(_NO_PAYMENT_THIS_CALL),
            "error": (
                f"{head} It could not be moved aside, so the file is still at {pending['path']}. "
                f"This call paid nothing. Until the file is moved, each call to {TOOL_NAME} "
                "tries again to move it aside and pays nothing; it does not resend it and does "
                f"not start a new renewal. Move the file aside yourself, then call {TOOL_NAME} "
                f"again to renew. Contact {SUPPORT_EMAIL} with the payment hash to have the "
                "payment looked at."
            ),
        }, indent=2)
    return json.dumps({
        "success": False,
        "retryable": False,
        "credentialExpired": True,
        "credentialFile": str(moved),
        "paymentHash": pending["paymentHash"],
        "activation": dict(_NO_PAYMENT_THIS_CALL),
        "previousPayment": {
            "paid": True, "amountSats": pending["paidSats"], "paymentHash": pending["paymentHash"],
        },
        "warning": (
            f"{head} It was moved to {moved}. This call paid nothing. Contact {SUPPORT_EMAIL} "
            f"with the payment hash to have the payment looked at. The next call to {TOOL_NAME} "
            "starts a new renewal and pays a new invoice."
        ),
    }, indent=2)


def _classify_resend(status: int, code: "str | None") -> str:
    """retryable | action | terminal | refused_for_now | unexpected_402 | unrecognized (see
    the tables above)."""
    if status == 402:
        return "unexpected_402"
    if 400 <= status < 500:
        if status in _RESEND_TRANSIENT_4XX:
            return "retryable"
        if (status, code) in _RESEND_TERMINAL:
            return "terminal"
        if (status, code) in _RESEND_REFUSED_FOR_NOW:
            return "refused_for_now"
        if (status, code) in _RESEND_ACTION_REQUIRED:
            return "action"
        return "unrecognized"
    # No answer (transport), an unconfirmed 2xx, a 3xx (never followed), or any 5xx.
    return "retryable"


def _action_message(action: str, pending: dict, hours: int) -> str:
    saved = _saved_sentence(pending)
    way_out = _way_out_sentence(pending, hours)
    resend = f"call {TOOL_NAME} again: it resends the same paid credential and does not pay a new invoice."
    if action == "cancel_card_subscription":
        return (
            "Lightning Enable did not credit the renewal payment you already made because this "
            "account still has a card subscription that is not canceled. This call paid nothing. "
            f"{saved} Cancel the card subscription in the billing portal, then {resend} {way_out} "
            f"Contact {SUPPORT_EMAIL} with the payment hash if you need help."
        )
    if action == "contact_support":
        return (
            "Lightning Enable did not credit the renewal payment you already made because this "
            f"account is disabled. This call paid nothing. {saved} Contact {SUPPORT_EMAIL} with "
            f"the payment hash; once the account is enabled again, {resend} {way_out}"
        )
    return (
        "Lightning Enable did not accept the configured API key on the resend (HTTP 401), so "
        "the renewal payment you already made was not credited yet. This call paid nothing. "
        f"{saved} Check that LIGHTNING_ENABLE_API_KEY (or lightningEnableApiKey in "
        "~/.lightning-enable/config.json) is the key of the account that paid and that the "
        f"account is active, then {resend} The saved credential is found by the API key it "
        f"was paid with, so if the key has changed, contact {SUPPORT_EMAIL} with the payment "
        f"hash. {way_out}"
    )


async def _resubmit(
    pending: dict,
    api_client: "LightningEnableApiClient",
    api_key: str,
    renew_url: str,
) -> str:
    """Resend a saved paid credential to ``renew_url`` (the URL it was saved for). Never
    pays: the API client has no wallet. Credited -> the file is removed. Only a recognised
    terminal error code removes it otherwise; every other answer keeps it."""
    redeem = getattr(api_client, "redeem_subscription_renewal", None)
    r: Any = None
    try:
        if redeem is None:
            raise RuntimeError("this API client cannot resend a renewal credential")
        r = await redeem(renew_url, pending["macaroon"], pending["preimage"])
    except Exception as e:  # noqa: BLE001 — a failed resend keeps the credential
        r = {"success": False, "error": f"The resend did not reach Lightning Enable: {e}"}
    if not isinstance(r, dict):
        r = {"success": False, "error": "The resend returned no answer."}

    status = _int_or_none(r.get("httpStatus")) or 0
    data = r.get("data") if isinstance(r.get("data"), dict) else {}
    path = str(pending["path"])
    previous_payment = {"paid": True, "amountSats": pending["paidSats"], "paymentHash": pending["paymentHash"]}
    current_period_end = _str_or_none(data.get("currentPeriodEnd"))

    if r.get("success") is True and current_period_end:
        credited_removed = _delete_pending(pending["path"])
        server_paid = _int_or_none(data.get("paidSats"))
        credited = {
            "success": True,
            "resubmitted": True,
            "receipt_written": None,
            "currentPeriodEnd": current_period_end,
            "paidSats": server_paid if server_paid is not None else pending["paidSats"],
            "paymentHash": _str_or_none(data.get("paymentHash")) or pending["paymentHash"],
            "alreadyCredited": data.get("alreadyCredited") is True,
            "planTier": _str_or_none(data.get("planTier")),
            "activation": dict(_NO_PAYMENT_THIS_CALL),
            "previousPayment": previous_payment,
            "credentialRemoved": credited_removed,
            "message": (
                "Your earlier renewal payment was credited; the Lightning Enable subscription is "
                f"paid through {current_period_end}. This call resent that payment's credential "
                "and paid nothing."
            ),
        }
        if not credited_removed:
            credited["credentialFile"] = path
            credited["warning"] = (
                f"Your renewal WAS credited (paid through {current_period_end}), but the saved "
                f"credential file at {path} could not be removed. Remove it by hand: until you do, "
                f"each call to {TOOL_NAME} resends that already-credited credential instead of "
                "paying for a new renewal."
            )
        return json.dumps(credited, indent=2)

    error = _safe(str(r.get("error") or f"The renew endpoint answered HTTP {status}."), api_key)
    raw_code = r.get("errorCode") if isinstance(r.get("errorCode"), str) else None
    error_code = raw_code if raw_code and _ERROR_CODE_SHAPE.match(raw_code) else None
    code_part = f" ({error_code})" if error_code else ""
    outcome = _classify_resend(status, raw_code)
    hours = _remaining_hours(pending["expiresAt"])
    base = {
        "success": False,
        "resubmitted": True,
        "error": error,
        "errorCode": error_code,
        "statusCode": status,
        "activation": dict(_NO_PAYMENT_THIS_CALL),
        "previousPayment": previous_payment,
    }

    if outcome == "terminal":
        removed = _delete_pending(pending["path"])
        head = (
            f"The renewal payment you already made ({_sats_phrase(pending['paidSats'])}payment "
            f"hash {pending['paymentHash']}) could not be credited: the server answered HTTP "
            f"{status}{code_part}."
        )
        if removed:
            warning = (
                f"{head} The saved credential at {path} was removed, so calling this tool again "
                "would pay a new invoice. Do not re-run it for this payment; contact "
                f"{SUPPORT_EMAIL} with the payment hash."
            )
        else:
            warning = (
                f"{head} The saved credential could not be removed: the file is still at {path}. "
                f"Until you remove it, each call to {TOOL_NAME} resends that same credential and "
                "does not pay a new invoice, and will get the same answer. Remove the file "
                "yourself; after that, calling this tool again would pay a new invoice. Contact "
                f"{SUPPORT_EMAIL} with the payment hash."
            )
        return json.dumps({
            **base,
            "retryable": False,
            "credentialRemoved": removed,
            "credentialFile": path,
            "warning": warning,
        }, indent=2)

    kept = {**base, "credentialSaved": True, "credentialFile": path, "credentialExpiresInHours": hours}
    saved = _saved_sentence(pending)
    way_out = _way_out_sentence(pending, hours)
    again = (
        f"You can call {TOOL_NAME} again to resend the same credential; it does not pay a new invoice."
    )

    if outcome == "action":
        action = _RESEND_ACTION_REQUIRED[(status, raw_code)]
        return json.dumps({
            **kept,
            "retryable": False,
            "actionRequired": action,
            "message": _action_message(action, pending, hours),
        }, indent=2)

    if outcome == "refused_for_now":
        return json.dumps({
            **kept,
            "retryable": False,
            "message": (
                f"Lightning Enable refused the saved renewal credential for now (HTTP "
                f"{status}{code_part}). It may have expired, it may have been credited already, or "
                "the price owed may have changed since it was paid (for example after a plan "
                "change or a price increase); in that last case the same credential can be "
                f"credited later. This call paid nothing. {saved} Contact {SUPPORT_EMAIL} with the "
                f"payment hash to have it looked at. Calling {TOOL_NAME} again resends this same "
                f"credential and does not pay a new invoice. {way_out}"
            ),
        }, indent=2)

    if outcome == "unexpected_402":
        return json.dumps({
            **kept,
            "retryable": False,
            "message": (
                "Lightning Enable answered the resend with HTTP 402 (payment required), which is "
                "unexpected for a paid credential. Nothing was paid: this tool does not pay on a "
                f"resend. {saved} Contact {SUPPORT_EMAIL} with the payment hash. {again} {way_out}"
            ),
        }, indent=2)

    if outcome == "unrecognized":
        return json.dumps({
            **kept,
            "retryable": False,
            "message": (
                f"Lightning Enable refused the resend with HTTP {status}{code_part}, an answer this "
                "tool does not recognize (unrecognized), so it kept the paid credential rather than "
                f"discard a payment that may still be creditable. This call paid nothing. {saved} "
                f"Contact {SUPPORT_EMAIL} with the payment hash. {again} {way_out}"
            ),
        }, indent=2)

    retry_after = _int_or_none(r.get("retryAfterSeconds"))
    wait = min(max(retry_after if retry_after is not None else DEFAULT_RETRY_AFTER_SECONDS, 1),
               _MAX_RETRY_AFTER_SECONDS)
    return json.dumps({
        **kept,
        "retryable": True,
        "retryAfterSeconds": wait,
        "message": (
            f"Resent the renewal payment you already made; Lightning Enable could not credit it "
            f"yet (HTTP {status}). This is temporary and this call paid nothing. {saved} Call "
            f"{TOOL_NAME} again in about {wait} seconds: it resends the same paid credential and "
            f"does not pay a new invoice. {way_out} If this keeps happening, contact "
            f"{SUPPORT_EMAIL} with the payment hash."
        ),
    }, indent=2)


def _int_or_none(value: Any) -> int | None:
    return value if isinstance(value, int) and not isinstance(value, bool) else None


def _str_or_none(value: Any) -> str | None:
    return value if isinstance(value, str) else None


async def _budget_gate(
    budget_service: "BudgetService",
    max_sats: int,
    confirmation_nonce: str | None,
    renew_url: str,
) -> tuple[str | None, str]:
    """Budget / out-of-band confirmation gate. Returns (blocked_result, policy_label);
    a non-None blocked result is returned as-is and nothing is paid."""
    from ..config import ApprovalLevel

    approval = await budget_service.check_approval_level(max_sats)
    policy = policy_label(approval.level)
    amount = {"maxSats": max_sats, "usd": round(float(approval.amount_usd), 2)}

    if approval.level == ApprovalLevel.DENY:
        return json.dumps({
            "success": False,
            "error": f"Subscription renewal denied by budget policy: {approval.denial_reason}",
            "budget": {
                "amountSats": max_sats,
                "amountUsd": float(approval.amount_usd),
                "remainingSessionUsd": float(approval.remaining_session_budget_usd),
            },
        }), policy

    if approval.requires_confirmation:
        if confirmation_nonce and confirmation_nonce.strip():
            confirmation = budget_service.validate_and_consume_confirmation(
                confirmation_nonce.strip().upper(), max_sats, TOOL_NAME, renew_url
            )
            if confirmation is None:
                return json.dumps({
                    "success": False,
                    "error": (
                        "Confirmation code is invalid, expired, already used, or does not match THIS "
                        "renewal's amount, tool, and destination. Codes are bound to the exact amount, "
                        "tool, and destination approved — a code cannot be redirected."
                    ),
                    "message": (
                        "The code may have expired (codes are short-lived), been used already, or been "
                        "issued for a different amount/tool. Request a new one by calling "
                        f"{TOOL_NAME} without a confirmation_nonce."
                    ),
                }), policy
            logger.info("Subscription renewal of $%.2f confirmed by the operator's code", float(approval.amount_usd))
        else:
            # OUT-OF-BAND CONFIRMATION: the code goes to the human on the CONFIGURED
            # approval channel and never into this result, so an injected agent can't
            # approve itself.
            from ..confirmation_text import (
                confirmation_reason,
                console_reason,
                reason_clause,
                up_to_usd_text,
            )

            reason = confirmation_reason(approval)
            dispatch = await budget_service.request_confirmation(
                ConfirmationRequest(
                    amount_sats=max_sats,
                    amount_usd=approval.amount_usd,
                    tool_name=TOOL_NAME,
                    description="Lightning Enable subscription renewal",
                    destination=renew_url,
                    title="SUBSCRIPTION RENEWAL CONFIRMATION REQUIRED",
                    summary=(
                        f"{TOOL_NAME} — {up_to_usd_text(approval.amount_usd)} ({max_sats:,} sats)"
                        f" — {console_reason(reason)}"
                    ),
                )
            )
            if not dispatch.delivered:
                return json.dumps({
                    "success": False,
                    "requiresConfirmation": False,
                    "confirmationChannel": dispatch.channel_name,
                    "error": dispatch.refusal_reason,
                    "message": (
                        "The renewal was REFUSED, not queued for approval — no human can be asked for "
                        "a code on this server. Retrying will not help until the operator changes the "
                        "configuration."
                    ),
                    "amount": amount,
                }), policy
            return json.dumps({
                "success": False,
                "requiresConfirmation": True,
                "confirmationChannel": dispatch.channel_name,
                "confirmationReason": reason,
                "error": "Subscription renewal requires human confirmation",
                "message": (
                    f"This renewal may cost {up_to_usd_text(approval.amount_usd)} ({max_sats:,} sats); "
                    f"this {reason_clause(reason)}. A confirmation code was {dispatch.operator_hint} — "
                    "visible to the human operator, NOT to you. Ask the human to read that code and "
                    "give it to you."
                ),
                "howToConfirm": (
                    "Ask the human operator for the confirmation code, then call "
                    f'{TOOL_NAME}(confirmation_nonce="<code-from-human>") with the same max_sats.'
                ),
                "expiresInSeconds": dispatch.expires_in_seconds,
                "amount": amount,
            }), policy

    if approval.level == ApprovalLevel.LOG_AND_APPROVE:
        logger.info(
            "Auto-approved subscription renewal: $%.2f (%s sats)", float(approval.amount_usd), max_sats
        )

    return None, policy


async def renew_lightning_enable_subscription(
    max_sats: int = 50000,
    confirmation_nonce: str | None = None,
    l402_client: "L402Client | None" = None,
    budget_service: "BudgetService | None" = None,
    api_client: "LightningEnableApiClient | None" = None,
) -> str:
    """
    Pay the L402 invoice that buys or extends one period of Lightning Enable Agentic
    Commerce for the account behind the configured API key.

    Args:
        max_sats: Maximum satoshis this call may pay (the server sets the price).
        confirmation_nonce: The code the human read off the approval channel (for an
            above-threshold renewal). Omit on the first call to request one.
        l402_client: L402 client instance (wallet-backed) — pays the renewal invoice.
        budget_service: BudgetService for multi-tier approval + out-of-band confirmation.
        api_client: LightningEnableApiClient — supplies the merchant API key.

    Returns:
        JSON string with the new period end and payment details, or an error.
    """
    # Captured once, before anything can fail, so every path below can redact it.
    # Never logged, never serialized.
    api_key = getattr(api_client, "api_key", None) if api_client is not None else None
    result = await _renew(max_sats, confirmation_nonce, l402_client, budget_service, api_client, api_key)
    # Belt and braces: whatever path produced the result, the key does not leave.
    return _redact_key(result, api_key)


async def _renew(
    max_sats: int,
    confirmation_nonce: str | None,
    l402_client: "L402Client | None",
    budget_service: "BudgetService | None",
    api_client: "LightningEnableApiClient | None",
    api_key: str | None,
) -> str:
    # Declared outside the try so the except handler can report whether a payment was
    # observed when the client raises AFTER the renewal settled.
    receipt_scope: PaymentReceiptScope | None = None
    renew_url: str | None = None
    try:
        # The client would happily send a blank X-Api-Key, so the gate lives here,
        # before any invoice is minted.
        if api_client is None or not api_client.is_configured or not (api_key or "").strip():
            return json.dumps({"success": False, "error": PRODUCER_API_KEY_REQUIRED})

        renew_url = _renew_url()

        # A paid credential the server could not credit yet (temporary 503): resend THAT,
        # never a new invoice. No wallet is involved, so no budget gate or confirmation.
        # A file that is there but unusable stops the call: it may hold an uncredited
        # payment. An expired one is moved aside; the NEXT call renews (never this one).
        state, pending = _load_pending(api_key, renew_url)
        if state == "unreadable_dir":
            return _unreadable_dir_result(*pending)
        if state == "unusable":
            return _unusable_result(*pending)
        if state == "found":
            if _is_expired(pending["expiresAt"]):
                return _expired_result(pending)
            return await _resubmit(pending, api_client, api_key, renew_url)

        if l402_client is None:
            return json.dumps({
                "success": False,
                "error": "No wallet configured. Renewing pays a Lightning invoice, so a "
                         "preimage-capable wallet (LND, NWC, or Strike) is required. Set "
                         "LND_REST_HOST+LND_MACAROON_HEX, NWC_CONNECTION_STRING, or STRIKE_API_KEY.",
            })

        # Budget gating BEFORE payment, on max_sats (the ceiling): the exact price isn't
        # known until the 402 is minted inside fetch.
        payment_policy = "auto (no budget check)"
        if budget_service is not None:
            blocked, payment_policy = await _budget_gate(
                budget_service, max_sats, confirmation_nonce, renew_url
            )
            if blocked is not None:
                return blocked

        # Ambient payment intent: the durable receipt is written at the wallet seam
        # (ReceiptRecordingWallet) when the renewal invoice is paid inside fetch.
        receipt_scope = PaymentReceiptScope(
            "l402", context="l402_subscription_renewal", policy=payment_policy
        )
        with receipt_scope:
            # POST {} -> 402 -> pay -> retry POST with the credential; the client merges
            # these headers (X-Api-Key included) into the paid retry.
            response_text, amount_paid, _payment_receipt = await l402_client.fetch(
                url=renew_url,
                method="POST",
                headers={"Content-Type": "application/json", "X-Api-Key": api_key},
                body="{}",
                max_sats=max_sats,
                # First-party write to the fixed, operator-configured origin — never a
                # model-chosen URL — so it uses the internal keyword-only allowance.
                first_party_write=True,
            )

        # PASSIVE: the client already recorded spend + history + cooldown exactly once
        # inside the payment leg. Recording again here would double-count.
        paid_sats = amount_paid if amount_paid is not None and amount_paid > 0 else 0
        paid = paid_sats > 0
        receipt_written = (receipt_scope.receipt_written or False) if paid else None

        try:
            renewal = json.loads(response_text)
        except Exception:
            return json.dumps({
                "success": False,
                "error": "Subscription renewal paid but the server response was not valid JSON.",
                "receipt_written": receipt_written,
                "paymentHash": None,
                "activation": {"paid": paid, "amountSats": paid_sats},
                "warning": _paid_but_failed_warning(paid_sats, None) if paid else None,
            })

        if not isinstance(renewal, dict):
            renewal = {}

        payment_hash = _str_or_none(renewal.get("paymentHash"))
        current_period_end = _str_or_none(renewal.get("currentPeriodEnd"))
        if not current_period_end:
            return json.dumps({
                "success": False,
                "error": "Subscription renewal completed but the server returned no currentPeriodEnd.",
                "receipt_written": receipt_written,
                "paymentHash": payment_hash,
                "activation": {"paid": paid, "amountSats": paid_sats},
                "warning": _paid_but_failed_warning(paid_sats, payment_hash) if paid else None,
            })

        already_credited = renewal.get("alreadyCredited") is True
        server_paid_sats = _int_or_none(renewal.get("paidSats"))
        return json.dumps({
            "success": True,
            "receipt_written": receipt_written,
            "currentPeriodEnd": current_period_end,
            "paidSats": server_paid_sats if server_paid_sats is not None else paid_sats,
            "paymentHash": payment_hash,
            "alreadyCredited": already_credited,
            "planTier": _str_or_none(renewal.get("planTier")),
            "activation": {"paid": paid, "amountSats": paid_sats},
            "message": (
                f"This payment was already credited; the Lightning Enable subscription is paid through {current_period_end}."
                if already_credited
                else f"Lightning Enable subscription renewed. It is now paid through {current_period_end}."
            ),
        }, indent=2)

    except Exception as e:  # noqa: BLE001 — every failure becomes a structured result
        raw = str(e)
        safe_error = _safe(raw, api_key)
        # Log the redacted text only, without a traceback: the raw message can carry a
        # server body that echoes the API key.
        logger.warning("Subscription renewal failed (%s): %s", type(e).__name__, safe_error)

        error_code = _extract_error_code(_redact_key(raw, api_key))
        status_code = _extract_status_code(raw)

        # PAID BUT RENEWAL FAILED — the client raises with `.amount_paid` when the invoice
        # settled (or is in flight) yet the authorized retry did not return a renewal. The
        # spend is ALREADY recorded inside the client; the job here is the agent-facing
        # signal, or the agent reads a retryable error and pays again.
        amount_paid = getattr(e, "amount_paid", None)
        receipt_seen = receipt_scope is not None and receipt_scope.receipt_written is not None
        from ..l402_client import L402RedirectError

        paid_redirect = isinstance(e, L402RedirectError)
        if paid_redirect and amount_paid:
            status_code = e.status_code

        # Temporary 503 after a VERIFIED paid token: nothing credited, and the same
        # credential is credited at most once on a retry. Keep it so the next call resends
        # it; only if it cannot be kept is this the do-not-re-run case. Saved whenever the
        # tool knows a payment was made (the client's amount OR the wallet seam's receipt)
        # and holds the credential — same rule as the .NET port.
        credential_saved: bool | None = None
        token = getattr(e, "l402_token", None)
        if (
            (amount_paid or receipt_seen)
            and not paid_redirect
            and status_code == 503
            and error_code in RETRYABLE_AFTER_PAYMENT
            and api_key
            and renew_url
            and token
        ):
            saved = _save_pending(api_key, renew_url, token, amount_paid or 0)
            credential_saved = saved is not None
            if saved is not None:
                return _paid_retryable_result(
                    safe_error, error_code, amount_paid or 0,
                    (receipt_scope.receipt_written if receipt_scope else None) or False,
                    _derive_payment_hash(token),
                    saved,
                )

        if amount_paid:
            payment_hash = _derive_payment_hash(token)
            return json.dumps({
                "success": False,
                "retryable": False,
                "credentialSaved": credential_saved,
                "error": (
                    "The subscription renewal was paid, but the server answered with a redirect instead "
                    "of confirming it. Do NOT pay again; contact support@lightningenable.com with the "
                    "payment hash."
                    if paid_redirect
                    else safe_error
                ),
                "errorCode": error_code,
                "statusCode": status_code,
                "receipt_written": (receipt_scope.receipt_written if receipt_scope else None) or False,
                "paymentHash": payment_hash,
                "activation": {"paid": True, "amountSats": amount_paid},
                "warning": _paid_but_failed_warning(amount_paid, payment_hash),
                "hint": (
                    "The renewal was paid but the server redirected instead of confirming it. Do not "
                    "re-pay; contact support with the payment hash."
                    if paid_redirect
                    # Do NOT say "check wallet balance" — the wallet paid; that contradicts
                    # the client's own "do not retry it" guidance.
                    else "The renewal invoice was paid but the server did not accept it yet — the payment "
                    "may still be in flight, or the wallet settled it without returning a preimage "
                    "(L402 needs one to prove payment). Check the payment status with your wallet "
                    "provider; do not re-pay."
                    if status_code in (None, 402)
                    else f"The server answered HTTP {status_code} after the payment (see errorCode and "
                         "error). Retrying would pay a new invoice; it would not resubmit this one."
                ),
            }, indent=2)

        # The wallet seam observed a payment under this call but the exception carries no
        # amount: still flag it, so the agent does not read a bare error as retryable.
        receipt_written = receipt_scope.receipt_written if receipt_scope else None
        if receipt_written is not None:
            receipt_only: dict[str, Any] = {}
            if credential_saved is not None:
                receipt_only["credentialSaved"] = credential_saved
            return json.dumps({
                **receipt_only,
                "success": False,
                "receipt_written": receipt_written,
                "error": f"Error renewing Lightning Enable subscription: {safe_error}",
                "activation": {"paid": True},
                "warning": (
                    "A payment may have been taken from your wallet before this error. Do NOT re-run "
                    "this tool or you may pay again — contact support@lightningenable.com with the "
                    "time of this call."
                ),
            }, indent=2)

        from ..l402_client import L402Error

        if isinstance(e, L402Error):
            # Genuinely unpaid — the server refused before any challenge was paid (Stripe
            # subscriber, Business plan, prepaid cap, disabled account, bad key) or the
            # client bailed before spending (ceiling too low, inconsistent challenge).
            if status_code == 503 and error_code in TRANSIENT_BEFORE_PAYMENT:
                # The server said "temporary, nothing was invoiced": safe to call again.
                return json.dumps({
                    "success": False,
                    "error": safe_error,
                    "errorCode": error_code,
                    "statusCode": status_code,
                    "retryable": True,
                    "retryAfterSeconds": DEFAULT_RETRY_AFTER_SECONDS,
                    "activation": {"paid": False, "amountSats": 0},
                    "hint": (
                        "This is a temporary server condition and no invoice was paid. Nothing was "
                        f"charged; call this tool again in about {DEFAULT_RETRY_AFTER_SECONDS} seconds."
                    ),
                })
            if status_code == 401:
                hint = (
                    "The Lightning Enable API key was rejected and no payment was made. Check "
                    "LIGHTNING_ENABLE_API_KEY (or lightningEnableApiKey in ~/.lightning-enable/config.json)."
                )
            elif status_code in (None, 402):
                hint = (
                    "The renewal challenge could not be completed and no payment was made. Check wallet "
                    "balance and configuration, and that max_sats covers the quoted price."
                )
            else:
                hint = (
                    "The renewal endpoint refused the request before any payment was made (see errorCode "
                    "and error). Nothing was charged; retrying will get the same answer until that changes."
                )
            return json.dumps({
                "success": False,
                "error": safe_error,
                "errorCode": error_code,
                "statusCode": status_code,
                "activation": {"paid": False, "amountSats": 0},
                "hint": hint,
            })

        # null = nothing was paid.
        return json.dumps({
            "success": False,
            "receipt_written": None,
            "error": f"Error renewing Lightning Enable subscription: {safe_error}",
        })


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
RENEW_LIGHTNING_ENABLE_SUBSCRIPTION_TOOL = Tool(
    name=TOOL_NAME,
    description=(
        "Pay the L402 invoice that buys or extends 30 days of Lightning Enable Agentic "
        "Commerce for the configured API key. Needs a preimage-capable wallet."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "max_sats": {
                "type": "integer",
                "description": "Max sats to pay",
                "default": 50000,
            },
            "confirmation_nonce": {
                "type": "string",
                "description": CONFIRMATION_NONCE_DESCRIPTION,
            },
        },
    },
)
