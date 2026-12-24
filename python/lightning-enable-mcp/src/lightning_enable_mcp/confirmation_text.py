"""Wording shared by every paying tool when a payment needs a confirmation code.

The budget service decides WHY a code is needed (``ApprovalCheckResult.confirmation_reason``);
the tools only word it. Mirrors the .NET ``ConfirmationText``; keep the two identical.
"""

from __future__ import annotations

from decimal import Decimal
from typing import Any, Optional

FIRST_PAYMENT = "first_payment"
ABOVE_THRESHOLD = "above_threshold"

FIRST_PAYMENT_CLAUSE = (
    "is the first payment of this session, which always needs confirmation "
    "(session.requireApprovalForFirstPayment)"
)
ABOVE_THRESHOLD_CLAUSE = "is above the auto-approve threshold"


def confirmation_reason(approval: Any) -> str:
    """``first_payment`` or ``above_threshold`` (the default when the budget gave none)."""
    reason: Optional[str] = getattr(approval, "confirmation_reason", None)
    return FIRST_PAYMENT if reason == FIRST_PAYMENT else ABOVE_THRESHOLD


def usd_text(amount_usd: Any) -> str:
    """A dollar figure for a confirmation message: never "$0.00" for a payment under a cent."""
    amount = Decimal(str(amount_usd))
    if amount < Decimal("0.01"):
        return "under $0.01"
    return f"${amount:,.2f}"


def up_to_usd_text(amount_usd: Any) -> str:
    """``up to $5.00``, or ``under $0.01`` (never "up to under ...")."""
    text = usd_text(amount_usd)
    return text if text.startswith("under") else f"up to {text}"


def reason_clause(reason: str) -> str:
    """The predicate naming why: ``... is the first payment of this session, ...`` or
    ``... is above the auto-approve threshold``."""
    return FIRST_PAYMENT_CLAUSE if reason == FIRST_PAYMENT else ABOVE_THRESHOLD_CLAUSE


def console_reason(reason: str) -> str:
    """The suffix for the operator's console line."""
    if reason == FIRST_PAYMENT:
        return (
            "first payment of this session, which always needs confirmation "
            "(session.requireApprovalForFirstPayment)"
        )
    return "above the auto-approve threshold"
