"""
Create Lightning Enable Account Tool (self-bootstrapping signup)

Activates a Lightning Enable account via the L402 "Fast Lane" and stores the new
merchant API key on the MCP server's machine. The key is never returned in the tool
result (credential boundary, ``shared/credential-boundary.json``); the result reports
where it was stored in ``apiKeyStorage``. This is an OUT-OF-THE-BOX tool: it requires NO Lightning Enable
API key (it CREATES one) — only a connected wallet that can pay a tiny activation
fee (~100 sats).

Flow (reuses the existing L402 machinery — no L402/NWC re-implementation):
  1. POST {email} to https://api.lightningenable.com/api/signup/l402 via L402Client.fetch
  2. The server replies 402 with an L402 challenge (macaroon + invoice)
  3. L402Client pays the invoice with the wallet and retries the SAME POST
     (body preserved) with `Authorization: L402 <macaroon>:<preimage>`
  4. The server returns the new merchant's { apiKey, merchantId, planTier, ... }

Funds-safety: the payment is gated through BudgetService exactly like
pay_l402_challenge / settle_agent_service — above the auto-approve threshold the
tool returns `requiresConfirmation` and prints an out-of-band code to the server
console (stderr) that the human (not the model) must relay back. The confirmation
is bound to the amount, this tool's name, and the signup URL.

Storage: the key goes into ~/.lightning-enable/config.json (lightningEnableApiKey, other
keys untouched) when that slot is empty or already holds this key; when another account's
key is configured (in the slot or in LIGHTNING_ENABLE_API_KEY) it goes to its own owner-only
``account-<merchantId>.key`` beside the config instead, so no key is ever overwritten.
Before any payment the tool refuses when storage is not durable (container or hosted
without LIGHTNING_ENABLE_PERSISTENT_STORAGE=1) or not writable. When the key cannot be saved
after payment the result says the account exists and is paid for, and names the dashboard
recovery (sign in with the signup email, Settings, regenerate the key); it never suggests
paying again, because signup has no replay.
"""

import asyncio
import json
import logging
import os
import re
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import TYPE_CHECKING, Any, Callable, Optional

import httpx

from ..credential_store import (
    CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS,
    PERSISTENT_STORAGE_ENV,
    STORAGE_NOT_DURABLE,
    CLAIM_LOCK_HEARTBEAT_SECONDS,
    CLAIM_LOCK_STALE_AFTER_SECONDS,
    ConfigLockTimeout,
    CredentialWriteError,
    LockHeartbeat,
    acquire_lock_file,
    describe_response_body,
    finish_in_thread,
    not_writable_refusal,
    release_lock_file,
    redact_secrets,
    register_issued_key,
    register_secret,
    register_sensitive_members,
    scrub_server_text,
    scrub_text,
    secret_scope,
    server_copy,
    storage_preflight,
    writability_refusal,
    update_config,
)
from ..l402_client import PaymentProgress, _response_error_code
from . import _signup_state as ss
from . import sanitize_error

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..l402_client import L402Challenge, L402Client
    from ..operation_ledger import OperationLedger
    from ..payment_history_service import PaymentHistoryService

from mcp.types import Tool

from ..confirmation_channel import ConfirmationRequest
from ..receipt_seam import PaymentReceiptScope, policy_label
from .consolidated import CONFIRMATION_NONCE_DESCRIPTION

logger = logging.getLogger("lightning-enable-mcp.tools.create_account")

# Reasonable email shape check (not RFC-perfect, just enough to fail fast before
# minting a Lightning invoice for an obviously bad address).
_EMAIL_RE = re.compile(r"^[^@\s]+@[^@\s]+\.[^@\s]+$")

_DEFAULT_BASE_URL = "https://api.lightningenable.com"
_SIGNUP_PATH = "/api/signup/l402"

_CONFIG_KEY = "lightningEnableApiKey"


def _api_base() -> str:
    """The API base URL, overridable via LIGHTNING_ENABLE_API_URL (same env var the L402
    producer API client honors) for dev/sandbox; no trailing slash."""
    return ss.resolve_api_base(os.getenv("LIGHTNING_ENABLE_API_URL"))


def _signup_url() -> str:
    """Signup endpoint URL."""
    return f"{_api_base()}{_SIGNUP_PATH}"


class _SlotTaken(CredentialWriteError):
    """The config slot holds a different key that may not be replaced."""


def _default_config_path() -> Path:
    return Path.home() / ".lightning-enable" / "config.json"


def _merge_api_key_into_config(
    api_key: str,
    config_path: "Optional[str]" = None,
    may_replace: "Optional[Callable[[str], bool]]" = None,
) -> tuple[bool, str, "Optional[str]"]:
    """Merge the API key into config.json without touching any other key (wallets, tiers,
    limits, ...), under the config lock and through the one credential writer.

    An unparseable or non-object config is never overwritten. A DIFFERENT key already in the
    slot is replaced only if ``may_replace`` is given and returns True for it (checked under
    the lock, so a concurrent writer cannot slip another account's key in between). Without
    ``may_replace`` a different key is never replaced.

    Returns (success, path, error); ``error`` is scrubbed and never carries the key.
    """
    path = Path(config_path) if config_path else _default_config_path()

    def mutate(data: dict) -> None:
        current = data.get(_CONFIG_KEY)
        if (
            isinstance(current, str)
            and current
            and current != api_key
            and (may_replace is None or not may_replace(current))
        ):
            raise _SlotTaken("the config slot holds another account's API key; not replaced")
        data[_CONFIG_KEY] = api_key

    try:
        update_config(path, mutate)
        return True, str(path), None
    except CredentialWriteError as e:
        return False, str(path), sanitize_error(str(e), 300)
    except Exception as e:  # noqa: BLE001 — reported, never raised at the agent
        logger.warning("Could not merge an API key into the config: %s", type(e).__name__)
        return False, str(path), sanitize_error(type(e).__name__)


def _server_value(value):
    """A value copied from the server's success body into a result
    (``shared/credential-boundary.json`` ``redaction``): strings scrubbed of registered values
    and merchant-key-shaped text; members with a sensitive name dropped."""
    return server_copy(value, drop_sensitive=True)


def _dashboard_url(account: dict) -> str:
    url = account.get("dashboardUrl")
    if isinstance(url, str) and url.startswith("https://"):
        return scrub_text(url)
    return f"{ss.resolve_api_base(os.getenv('LIGHTNING_ENABLE_API_URL'))}/dashboard"


def _store_and_report(
    account: dict,
    api_key: str,
    email: str,
    config_path: "Optional[str]",
    receipt_written: "Optional[bool]",
    paid: bool,
    amount_paid: "Optional[int]",
    paid_this_call: bool = False,
    payment_hash: "Optional[str]" = None,
) -> dict:
    """Store the key (config slot when free, else ``account-<merchantId>.key``) and build the
    result. Never includes the key."""
    from . import _api_key_storage as keys

    config_file = str(Path(config_path) if config_path else _default_config_path())
    merchant_id = account.get("merchantId")
    # A JSON number or a string. No merchant id: ``account-unknown-<random>.key``, so this
    # key file can never collide with another one.
    key_file = keys.key_file_path(
        config_file, "account",
        merchant_id if isinstance(merchant_id, (int, str)) and not isinstance(merchant_id, bool)
        else None,
    )
    location, _ = keys.plan_key_target(config_file, key_file, api_key, replace_config=False)
    attempts: list = []
    storage = keys.store_api_key(
        config_file, key_file, api_key, location, attempt_errors=attempts
    )

    config_block: dict = {
        "written": storage["written"] and storage["location"] == keys.LOCATION_CONFIG,
        "path": config_file,
        "key": _CONFIG_KEY,
    }
    config_error = keys.config_error_from(attempts) if location == keys.LOCATION_CONFIG else None
    if location == keys.LOCATION_CONFIG and not config_block["written"] and config_error:
        config_block["error"] = config_error
    elif location != keys.LOCATION_CONFIG:
        config_block["error"] = (
            "another account's API key is configured on this server; it was left in place"
        )

    account_fields = {
        name: _server_value(value)
        for name, value in (
            ("merchantId", merchant_id),
            ("email", account.get("email", email)),
            ("planTier", account.get("planTier")),
            ("subscriptionStatus", account.get("subscriptionStatus")),
            ("trialEndsAt", account.get("trialEndsAt")),
            ("dashboardUrl", account.get("dashboardUrl")),
        )
    }

    activation = {"paid": paid, "amountSats": int(amount_paid or 0) if paid else 0}
    if not storage["written"]:
        dashboard = _dashboard_url(account)
        return {
            "success": False,
            "error": KEY_NOT_SAVED,
            "stage": KEY_NOT_SAVED_STAGE,
            "paid": paid,
            "paidThisCall": paid_this_call,
            "accountCreated": True,
            "retryable": False,
            "receipt_written": receipt_written,
            "merchantId": account_fields["merchantId"],
            "email": account_fields["email"],
            "activation": activation,
            "apiKeyStorage": storage,
            "config": config_block,
            "recovery": {
                "method": "dashboard",
                "dashboardUrl": dashboard,
                "paymentHash": payment_hash,
                "instructions": (
                    f"The account exists and the activation fee is paid; do not pay again. To get "
                    f"a working API key, a person signs in at {dashboard} with the signup email "
                    f"({account_fields['email']}) using the emailed sign-in link, opens "
                    "Settings, and regenerates the API key, then puts the new key in this MCP "
                    f"server's configuration ({_CONFIG_KEY} in {config_file}, or "
                    "LIGHTNING_ENABLE_API_KEY) themselves and restarts the server."
                ),
            },
            "message": (
                "Lightning Enable account activated and paid for, but its API key could not be "
                "saved on the machine running the MCP server, and it is not shown here. Do not "
                "pay again and do not re-run this tool: recover the key from the dashboard as "
                "described in recovery.instructions."
            ),
        }

    return {
        "success": True,
        # Top level for consistency with every other payment tool's result shape.
        "receipt_written": receipt_written,
        "paidThisCall": paid_this_call,
        **account_fields,
        "activation": activation,
        "apiKeyStorage": storage,
        "config": config_block,
        "apiKeyNote": keys.storage_note(storage, config_error) + keys.HUMAN_ONLY,
        "message": (
            "Lightning Enable account activated. "
            + (
                "Restart the MCP server to unlock the producer and agent-marketplace tools "
                "(l402_producer and agent_services). After the restart, l402_producer "
                "action=configure_receive points payouts at your own wallet, and "
                "action=status shows what is still missing."
                if storage["active"]
                # ``configFallback``: "keeps using the key it already has" only when the slot
                # really holds a different key.
                else "The config file could not be updated, so the new account's key is stored "
                "in a separate file (see apiKeyNote)."
                if location == keys.LOCATION_CONFIG and not config_block["written"]
                else "This server keeps using the API key it already has; the new account's "
                "key is stored separately (see apiKeyNote)."
            )
        ),
    }


#: A paid signup whose key could not be stored (``shared/credential-boundary.json``).
KEY_NOT_SAVED = "api_key_not_saved"
KEY_NOT_SAVED_STAGE = "key_storage"

#: ``keyNotReturned``: a paid signup answered 2xx without an API key.
KEY_NOT_RETURNED = "api_key_not_returned"


