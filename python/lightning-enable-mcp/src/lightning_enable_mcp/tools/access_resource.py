"""
Access L402 Resource Tool

Fetches URLs with automatic L402 payment handling.
Uses the new BudgetService with multi-tier approval logic.
"""

import json
import logging
from typing import TYPE_CHECKING, Optional

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..l402_client import L402Client
    from ..payment_history_service import PaymentHistoryService

from mcp.types import Tool

from .._url_redact import redact_url_for_display as _redact_url_for_display
from ..config import ApprovalLevel
from ..confirmation_channel import ConfirmationRequest
from ..l402_client import (
    GENERIC_PAID_HTTP_METHODS,
    L402MethodNotAllowedError,
    L402RedirectError,
    enforce_paid_http_method,
    normalize_http_method,
)
from ..receipt_seam import PaymentReceiptScope, policy_label
from . import sanitize_error
from ._ssrf_guard import SsrfError, validate_url_allowed
from .consolidated import CONFIRMATION_NONCE_DESCRIPTION

logger = logging.getLogger("lightning-enable-mcp.tools.access")


async def access_l402_resource(
    url: str,
    method: str = "GET",
    headers: dict[str, str] | None = None,
    body: str | None = None,
    max_sats: int = 1000,
    confirmation_nonce: "Optional[str]" = None,
    l402_client: "L402Client | None" = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
) -> str:
    """
    Fetch a URL with automatic L402 payment handling.

    If the server returns a 402 Payment Required response with an L402 challenge,
    this function will automatically pay the invoice and retry the request.

    L402 payments above the auto-approve threshold require OUT-OF-BAND confirmation: the
    server prints a code to its console/stderr (the human operator sees it; the model does
    not), and you must ask the human for that code and pass it as confirmation_nonce. The
    code is never in a tool result, so a prompt-injected agent cannot self-approve.

    Args:
        url: The URL to fetch
        method: HTTP method — GET or HEAD only. Paid HTTP is read-only: the request is
            replayed after payment against a caller-chosen URL, so state-changing
            methods are refused before any request or payment.
        headers: Optional additional request headers
        body: Optional request body (rarely needed for GET/HEAD)
        max_sats: Maximum satoshis to pay for this request
        confirmation_nonce: The code the human read from the server console (for payments
            above the auto-approve threshold). Omit on the first call to request one.
        l402_client: L402 client instance
        budget_service: BudgetService for multi-tier approval logic
        payment_history_service: PaymentHistoryService for the session audit trail

    Returns:
        Response body text or error message
    """
    if not l402_client:
        return "Error: L402 client not initialized. Check NWC connection."

    headers = headers or {}

    # Method gate (A3): generic paid HTTP is READ-ONLY — GET and HEAD only. Checked
    # first, before the SSRF pre-check, the budget check and any network/wallet
    # activity. The same allowlist is enforced again inside L402Client.fetch, so this
    # layer only exists to give the agent a clear, structured error.
    try:
        method = enforce_paid_http_method(method)
    except L402MethodNotAllowedError as e:
        return json.dumps({
            "success": False,
            "url": url,
            "method": normalize_http_method(method),
            "error": str(e),
            "allowedMethods": sorted(GENERIC_PAID_HTTP_METHODS),
        }, indent=2)

    # SSRF guard (F-10e): refuse targets that resolve to a private/internal/reserved
    # address (loopback, RFC1918, link-local incl. 169.254.169.254 cloud metadata,
    # etc.) BEFORE any request is made. The message is generic — it never echoes the
    # resolved internal host/IP. See _ssrf_guard for the DNS-rebind residual window.
    try:
        await validate_url_allowed(url)
    except SsrfError as e:
        return json.dumps({
            "success": False,
            "url": url,
            "method": method,
            "error": str(e),
        }, indent=2)

    # Captured for the durable receipt (success path). Overwritten with the real
    # approval tier once the budget check runs.
    payment_policy = "auto (no budget check)"

    # Declared outside the try so the except handler can report whether a durable
    # receipt landed when the client raises AFTER the invoice settled.
    receipt_scope = None

    try:
        # BudgetService is the single source of truth for spending limits + the
        # out-of-band confirmation flow.
        if budget_service:
            # Check approval level using new multi-tier system
            result = await budget_service.check_approval_level(max_sats)
            payment_policy = policy_label(result.level)

            if result.level == ApprovalLevel.DENY:
                return json.dumps({
                    "success": False,
                    "error": "Payment denied by budget policy",
                    "denialReason": result.denial_reason,
                    "url": url,
                    "budget": {
                        "maxSats": max_sats,
                        "maxUsd": float(result.amount_usd),
                        "remainingSessionUsd": float(result.remaining_session_budget_usd),
                    },
                    "note": "Edit ~/.lightning-enable/config.json to change limits."
                })

            # OUT-OF-BAND confirmation for above-threshold L402 payments. The code is
            # printed to the server console (stderr) only — never in this result — so the
            # human operator (not the model) must read it and relay it back.
            if result.requires_confirmation:
                url_display = _redact_url_for_display(url)
                if confirmation_nonce:
                    confirmation = budget_service.validate_and_consume_confirmation(
                        confirmation_nonce.strip().upper(), max_sats, "access_l402_resource", url
                    )
                    if confirmation is None:
                        return json.dumps({
                            "success": False,
                            "error": (
                                "Confirmation code is invalid, expired, already used, or does not match THIS "
                                "request's amount, tool, and URL. Codes are bound to the exact amount, tool, and "
                                "destination approved — a code cannot be redirected to a different URL."
                            ),
                            "message": (
                                "Ask the human operator for the code shown in the server console, then call "
                                "access_l402_resource again with confirmation_nonce set to it."
                            ),
                        })
                    # Human-relayed code validated (amount + tool + URL bound) — fall through.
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

                    reason = confirmation_reason(result)
                    dispatch = await budget_service.request_confirmation(
                        ConfirmationRequest(
                            amount_sats=max_sats,
                            amount_usd=result.amount_usd,
                            tool_name="access_l402_resource",
                            description=url_display,
                            destination=url,
                            title="L402 PAYMENT CONFIRMATION REQUIRED",
                            summary=(
                                f"access_l402_resource — {up_to_usd_text(result.amount_usd)} "
                                f"({max_sats:,} sats), {url_display} — {console_reason(reason)}"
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
                                "The request was REFUSED, not queued for approval — no human can be asked "
                                "for a code on this server. Retrying will not help until the operator "
                                "changes the configuration."
                            ),
                            "amount": {"maxSats": max_sats, "maxUsd": float(result.amount_usd)},
                        })
                    return json.dumps({
                        "success": False,
                        "requiresConfirmation": True,
                        "confirmationChannel": dispatch.channel_name,
                        "approvalLevel": result.level.value,
                        "confirmationReason": reason,
                        "error": "L402 payment requires human confirmation",
                        "message": (
                            f"This L402 request to {url_display} may cost {up_to_usd_text(result.amount_usd)} "
                            f"({max_sats:,} sats); this {reason_clause(reason)}. A confirmation code was "
                            f"{dispatch.operator_hint} — visible to the human operator, NOT to you. Ask the human to "
                            "read that code and give it to you."
                        ),
                        "howToConfirm": (
                            "Ask the human operator for the confirmation code, then call "
                            'access_l402_resource(url="...", confirmation_nonce="<code-from-human>").'
                        ),
                        "amount": {"maxSats": max_sats, "maxUsd": float(result.amount_usd)},
                        "expiresInSeconds": dispatch.expires_in_seconds,
                        "budget": {"remainingSessionUsd": float(result.remaining_session_budget_usd)},
                    })

            # LOG_AND_APPROVE: Log for user awareness but proceed
            if result.level == ApprovalLevel.LOG_AND_APPROVE:
                logger.info(f"Log-and-approve L402 request: up to {max_sats} sats (${result.amount_usd:.2f}) for {_redact_url_for_display(url)}")

        # Ambient payment intent: the durable receipt is written by the wallet-seam
        # decorator (ReceiptRecordingWallet) the moment the invoice is paid inside
        # l402_client.fetch — this scope only enriches it (redacted endpoint +
        # policy) and carries back the honest receipt_written signal. The tool
        # itself writes nothing, so an L402 payment produces exactly ONE receipt.
        receipt_scope = PaymentReceiptScope(
            "l402", context=_redact_url_for_display(url), policy=payment_policy
        )
        with receipt_scope:
            fetched = await l402_client.fetch(
                url=url,
                method=method,
                headers=headers,
                body=body,
                max_sats=max_sats,
            )
        response_text, amount_paid, payment_receipt = fetched
        # Set only when the payment went over x402 (PAYMENT-REQUIRED); L402/MPP results are
        # plain tuples, so their output below is unchanged.
        x402_details = getattr(fetched, "x402", None)

        # PASSIVE: the client (l402_client.fetch) already recorded the spend + payment
        # history + cooldown EXACTLY ONCE. The tool must NOT record any of that again — it
        # only READS (never writes) the session totals for display.
        session_info = None
        if amount_paid is not None:
            if budget_service:
                logger.info(f"Paid {amount_paid} sats for L402 access to {_redact_url_for_display(url)}")

                # Read (do not write) the updated session info for display. Decoration only:
                # the payment already happened, so a failure here drops the session block,
                # never the paid result.
                try:
                    status = budget_service.get_status()
                    session_info = {
                        "spentSats": status["session"]["spentSats"],
                        "spentUsd": status["session"]["spentUsd"],
                        "remainingUsd": status["session"]["remainingUsd"],
                        "requestCount": status["session"]["requestCount"],
                    }
                except Exception as e:
                    logger.warning("Session totals omitted from a paid result: %s", type(e).__name__)

        # Format response
        result = {
            "success": True,
            "url": url,
            "method": method,
            "paid_sats": amount_paid,
            "response": response_text[:5000] if len(response_text) > 5000 else response_text,
        }

        if amount_paid:
            result["message"] = f"Paid {amount_paid} sats for access"
            result["receipt_written"] = receipt_scope.receipt_written or False

        # Draft-00 Payment-Receipt from the server, when present (payment hash only —
        # never the preimage). None for legacy/L402 endpoints.
        result["paymentReceipt"] = payment_receipt

        if x402_details is not None:
            # x402 over Lightning: which protocol paid, plus the seller's settlement
            # response (PAYMENT-RESPONSE; its transaction is the payment hash).
            result["protocol"] = "x402"
            result["scheme"] = x402_details.get("scheme")
            result["network"] = x402_details.get("network")
            result["paymentResponse"] = x402_details.get("paymentResponse")

        if session_info:
            result["session"] = session_info

        return json.dumps(result, indent=2)

    except Exception as e:
        logger.exception(f"Error accessing {_redact_url_for_display(url)}")

        # Paid-but-retry-failed (a 3xx redirect OR an error such as HTTP 500): the invoice
        # settled inside l402_client.fetch, which ALREADY recorded the spend + cooldown once
        # AND wrote the durable receipt at the wallet seam before raising. The tool is
        # PASSIVE — it records nothing; it only surfaces the settled amount + token and the
        # honest receipt signal: None = nothing was paid, True/False = money moved and the
        # receipt did/didn't land.
        amount_paid = getattr(e, "amount_paid", None)
        l402_token = getattr(e, "l402_token", None)

        error_result = {
            "success": False,
            "url": url,
            "method": method,
            "error": sanitize_error(str(e)),
            "receipt_written": receipt_scope.receipt_written if receipt_scope else None,
        }

        # Unfollowed 3xx redirect (follow_redirects=False): surface the target as an
        # actionable next URL so the agent can re-call, instead of a cryptic HTTP error.
        # We never follow it (header-leak / L402 host-change reasons). Parity with .NET's
        # redirect_location field.
        if isinstance(e, L402RedirectError):
            error_result["redirect_location"] = e.location

        # Paid-but-not-2xx (redirect OR error): surface the paid amount + credential + an
        # explicit "already paid, do NOT re-pay" message so the agent retries the target WITH
        # the token instead of paying a second time (parity with .NET). This covers BOTH a
        # paid-retry redirect and a paid-retry error (e.g. HTTP 500) — never a "verify the
        # URL" / not-paid result for a settlement whose invoice was paid.
        if amount_paid:
            error_result["alreadyPaid"] = True
            # Money moved — the signal must be a definite boolean, never null.
            error_result["receipt_written"] = (
                (receipt_scope.receipt_written if receipt_scope else None) or False
            )
            error_result["payment"] = {
                "paid": True,
                "amountSats": amount_paid,
                "l402Token": l402_token,
            }
            x402_details = getattr(e, "x402", None) if getattr(e, "protocol", None) == "x402" else None
            if x402_details is not None:
                # x402: the token is the PAYMENT-SIGNATURE header value, not an
                # Authorization credential — say exactly how to reuse it.
                error_result["payment"].update({
                    "protocol": "x402",
                    "scheme": x402_details.get("scheme"),
                    "network": x402_details.get("network"),
                    "paymentHeader": x402_details.get("paymentHeader"),
                })
                if x402_details.get("paymentResponse") is not None:
                    error_result["paymentResponse"] = x402_details["paymentResponse"]
                if isinstance(e, L402RedirectError):
                    # The credential is bound to the original request: never point it at the
                    # redirect target.
                    error_result["message"] = (
                        f"Payment succeeded ({amount_paid} sats) over x402, but the resource redirected "
                        f"to {e.location} after payment. You have ALREADY PAID — do NOT pay again. The "
                        "PAYMENT-SIGNATURE credential (l402Token above) is valid only for the original "
                        "URL, not for the redirect target; contact the seller with it."
                    )
                else:
                    error_result["message"] = (
                        f"Payment succeeded ({amount_paid} sats) over x402, but the paid request did not "
                        "complete. You have ALREADY PAID — do NOT pay again. Retry the endpoint with the "
                        "same method, URL, headers and body, adding the header PAYMENT-SIGNATURE set to "
                        "the l402Token value above."
                    )
            elif isinstance(e, L402RedirectError):
                error_result["message"] = (
                    f"Payment succeeded ({amount_paid} sats). The resource redirected to {e.location}. "
                    "You have ALREADY PAID — do NOT pay again. Retry the redirect target with the l402Token above."
                )
            else:
                error_result["message"] = (
                    f"Payment succeeded ({amount_paid} sats), but the endpoint returned an error on the "
                    "authorized retry. You have ALREADY PAID — do NOT pay again. Retry the endpoint with the "
                    "l402Token above."
                )

        return json.dumps(error_result, indent=2)


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
ACCESS_L402_RESOURCE_TOOL = Tool(
    name="access_l402_resource",
    description=(
        "Fetch a URL with GET or HEAD, automatically paying any L402 challenge and "
        "retrying. Read-only: other HTTP methods are refused. "
        "Returns the response plus what was paid."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "url": {"type": "string", "description": "URL to fetch"},
            "method": {
                "type": "string",
                "default": "GET",
                "enum": ["GET", "HEAD"],
                "description": "GET or HEAD only (paid HTTP is read-only)",
            },
            "headers": {
                "type": "object",
                "description": "Extra headers",
                "additionalProperties": {"type": "string"},
            },
            "body": {"type": "string", "description": "Optional request body (rarely needed)"},
            "max_sats": {
                "type": "integer",
                "description": "Max sats to pay",
                "default": 1000,
            },
            "confirmation_nonce": {
                "type": "string",
                "description": CONFIRMATION_NONCE_DESCRIPTION,
            },
        },
        "required": ["url"],
    },
)
