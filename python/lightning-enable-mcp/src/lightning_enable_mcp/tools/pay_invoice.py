"""
Pay Invoice Tool

Pay a Lightning invoice directly and get the preimage as proof of payment.
Uses the new BudgetService with multi-tier approval logic.
"""

import asyncio
import json
import logging
from typing import TYPE_CHECKING, Optional, Union

if TYPE_CHECKING:
    from ..budget_service import BudgetService
    from ..nwc_wallet import NWCWallet
    from ..opennode_wallet import OpenNodeWallet
    from ..payment_history_service import PaymentHistoryService

from bolt11 import decode as decode_bolt11
from mcp.types import Tool

from ..config import ApprovalLevel
from ..confirmation_channel import ConfirmationRequest
from ..receipt_seam import PaymentReceiptScope, policy_label
from ..idempotent_wallet import DuplicateSubmissionError
from ..operation_ledger import (
    LedgerReadError,
    LedgerWriteError,
    ledger_refusal,
    ledger_unreadable_refusal,
)
from ..wallet_errors import PaymentPendingError, PreimageUnavailableError
from ..wallet_messages import WALLET_NOT_CONFIGURED_FOR_PAYMENT
from . import sanitize_error
from .consolidated import CONFIRMATION_NONCE_DESCRIPTION

logger = logging.getLogger("lightning-enable-mcp.tools.pay_invoice")