def _key_not_returned(
    account: dict,
    email: str,
    receipt_written: "Optional[bool]",
    amount_paid: "Optional[int]",
    payment_receipt: "Optional[dict]",
    saved_payment_hash: "Optional[str]" = None,
    paid_this_call: bool = True,
) -> dict:
    """The fee is paid and the server answered 2xx, but with no API key: never a success.
    Recovery is the dashboard; running the tool again would pay a second fee."""
    from . import _api_key_storage as keys

    dashboard = _dashboard_url(account)
    from ..l402_client import last_paid_payment_hash

    reference = payment_receipt.get("reference") if isinstance(payment_receipt, dict) else None
    # The server's receipt when it sent one, else the hash of the invoice this call paid.
    payment_hash = (
        reference if isinstance(reference, str) and reference
        else saved_payment_hash or last_paid_payment_hash.get()
    )
    shown_email = _server_value(account.get("email", email))
    return {
        "success": False,
        "error": KEY_NOT_RETURNED,
        "stage": KEY_NOT_SAVED_STAGE,
        "paid": True,
        "paidThisCall": paid_this_call,
        "accountCreated": True,
        "retryable": False,
        "phase": "paid",
        "receipt_written": receipt_written,
        "email": shown_email,
        "activation": {"paid": True, "amountSats": int(amount_paid or 0)},
        "apiKeyStorage": keys.storage_result(
            False, keys.LOCATION_NONE, None, False,
            "the server returned no API key for this account, so there was nothing to store",
        ),
        "recovery": {
            "method": "dashboard",
            "dashboardUrl": dashboard,
            "paymentHash": payment_hash,
            "instructions": (
                "The activation fee is paid; do not pay again. The server returned no API key, "
                f"so a person signs in at {dashboard} with the signup email ({shown_email}) "
                "using the emailed sign-in link, opens Settings, and regenerates the API key, "
                "then puts it in this MCP server's configuration themselves and restarts the "
                "server. If no account exists for that email, write to "
                "support@lightningenable.com"
                + (f" with the payment hash ({payment_hash})." if payment_hash else
                   " with this email and the time of this call.")
            ),
        },
        "warning": (
            "The activation fee was paid. Do not run this tool again for this email: it would "
            "not pay again, but the server returned no key and will not issue one through "
            "this tool. Recover the key as described in recovery.instructions."
        ),
        "message": (
            "Paid, and the server answered that the account was activated, but it returned no "
            "API key, so nothing was stored. Do not pay again; recover the key from the "
            "dashboard as described in recovery.instructions."
        ),
    }


# ── The signup's pending-payment record (``signupState``) ────────────────────────────

#: ``signupState.lock``: the claim lock's timings.
SIGNUP_LOCK_ACQUIRE_TIMEOUT_SECONDS = CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS
SIGNUP_BUSY = "signup_busy"
SIGNUP_LOCK_FAILED = "signup_lock_failed"
SIGNUP_LOCK_STAGE = "signup_lock"
ALREADY_ACTIVATED = "already_activated"
MERCHANT_EXISTS = "merchant_exists"
INVALID_TOKEN = "invalid_l402_token"
SIGNUP_INCOMPLETE = "signup_incomplete"
SIGNUP_RETRY_STAGE = "signup_retry"
NETWORK_ERROR = "network_error"
PAYMENT_STATE_UNKNOWN = "payment_state_unknown"

#: Serializes calls for the same API URL and email within this process.
_signup_locks: dict[str, asyncio.Lock] = {}


@dataclass
class _SignupCtx:
    email: str
    max_sats: int
    confirmation_nonce: "Optional[str]"
    l402_client: "Any"
    budget_service: "Any"
    config_path: str
    api_base: str
    directory: Path
    ledger: "Any" = None


