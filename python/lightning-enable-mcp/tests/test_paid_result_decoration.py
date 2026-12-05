"""After money has moved, display-only steps (session totals, audit history) must never turn
the paid result into an error. Parity with the .NET PaidResultSurvivesPriceOutageTests: a
failure there drops the decoration, never the payment, the token, or the content."""

import json
from decimal import Decimal
from unittest.mock import AsyncMock, MagicMock

import pytest

from lightning_enable_mcp.budget_service import SpendReservationResult
from lightning_enable_mcp.config import ApprovalLevel
from tests.x402_test_support import SPEC_PREIMAGE, encode_invoice

INVOICE = encode_invoice()  # 25 sats, valid BOLT11


def _budget(*, status_raises: bool):
    budget = MagicMock()
    approval = MagicMock()
    approval.level = ApprovalLevel.AUTO_APPROVE
    approval.requires_confirmation = False
    approval.amount_usd = Decimal("0.01")
    approval.denial_reason = None
    approval.remaining_session_budget_usd = Decimal("100.00")
    budget.check_approval_level = AsyncMock(return_value=approval)
    budget.try_reserve = AsyncMock(side_effect=lambda amt: SpendReservationResult.reserved("r-1", amt))
    budget.commit_reservation = MagicMock()
    budget.release_reservation = MagicMock()
    budget.record_payment_time = MagicMock()
    if status_raises:
        budget.get_status = MagicMock(side_effect=RuntimeError("price snapshot unavailable"))
    return budget


def _broken_history():
    history = MagicMock()
    history.record_payment = MagicMock(side_effect=RuntimeError("history store failed"))
    return history


@pytest.mark.asyncio
async def test_access_resource_paid_result_survives_status_failure():
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    client = AsyncMock()
    client.fetch = AsyncMock(return_value=("paid body", 25, None))
    out = json.loads(await access_l402_resource(
        url="https://api.example.com/data", l402_client=client, budget_service=_budget(status_raises=True),
    ))

    assert out["success"] is True
    assert out["paid_sats"] == 25
    assert out["response"] == "paid body"
    assert "session" not in out


@pytest.mark.asyncio
async def test_pay_invoice_paid_result_survives_status_and_history_failure():
    from lightning_enable_mcp.tools.pay_invoice import pay_invoice

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(return_value=SPEC_PREIMAGE)
    budget = _budget(status_raises=True)
    out = json.loads(await pay_invoice(
        invoice=INVOICE, wallet=wallet, budget_service=budget, payment_history_service=_broken_history(),
    ))

    assert out["success"] is True
    assert out["preimage"] == SPEC_PREIMAGE
    budget.commit_reservation.assert_called_once_with("r-1", 25)
    budget.release_reservation.assert_not_called()


@pytest.mark.asyncio
async def test_pay_challenge_paid_result_survives_history_failure():
    from lightning_enable_mcp.tools.pay_challenge import pay_l402_challenge

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(return_value=SPEC_PREIMAGE)
    budget = _budget(status_raises=False)
    out = json.loads(await pay_l402_challenge(
        invoice=INVOICE, macaroon="bWFj", wallet=wallet, budget_service=budget,
        payment_history_service=_broken_history(),
    ))

    assert out["success"] is True
    assert out["token"] == f"bWFj:{SPEC_PREIMAGE}"
    budget.commit_reservation.assert_called_once_with("r-1", 25)
    budget.release_reservation.assert_not_called()
