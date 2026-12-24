"""
Pay L402 Challenge Tool

Manually pay an L402 invoice and get the authorization token.
"""

import asyncio
import json
import logging
from typing import TYPE_CHECKING, Optional

from bolt11 import decode as decode_bolt11
from mcp.types import Tool

from ..confirmation_channel import ConfirmationRequest
from ..l402_client import L402Error, parse_payment_challenge
from ..operation_ledger import (
    LedgerReadError,
    LedgerWriteError,
    ledger_refusal,
    ledger_unreadable_refusal,
)
from ..receipt_seam import PaymentReceiptScope, policy_label
from ..wallet_errors import PaymentPendingError, PaymentProofUnavailableError
from . import sanitize_error
from .consolidated import CONFIRMATION_NONCE_DESCRIPTION

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..nwc_wallet import NWCWallet
    from ..payment_history_service import PaymentHistoryService

logger = logging.getLogger("lightning-enable-mcp.tools.pay")


async def pay_l402_challenge(
    invoice: str,
    macaroon: str | None = None,
    max_sats: int = 1000,
    confirmation_nonce: "Optional[str]" = None,
    challenge_header: "Optional[str]" = None,
    wallet: "NWCWallet | None" = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
) -> str:
    """
    Manually pay an L402 or MPP invoice and receive the authorization token.

    This is useful when you want to handle the L402/MPP flow yourself rather than
    using access_l402_resource which does it automatically.

    When macaroon is provided, uses L402 protocol.
    When macaroon is omitted, uses MPP (Machine Payments Protocol) — preimage only.
    When challenge_header carries a modern (draft-00) Payment challenge, the invoice
    inside it is paid and a single-use Payment credential is returned.

    Args:
        invoice: BOLT11 Lightning invoice string (optional when challenge_header is given)
        macaroon: Base64-encoded macaroon from the L402 challenge (optional; omit for MPP mode)
        max_sats: Maximum satoshis allowed for this payment
        confirmation_nonce: The code the human read from the server console (for payments above
            the auto-approve threshold). Omit on the first call to request one.
        challenge_header: Raw WWW-Authenticate value of a Payment-scheme challenge
        wallet: NWC wallet instance
        budget_service: BudgetService for multi-tier approval + out-of-band confirmation
        payment_history_service: PaymentHistoryService for the session audit trail

    Returns:
        JSON with L402/MPP token or error message
    """
    if not wallet:
        return json.dumps(
            {"success": False, "error": "Wallet not initialized. Check NWC connection."}
        )

    # Normalize macaroon: strip whitespace and treat empty/whitespace-only as None
    if macaroon is not None:
        macaroon = macaroon.strip()
        if not macaroon:
            macaroon = None

    # Payment-scheme challenge handed in raw: parse it, take the invoice from inside
    # it, and (for modern draft-00) return a single-use Payment credential.
    payment_challenge = None
    if challenge_header and challenge_header.strip():
        try:
            payment_challenge = parse_payment_challenge(challenge_header)
        except L402Error as e:
            return json.dumps({
                "success": False,
                "error": f"Could not parse challenge_header as a Payment challenge: {e}",
            })
        if macaroon is not None:
            return json.dumps({
                "success": False,
                "error": (
                    "challenge_header is for Payment-scheme (MPP) challenges — a macaroon "
                    "does not apply. For L402, pass invoice + macaroon instead."
                ),
            })
        if invoice and invoice.strip() and invoice.strip().lower() != payment_challenge.invoice.lower():
            return json.dumps({
                "success": False,
                "error": (
                    "The invoice argument does not match the invoice inside challenge_header "
                    "— refusing to pay. Omit invoice or pass the one from the challenge."
                ),
            })
        if payment_challenge.is_modern and payment_challenge.is_expired():
            return json.dumps({
                "success": False,
                "error": (
                    f"Payment challenge expired at {payment_challenge.expires} — refusing to "
                    "pay. Request a fresh challenge from the endpoint."
                ),
            })
        invoice = payment_challenge.invoice

    if not invoice:
        return json.dumps({
            "success": False,
            "error": "Invoice is required (pass invoice, or challenge_header for a Payment-scheme challenge)",
        })

    # Normalize invoice: strip whitespace/newlines that could cause decode or payment failures
    invoice = invoice.strip()

    is_mpp = macaroon is None

    # Budget policy label for the durable receipt; set once the budget check runs.
    payment_policy = None
    # Declared outside the try so the generic handler can report the receipt signal.
    receipt_scope = None
    # Atomic spend-reservation handle. Set once we're about to pay; committed on
    # settle/pending, released on a proven hard failure or a pre-payment exception.
    reservation_id = None

    try:
        # Parse invoice to get amount
        decoded = decode_bolt11(invoice)
        amount_msat = None
        amount_sats = None

        if hasattr(decoded, "amount_msat") and decoded.amount_msat:
            amount_msat = decoded.amount_msat
            amount_sats = -(-amount_msat // 1000)  # ceil division: sub-sat amounts round up to 1
        elif hasattr(decoded, "amount") and decoded.amount:
            amount_sats = decoded.amount

        # Reject no-amount invoices (security: could bypass budget checks)
        if amount_sats is None or amount_sats <= 0:
            return json.dumps(
                {
                    "success": False,
                    "error": "Invoice has no amount specified. For security, only invoices with explicit amounts are supported.",
                }
            )

        # Check against max_sats
        if amount_sats > max_sats:
            return json.dumps(
                {
                    "success": False,
                    "error": f"Invoice amount {amount_sats} sats exceeds maximum {max_sats} sats",
                    "amount_sats": amount_sats,
                }
            )

        # Modern draft-00 sanity check: the declared amount must agree with the invoice.
        if (
            payment_challenge is not None
            and payment_challenge.is_modern
            and payment_challenge.amount is not None
            and payment_challenge.amount.isdigit()
            and int(payment_challenge.amount) != amount_sats
        ):
            return json.dumps({
                "success": False,
                "error": (
                    f"Payment challenge declares {int(payment_challenge.amount)} sats but the "
                    f"invoice is for {amount_sats} sats — refusing to pay an inconsistent challenge."
                ),
            })

        # Budget approval + OUT-OF-BAND confirmation (BudgetService path). Above the
        # auto-approve threshold the code is printed to the server console (stderr) only —
        # never in the result — so the human, not the model, must read it and relay it back.
        if budget_service:
            from ..config import ApprovalLevel
            approval = await budget_service.check_approval_level(amount_sats)
            payment_policy = policy_label(approval.level)
            if approval.level == ApprovalLevel.DENY:
                return json.dumps({
                    "success": False,
                    "error": f"Payment denied by budget policy: {approval.denial_reason}",
                    "amount_sats": amount_sats,
                })
            if approval.requires_confirmation:
                inv_prefix = invoice[:30] + "..."
                if confirmation_nonce:
                    confirmation = budget_service.validate_and_consume_confirmation(
                        confirmation_nonce.strip().upper(), amount_sats, "pay_l402_challenge", invoice
                    )
                    if confirmation is None:
                        return json.dumps({
                            "success": False,
                            "error": (
                                "Confirmation code is invalid, expired, already used, or does not match THIS "
                                "payment's amount, tool, and invoice. Codes are bound to the exact amount, tool, "
                                "and destination approved — a code cannot be redirected to a different invoice."
                            ),
                            "message": (
                                "Ask the human operator for the code shown in the server console, then call "
                                "pay_l402_challenge again with confirmation_nonce set to it."
                            ),
                        })
                    # Human-relayed code validated (amount + tool + invoice bound) — fall through and pay.
                else:
                    # OUT-OF-BAND CONFIRMATION: the code goes to the human on the CONFIGURED
                    # approval channel (stderr locally; webhook/file/refuse when hosted) and
                    # never into this result, so an injected agent can't self-approve.
                    from ..confirmation_text import (
                        confirmation_reason,
                        console_reason,
                        reason_clause,
                        usd_text,
                    )

                    reason = confirmation_reason(approval)
                    dispatch = await budget_service.request_confirmation(
                        ConfirmationRequest(
                            amount_sats=amount_sats,
                            amount_usd=approval.amount_usd,
                            tool_name="pay_l402_challenge",
                            description=inv_prefix,
                            destination=invoice,
                            title="L402 CHALLENGE PAYMENT CONFIRMATION REQUIRED",
                            summary=(
                                f"pay_l402_challenge — {usd_text(approval.amount_usd)} ({amount_sats:,} sats), "
                                f"invoice {inv_prefix} — {console_reason(reason)}"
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
                                "The payment was REFUSED, not queued for approval — no human can be asked "
                                "for a code on this server. Retrying will not help until the operator "
                                "changes the configuration."
                            ),
                            "amount": {"sats": amount_sats, "usd": float(approval.amount_usd)},
                        })
                    return json.dumps({
                        "success": False,
                        "requiresConfirmation": True,
                        "confirmationChannel": dispatch.channel_name,
                        "confirmationReason": reason,
                        "error": "L402 challenge payment requires human confirmation",
                        "message": (
                            f"This payment of {usd_text(approval.amount_usd)} ({amount_sats:,} sats) "
                            f"{reason_clause(reason)}. A confirmation code was {dispatch.operator_hint} "
                            "— visible to the human operator, NOT to you. Ask the human to read that code and "
                            "give it to you."
                        ),
                        "howToConfirm": (
                            "Ask the human operator for the confirmation code, then "
                            'call pay_l402_challenge(invoice="...", confirmation_nonce="<code-from-human>").'
                        ),
                        "amount": {"sats": amount_sats, "usd": float(approval.amount_usd)},
                        "expiresInSeconds": dispatch.expires_in_seconds,
                    })

            # Atomically reserve against the session cap BEFORE paying — closes the
            # check-then-pay race so two concurrent payments can't both pass against the same
            # balance. Committed on settle/pending, released on a proven hard failure.
            reservation = await budget_service.try_reserve(amount_sats)
            if not reservation.success:
                return json.dumps({
                    "success": False,
                    "error": f"Payment denied by budget policy: {reservation.denial_reason}",
                    "amount_sats": amount_sats,
                })
            reservation_id = reservation.reservation_id

        # Pay the invoice
        protocol = "MPP" if is_mpp else "L402"
        logger.info(f"Paying {protocol} invoice for {amount_sats} sats")
        # Ambient payment intent for the wallet-seam receipt writer. "manual_payment"
        # matches what this flow has always recorded in payment history — the
        # challenge was handed to the tool directly, so no endpoint URL exists.
        receipt_scope = PaymentReceiptScope("l402", context="manual_payment", policy=payment_policy)
        try:
            with receipt_scope:
                preimage = await wallet.pay_invoice(invoice)
        except PaymentProofUnavailableError as e:
            # No preimage exists (the wallet never returns them, or the payment
            # hasn't settled), so there is no way to authenticate — but the funds
            # have left (or are leaving) the wallet. Commit the reservation as spend
            # rather than silently losing it, then report the truth: paid, unusable.
            if budget_service and reservation_id:
                budget_service.commit_reservation(reservation_id, amount_sats)
                budget_service.record_payment_time()
            if payment_history_service and amount_sats:
                payment_history_service.record_payment(
                    url=f"manual_{protocol.lower()}_payment",
                    amount_sats=amount_sats,
                    status="pending" if isinstance(e, PaymentPendingError) else "paid_no_preimage",
                    invoice=invoice,
                )
            pending = isinstance(e, PaymentPendingError)
            return json.dumps({
                "success": False,
                "status": "pending" if pending else "paid_no_preimage",
                "trackingId": e.tracking_id,
                "receipt_written": receipt_scope.receipt_written or False,
                "error": (
                    f"{protocol} payment has not settled yet — it may still succeed or fail."
                    if pending else
                    f"{protocol} payment settled but {e.provider} returned no preimage, so it "
                    f"cannot authenticate. {protocol} requires a preimage as proof of payment."
                ),
                "message": (
                    "Do NOT retry — the funds have left your wallet. Check the payment status "
                    "with the provider using the tracking ID."
                    if pending else
                    f"The funds have left your wallet, but {e.provider} cannot prove the payment. "
                    "Use an NWC or LND wallet for L402/MPP support."
                ),
                "amount_sats": amount_sats,
            }, indent=2)

        # A falsy preimage means the payment did NOT settle. Do not record spend/history
        # or return a success response with an invalid Authorization header.
        if not preimage:
            # Hard failure — no funds moved, so release the reservation and free its budget.
            if budget_service and reservation_id:
                budget_service.release_reservation(reservation_id)
            return json.dumps({
                "success": False,
                "error": f"{protocol} payment failed — the wallet returned no preimage.",
                "amount_sats": amount_sats,
                # null: no money provably moved, so nothing was receipted.
                "receipt_written": receipt_scope.receipt_written,
            })

        # Record payment — the money moved, so commit the reservation as spend.
        if budget_service and reservation_id:
            budget_service.commit_reservation(reservation_id, amount_sats)
            budget_service.record_payment_time()

        # Audit trail (separate from limits). Preimage is NEVER stored. A recorder failure
        # must not turn the paid result into an error (the outer handler would release the
        # committed reservation and hide the token).
        if payment_history_service and amount_sats:
            try:
                payment_history_service.record_payment(
                    url=f"manual_{protocol.lower()}_payment",
                    amount_sats=amount_sats,
                    status="success",
                    invoice=invoice,
                )
            except Exception as e:
                logger.warning("Could not record a paid challenge in session history: %s", type(e).__name__)

        # Construct authorization header based on protocol
        modern = payment_challenge is not None and payment_challenge.is_modern
        if modern:
            # Modern draft-00: single-use credential (byte-exact challenge echo +
            # lowercase preimage). Never cache or replay it.
            credential = payment_challenge.build_modern_credential(preimage)
            authorization_header = f"Payment {credential}"
        elif is_mpp:
            authorization_header = f'Payment method="lightning", preimage="{preimage}"'
        else:
            l402_token = f"{macaroon}:{preimage}"
            authorization_header = f"L402 {l402_token}"

        result = {
            "success": True,
            "preimage": preimage,
            "amount_sats": amount_sats,
            "protocol": protocol,
            "receipt_written": receipt_scope.receipt_written or False,
            "usage": {
                "headerName": "Authorization",
                "headerValue": authorization_header,
                "protocol": protocol,
                "description": (
                    "Single-use Payment credential — use it once on the retry to the same "
                    "endpoint, then request a fresh challenge for any further calls"
                    if modern else
                    "Include this header in subsequent requests to the same endpoint"
                ),
            },
            "message": (
                f"Payment successful ({protocol}). Use the authorization header value "
                f"to access the protected resource."
            ),
        }

        # Include token and authorization_header for backward compatibility across protocols
        if modern:
            # For modern draft-00, the token is the single-use credential.
            result["token"] = credential
            result["singleUse"] = True
        elif is_mpp:
            # For MPP, the token is just the preimage
            result["token"] = preimage
        else:
            # For L402, preserve existing macaroon:preimage token format
            result["token"] = f"{macaroon}:{preimage}"

        # Always include the full authorization header
        result["authorization_header"] = authorization_header

        return json.dumps(result, indent=2)

    except asyncio.CancelledError:
        # CancelledError is a BaseException, so the `except Exception` below never sees it —
        # a cancelled/timed-out payment would otherwise strand the reservation. Release it
        # (same guard + call as the Exception branch), then re-raise untouched. No other
        # Exception-branch bookkeeping (no error wrapping / receipt reporting).
        if budget_service and reservation_id:
            budget_service.release_reservation(reservation_id)
        raise

    except LedgerWriteError as e:
        # The 'submitted' record could not be written, so the wallet was not asked.
        if budget_service and reservation_id:
            budget_service.release_reservation(reservation_id)
        return json.dumps(ledger_refusal(e))

    except LedgerReadError as e:
        # The ledger could not be read, so the wallet was not asked (operationLedger.read).
        if budget_service and reservation_id:
            budget_service.release_reservation(reservation_id)
        return json.dumps(ledger_unreadable_refusal(e))

    except Exception as e:
        logger.exception("Error paying L402/MPP challenge")
        # Release the reservation so a failed attempt doesn't strand budget (funds-moved
        # ambiguity after wallet-accept is resolved later by the durable operation ledger;
        # here we preserve the prior behavior of recording no spend on exception).
        if budget_service and reservation_id:
            budget_service.release_reservation(reservation_id)
        # null = nothing was paid; true/false = money moved (the wallet can raise
        # after settlement) and the durable receipt did/didn't land.
        return json.dumps({
            "success": False,
            "receipt_written": receipt_scope.receipt_written if receipt_scope else None,
            "error": sanitize_error(str(e)),
        })


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
PAY_L402_CHALLENGE_TOOL = Tool(
    name="pay_l402_challenge",
    description=(
        "Pay an L402 or MPP invoice yourself and get the authorization token. Omit "
        "macaroon for MPP; pass challenge_header for a draft-00 Payment challenge."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "invoice": {
                "type": "string",
                "description": "BOLT11 invoice. Optional if challenge_header carries one.",
            },
            "macaroon": {
                "type": ["string", "null"],
                "description": "Base64 macaroon from the challenge. Omit for MPP.",
            },
            "max_sats": {
                "type": "integer",
                "description": "Max sats to pay",
                "default": 1000,
            },
            "confirmation_nonce": {
                "type": "string",
                "description": CONFIRMATION_NONCE_DESCRIPTION,
            },
            "challenge_header": {
                "type": "string",
                "description": "Raw WWW-Authenticate value of a 'Payment' challenge; draft-00 yields a single-use credential.",
            },
        },
        "required": [],
    },
)