async def _acquire_signup_lock(path: Path) -> bytes:
    """The signup lock, waited for off the event loop. A cancelled wait that still acquires
    the lock releases it at once."""
    task = asyncio.ensure_future(
        asyncio.to_thread(
            acquire_lock_file, path, SIGNUP_LOCK_ACQUIRE_TIMEOUT_SECONDS,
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


async def ask_wallet_about_payment(wallet: Any, payment_hash: "Optional[str]") -> Any:
    """``signupState.phases.paying``: the wallet's report on an outgoing payment, when the
    wallet can give one (a ``lookup_payment`` defined on its class: LND's TrackPaymentV2);
    else None. Any failure is ``UNKNOWN``, which never allows a payment."""
    from ..receipt_service import unwrap_wallet
    from ..wallet_errors import PaymentLookup

    if wallet is None or not payment_hash:
        return None
    inner = unwrap_wallet(wallet)
    if not callable(getattr(type(inner), "lookup_payment", None)):
        return None
    try:
        outcome = await inner.lookup_payment(payment_hash)
    except Exception as ex:  # noqa: BLE001 — an unanswered lookup proves nothing
        logger.warning("The wallet's payment lookup failed: %s", type(ex).__name__)
        return PaymentLookup(PaymentLookup.UNKNOWN)
    if not isinstance(outcome, PaymentLookup):
        return PaymentLookup(PaymentLookup.UNKNOWN)
    if outcome.status == PaymentLookup.SETTLED:
        # Proof, not a claim: the preimage must hash to this payment hash.
        import hashlib

        try:
            proven = (
                isinstance(outcome.preimage, str)
                and len(outcome.preimage) == 64
                and hashlib.sha256(bytes.fromhex(outcome.preimage)).hexdigest()
                == payment_hash.strip().lower()
            )
        except ValueError:
            proven = False
        if not proven:
            return PaymentLookup(PaymentLookup.UNKNOWN)
    return outcome


def _paying_detail(ctx: "Any", saved: "ss.SignupState") -> "Optional[str]":
    """``phases.paying`` (2): None when the ledger, read from disk, proves the saved invoice
    was never submitted and it has not expired (the same invoice may be paid); otherwise the
    fixed ``detail`` of the payment-state-unknown answer."""
    from ..operation_ledger import NEVER_SUBMITTED

    verdict = ledger_verdict_for(ctx.ledger, saved.invoice)
    if verdict != NEVER_SUBMITTED:
        return ledger_detail(verdict)
    if saved.is_expired(datetime.now(timezone.utc)):
        return SAVED_INVOICE_EXPIRED
    return None


def _save_quietly(state: "ss.SignupState") -> "Optional[str]":
    """Save; on failure log and return the reason (used where nothing may be hidden)."""
    try:
        state.save()
        return None
    except Exception as ex:  # noqa: BLE001
        logger.warning("The signup record could not be updated: %s", type(ex).__name__)
        return type(ex).__name__


def _delete_quietly(path: Path) -> None:
    try:
        Path(path).unlink()
    except OSError:
        pass


def _receipt_hash(receipt: "Optional[dict]") -> "Optional[str]":
    reference = receipt.get("reference") if isinstance(receipt, dict) else None
    return reference if isinstance(reference, str) and reference else None


def _token_expiry(state: "ss.SignupState") -> "Optional[str]":
    """The paid token's deadline as the signup 402 stated it (``tokenExpiresAt``), else None
    (an older server): the wording is then hedged and no timestamp is printed."""
    return state.token_expires_at or None


def signup_retry_deadline_note(token_expires_at: "Optional[str]") -> str:
    """``retryDeadlineNote`` for a paid signup: the token's own expiry when it can be read,
    else the hedged window. The invoice's expiry is never named as this deadline."""
    if token_expires_at and ss.deadline_passed(token_expires_at):
        return (
            f"This signup's paid token expired at {token_expires_at} (the tokenExpiresAt the "
            "server stated with the challenge). The invoice's expiry is not this deadline. A "
            "retry with the same email is most likely refused now (invalid_l402_token): the "
            "payment is not lost and the account may already exist, but the API key can no "
            "longer be issued through this tool. Recovery is the dashboard: sign in with this "
            "email and regenerate the API key; if no account exists, write to "
            "support@lightningenable.com with the payment hash. Never pay again for this email."
        )
    window = (
        f"until {token_expires_at} (the tokenExpiresAt the server stated with the challenge)"
        if token_expires_at
        else "only for a limited time after the challenge (about an hour on current servers, "
        "set by the server)"
    )
    return (
        f"The server accepts this signup's paid token {window}. The invoice's expiry is not "
        "this deadline. Call "
        "create_lightning_enable_account again with the same email before then: it retries "
        "with the saved payment and pays nothing. After that the server refuses the token "
        "(invalid_l402_token): the payment is not lost and the account may already exist, but "
        "the API key can no longer be issued through this tool. Recovery is then the "
        "dashboard: sign in with this email and regenerate the API key; if no account exists, "
        "write to support@lightningenable.com with the payment hash. Never pay again for this "
        "email."
    )


_NEVER_AGAIN = (
    " The activation is already paid: do not pay again, and do not start the signup over for "
    "this email."
)


def _dashboard_recovery(state: "ss.SignupState", dashboard: str, lead: str = "") -> dict:
    """``signupState.resultParity.finalPaidAnswers``: {method, dashboardUrl, paymentHash,
    instructions}."""
    return {
        "method": "dashboard",
        "dashboardUrl": dashboard,
        "paymentHash": state.payment_hash,
        "instructions": (
            (f"{lead} " if lead else "")
            + f"A person signs in at {dashboard} with the signup email ({state.email}) using the "
            "emailed sign-in link, opens Settings, and regenerates the API key, then puts it in "
            "this MCP server's configuration (LIGHTNING_ENABLE_API_KEY, or lightningEnableApiKey "
            "in its config file) and restarts the server. If no account exists for that email, "
            f"write to support@lightningenable.com with the payment hash ({state.payment_hash}), "
            "never the saved signup file's contents." + _NEVER_AGAIN
        ),
    }


def _support_recovery(state: "ss.SignupState") -> dict:
    """A refusal right after paying (the account was not created): support, with the hash."""
    return {
        "method": "support",
        "paymentHash": state.payment_hash,
        "instructions": (
            f"Write to support@lightningenable.com with the payment hash ({state.payment_hash}) "
            "and this email, never the saved signup file's contents." + _NEVER_AGAIN
        ),
    }


def _check_wallet_recovery(state: "ss.SignupState") -> dict:
    """A final answer whose payment cannot be proven: support, with the hash
    (``resultParity.finalPaidAnswers``; ``retryable`` is false, so no retry block)."""
    return {
        "method": "support",
        "paymentHash": state.payment_hash,
        "instructions": (
            f"Check the wallet's payment history for the payment hash {state.payment_hash}, "
            "then write to support@lightningenable.com with it and this email (never the saved "
            "state file's contents). Do not pay again. Calling create_lightning_enable_account "
            "again with the same email requests no new invoice: it answers from the saved signup "
            "(the saved invoice is submitted again only when the operation ledger shows it was "
            "never submitted, and a settled invoice cannot be paid twice), and "
            "finishes the signup only if the wallet can confirm the payment (an LND node "
            "reporting it settled). Keep the saved signup state."
        ),
    }


def paying_storage_refusal(refusal: dict, subject: str, again: str) -> dict:
    """The storage refusal for a signup or claim in phase ``paying`` (no proof of payment saved;
    the wallet may have been asked). Shared shape with the .NET port: the ordinary refusal's
    members with ``paid: "unknown"``, ``paidThisCall: false``, ``retryable: true`` and NO
    recovery block (there is no paid token to retry with). ``subject`` is "signup" or "claim";
    ``again`` completes "then ..." (how to call again)."""
    directory = refusal.get("directory")
    if refusal.get("error") == STORAGE_NOT_DURABLE:
        problem = (
            "This MCP server runs in a container or a hosted deployment without "
            f"{PERSISTENT_STORAGE_ENV}=1, so a new API key could not be saved safely."
        )
        fix = (
            f"Mount persistent storage at the config directory ({directory}), set "
            f"{PERSISTENT_STORAGE_ENV}=1 in the server's environment and restart it; then {again}."
        )
    else:
        problem = (
            f"The MCP server cannot create an owner-only file in {directory}, so a new API key "
            "could not be saved."
        )
        fix = (
            "A person can fix that directory's permissions on the machine running the MCP "
            f"server; then {again}."
        )
    return {
        "success": False,
        **refusal,
        "paid": "unknown",
        "paidThisCall": False,
        "retryable": True,
        "message": (
            f"{problem} This call paid nothing and sent nothing, but this {subject} was already "
            "at the payment step, so its saved invoice may have reached the wallet. Do not pay "
            f"again. {fix} The next call asks the wallet (when the wallet can answer) or the "
            f"operation ledger about this payment: it never pays this {subject} a second time, "
            "and it finishes only if the payment can be confirmed."
        ),
    }


def _retry_recovery(state: "ss.SignupState") -> dict:
    """``signupState.resultParity.retryablePaidAnswers``: the claim's recovery block
    (``paidClaimRecovery``), with tokenExpiresAt and retryDeadlineNote by the
    ``retryDeadline`` rule."""
    spent: Any = True if state.preimage else "unknown"
    return {
        "paymentSpent": spent,
        "paymentHash": state.payment_hash,
        "stateFile": os.path.abspath(str(state.file_path)),
        "tokenExpiresAt": _token_expiry(state),
        "retryDeadlineNote": signup_retry_deadline_note(_token_expiry(state)),
        "instructions": (
            "The activation fee is spent; do not pay again. The saved signup state lets this "
            "tool finish the signup without paying: do not open, edit or share it. To retry, "
            "call create_lightning_enable_account again with the same email promptly (see "
            "retryDeadlineNote); it skips the payment and retries with the paid token. If it "
            "keeps failing, contact support@lightningenable.com with the payment hash only."
            if spent is True
            else "No proof of payment was saved, and the wallet may have paid. Do not pay "
            "again; calling create_lightning_enable_account again with the same email answers "
            "from the saved signup and requests no new invoice (the saved invoice is submitted "
            "again only when the operation ledger shows it was never submitted, and a settled "
            "invoice cannot be paid twice). Check the wallet's payment history "
            "for the payment hash, then contact support@lightningenable.com with the payment "
            "hash only. Keep the saved signup state: do not open, edit or share it."
        ),
    }


def _do_not_pay_again(state: "ss.SignupState") -> str:
    return (
        f"Do NOT pay again. Calling create_lightning_enable_account again for {state.email} "
        "answers from the saved signup and requests no new invoice (a settled invoice "
        "cannot be paid twice); if the payment cannot be "
        "confirmed, contact support@lightningenable.com with the payment hash in "
        "recovery.paymentHash."
    )


def _default_dashboard() -> str:
    return f"{_api_base()}/dashboard"


def _activation(state: "ss.SignupState", amount: "Optional[int]" = None) -> dict:
    return {"paid": True, "amountSats": int(amount if amount is not None else state.price_sats or 0)}


def _unpaid_activation() -> dict:
    return {"paid": False, "amountSats": 0}


#: The hint of an answer to the first request that failed before anything was paid.
_UNPAID_HINT_402 = (
    "The L402 activation challenge could not be completed and no payment was made. Check the "
    "wallet's balance and configuration, then call create_lightning_enable_account again with "
    "the same email: it reuses the saved challenge while it is valid."
)
_UNPAID_HINT_HTTP = (
    "The signup endpoint returned an error before any payment was made. The email may already "
    "have an account, or the service is unavailable."
)
_UNPAID_HINT_TRANSPORT = (
    "The signup endpoint could not be reached, so nothing was requested or paid. Check the "
    "network connection and LIGHTNING_ENABLE_API_URL, then call create_lightning_enable_account again."
)


def _unpaid_failure(
    code: str, message: str, status: int, hint: "Optional[str]", stage: str = "signup_request"
) -> dict:
    """A failure before anything was paid (contract keyNotReturned: no phase)."""
    result: dict = {
        "success": False,
        "error": code,
        "stage": stage,
        "message": message,
        "statusCode": status,
        "paid": False,
        "paidThisCall": False,
        "activation": _unpaid_activation(),
    }
    if hint is not None:
        result["hint"] = hint
    return result


def _key_at_recorded_path(state: "ss.SignupState") -> bool:
    """Whether the key this signup recorded (``keySha256``) is at ``keyPath`` NOW."""
    from . import _api_key_storage as keys

    if not (state.key_sha256 and state.key_path):
        return False
    if state.key_location == keys.LOCATION_CONFIG:
        value = keys.read_config_key(state.key_path)
        return bool(value) and keys.fingerprint(value) == state.key_sha256
    if state.key_location == keys.LOCATION_KEY_FILE:
        return keys.holds_fingerprint(Path(state.key_path), state.key_sha256)
    return False


def _find_recorded_key(state: "ss.SignupState", config_path: str) -> bool:
    """``signupState.phases.done``: the key this signup recorded (``keySha256``, or the
    ``pendingKeySha256`` of a write that may have finished) found on disk: at ``keyPath``, in
    the config slot, or in an ``account-*.key`` file beside the config. When found, the
    state's ``key*`` fields name it and True is returned."""
    from . import _api_key_storage as keys

    if _key_at_recorded_path(state):
        return True
    config_dir = Path(config_path).parent
    for wanted in (state.key_sha256, state.pending_key_sha256):
        if not wanted:
            continue
        value = keys.read_config_key(config_path)
        if value and keys.fingerprint(value) == wanted:
            state.key_location, state.key_path = keys.LOCATION_CONFIG, str(config_path)
            state.key_sha256, state.pending_key_sha256 = wanted, None
            return True
        try:
            candidates = sorted(config_dir.glob("account-*.key"))
        except OSError:
            candidates = []
        for candidate in candidates:
            if keys.holds_fingerprint(candidate, wanted):
                state.key_location, state.key_path = keys.LOCATION_KEY_FILE, str(candidate)
                state.key_sha256, state.pending_key_sha256 = wanted, None
                return True
    return False


def _already_activated(state: "ss.SignupState", config_path: str) -> dict:
    """Phase ``done``: nothing requested, nothing paid. A key is reported as stored only
    when the recorded fingerprint is found at ``keyPath`` now."""
    from . import _api_key_storage as keys

    stored = (
        state.key_location in (keys.LOCATION_CONFIG, keys.LOCATION_KEY_FILE)
        and _key_at_recorded_path(state)
    )
    if stored:
        storage = keys.storage_result(
            True, state.key_location, state.key_path,
            keys.is_active(state.key_location, True, state.key_sha256, config_path), None,
        )
    else:
        storage = keys.storage_result(
            False, keys.LOCATION_NONE, None, False,
            "no API key from this signup is stored on this machine now (the server answered "
            "that the account already exists, no key came back, it could not be saved, or it "
            "was removed or replaced since)"
            if not state.key_path
            else f"the API key this signup stored in {state.key_path} is no longer there",
        )
    result: dict = {
        "success": stored,
        "stage": ALREADY_ACTIVATED,
        "alreadyActivated": True,
        "paid": True,
        "paidThisCall": False,
        "email": state.email,
        "paymentHash": state.payment_hash,
        "completedAt": state.completed_at,
        "apiKeyStorage": storage,
    }
    if stored:
        result["message"] = (
            f"The account for {state.email} was already activated by an earlier call "
            f"(completed {state.completed_at}). Nothing was requested or paid again. Its API "
            f"key was stored on the machine running the MCP server, in {state.key_path}, and is "
            "never shown."
        )
    else:
        result["error"] = ALREADY_ACTIVATED
        result["retryable"] = False
        result["recovery"] = _dashboard_recovery(state, _default_dashboard())
        result["message"] = (
            f"The signup for {state.email} was already completed (completed "
            f"{state.completed_at}). Nothing was requested or paid again. No API key from this "
            "signup is stored on this machine now; recover it as described in "
            "recovery.instructions."
        )
    return result


def _signup_busy() -> dict:
    """``signupState.lock``: no lock file path; the ten-minute expiry of an abandoned lock."""
    return {
        "success": False,
        "stage": SIGNUP_LOCK_STAGE,
        "error": SIGNUP_BUSY,
        "retryable": True,
        "paid": "unknown",
        "paidThisCall": False,
        "message": (
            "Another create_lightning_enable_account call for this email is still running (in "
            "this or another MCP server process on this machine), so this call did nothing: it "
            "requested and paid nothing. Whether the fee is paid is up to that other call. Wait "
            "for it to finish, then call again with the same email: it answers from the saved "
            "signup and requests no new invoice while a payment may be in flight. A lock left by "
            "a stopped process expires after ten "
            "minutes."
        ),
    }


def _signup_lock_failed(ctx: "_SignupCtx", error: Exception) -> dict:
    """The lock cannot be created at all: answered from the saved state as ``claimLock``
    says. Done: already activated. No state: the storage refusal. Otherwise
    ``signup_lock_failed`` with ``paid`` from the state (an unreadable state: 'unknown').
    Nothing requested or paid."""
    reason = sanitize_error(str(error) or type(error).__name__, 300)
    unreadable = False
    try:
        saved = ss.SignupState.load(ctx.directory, ctx.api_base, ctx.email)
    except OSError:
        saved, unreadable = None, True
    if saved is not None and saved.phase == ss.DONE:
        return _already_activated(saved, ctx.config_path)
    if saved is None and not unreadable:
        refusal = storage_preflight([Path(ctx.config_path).parent], Path(ctx.config_path).parent)
        return {
            "success": False, **(refusal or not_writable_refusal(ctx.directory, reason)),
            "paidThisCall": False,
        }
    paid: Any = (
        "unknown" if saved is None
        else {ss.PAID: True, ss.CHALLENGE: False}.get(saved.phase, "unknown")
    )
    result: dict = {
        "success": False,
        "stage": SIGNUP_LOCK_STAGE,
        "error": SIGNUP_LOCK_FAILED,
        "retryable": True,
        "paid": paid,
        "paidThisCall": False,
        "detail": reason,
        "message": (
            "The signup's lock file could not be created, so this call requested and paid "
            "nothing. "
            + (
                "The activation fee is paid; do not pay again. Make the signup directory "
                "writable, then call again with the same email promptly (see "
                "recovery.retryDeadlineNote)."
                if paid is True
                else "Make the signup directory writable, then call again with the same email."
                if paid is False
                else "The activation fee may have been paid; do not pay again. Make the signup "
                "directory writable, then call again with the same email: it answers from the "
                "saved signup."
            )
        ),
    }
    if paid is True:
        result["recovery"] = _retry_recovery(saved)
    return result


def _state_unreadable(ctx: "_SignupCtx") -> dict:
    return {
        "success": False,
        "stage": "signup_state",
        "error": "signup_state_unreadable",
        "retryable": False,
        "paid": "unknown",
        "paidThisCall": False,
        "stateFile": os.path.abspath(
            str(ctx.directory / ss.state_file_name(ctx.api_base, ctx.email))
        ),
        "message": (
            "A saved signup record for this email exists but could not be read, so this call "
            "requested and paid nothing: an earlier call may already have paid the activation "
            "fee. Do not pay again. Check the wallet's payment history, then contact "
            "support@lightningenable.com with the payment hash if a payment was made."
        ),
    }


# ── payment_state_unknown ``detail``: one fixed sentence per verdict (the .NET port's
# constants, copied exactly), never text the wallet or an exception supplied. Shared with
# sell_url. ──

#: The wallet lookup answered neither settled nor failed.
WALLET_LOOKUP_UNCLEAR = (
    "The wallet was asked about this payment hash and reported it as neither settled nor "
    "failed (it may still be in flight)."
)
#: This call asked the wallet to pay and got no clear outcome.
WALLET_OUTCOME_UNCLEAR = (
    "The wallet was asked to pay the saved invoice and did not report a clear outcome (the "
    "payment may have been made or may still be in flight)."
)
#: The ledger, read from disk, records the saved invoice as submitted.
LEDGER_RECORDS_SUBMISSION = (
    "The operation ledger records that the saved invoice was submitted to the wallet."
)
#: The ledger could not be read (``operationLedger.read``).
LEDGER_UNREADABLE_DETAIL = (
    "The operation ledger could not be read, so whether the saved invoice was submitted to "
    "the wallet is unknown."
)
#: No ledger is available to this call.
NO_LEDGER_DETAIL = (
    "No operation ledger is available to show that the saved invoice never reached the wallet."
)
#: The ledger shows no submission, but the saved invoice has expired.
SAVED_INVOICE_EXPIRED = (
    "The saved invoice has expired, and no new invoice is requested while a payment may be "
    "in flight."
)
#: Something escaped after the state reached the payment step.
STOPPED_AT_PAYMENT_STEP = "The call stopped unexpectedly after the state reached the payment step."


def ledger_detail(verdict: str) -> str:
    """The fixed detail for a ledger reading that does not allow paying."""
    from ..operation_ledger import LEDGER_READ_FAILED, NO_LEDGER, SUBMITTED_ON_DISK

    return {
        NO_LEDGER: NO_LEDGER_DETAIL,
        LEDGER_READ_FAILED: LEDGER_UNREADABLE_DETAIL,
        SUBMITTED_ON_DISK: LEDGER_RECORDS_SUBMISSION,
    }.get(verdict, SAVED_INVOICE_EXPIRED)


def after_pay_detail(unreadable: bool, known_pre_wallet_refusal: bool) -> str:
    """The fixed detail after this call's pay attempt did not succeed and was not provably
    refused before the wallet: an unreadable ledger, a ledger that records the invoice, or
    the wallet."""
    if unreadable:
        return LEDGER_UNREADABLE_DETAIL
    return LEDGER_RECORDS_SUBMISSION if known_pre_wallet_refusal else WALLET_OUTCOME_UNCLEAR


def ledger_verdict_for(ledger: "Any", invoice: "Optional[str]") -> str:
    """``ledger_verdict`` for a saved invoice (no invoice: no ledger can speak for it)."""
    from ..idempotent_wallet import _derive_operation_id
    from ..operation_ledger import NO_LEDGER, ledger_verdict

    if not invoice:
        return NO_LEDGER
    return ledger_verdict(ledger, _derive_operation_id(invoice))


def _signup_unknown(
    state: "ss.SignupState", paid_this_call: Any = False, detail: "Optional[str]" = None
) -> dict:
    """Phase ``paying`` the ledger cannot clear: the payment-state-unknown answer.
    ``paidThisCall`` is 'unknown' only on the call that asked the wallet."""
    result: dict = {
        "success": False,
        "error": "payment_state_unknown",
        "stage": "payment",
        "message": (
            "The activation payment may have been made: the attempt did not finish cleanly "
            "after the wallet was asked. Do NOT pay again. Check the wallet's payment history "
            "for the payment hash, then contact support@lightningenable.com with it."
            if paid_this_call == "unknown"
            else "The activation payment may have been made: an earlier call asked the wallet "
            "and did not finish cleanly, and this call did not pay. Do NOT pay again. Check the "
            "wallet's payment history for the payment hash, then contact "
            "support@lightningenable.com with it."
        ),
        "retryable": False,
        "paid": "unknown",
        "paidThisCall": paid_this_call,
        "recovery": _check_wallet_recovery(state),
        "warning": _do_not_pay_again(state),
    }
    if detail:
        result["detail"] = detail
    return result


def _payment_unproven(
    state: "ss.SignupState", receipt_written: "Optional[bool]", detail: "Optional[str]"
) -> dict:
    """The wallet reports the payment pending, or returned no preimage: the money left (or is
    leaving) the wallet, but there is no proof to finish the signup with."""
    result: dict = {
        "success": False,
        "error": "payment_unproven",
        "stage": "payment",
        "message": (
            "The activation payment left the wallet (or is in flight), but the wallet returned "
            "no proof of payment, so the signup cannot be finished yet. Do NOT pay again."
        ),
        "retryable": False,
        "paid": True,
        # resultParity.paidThisCall: the wallet was asked and the outcome is not proven.
        "paidThisCall": "unknown",
        "receipt_written": receipt_written,
        "activation": _activation(state),
        "recovery": _check_wallet_recovery(state),
        "warning": _do_not_pay_again(state),
    }
    if detail:
        result["detail"] = detail
    return result


def _merchant_exists(
    state: "ss.SignupState", receipt_written: "Optional[bool]", paid_this_call: bool
) -> dict:
    return {
        "success": False,
        "error": MERCHANT_EXISTS,
        "stage": SIGNUP_RETRY_STAGE,
        "httpStatus": 409,
        "paid": True,
        "paidThisCall": paid_this_call,
        "retryable": False,
        "accountCreated": True,
        "receipt_written": receipt_written,
        "activation": _activation(state),
        "recovery": _dashboard_recovery(
            state, _default_dashboard(),
            "The account exists (an earlier request got through, or the email already had an "
            "account) and the activation fee is paid.",
        ),
        "message": (
            f"An account already exists for {state.email}. The activation fee is paid; nothing "
            "more will be paid for this email. The API key was not issued to this call: recover "
            "it as described in recovery.instructions."
        ),
        "warning": "Do NOT pay again. Do NOT re-run this tool for this email.",
    }


def _invalid_token(
    state: "ss.SignupState",
    receipt_written: "Optional[bool]",
    paid_this_call: bool,
    detail: "Optional[str]",
) -> dict:
    """401 on the paid request. On the call that paid, the account was not created:
    support. On a resumed paid state an earlier retry may have got through: the dashboard."""
    return {
        "success": False,
        "error": INVALID_TOKEN,
        "stage": SIGNUP_RETRY_STAGE,
        "httpStatus": 401,
        "paid": True,
        "paidThisCall": paid_this_call,
        "retryable": False,
        "detail": detail,
        "receipt_written": receipt_written,
        "activation": _activation(state),
        "recovery": (
            _support_recovery(state) if paid_this_call
            else _dashboard_recovery(
                state, _default_dashboard(),
                "If an earlier call reported success or api_key_not_saved, the account exists.",
            )
        ),
        "message": (
            "The activation fee was paid, but the server no longer accepts the paid token (it "
            "is accepted only for a limited time after the challenge), so this tool cannot "
            "finish the signup. Do not pay again. Recover as described in "
            "recovery.instructions."
        ),
    }


def _paid_retryable(
    state: "ss.SignupState",
    code: str,
    status: "Optional[int]",
    receipt_written: "Optional[bool]",
    paid_this_call: bool,
    detail: "Optional[str]",
    lead: str,
) -> dict:
    """Paid, the retry failed for a reason that may pass (5xx, 429, network): retry with the
    same arguments. The state stays ``paid``."""
    result: dict = {
        "success": False,
        "error": code,
        "stage": SIGNUP_RETRY_STAGE,
        "paid": True,
        "paidThisCall": paid_this_call,
        "retryable": True,
    }
    if status:
        result["httpStatus"] = status
    if detail:
        result["detail"] = detail
    result["receipt_written"] = receipt_written
    result["activation"] = _activation(state)
    result["recovery"] = _retry_recovery(state)
    result["message"] = (
        f"{lead} Do not pay again. Call create_lightning_enable_account again with the same "
        "email promptly (see recovery.retryDeadlineNote): it retries with the saved paid token "
        "and pays nothing."
    )
    return result


def _paid_5xx_code(code: "Optional[str]", status: int) -> str:
    """The error code of a paid request the server could not finish (5xx or 429)."""
    return SIGNUP_INCOMPLETE


def _paid_error_answer(
    state: "ss.SignupState",
    ctx: "_SignupCtx",
    status: int,
    error_code: "Optional[str]",
    receipt_written: "Optional[bool]",
    paid_this_call: bool,
    detail: "Optional[str]",
) -> str:
    """``signupState.paidRetryAnswers`` for a non-2xx answer to the paid request."""
    if status == 409 and error_code == MERCHANT_EXISTS and ctx is not None and (
        _find_recorded_key(state, ctx.config_path)
    ):
        # The key this signup stored (or was storing) is on disk: the account is ours and
        # its key is in place, not a regenerate-the-key case.
        note = None
        try:
            state.mark_done()
        except Exception as ex:  # noqa: BLE001
            logger.warning("The signup record could not be finished: %s", type(ex).__name__)
            note = (
                "The saved signup state could not be marked finished; a later call retries the "
                "paid token and pays nothing."
            )
        result = _already_activated(state, ctx.config_path)
        result["paidThisCall"] = paid_this_call
        if note:
            result["stateNote"] = note
        return json.dumps(result, indent=2)
    if status == 409 and error_code == MERCHANT_EXISTS:
        result = _merchant_exists(state, receipt_written, paid_this_call)
        try:
            state.mark_done()
        except Exception as ex:  # noqa: BLE001
            logger.warning("The signup record could not be finished: %s", type(ex).__name__)
            result["stateNote"] = (
                "The saved signup state could not be marked finished; a later call retries the "
                "paid token and pays nothing."
            )
        return json.dumps(result, indent=2)
    if status == 401:
        return json.dumps(
            _invalid_token(state, receipt_written, paid_this_call, detail), indent=2
        )
    if status == 429 or status >= 500:
        return json.dumps(_paid_retryable(
            state, _paid_5xx_code(error_code, status), status, receipt_written, paid_this_call,
            detail, "The activation fee is paid, but the server could not finish the signup "
            "right now.",
        ), indent=2)
    if 300 <= status < 400:
        return json.dumps(
            _paid_redirect_answer(state, status, receipt_written, paid_this_call), indent=2
        )
    return json.dumps({
        "success": False,
        # A stable name; the server's own code or text is in ``detail``.
        "error": "signup_refused",
        "stage": SIGNUP_RETRY_STAGE,
        "httpStatus": status,
        "paid": True,
        "paidThisCall": paid_this_call,
        "retryable": False,
        "detail": detail,
        "receipt_written": receipt_written,
        "activation": _activation(state),
        "recovery": _support_recovery(state),
        "message": (
            f"The activation fee is paid, but the server refused the signup ({status}). Do not "
            "pay again: contact support@lightningenable.com with the payment hash in "
            "recovery.paymentHash."
        ),
    }, indent=2)


def _paid_redirect_answer(
    state: "ss.SignupState",
    status: "Optional[int]",
    receipt_written: "Optional[bool]",
    paid_this_call: bool,
) -> dict:
    return {
        "success": False,
        "error": "unexpected_redirect",
        "stage": SIGNUP_RETRY_STAGE,
        "httpStatus": int(status or 0),
        "paid": True,
        "paidThisCall": paid_this_call,
        "retryable": False,
        "receipt_written": receipt_written,
        "activation": _activation(state),
        "recovery": _support_recovery(state),
        "message": (
            "The account activation was paid, but the server answered with a redirect instead "
            "of returning the account. Do NOT pay again; contact support@lightningenable.com "
            "with the payment hash in recovery.paymentHash."
        ),
    }


async def _send_with_authorization(
    client: "Any", url: str, body: str, authorization: str
) -> "tuple[int, str, Optional[dict]]":
    sender = getattr(client, "send_with_authorization", None) if client is not None else None
    if sender is not None:
        return await sender(
            url, "POST", {"Content-Type": "application/json"}, body, authorization,
            first_party_write=True,
        )
    from ..l402_client import L402RedirectError, parse_payment_receipt, resolve_redirect_location

    async with httpx.AsyncClient(follow_redirects=False, timeout=30.0) as http:
        response = await http.post(
            url, content=body.encode(),
            headers={"Content-Type": "application/json", "Authorization": authorization},
        )
    redirect = resolve_redirect_location(url, response)
    if redirect is not None:
        raise L402RedirectError(redirect, response.status_code)
    return (
        response.status_code, response.text,
        parse_payment_receipt(response.headers.get("Payment-Receipt")),
    )


def _invoice_facts(invoice: str) -> "tuple[Optional[str], Optional[str]]":
    """(payment hash, expiry) read from the BOLT11 itself, when it decodes."""
    try:
        from bolt11 import decode as _decode

        decoded = _decode(invoice.strip().lower())
    except Exception:  # noqa: BLE001
        return None, None
    payment_hash = getattr(decoded, "payment_hash", None)
    expires = None
    try:
        expires = ss.utc_now_z(datetime.fromtimestamp(
            int(decoded.date) + int(getattr(decoded, "expiry", None) or 3600), tz=timezone.utc
        ))
    except Exception:  # noqa: BLE001
        expires = None
    return (payment_hash if isinstance(payment_hash, str) else None), expires


def _progress_kwargs(fetch: "Any", progress: "PaymentProgress", reuse: "Any") -> dict:
    """The progress hooks for a ``fetch`` that takes them (every :class:`L402Client`); a
    client whose signature shows it does not take them pays as before and the state records
    the payment afterwards. A saved challenge can be reused only through hooks.

    A signature that cannot be read gets the hooks (on Python 3.10 ``inspect.signature``
    raises for an ``AsyncMock``, which 3.12 reads as ``(*args, **kwargs)``): the hooked path
    is the one that saves the phases before the wallet is asked, and a fetch that really
    lacks them raises TypeError at the call, before any request, which answers unpaid."""
    import inspect

    hooks = {"progress": progress, "saved_challenge": reuse}
    try:
        params = inspect.signature(fetch).parameters
    except (TypeError, ValueError):
        return hooks
    takes_all = any(p.kind is inspect.Parameter.VAR_KEYWORD for p in params.values())
    if takes_all or ("progress" in params and "saved_challenge" in params):
        return hooks
    return {}


class _SignupProgress(PaymentProgress):
    """Writes the phases through the one writer as :meth:`L402Client.fetch` reaches them;
    every write is finished even if the call is cancelled."""

    def __init__(self, state: "ss.SignupState") -> None:
        self.state = state
        self.paid_saved = state.phase == ss.PAID and bool(state.preimage)
        #: Whether this call began from a saved ``paying`` state.
        self.resumed_paying = state.phase == ss.PAYING
        #: Whether the client took the hooks (so the phases below are known).
        self.hooked = False
        #: Whether a 402 was received this call.
        self.challenged = False
        #: The status of a 2xx that needed no payment.
        self.unpaid_status = 200
        #: Whether this call reached the point of asking the wallet.
        self.wallet_asked = False
        #: Whether the wallet's preimage could not be saved (``resultParity.paidSaveFailed``).
        self.paid_save_failed = False

    async def on_challenge(self, challenge: "L402Challenge", response_text: "Optional[str]") -> None:
        self.challenged = True
        st = self.state
        if st.phase == ss.PAYING and st.invoice == challenge.invoice:
            # Resuming a paying state with its own saved invoice: never stepped back.
            return
        if st.invoice != challenge.invoice:
            body: Any = None
            try:
                body = json.loads(response_text or "")
            except (ValueError, TypeError):
                body = None
            body = body if isinstance(body, dict) else {}
            hash_from_invoice, expiry_from_invoice = _invoice_facts(challenge.invoice)
            body_hash = body.get("paymentHash")
            body_expiry = body.get("expiresAt")
            token_expiry = body.get("tokenExpiresAt")
            st.token_expires_at = ss.normalize_timestamp(token_expiry)
            st.invoice, st.macaroon = challenge.invoice, challenge.macaroon
            st.payment_hash = hash_from_invoice or (
                body_hash if isinstance(body_hash, str) else None
            )
            st.expires_at = (body_expiry if isinstance(body_expiry, str) else None) or (
                expiry_from_invoice
            )
            st.price_sats = int(challenge.amount_sats or 0)
            st.challenged_at = ss.utc_now_z()
            st.preimage = None
        st.phase = ss.CHALLENGE
        await finish_in_thread(st.save, True)

    async def on_paying(self, challenge: "L402Challenge") -> None:
        self.wallet_asked = True
        self.state.phase = ss.PAYING
        await finish_in_thread(self.state.save)

    async def on_paid(self, challenge: "L402Challenge", preimage: str) -> None:
        register_secret(preimage)
        register_secret(challenge.macaroon)
        self.state.preimage = preimage
        self.state.phase = ss.PAID
        try:
            await finish_in_thread(self.state.save)
        except Exception as ex:  # noqa: BLE001 — the retry is still sent with this token
            logger.warning("The paid signup state could not be saved: %s", type(ex).__name__)
            self.paid_save_failed = True
        # The preimage is in hand (in memory if not on disk): the paid answers apply.
        self.paid_saved = True


async def create_lightning_enable_account(
    email: str,
    max_sats: int = 1000,
    confirmation_nonce: "Optional[str]" = None,
    l402_client: "L402Client | None" = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
    config_path: "Optional[str]" = None,
    operation_ledger: "OperationLedger | None" = None,
) -> str:
    """
    Create (activate) a Lightning Enable account with a Lightning micropayment, store the
    new merchant API key on the MCP server's machine, and report where (never the key).

    Every result and every log record produced on this path has the key's literal value
    redacted, on top of the pattern scrub.

    Args:
        email: Email address to register the account under.
        max_sats: Maximum satoshis to pay for activation (fee is ~100 sats).
        confirmation_nonce: The code the human read from the server console (for an
            above-threshold activation fee). Omit on the first call to request one.
        l402_client: L402 client instance (wallet-backed) — pays the activation invoice.
        budget_service: BudgetService for multi-tier approval + out-of-band confirmation.
        payment_history_service: PaymentHistoryService for the session audit trail.
        config_path: Override for the config file path (testing). Defaults to
            ~/.lightning-enable/config.json.
        operation_ledger: The wallet's durable operation ledger, which decides whether a
            signup left in phase ``paying`` may be paid (``signupState``).

    Returns:
        JSON string with the merchant details and ``apiKeyStorage``, or an error.
    """
    with secret_scope():
        try:
            result = await _create_account(
                email, max_sats, confirmation_nonce, l402_client, budget_service,
                payment_history_service, config_path, operation_ledger,
            )
        except Exception as e:  # noqa: BLE001 — whatever escaped, the saved state decides
            logger.warning("create_lightning_enable_account stopped: %s", type(e).__name__)
            result = _stopped_answer(e, email, config_path)
        return redact_secrets(result)


def _stopped_answer(e: Exception, email: str, config_path: "Optional[str]") -> str:
    """An unexpected failure: the saved state says whether money may have moved."""
    saved = None
    try:
        if email and ss.ascii_trim(email):
            resolved = Path(config_path) if config_path else _default_config_path()
            saved = ss.SignupState.load(
                ss.state_directory(resolved), _api_base(), ss.ascii_trim(email)
            )
    except Exception:  # noqa: BLE001
        saved = None
    if saved is not None and saved.phase == ss.PAID:
        return json.dumps(_paid_retryable(
            saved, "signup_failed", None, None, False, _exception_text(e, 300),
            "create_lightning_enable_account stopped after the activation fee was paid.",
        ), indent=2)
    if saved is not None and saved.phase == ss.PAYING:
        # This call may have been the one that asked the wallet.
        return json.dumps(
            _signup_unknown(saved, "unknown", STOPPED_AT_PAYMENT_STEP), indent=2
        )
    if saved is not None and saved.phase == ss.DONE:
        resolved = Path(config_path) if config_path else _default_config_path()
        return json.dumps(_already_activated(saved, str(resolved)), indent=2)
    return _legacy_error_answer(e, None)


async def _gate_payment(
    budget_service: "BudgetService | None",
    max_sats: int,
    confirmation_nonce: "Optional[str]",
    email: str,
    signup_url: str,
    policy: list,
) -> "Optional[str]":
    """The budget and out-of-band confirmation gate, before anything is paid. Returns an
    answer when the payment may not go ahead; ``policy[0]`` receives the approval label, and
    ``policy`` gets a second item, the denial reason, when the budget denied the payment."""
    # Budget gating BEFORE payment (mirrors settle_agent_service / pay_l402_challenge).
    # We gate on max_sats (the ceiling) because the exact fee isn't known until the
    # 402 challenge is minted inside fetch — the confirmation is bound to max_sats,
    # this tool, and the signup URL, so a code can't be redirected or reused.
    # NOTE: the destination bound to the confirmation is the (constant) signup URL,
    # NOT the email — every activation POSTs to the same endpoint.
    if budget_service is not None:
        from ..config import ApprovalLevel
        approval = await budget_service.check_approval_level(max_sats)
        policy[0] = policy_label(approval.level)

        if approval.level == ApprovalLevel.DENY:
            policy.append(str(approval.denial_reason or "Denied by budget policy."))
            return json.dumps({
                "success": False,
                "error": f"Account activation denied by budget policy: {approval.denial_reason}",
                "details": {
                    "requestedSats": max_sats,
                    "maxUsd": float(approval.amount_usd),
                    "remainingSessionUsd": float(approval.remaining_session_budget_usd),
                },
                "hint": "The activation fee ceiling exceeds your budget policy. Lower max_sats, wait out any "
                        "cooldown, or raise your limits in ~/.lightning-enable/config.json.",
            })

        if approval.requires_confirmation:
            if confirmation_nonce:
                confirmation = budget_service.validate_and_consume_confirmation(
                    confirmation_nonce.strip().upper(), max_sats, "create_lightning_enable_account", signup_url
                )
                if confirmation is None:
                    return json.dumps({
                        "success": False,
                        "error": (
                            "Confirmation code is invalid, expired, already used, or does not match THIS "
                            "activation's amount, tool, and destination. Codes are bound to the exact amount, "
                            "tool, and destination approved — a code cannot be redirected."
                        ),
                        "message": (
                            "Ask the human operator for the code shown in the server console, then call "
                            "create_lightning_enable_account again with confirmation_nonce set to it."
                        ),
                    })
                # Human-relayed code validated — fall through and activate.
            else:
                # OUT-OF-BAND CONFIRMATION: the code goes to the human on the CONFIGURED
                # approval channel (stderr locally; webhook/file/refuse when hosted) and
                # never into this result, so an injected agent can't self-approve.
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
                        tool_name="create_lightning_enable_account",
                        description=f"activation for {email}",
                        destination=signup_url,
                        title="ACCOUNT ACTIVATION CONFIRMATION REQUIRED",
                        summary=(
                            f"create_lightning_enable_account — {up_to_usd_text(approval.amount_usd)} "
                            f"({max_sats:,} sats), email {email} — {console_reason(reason)}"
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
                            "The activation was REFUSED, not queued for approval — no human can be asked "
                            "for a code on this server. Retrying will not help until the operator "
                            "changes the configuration."
                        ),
                        "amount": {"maxSats": max_sats, "maxUsd": float(approval.amount_usd)},
                    })
                return json.dumps({
                    "success": False,
                    "requiresConfirmation": True,
                    "confirmationChannel": dispatch.channel_name,
                    "approvalLevel": approval.level.value,
                    "confirmationReason": reason,
                    "error": "Account activation requires human confirmation",
                    "message": (
                        f"Activating this account may cost {up_to_usd_text(approval.amount_usd)} ({max_sats:,} sats); "
                        f"this {reason_clause(reason)}. A confirmation code was {dispatch.operator_hint} "
                        "— visible to the human operator, NOT to you. Ask the human to read that "
                        "code and give it to you."
                    ),
                    "howToConfirm": (
                        "Ask the human operator for the confirmation code, then call "
                        'create_lightning_enable_account(email="...", confirmation_nonce="<code-from-human>").'
                    ),
                    "amount": {"maxSats": max_sats, "maxUsd": float(approval.amount_usd)},
                    "expiresInSeconds": dispatch.expires_in_seconds,
                })

        if approval.level == ApprovalLevel.LOG_AND_APPROVE:
            logger.info(
                "Log-and-approve account activation: up to %s sats ($%.2f) for %s",
                max_sats, float(approval.amount_usd), email,
            )

    return None