async def pay_invoice(
    invoice: str,
    max_sats: int = 1000,
    confirmation_nonce: "Optional[str]" = None,
    wallet: "Union[NWCWallet, OpenNodeWallet, None]" = None,
    budget_service: "BudgetService | None" = None,
    payment_history_service: "PaymentHistoryService | None" = None,
) -> str:
    """
    Pay a Lightning invoice directly and get the preimage as proof of payment.

    This tool allows direct payment of any BOLT11 Lightning invoice without
    the L402 protocol overhead. Useful for tipping, donations, or paying
    for services that accept Lightning directly.

    Payments above the auto-approve threshold require OUT-OF-BAND confirmation: the
    server prints a code to its console/stderr (the human operator sees it; the model
    does not), and you must ask the human for that code and pass it as confirmation_nonce.
    The code is never returned in a tool result, so a prompt-injected agent cannot
    self-approve.

    Args:
        invoice: BOLT11 Lightning invoice string to pay
        max_sats: Maximum satoshis allowed to pay. Defaults to 1000
        confirmation_nonce: The code the human read from the server console (for payments
            above the auto-approve threshold). Omit on the first call to request one.
        wallet: Wallet instance (NWC or OpenNode)
        budget_service: BudgetService for multi-tier approval logic
        payment_history_service: PaymentHistoryService for the session audit trail

    Returns:
        JSON with payment result including preimage or error message
    """
    # Validate invoice is provided
    if not invoice or not invoice.strip():
        return json.dumps({
            "success": False,
            "error": "Invoice is required"
        })

    if not wallet:
        return json.dumps({
            "success": False,
            "error": WALLET_NOT_CONFIGURED_FOR_PAYMENT
        })

    # Budget policy label for the durable receipt; set once the budget check runs.
    payment_policy = None
    # Declared outside the try so the generic handler can report the receipt signal.
    receipt_scope = None
    # Atomic spend-reservation handle. Set once we're about to pay; committed on
    # settle/pending, released on a proven hard failure or a pre-payment exception.
    reservation_id = None

    try:
        # Normalize invoice to lowercase
        normalized_invoice = invoice.strip().lower()

        # Basic validation - must be a BOLT11 invoice
        if not normalized_invoice.startswith("lnbc") and not normalized_invoice.startswith("lntb"):
            return json.dumps({
                "success": False,
                "error": "Invalid invoice format. Must be a BOLT11 invoice starting with 'lnbc' (mainnet) or 'lntb' (testnet)"
            })

        # Decode the ACTUAL amount encoded in the invoice and enforce the budget against
        # IT, not max_sats. The wallet pays the encoded amount, so checking only max_sats
        # would let a tiny cap auto-approve a large payment (budget bypass + mis-counted
        # spend). Mirrors pay_l402_challenge and the .NET PayInvoiceTool.
        try:
            decoded = decode_bolt11(normalized_invoice)
        except Exception:
            return json.dumps({
                "success": False,
                "error": "Could not decode the BOLT11 invoice."
            })

        amount_sats = None
        if getattr(decoded, "amount_msat", None):
            amount_sats = -(-decoded.amount_msat // 1000)  # ceil; sub-sat rounds up to 1
        elif getattr(decoded, "amount", None):
            amount_sats = decoded.amount

        if amount_sats is None or amount_sats <= 0:
            return json.dumps({
                "success": False,
                "error": "Invoice has no amount specified. For security, only invoices with an explicit amount are supported."
            })

        if amount_sats > max_sats:
            return json.dumps({
                "success": False,
                "error": f"Invoice amount {amount_sats:,} sats exceeds the maximum {max_sats:,} sats you allowed.",
                "amount_sats": amount_sats,
            })

        # BudgetService is the single source of truth for spending limits + the
        # out-of-band confirmation flow.
        if budget_service:
            # Check approval level against the DECODED invoice amount (what will be paid)
            result = await budget_service.check_approval_level(amount_sats)
            payment_policy = policy_label(result.level)

            if result.level == ApprovalLevel.DENY:
                return json.dumps({
                    "success": False,
                    "error": "Payment denied by budget policy",
                    "denialReason": result.denial_reason,
                    "budget": {
                        "requestedSats": amount_sats,
                        "requestedUsd": float(result.amount_usd),
                        "remainingSessionUsd": float(result.remaining_session_budget_usd),
                    },
                    "note": "Edit ~/.lightning-enable/config.json to change limits."
                })

            # OUT-OF-BAND confirmation for above-threshold payments. The code is printed to
            # the server console (stderr) ONLY — never in this result — so the human operator
            # (not the model) must read it and relay it back. This is what stops a
            # prompt-injected agent from reading its own code and self-approving.
            if result.requires_confirmation:
                if confirmation_nonce:
                    confirmation = budget_service.validate_and_consume_confirmation(
                        confirmation_nonce.strip().upper(), amount_sats, "pay_invoice", normalized_invoice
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
                                "pay_invoice again with confirmation_nonce set to it."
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

                    reason = confirmation_reason(result)
                    dispatch = await budget_service.request_confirmation(
                        ConfirmationRequest(
                            amount_sats=amount_sats,
                            amount_usd=result.amount_usd,
                            tool_name="pay_invoice",
                            description=normalized_invoice[:30] + "...",
                            destination=normalized_invoice,
                            title="PAYMENT CONFIRMATION REQUIRED",
                            summary=(
                                f"pay_invoice — {usd_text(result.amount_usd)} ({amount_sats:,} sats), "
                                f"invoice {normalized_invoice[:30]}... — {console_reason(reason)}"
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
                            "amount": {"sats": amount_sats, "usd": float(result.amount_usd)},
                        })
                    return json.dumps({
                        "success": False,
                        "requiresConfirmation": True,
                        "confirmationChannel": dispatch.channel_name,
                        "approvalLevel": result.level.value,
                        "confirmationReason": reason,
                        "error": "Payment requires human confirmation",
                        "message": (
                            f"This payment of {usd_text(result.amount_usd)} ({amount_sats:,} sats) "
                            f"{reason_clause(reason)}. A confirmation code was {dispatch.operator_hint} "
                            "— visible to the human operator, NOT to you. Ask the human to read that code and "
                            "give it to you."
                        ),
                        "howToConfirm": (
                            "Ask the human operator for the confirmation code, then "
                            'call pay_invoice(invoice="...", confirmation_nonce="<code-from-human>").'
                        ),
                        "amount": {"sats": amount_sats, "usd": float(result.amount_usd)},
                        "expiresInSeconds": dispatch.expires_in_seconds,
                        "budget": {"remainingSessionUsd": float(result.remaining_session_budget_usd)},
                    })

            # LOG_AND_APPROVE: Log for user awareness but proceed
            if result.level == ApprovalLevel.LOG_AND_APPROVE:
                logger.info(f"Log-and-approve payment: {amount_sats} sats (${result.amount_usd:.2f})")

            # Atomically reserve the amount against the session cap BEFORE calling the wallet.
            # This closes the check-then-pay race: a second concurrent payment sees this
            # reservation and is denied here instead of passing its own check against the same
            # pre-payment balance. Committed on settle/pending, released on a proven failure.
            reservation = await budget_service.try_reserve(amount_sats)
            if not reservation.success:
                return json.dumps({
                    "success": False,
                    "error": "Payment denied by budget policy",
                    "denialReason": reservation.denial_reason,
                    "budget": {
                        "requestedSats": amount_sats,
                        "requestedUsd": float(result.amount_usd),
                        "remainingSessionUsd": float(result.remaining_session_budget_usd),
                    },
                    "note": "Edit ~/.lightning-enable/config.json to change limits.",
                })
            reservation_id = reservation.reservation_id

        # Pay the invoice.
        #
        # Two non-failure outcomes have no preimage and must NOT be flattened into
        # either "success" or "failure" — both would misinform the agent, and one of
        # them (reporting a settled payment as failed) invites a double-spend retry.
        logger.info(f"Paying invoice: {normalized_invoice[:30]}...")
        # Ambient payment intent: the durable receipts.jsonl line is written by the
        # wallet-seam decorator (ReceiptRecordingWallet) when the payment settles or
        # commits; this scope enriches it (policy) and carries back the honest
        # receipt_written signal for the tool result.
        receipt_scope = PaymentReceiptScope("invoice", policy=payment_policy)
        try:
            with receipt_scope:
                preimage = await wallet.pay_invoice(normalized_invoice)
        except PaymentPendingError as e:
            # In flight, may still fail. Count it against the budget anyway (the
            # funds are committed; not counting them would let an agent retry past
            # its limit), but never claim the payment succeeded. Commit the reservation
            # (do NOT release — an accepted payment that may still settle keeps consuming budget).
            if budget_service and reservation_id:
                budget_service.commit_reservation(reservation_id, amount_sats)
                budget_service.record_payment_time()
            if payment_history_service:
                payment_history_service.record_payment(
                    url="direct-invoice",
                    amount_sats=amount_sats,
                    status="pending",
                    invoice=normalized_invoice,
                )
            return json.dumps({
                "success": False,
                "status": "pending",
                "trackingId": e.tracking_id,
                "receipt_written": receipt_scope.receipt_written or False,
                "error": "Payment has not settled yet — it may still succeed or fail.",
                "message": (
                    f"{e.provider} accepted the payment but has not settled it. Do NOT treat this "
                    "as paid and do NOT retry it — retrying may pay twice. Check the payment's "
                    "status with the provider using the tracking ID."
                ),
                "amount": {"sats": amount_sats},
            }, indent=2)
        except PreimageUnavailableError as e:
            # Settled: the money is GONE, so record the spend by committing the reservation.
            # But there is no preimage, so no L402 proof — say so plainly instead of
            # inventing one.
            if budget_service and reservation_id:
                budget_service.commit_reservation(reservation_id, amount_sats)
                budget_service.record_payment_time()
            if payment_history_service:
                payment_history_service.record_payment(
                    url="direct-invoice",
                    amount_sats=amount_sats,
                    status="success",
                    invoice=normalized_invoice,
                )
            return json.dumps({
                "success": True,
                "preimage": None,
                "trackingId": e.tracking_id,
                "receipt_written": receipt_scope.receipt_written or False,
                "message": "Payment successful",
                "warning": (
                    f"{e.provider} does not return a preimage for this payment, so there is NO "
                    "proof of payment: L402/MPP verification will not work and this payment "
                    "cannot be used to authenticate. Use an NWC or LND wallet for L402 support."
                ),
                "amount": {"sats": amount_sats},
                "invoice": {
                    "paid": normalized_invoice[:30] + "..." if len(normalized_invoice) > 30 else normalized_invoice
                },
            }, indent=2)

        if not preimage:
            # Hard failure — the wallet proves no funds moved, so release the reservation
            # and free the budget it was holding.
            if budget_service and reservation_id:
                budget_service.release_reservation(reservation_id)
            # Record failed payment (preimage is never stored in history).
            if payment_history_service:
                payment_history_service.record_payment(
                    url="direct-invoice",
                    amount_sats=amount_sats,
                    status="failed",
                    invoice=normalized_invoice,
                )
            return json.dumps({
                "success": False,
                # null: no money provably moved, so nothing was receipted.
                "receipt_written": receipt_scope.receipt_written,
                "error": "Payment failed - no preimage returned"
            })

        # Record the payment — the money moved, so commit the reservation as spend.
        session_info = None
        if budget_service and reservation_id:
            budget_service.commit_reservation(reservation_id, amount_sats)
            budget_service.record_payment_time()

            # Get updated session info. Decoration only: the invoice is paid, so a failure
            # here drops the session block, never the paid result.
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

        # Audit trail (separate from limits). Preimage is NEVER stored. A recorder failure
        # must not turn the paid result into an error (the outer handler would release the
        # committed reservation and report the payment as failed).
        if payment_history_service:
            try:
                payment_history_service.record_payment(
                    url="direct-invoice",
                    amount_sats=amount_sats,
                    status="success",
                    invoice=normalized_invoice,
                )
            except Exception as e:
                logger.warning("Could not record a paid invoice in session history: %s", type(e).__name__)

        # Return success with preimage
        response = {
            "success": True,
            "preimage": preimage,
            "receipt_written": receipt_scope.receipt_written or False,
            "message": "Payment successful",
            "invoice": {
                "paid": normalized_invoice[:30] + "..." if len(normalized_invoice) > 30 else normalized_invoice
            }
        }

        if session_info:
            response["session"] = session_info

        return json.dumps(response, indent=2)

    except asyncio.CancelledError:
        # CancelledError is a BaseException, so the `except Exception` below never sees it —
        # a cancelled/timed-out payment would otherwise strand the reservation and
        # over-restrict the session budget forever. Release it (same guard + call as the
        # Exception branch), then re-raise so the cancellation propagates untouched. Do NOT
        # record a failed payment or do the other Exception-branch bookkeeping.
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

    except DuplicateSubmissionError as e:
        # The operation ledger refused a re-pay of an invoice that may already have moved
        # funds. Nothing was sent, but the ORIGINAL attempt's budget stays committed, so do
        # not release anything here. Parity with .NET's ALREADY_SUBMITTED result.
        return json.dumps({
            "success": False,
            "errorCode": "ALREADY_SUBMITTED",
            "duplicate": True,
            "error": str(e),
            "receipt_written": False,
        })

    except Exception as e:
        logger.exception("Error paying invoice")

        # Release the reservation so a failed attempt doesn't strand budget. NOTE: an
        # exception raised AFTER the wallet accepted the payment is ambiguous — funds may
        # have moved. Releasing preserves the pre-existing behavior (the old code recorded
        # no spend on exception); the durable operation ledger is what resolves that later.
        if budget_service and reservation_id:
            budget_service.release_reservation(reservation_id)

        # Record failed payment (preimage is never stored in history).
        if payment_history_service:
            payment_history_service.record_payment(
                url="direct-invoice",
                amount_sats=0,
                status="failed",
                invoice=invoice,
            )

        # null = nothing was paid; true/false = money moved (the wallet can raise
        # after settlement) and the durable receipt did/didn't land.
        return json.dumps({
            "success": False,
            "receipt_written": receipt_scope.receipt_written if receipt_scope else None,
            "error": sanitize_error(str(e))
        })


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
PAY_INVOICE_TOOL = Tool(
    name="pay_invoice",
    description=(
        "Pay a BOLT11 Lightning invoice directly and get the preimage as proof."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "invoice": {"type": "string", "description": "BOLT11 invoice to pay"},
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
        "required": ["invoice"],
    },
)
