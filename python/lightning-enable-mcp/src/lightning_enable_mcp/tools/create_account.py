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

import json
import logging
import os
import re
from pathlib import Path
from typing import TYPE_CHECKING, Callable, Optional

from ..credential_store import (
    CredentialWriteError,
    finish_in_thread,
    redact_secrets,
    register_secret,
    register_sensitive_members,
    scrub_text,
    secret_scope,
    server_copy,
    storage_preflight,
    update_config,
)
from . import sanitize_error

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..l402_client import L402Client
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


def _signup_url() -> str:
    """Signup endpoint URL. Base is overridable via LIGHTNING_ENABLE_API_URL
    (same env var the L402 producer API client honors) for dev/sandbox."""
    base = os.getenv("LIGHTNING_ENABLE_API_URL")
    if not base or base.startswith("${"):
        base = _DEFAULT_BASE_URL
    return f"{base.rstrip('/')}{_SIGNUP_PATH}"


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
    base = os.getenv("LIGHTNING_ENABLE_API_URL")
    if not base or base.startswith("${"):
        base = _DEFAULT_BASE_URL
    return f"{base.rstrip('/')}/dashboard"


def _store_and_report(
    account: dict,
    api_key: str,
    email: str,
    config_path: "Optional[str]",
    receipt_written: "Optional[bool]",
    paid: bool,
    amount_paid: "Optional[int]",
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

    if not storage["written"]:
        dashboard = _dashboard_url(account)
        return {
            "success": False,
            "error": KEY_NOT_SAVED,
            "stage": KEY_NOT_SAVED_STAGE,
            "paid": True,
            "accountCreated": True,
            "retryable": False,
            "receipt_written": receipt_written,
            **account_fields,
            "activation": {"paid": paid, "amountSats": amount_paid},
            "apiKeyStorage": storage,
            "config": config_block,
            "recovery": {
                "method": "dashboard",
                "dashboardUrl": dashboard,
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
        **account_fields,
        "activation": {"paid": paid, "amountSats": amount_paid},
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
) -> dict:
    """The fee is paid and the server answered 2xx, but with no API key: never a success.
    Recovery is the dashboard; running the tool again would pay a second fee."""
    from . import _api_key_storage as keys

    dashboard = _dashboard_url(account)
    from ..l402_client import last_paid_payment_hash

    reference = payment_receipt.get("reference") if isinstance(payment_receipt, dict) else None
    # The server's receipt when it sent one, else the hash of the invoice this call paid.
    payment_hash = (
        reference if isinstance(reference, str) and reference else last_paid_payment_hash.get()
    )
    shown_email = _server_value(account.get("email", email))
    return {
        "success": False,
        "error": KEY_NOT_RETURNED,
        "stage": KEY_NOT_SAVED_STAGE,
        "paid": True,
        "accountCreated": True,
        "retryable": False,
        "phase": "paid",
        "receipt_written": receipt_written,
        "email": shown_email,
        "activation": {"paid": True, "amountSats": amount_paid},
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
            "The activation fee was paid. Do NOT run this tool again: it would pay a second "
            "fee. Recover the key as described in recovery.instructions."
        ),
        "message": (
            "Paid, and the server answered that the account was activated, but it returned no "
            "API key, so nothing was stored. Do not pay again; recover the key from the "
            "dashboard as described in recovery.instructions."
        ),
    }


async def create_lightning_enable_account(
    email: str,
    max_sats: int = 1000,
    confirmation_nonce: "Optional[str]" = None,
    l402_client: "L402Client | None" = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
    config_path: "Optional[str]" = None,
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

    Returns:
        JSON string with the merchant details and ``apiKeyStorage``, or an error.
    """
    with secret_scope():
        result = await _create_account(
            email, max_sats, confirmation_nonce, l402_client, budget_service,
            payment_history_service, config_path,
        )
        return redact_secrets(result)


async def _create_account(
    email: str,
    max_sats: int,
    confirmation_nonce: "Optional[str]",
    l402_client: "L402Client | None",
    budget_service: "BudgetService | None",
    payment_history_service: "PaymentHistoryService | None",
    config_path: "Optional[str]",
) -> str:
    # Captured for the durable receipt; overwritten with the real approval tier
    # once the budget check runs (parity with access_l402_resource).
    payment_policy = "auto (no budget check)"
    # Declared outside the try so the except handler can report whether a durable
    # receipt landed when the client raises AFTER the activation fee settled.
    receipt_scope = None
    try:
        # Validate email BEFORE minting any invoice.
        if not email or not email.strip():
            return json.dumps({
                "success": False,
                "error": "Email is required to create a Lightning Enable account.",
            })
        email = email.strip()
        if not _EMAIL_RE.match(email):
            return json.dumps({
                "success": False,
                "error": f"'{email}' is not a valid email address. Provide a real email — the account and API key are tied to it.",
            })

        if l402_client is None:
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
        resolved_config = Path(config_path) if config_path else _default_config_path()
        refusal = storage_preflight([resolved_config.parent], resolved_config.parent)
        if refusal is not None:
            return json.dumps({"success": False, **refusal}, indent=2)

        signup_url = _signup_url()

        # Budget gating BEFORE payment (mirrors settle_agent_service / pay_l402_challenge).
        # We gate on max_sats (the ceiling) because the exact fee isn't known until the
        # 402 challenge is minted inside fetch — the confirmation is bound to max_sats,
        # this tool, and the signup URL, so a code can't be redirected or reused.
        # NOTE: the destination bound to the confirmation is the (constant) signup URL,
        # NOT the email — every activation POSTs to the same endpoint.
        if budget_service is not None:
            from ..config import ApprovalLevel
            approval = await budget_service.check_approval_level(max_sats)
            payment_policy = policy_label(approval.level)

            if approval.level == ApprovalLevel.DENY:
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
                    dispatch = await budget_service.request_confirmation(
                        ConfirmationRequest(
                            amount_sats=max_sats,
                            amount_usd=approval.amount_usd,
                            tool_name="create_lightning_enable_account",
                            description=f"activation for {email}",
                            destination=signup_url,
                            title="ACCOUNT ACTIVATION CONFIRMATION REQUIRED",
                            summary=(
                                f"create_lightning_enable_account — up to ${approval.amount_usd:.2f} "
                                f"({max_sats:,} sats), email {email}"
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
                        "error": "Account activation requires human confirmation",
                        "message": (
                            f"Activating this account may cost up to ${approval.amount_usd:.2f} ({max_sats:,} sats), "
                            f"above the auto-approve threshold. A confirmation code was {dispatch.operator_hint} "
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

        # Execute the L402 signup flow: POST {email} -> 402 -> pay -> retry POST.
        # Ambient payment intent: the durable receipt is written at the wallet seam
        # (ReceiptRecordingWallet) when the activation fee is paid inside
        # l402_client.fetch; this scope enriches it and returns the honest signal.
        receipt_scope = PaymentReceiptScope(
            "l402", context="l402_fastlane_signup", policy=payment_policy
        )
        body = json.dumps({"email": email})
        from ..l402_client import last_paid_payment_hash

        last_paid_payment_hash.set(None)  # only a payment made by THIS call is named
        with receipt_scope:
            response_text, amount_paid, _payment_receipt = await l402_client.fetch(
                url=signup_url,
                method="POST",
                headers={"Content-Type": "application/json"},
                body=body,
                max_sats=max_sats,
                # Generic paid HTTP is GET/HEAD only (A3). This is the one first-party
                # write — a fixed signup origin, never a model-chosen URL — so it uses
                # the internal keyword-only allowance instead of widening the rule.
                first_party_write=True,
            )

        # PASSIVE: the client (l402_client.fetch) already recorded the spend +
        # payment history + cooldown EXACTLY ONCE inside the payment leg
        # (_record_settled_payment) — recording again here double-counted every
        # activation against the session budget and wrote a duplicate history
        # entry. Same delegation contract as access_l402_resource / settle.

        # The fee was paid whenever amount_paid > 0 — the paid marker + receipt
        # signal must survive even a garbled or incomplete response body.
        paid = amount_paid is not None and amount_paid > 0
        receipt_written = (receipt_scope.receipt_written or False) if paid else None

        # Parse the account payload the server returned after payment.
        try:
            account = json.loads(response_text)
        except Exception:
            return json.dumps({
                "success": False,
                "error": "Account activation paid but the server response was not valid JSON.",
                "receipt_written": receipt_written,
                "activation": {"paid": paid, "amountSats": amount_paid},
            })

        # Before anything is built from the body: every string under a sensitive member name
        # (apiKey, any *secret*, *token*, ...) at any depth is redacted from here on.
        register_sensitive_members(account)
        api_key = account.get("apiKey") if isinstance(account, dict) else None
        if not isinstance(api_key, str) or not api_key:
            # Never echo the server body: it could carry a credential in a shape the scrub
            # does not know.
            if paid:
                return json.dumps(
                    _key_not_returned(
                        account if isinstance(account, dict) else {}, email, receipt_written,
                        amount_paid, _payment_receipt,
                    ),
                    indent=2,
                )
            return json.dumps({
                "success": False,
                "error": "Account activation completed but no apiKey was returned by the server.",
                "receipt_written": receipt_written,
                "activation": {"paid": paid, "amountSats": amount_paid},
            })
        # From here on the literal key is redacted from every result and log record.
        register_secret(api_key)

        # Off the event loop: the config lock can be waited for (up to its timeout) and the
        # permission change on Windows runs a subprocess.
        # Finished even if this call is cancelled (``finish_in_thread``).
        result = await finish_in_thread(
            _store_and_report, account, api_key, email, config_path, receipt_written, paid,
            amount_paid,
        )
        return json.dumps(result, indent=2)

    except Exception as e:
        logger.warning(
            "Error creating Lightning Enable account (%s): %s",
            type(e).__name__, sanitize_error(str(e)),
        )

        # Paid-but-retry-failed: L402Client.fetch raises an L402Error carrying
        # `.amount_paid` when the activation invoice SETTLED (money left the wallet)
        # but the authorized retry returned >=400. Record that real spend so the
        # budget/history/receipt don't silently omit it, and surface the settled sats
        # so the human knows a payment went through (and won't re-run and double-pay).
        # Best-effort; never mask the original error. Mirrors access_l402_resource.
        amount_paid = getattr(e, "amount_paid", None)
        if amount_paid:
            from ..l402_client import L402RedirectError

            # PASSIVE: the client recorded the spend (+ cooldown) once before raising
            # — recording again here would double-count. The tool only surfaces the
            # settled amount so the human knows money moved and won't re-run.
            # The durable receipt was already written at the wallet seam inside the
            # client's payment leg; surface a definite boolean for the moved money.
            #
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
                    else sanitize_error(str(e))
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
                "error": sanitize_error(str(e)),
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
            "error": sanitize_error(str(e)),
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