async def _create_account(
    email: str,
    max_sats: int,
    confirmation_nonce: "Optional[str]",
    l402_client: "L402Client | None",
    budget_service: "BudgetService | None",
    payment_history_service: "PaymentHistoryService | None",
    config_path: "Optional[str]",
    operation_ledger: "OperationLedger | None" = None,
) -> str:
    # Validate email BEFORE minting any invoice.
    # ASCII whitespace only (as the .NET port): a trailing NBSP stays and is invalid.
    if not email or not ss.ascii_trim(email):
        return json.dumps({
            "success": False,
            "error": "Email is required to create a Lightning Enable account.",
        })
    email = ss.ascii_trim(email)
    if not _EMAIL_RE.match(email):
        return json.dumps({
            "success": False,
            "error": f"'{email}' is not a valid email address. Provide a real email — the account and API key are tied to it.",
        })

    resolved_config = Path(config_path) if config_path else _default_config_path()
    api_base = _api_base()
    directory = ss.state_directory(resolved_config)
    ctx = _SignupCtx(
        email=email, max_sats=max_sats, confirmation_nonce=confirmation_nonce,
        l402_client=l402_client, budget_service=budget_service,
        config_path=str(resolved_config), api_base=api_base, directory=directory,
        ledger=operation_ledger,
    )

    # One call per API URL and email at a time: in this process, then across processes
    # (``signupState.lock``, the claim lock's protocol and timings), around the whole resume,
    # pay, retry and store sequence.
    key = os.path.normcase(os.path.abspath(directory / ss.state_file_name(api_base, email)))
    in_process = _signup_locks.setdefault(key, asyncio.Lock())
    async with in_process:
        lock_file = ss.lock_path(directory, api_base, email)
        try:
            token = await _acquire_signup_lock(lock_file)
        except ConfigLockTimeout:
            return json.dumps(_signup_busy(), indent=2)
        except (CredentialWriteError, OSError) as ex:
            return json.dumps(_signup_lock_failed(ctx, ex), indent=2)
        heartbeat = LockHeartbeat(lock_file, token, CLAIM_LOCK_HEARTBEAT_SECONDS).start()
        try:
            return await _signup_locked(ctx)
        finally:
            heartbeat.stop()
            release_lock_file(lock_file, token)


async def _signup_locked(ctx: "_SignupCtx") -> str:
    try:
        saved = ss.SignupState.load(ctx.directory, ctx.api_base, ctx.email)
    except OSError as ex:
        # Unreadable, unparseable, another signup's, or an unknown phase: money may have
        # moved, so nothing is paid on top of it.
        logger.warning("The saved signup record could not be read: %s", type(ex).__name__)
        return json.dumps(_state_unreadable(ctx), indent=2)
    if saved is not None and saved.phase == ss.DONE:
        return json.dumps(_already_activated(saved, ctx.config_path), indent=2)
    if (
        saved is not None
        and saved.phase == ss.PAID
        and (saved.key_sha256 or saved.pending_key_sha256)
        and _find_recorded_key(saved, ctx.config_path)
    ):
        # ``signupState.phases.paid``: the key this signup recorded is already on disk (a run
        # stopped after the write, before the state said done). Finished locally: no request.
        try:
            saved.mark_done()
        except Exception as ex:  # noqa: BLE001 — the key is stored; a later call repeats this
            logger.warning("The finished signup could not be recorded: %s", type(ex).__name__)
        return json.dumps(_already_activated(saved, ctx.config_path), indent=2)

    if saved is not None and saved.phase == ss.PAYING and ctx.l402_client is None:
        # ``phases.paying``: the state is loaded before the wallet check. With no wallet
        # nothing can be asked or paid: the paying rule's answer, never "No wallet".
        return json.dumps(_signup_unknown(saved, detail=_paying_detail(ctx, saved)), indent=2)

    if ctx.l402_client is None and not (saved is not None and saved.phase == ss.PAID):
        return json.dumps({
            "success": False,
            "error": "No wallet configured. Account activation pays a tiny Lightning fee (~100 sats), "
                     "so a preimage-capable wallet (LND, NWC, or Strike) is required. Connect one "
                     "with setup_wallet(action=\"connect\"), or have the operator set "
                     "LND_REST_HOST+LND_MACAROON_HEX, NWC_CONNECTION_STRING, or STRIKE_API_KEY "
                     "in the server's environment.",
        })

    # Storage preflight BEFORE any confirmation, invoice or payment: the key is never
    # printed, so a key that cannot be kept would be a paid-for account nobody can use.
    # A paying state is checked for storage only once the paying rule has decided to pay or
    # to redeem (``phases.paying`` ORDER), below.
    if saved is None or saved.phase != ss.PAYING:
        refusal = _storage_refusal(ctx, saved)
        if refusal is not None:
            return refusal

    if saved is not None and saved.phase == ss.PAID:
        # Paid: retry with the saved token. Nothing is paid, so no budget gate.
        return await _retry_paid(saved, ctx)

    reuse: "Optional[L402Challenge]" = None
    if saved is not None and saved.phase == ss.PAYING:
        # ``signupState.phases.paying``: the wallet may have been asked. The state is never
        # deleted, replaced, expired or stepped back, and no new invoice is requested for it.
        # Only THE SAME unexpired saved invoice is paid, and only when a fresh read of the
        # ledger proves it was never submitted (paying it twice cannot settle twice).
        # A wallet that can report on the payment hash is asked first: settled with a
        # preimage -> paid, and the retry proceeds; anything not certain -> unknown.
        from ..wallet_errors import PaymentLookup

        outcome = await ask_wallet_about_payment(
            ctx.l402_client.wallet if ctx.l402_client is not None else None,
            saved.payment_hash,
        )
        if outcome is not None and outcome.status == PaymentLookup.SETTLED and outcome.preimage:
            register_secret(outcome.preimage)
            saved.preimage = outcome.preimage
            saved.phase = ss.PAID
            try:
                await finish_in_thread(saved.save)
            except Exception as ex:  # noqa: BLE001 — the retry still runs from memory
                logger.warning("The paid signup state could not be saved: %s", type(ex).__name__)
            # About to redeem: a writable directory is required, durability is not.
            refusal = _storage_refusal(ctx, saved)
            if refusal is not None:
                return refusal
            return await _retry_paid(saved, ctx)
        if outcome is not None and outcome.status == PaymentLookup.UNKNOWN:
            return json.dumps(_signup_unknown(saved, detail=WALLET_LOOKUP_UNCLEAR), indent=2)
        # FAILED, NOT_FOUND, UNSUPPORTED or no lookup: the ledger rule, read from disk.
        detail = _paying_detail(ctx, saved)
        if detail is None:
            reuse = _saved_challenge(ctx, saved)
        if reuse is not None and not _progress_kwargs(ctx.l402_client.fetch, PaymentProgress(), reuse):
            # A client that cannot be told to pay THE SAVED invoice (no hook support) would
            # ask the server for a new one: it never pays for a paying state.
            reuse = None
        if reuse is None:
            return json.dumps(_signup_unknown(saved, detail=detail), indent=2)
        # About to pay the same saved invoice: the full storage check.
        refusal = storage_preflight([Path(ctx.config_path).parent], Path(ctx.config_path).parent)
        if refusal is not None:
            return json.dumps(paying_storage_refusal(
                refusal, "signup", "call create_lightning_enable_account again with the same email"
            ), indent=2)

    if saved is not None and saved.phase == ss.CHALLENGE:
        if not saved.is_expired(datetime.now(timezone.utc)):
            reuse = _saved_challenge(ctx, saved)
        if reuse is None:
            # A challenge the wallet never saw: worth nothing once expired.
            await finish_in_thread(_delete_quietly, saved.file_path)
            saved = None

    signup_url = ctx.api_base + _SIGNUP_PATH
    policy = ["auto (no budget check)"]
    gate = await _gate_payment(
        ctx.budget_service, ctx.max_sats, ctx.confirmation_nonce, ctx.email, signup_url, policy
    )
    if gate is not None:
        if saved is not None and saved.phase == ss.PAYING and len(policy) > 1:
            # ``phases.paying``: a resumed paying state refused by the budget before the wallet
            # is asked: nothing paid by this call, the state stays paying, and the next call
            # pays the same saved invoice.
            answer = _unpaid_failure(
                "payment_refused",
                f"Account activation denied by budget policy: {policy[1]}",
                402,
                "Nothing was paid by this call. Fix what refused the payment (for example the "
                "budget), then call create_lightning_enable_account again with the same email: "
                "it pays the same saved invoice, never a new one.",
                "payment",
            )
            answer["retryable"] = True
            return json.dumps(answer, indent=2)
        return gate

    state = saved or ss.SignupState(
        directory=ctx.directory, api_url=ctx.api_base, email=ctx.email
    )
    return await _pay_and_activate(ctx, state, reuse, policy[0], signup_url)


def _storage_refusal(ctx: "_SignupCtx", saved: "Optional[ss.SignupState]") -> Optional[str]:
    """The storage check BEFORE any confirmation, invoice, payment or redeem: the key is
    never printed, so a key that cannot be kept would be a paid-for account nobody can use.
    A paid state (``paidStateStorage``) needs only a writable directory (it finishes in a
    container without persistent storage, the key written and named, nothing paid); anything
    else needs the full preflight."""
    if saved is not None and saved.phase == ss.PAID:
        refusal = writability_refusal([Path(ctx.config_path).parent, ctx.directory])
    else:
        refusal = storage_preflight([Path(ctx.config_path).parent], Path(ctx.config_path).parent)
    if refusal is None:
        return None
    answer: dict = {"success": False, **refusal, "paidThisCall": False}
    if saved is not None and saved.phase == ss.PAID:
        # Not redeemed on purpose: a key issued now could not be kept, and the token is
        # still good after the storage is fixed (see recovery.retryDeadlineNote).
        answer["paid"] = True
        answer["recovery"] = _retry_recovery(saved)
        answer["message"] = (
            f"{answer.get('message', '')} The activation fee for this email is already paid. "
            "Do not pay again: fix the storage, then call again with the same email promptly "
            "(see recovery.retryDeadlineNote); it resends the paid token and pays nothing."
        ).strip()
    return json.dumps(answer, indent=2)


def _saved_challenge(ctx: "_SignupCtx", saved: "ss.SignupState") -> "Optional[L402Challenge]":
    """The saved invoice and macaroon as a challenge, or None when they cannot be used."""
    from ..l402_client import L402Challenge

    if not (saved.invoice and saved.macaroon):
        return None
    amount_msat = None
    reader = getattr(ctx.l402_client, "_get_invoice_amount_msat", None)
    if callable(reader):
        try:
            amount_msat = reader(saved.invoice)
        except Exception:  # noqa: BLE001 — an unreadable invoice is never paid
            amount_msat = None
    if isinstance(amount_msat, int) and amount_msat > 0:
        return L402Challenge(
            macaroon=saved.macaroon, invoice=saved.invoice, amount_msat=amount_msat
        )
    return None


async def _pay_and_activate(
    ctx: "_SignupCtx",
    state: "ss.SignupState",
    reuse: "Optional[L402Challenge]",
    payment_policy: str,
    signup_url: str,
) -> str:
    # Ambient payment intent: the durable receipt is written at the wallet seam
    # (ReceiptRecordingWallet) when the activation fee is paid inside l402_client.fetch;
    # this scope enriches it and returns the honest signal.
    receipt_scope = PaymentReceiptScope(
        "l402", context="l402_fastlane_signup", policy=payment_policy
    )
    progress = _SignupProgress(state)
    body = json.dumps({"email": ctx.email})
    from ..l402_client import last_paid_payment_hash

    hooks = _progress_kwargs(ctx.l402_client.fetch, progress, reuse)
    progress.hooked = bool(hooks)
    last_paid_payment_hash.set(None)  # only a payment made by THIS call is named
    try:
        with receipt_scope:
            fetched = await ctx.l402_client.fetch(
                url=signup_url,
                method="POST",
                headers={"Content-Type": "application/json"},
                body=body,
                max_sats=ctx.max_sats,
                # Generic paid HTTP is GET/HEAD only (A3). This is the one first-party
                # write — a fixed signup origin, never a model-chosen URL — so it uses
                # the internal keyword-only allowance instead of widening the rule.
                first_party_write=True,
                **hooks,
            )
            response_text, amount_paid, payment_receipt = fetched
    except Exception as e:  # noqa: BLE001
        logger.warning(
            "Error creating Lightning Enable account (%s): %s",
            type(e).__name__, _exception_text(e),
        )
        return await _after_paid_save_failure(
            _pay_failure_answer(e, state, progress, receipt_scope, ctx), state, progress
        )

    # PASSIVE: the client (l402_client.fetch) already recorded the spend + payment history +
    # cooldown EXACTLY ONCE inside the payment leg (_record_settled_payment).
    paid = amount_paid is not None and amount_paid > 0
    receipt_written = (receipt_scope.receipt_written or False) if paid else None
    answered = getattr(fetched, "status_code", None)
    progress.unpaid_status = answered if isinstance(answered, int) else 200
    if paid and state.phase not in (ss.PAID, ss.DONE):
        # A payment the hooks did not see (a client without them): recorded now.
        state.phase = ss.PAID
        state.price_sats = state.price_sats or int(amount_paid or 0)
        state.payment_hash = state.payment_hash or _receipt_hash(payment_receipt)
    return await _after_paid_save_failure(
        await _handle_success_body(
            ctx, state, response_text, payment_receipt, receipt_written, paid, amount_paid,
            paid_this_call=paid, http_status=progress.unpaid_status,
        ),
        state,
        progress,
    )


def _exception_text(e: Exception, limit: int = 300) -> str:
    """An exception's text for a result or a log record (``serverDetailText``). When the
    client kept the server's whole body, it is scrubbed whole (the unanchored key-shape pass
    included) and only then cut; the exception's own message was cut by the client first, so
    a key straddling that cut would leave a fragment the shape pass cannot see."""
    body = getattr(e, "response_body", None)
    status = getattr(e, "unpaid_status_code", None) or getattr(e, "status_code", None)
    if isinstance(body, str) and isinstance(status, int):
        lead = "Request failed after payment" if getattr(e, "amount_paid", None) else "Request failed"
        return sanitize_error(
            f"{lead}: {status} "
            f"{describe_response_body(body, limit=max(limit - 50, 40), server_text=True)}",
            limit,
        )
    return sanitize_error(scrub_server_text(str(e) or type(e).__name__), limit)


async def _after_paid_save_failure(
    answer: str, state: "ss.SignupState", progress: "_SignupProgress"
) -> str:
    """``signupState.resultParity.paidSaveFailed``: the retry was sent with the in-memory
    token. The paid state is saved once more; if that works the answer stands (a later call
    can retry from the file). If not, a later call cannot use the proof: an answer that
    promised a retry becomes ``payment_state_unknown`` (final, support recovery), and every
    failed answer carries ``stateNote``. A final answer keeps its own stable code."""
    if not progress.paid_save_failed or state.phase != ss.PAID:
        return answer
    if await finish_in_thread(_save_quietly, state) is None:
        return answer
    try:
        data = json.loads(answer)
    except ValueError:
        return answer
    if not isinstance(data, dict) or data.get("success") is True:
        return answer
    data["stateNote"] = (
        "The wallet's proof of payment could not be saved to the signup state file, so this "
        "call sent the paid token from memory. A later call cannot resume this signup from the "
        "file: it answers payment_state_unknown and pays nothing."
    )
    if data.get("retryable") is True:
        data["error"] = PAYMENT_STATE_UNKNOWN
        data["retryable"] = False
        data["recovery"] = _support_recovery(state)
        data["message"] = (
            "The activation fee was paid, but the server's answer did not finish the signup and "
            "the proof of payment could not be saved, so this tool cannot retry it. Do NOT pay "
            "again. Contact support@lightningenable.com with the payment hash in "
            "recovery.paymentHash."
        )
        data["warning"] = (
            f"Do NOT pay again. Calling create_lightning_enable_account again for {state.email} "
            "answers from the saved signup and requests no new invoice (a settled invoice "
            "cannot be paid twice); if the payment cannot be "
            "confirmed, contact support@lightningenable.com with the payment hash in "
            "recovery.paymentHash."
        )
    return json.dumps(data, indent=2)


def _caused_by(e: BaseException, kind: type) -> bool:
    """``e`` or an exception it was raised from / during is a ``kind``."""
    seen: set = set()
    current: "Optional[BaseException]" = e
    while current is not None and id(current) not in seen:
        if isinstance(current, kind):
            return True
        seen.add(id(current))
        current = current.__cause__ or current.__context__
    return False


def _pay_failure_answer(
    e: Exception,
    state: "ss.SignupState",
    progress: "_SignupProgress",
    receipt_scope: "PaymentReceiptScope",
    ctx: "Optional[_SignupCtx]" = None,
) -> str:
    """A call that paid (or tried to) and raised: the saved phase decides."""
    from ..l402_client import L402BudgetExceededError, L402Error, L402RedirectError
    from ..operation_ledger import LedgerReadError, LedgerWriteError

    receipt_written = receipt_scope.receipt_written or False
    amount_paid = getattr(e, "amount_paid", None)
    stepped_back_hint = (
        "it reuses the saved invoice while it is valid; the wallet never saw it, so once it "
        "expires the tool requests a new one."
    )
    if isinstance(e, LedgerReadError) and not progress.resumed_paying:
        # Refused before the wallet, on a state THIS call moved from challenge: back to
        # challenge, never payment_state_unknown (the wallet was not asked, and nothing
        # before this call could have paid an invoice still in challenge).
        if state.phase == ss.PAYING:
            state.phase = ss.CHALLENGE
            try:
                state.save(allow_downgrade_from_paying=True)
            except Exception as ex:  # noqa: BLE001 — paying is the safe side
                logger.warning("The signup state could not be restored: %s", type(ex).__name__)
        answer = _unpaid_failure(
            "payment_refused", _exception_text(e, 400), 0,
            "The operation ledger could not be read, so the wallet was not asked and nothing "
            "was paid. Fix the file's access (another program may hold it open), then call "
            "create_lightning_enable_account again with the same email: " + stepped_back_hint,
            "payment",
        )
        answer.update({"retryable": True, "ledgerFile": str(e.path)})
        return json.dumps(answer, indent=2)
    if isinstance(e, LedgerWriteError):
        # ``operationLedger.write``: the wallet was not asked. This call's own step to paying
        # is undone (back to challenge); a resumed paying state stays paying.
        stepped_back = state.phase == ss.PAYING and not progress.resumed_paying
        if stepped_back:
            state.phase = ss.CHALLENGE
            try:
                state.save(allow_downgrade_from_paying=True)
            except Exception as ex:  # noqa: BLE001 — paying is the safe side
                logger.warning("The signup state could not be restored: %s", type(ex).__name__)
        answer = _unpaid_failure(
            "payment_refused", _exception_text(e, 400), 0,
            "Make the operation ledger file writable, then call create_lightning_enable_account "
            "again with the same email: "
            + (stepped_back_hint if stepped_back
               else "it pays the same saved invoice while it is valid and never requests a new "
                    "one. If that invoice expires first, the tool does not start over on its own."),
            "payment",
        )
        answer.update({"retryable": True, "ledgerFile": str(e.path)})
        return json.dumps(answer, indent=2)
    if (
        state.phase == ss.PAYING
        and progress.resumed_paying
        and not progress.wallet_asked
        and isinstance(e, L402BudgetExceededError)
    ):
        # ``phases.paying``: refused by the budget before the wallet was asked.
        answer = _unpaid_failure(
            "payment_refused", _exception_text(e, 300), 402,
            "Nothing was paid by this call. Fix what refused the payment (for example the "
            "budget), then call create_lightning_enable_account again with the same email: it "
            "pays the same saved invoice, never a new one.",
            "payment",
        )
        answer["retryable"] = True
        return json.dumps(answer, indent=2)
    if progress.paid_saved:
        # The preimage is on disk: the paid-retry answers (``signupState.paidRetryAnswers``).
        if isinstance(e, L402RedirectError):
            return json.dumps(_paid_redirect_answer(
                state, getattr(e, "status_code", None), receipt_written, True
            ), indent=2)
        if isinstance(e, L402Error) and getattr(e, "status_code", None) is not None:
            return _paid_error_answer(
                state, ctx, e.status_code, getattr(e, "error_code", None), receipt_written,
                True, getattr(e, "error_detail", None),
            )
        if isinstance(e, (httpx.HTTPError, asyncio.TimeoutError)):
            return json.dumps(_paid_retryable(
                state, NETWORK_ERROR, None, receipt_written, True, None,
                "The activation fee is paid, but the connection failed before the server's "
                "answer arrived.",
            ), indent=2)
        return json.dumps(_paid_retryable(
            state, "signup_failed", None, receipt_written, True, _exception_text(e, 300),
            "create_lightning_enable_account stopped after the activation fee was paid.",
        ), indent=2)
    if progress.hooked and state.phase == ss.PAYING:
        # The wallet was asked. Money left without a proof (pending, or no preimage), or
        # the outcome is not known: never an unpaid answer.
        detail = _exception_text(e, 300)
        if amount_paid or receipt_scope.receipt_written is not None:
            return json.dumps(_payment_unproven(state, receipt_written, detail), indent=2)
        # A resumed paying state refused before the wallet was asked: nothing paid THIS call.
        from ..idempotent_wallet import DuplicateSubmissionError
        from ..operation_ledger import LedgerReadError

        fixed = after_pay_detail(
            _caused_by(e, LedgerReadError), _caused_by(e, DuplicateSubmissionError)
        )
        return json.dumps(
            _signup_unknown(state, "unknown" if progress.wallet_asked else False, fixed),
            indent=2,
        )
    if progress.hooked and not amount_paid and receipt_scope.receipt_written is None:
        # Nothing was paid: the first request failed, or a refusal before the wallet.
        from ..l402_client import L402BudgetExceededError

        text = _exception_text(e, 200)
        status = getattr(e, "unpaid_status_code", None)
        if isinstance(e, L402RedirectError):
            status = getattr(e, "status_code", None)
        if isinstance(e, (httpx.HTTPError, asyncio.TimeoutError)) and not progress.challenged:
            answer = _unpaid_failure(
                NETWORK_ERROR, f"Request failed: {text}", 0, _UNPAID_HINT_TRANSPORT
            )
        elif isinstance(status, int):
            answer = _unpaid_failure(
                "signup_rejected", text, status,
                _UNPAID_HINT_402 if status == 402 else _UNPAID_HINT_HTTP,
            )
        elif progress.challenged or isinstance(e, L402BudgetExceededError):
            # Refused before the wallet was asked (the amount ceiling, the budget, an
            # amountless invoice): the saved challenge stays reusable.
            answer = _unpaid_failure("payment_refused", text, 402, _UNPAID_HINT_402, "payment")
        elif isinstance(e, L402Error):
            # A 402 this client could not use (no usable challenge in it).
            answer = _unpaid_failure("signup_rejected", text, 402, _UNPAID_HINT_402)
        else:
            # Any other failure before a challenge arrived: no HTTP status to name.
            answer = _unpaid_failure("signup_rejected", text, 0, _UNPAID_HINT_HTTP)
        return json.dumps(answer, indent=2)
    return _legacy_error_answer(e, receipt_scope)


async def _retry_paid(state: "ss.SignupState", ctx: "_SignupCtx") -> str:
    """Phase ``paid``: send the signup request again with the saved token; pays nothing."""
    from ..l402_client import L402RedirectError

    signup_url = ctx.api_base + _SIGNUP_PATH
    authorization = f"L402 {state.macaroon}:{state.preimage}"
    try:
        status, text, receipt = await _send_with_authorization(
            ctx.l402_client, signup_url, json.dumps({"email": ctx.email}), authorization
        )
    except L402RedirectError as e:
        return json.dumps(
            _paid_redirect_answer(state, getattr(e, "status_code", None), None, False), indent=2
        )
    except (httpx.HTTPError, asyncio.TimeoutError) as e:
        logger.warning("The paid signup retry did not complete: %s", type(e).__name__)
        return json.dumps(_paid_retryable(
            state, NETWORK_ERROR, None, None, False, None,
            "The activation fee is paid, but the connection failed before the server's answer "
            "arrived.",
        ), indent=2)
    if 200 <= status < 300:
        return await _handle_success_body(
            ctx, state, text, receipt, None, True, state.price_sats or None,
            paid_this_call=False, http_status=status,
        )
    from ..l402_client import _response_error_detail

    return await finish_in_thread(
        _paid_error_answer, state, ctx, status, _response_error_code(text), None, False,
        _response_error_detail(text),
    )


async def _handle_success_body(
    ctx: "_SignupCtx",
    state: "ss.SignupState",
    response_text: str,
    payment_receipt: "Optional[dict]",
    receipt_written: "Optional[bool]",
    paid: bool,
    amount_paid: "Optional[int]",
    paid_this_call: bool,
    http_status: int = 200,
) -> str:
    """A 2xx signup answer: store the key (phase ``done``), or report what is missing (the
    state stays ``paid``)."""
    try:
        account = json.loads(response_text)
    except Exception:  # noqa: BLE001
        account = None
    if not isinstance(account, dict):
        if paid:
            return json.dumps({
                "success": False,
                "error": "invalid_response",
                "stage": SIGNUP_RETRY_STAGE,
                "httpStatus": http_status,
                "message": (
                    "Account activation paid but the server response was not valid JSON. Do "
                    "not pay again. Call create_lightning_enable_account again with the same "
                    "email promptly (see recovery.retryDeadlineNote): it retries with the saved "
                    "paid token and pays nothing."
                ),
                "paid": True,
                "paidThisCall": paid_this_call,
                "retryable": True,
                "receipt_written": receipt_written,
                "activation": _activation(state, amount_paid),
                "recovery": _retry_recovery(state),
            }, indent=2)
        account = {}

    # Before anything is built from the body: every string under a sensitive member name
    # (apiKey, any *secret*, *token*, ...) at any depth is redacted from here on.
    register_sensitive_members(account)
    api_key = account.get("apiKey")
    if not isinstance(api_key, str) or not api_key:
        # Never echo the server body: it could carry a credential in a shape the scrub
        # does not know.
        if paid:
            result = _key_not_returned(
                account, ctx.email, receipt_written, amount_paid, payment_receipt,
                state.payment_hash, paid_this_call,
            )
            if state.phase == ss.PAID and state.preimage:
                await finish_in_thread(_save_quietly, state)
            return json.dumps(result, indent=2)
        # Contract keyNotReturned: with nothing paid this is an ordinary error, no phase.
        return json.dumps(_unpaid_failure(
            "signup_no_key",
            "The signup endpoint answered without an API key and without asking for the "
            "activation fee. Nothing was paid.", http_status, None,
        ), indent=2)
    # From here on the literal key is redacted from every result and log record.
    register_issued_key(api_key)

    # Off the event loop: the config lock can be waited for (up to its timeout) and the
    # permission change on Windows runs a subprocess. Finished even if this call is
    # cancelled (``finish_in_thread``).
    result = await finish_in_thread(
        _store_record_and_report, state, account, api_key, ctx.email, ctx.config_path,
        receipt_written if paid_this_call else None, paid, amount_paid, paid_this_call,
    )
    return json.dumps(result, indent=2)


def _store_record_and_report(
    state: "ss.SignupState",
    account: dict,
    api_key: str,
    email: str,
    config_path: str,
    receipt_written: "Optional[bool]",
    paid: bool,
    amount_paid: "Optional[int]",
    paid_this_call: bool = False,
) -> dict:
    """Store the key with the claim's rules: ``pendingKeySha256`` before the write, ``key*``
    only for a key actually written, then phase ``done`` with the secrets removed. A key the
    server issued without asking for the fee has no signup record."""
    from . import _api_key_storage as keys

    tracked = paid or state.invoice is not None
    if tracked:
        state.pending_key_sha256 = keys.fingerprint(api_key)
        _save_quietly(state)
    result = _store_and_report(
        account, api_key, email, config_path, receipt_written, paid, amount_paid,
        paid_this_call, state.payment_hash if paid else None,
    )
    if not tracked:
        return result
    storage = result.get("apiKeyStorage") or {}
    if storage.get("written"):
        state.key_location, state.key_path = storage["location"], storage["path"]
        state.key_sha256 = keys.fingerprint(api_key)
        state.pending_key_sha256 = None
        try:
            state.mark_done()
        except Exception as ex:  # noqa: BLE001 — the key is stored; never hidden
            logger.warning("The signup record could not be finished: %s", type(ex).__name__)
            result["stateNote"] = (
                "The key is handled as described, but the saved signup state could not be "
                "marked finished. Do not call create_lightning_enable_account again for this "
                "email unless the stored key is lost: it would only retry the paid token."
            )
    else:
        # api_key_not_saved: the signup has no replay, so nothing more can be obtained with
        # the token. The state is finished (``signupState.phases.done``); its pending
        # fingerprint is kept, so a key that did reach the disk is still recognised.
        try:
            state.mark_done()
        except Exception as ex:  # noqa: BLE001
            logger.warning("The signup record could not be finished: %s", type(ex).__name__)
    return result


def _legacy_error_answer(e: Exception, receipt_scope: "Optional[PaymentReceiptScope]") -> str:
    """The answers for a failure with no saved preimage (unchanged)."""
    amount_paid = getattr(e, "amount_paid", None)
    if amount_paid:
        from ..l402_client import L402RedirectError

        # PASSIVE: the client recorded the spend (+ cooldown) once before raising.
        # A paid redirect's own text says "call this tool again with that URL" — this
        # tool never returns the token, so that advice would only buy a second fee.
        paid_redirect = isinstance(e, L402RedirectError)
        return json.dumps({
            "success": False,
            "error": (
                "The account activation was paid, but the server answered with a redirect instead "
                "of returning the account. Do NOT pay again; contact support@lightningenable.com "
                "with the payment hash from your wallet's payment record."
                if paid_redirect
                else _exception_text(e)
            ),
            "receipt_written": (
                (receipt_scope.receipt_written if receipt_scope else None) or False
            ),
            "activation": {"paid": True, "amountSats": amount_paid},
            "warning": (
                f"A payment of {amount_paid} sats SETTLED but account activation did not complete. "
                "Do NOT re-run this tool or you may pay again — contact support@lightningenable.com "
                "with this email to recover the account."
            ),
        }, indent=2)

    # The wallet seam observed a payment under this call but the exception carries no
    # amount: still flag it, so the agent does not read a bare error as retryable.
    receipt_written = receipt_scope.receipt_written if receipt_scope else None
    if receipt_written is not None:
        return json.dumps({
            "success": False,
            "receipt_written": receipt_written,
            "error": _exception_text(e),
            "activation": {"paid": True},
            "warning": (
                "A payment may have been taken from your wallet before this error. Do NOT re-run "
                "this tool or you may pay again — contact support@lightningenable.com with this "
                "email and the time of this call."
            ),
        }, indent=2)

    # null = nothing was paid.
    return json.dumps({
        "success": False,
        "receipt_written": None,
        "error": _exception_text(e),
    })


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
CREATE_LIGHTNING_ENABLE_ACCOUNT_TOOL = Tool(
    name="create_lightning_enable_account",
    description=(
        "Self-bootstrapping signup: pay a ~100-sat activation fee for a Lightning "
        "Enable merchant API key. Needs only a wallet; the key is saved on the MCP "
        "server's machine and never shown."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "email": {
                "type": "string",
                "description": "Email to register",
            },
            "max_sats": {
                "type": "integer",
                "description": "Max sats for the ~100-sat fee",
                "default": 1000,
            },
            "confirmation_nonce": {
                "type": "string",
                "description": CONFIRMATION_NONCE_DESCRIPTION,
            },
        },
        "required": ["email"],
    },
)
