"""Issue #154: a confirmation demanded by the first-payment rule says so.

With the default configuration (``session.requireApprovalForFirstPayment: true``) the first
payment of a server session needs a confirmation code whatever the amount. The tool result
and the console line used to call that "above the auto-approve threshold" and print a
sub-cent amount as "$0.00". The budget service now reports why (``confirmation_reason``),
every paying tool words its message and console line from that, adds
``confirmationReason`` to the result, and prints an amount under one cent as "under $0.01".
No network, no payment; budget services are mocks or built from in-memory configuration.
"""

from __future__ import annotations

import json
from decimal import Decimal
from unittest.mock import AsyncMock, MagicMock

import pytest

from lightning_enable_mcp.budget_service import BudgetService
from lightning_enable_mcp.config import (
    ApprovalCheckResult,
    ApprovalLevel,
    PaymentLimits,
    SessionSettings,
    TierThresholds,
    UserBudgetConfiguration,
)
from tests.confirmation_helpers import setup_delivered
from tests.test_confirmation_channel import (
    _call_access_l402_resource,
    _call_create_account,
    _call_pay_invoice,
    _call_pay_l402_challenge,
    _call_settle_agent_service,
)
from tests.test_producer_sell_url import env  # noqa: F401 — a fixture
from tests.test_renew_subscription import _renew

FIRST_RULE = "first payment of this session"
SETTING = "session.requireApprovalForFirstPayment"
THRESHOLD = "auto-approve threshold"


def _price_service():
    """BTC = $100,000: 1 sat = $0.001, 1 USD = 1,000 sats."""
    price = MagicMock()
    price.usd_to_sats = AsyncMock(side_effect=lambda usd: int(Decimal(str(usd)) * 1000))
    price.sats_to_usd = AsyncMock(side_effect=lambda sats: Decimal(sats) / 1000)
    price.get_btc_price = AsyncMock(return_value=Decimal("100000"))
    price.get_cached_btc_price = MagicMock(return_value=Decimal("100000"))
    price.get_last_snapshot = MagicMock(return_value=None)
    return price


def _real_budget(first_payment_rule: bool = True) -> BudgetService:
    config = MagicMock()
    config.configuration = UserBudgetConfiguration(
        tiers=TierThresholds(),
        limits=PaymentLimits(max_per_payment=Decimal("500.00"), max_per_session=Decimal("50.00")),
        session=SessionSettings(
            require_approval_for_first_payment=first_payment_rule, cooldown_seconds=0
        ),
    )
    return BudgetService(config_service=config, price_service=_price_service())


# ── The budget service reports why ──────────────────────────────────────────────────────


@pytest.mark.asyncio
async def test_the_first_payment_rule_is_reported_as_first_payment():
    result = await _real_budget().check_approval_level(1)
    assert result.requires_confirmation
    assert result.confirmation_reason == "first_payment"
    assert "$0.00" not in (result.confirmation_message or "")


@pytest.mark.asyncio
async def test_a_later_payment_over_the_threshold_is_reported_as_above_threshold():
    budget = _real_budget()
    budget.record_spend(1)  # the session's first payment has happened
    budget.record_payment_time()
    result = await budget.check_approval_level(5000)  # $5.00 at $100k/BTC
    assert result.requires_confirmation
    assert result.confirmation_reason == "above_threshold"


@pytest.mark.asyncio
async def test_no_reason_when_no_confirmation_is_needed():
    result = await _real_budget(first_payment_rule=False).check_approval_level(1)
    assert not result.requires_confirmation
    assert result.confirmation_reason is None


# ── Every paying tool words its answer from that reason ─────────────────────────────────


def _budget(reason: str, amount_usd: Decimal):
    budget = MagicMock()
    budget.check_approval_level = AsyncMock(return_value=ApprovalCheckResult(
        level=ApprovalLevel.FORM_CONFIRM,
        amount_sats=1,
        amount_usd=amount_usd,
        remaining_session_budget_usd=Decimal("50.00"),
        confirmation_reason=reason,
    ))
    budget.record_spend = MagicMock()
    budget.record_payment_time = MagicMock()
    budget.try_reserve = AsyncMock()
    setup_delivered(budget)
    return budget


async def _renew_call(budget, tmp_path):
    return await _renew(budget_service=budget), None


async def _account_call(budget, tmp_path):
    return await _call_create_account(budget, tmp_path)


def _plain(call):
    async def run(budget, tmp_path):
        return await call(budget)
    return run


TOOLS = {
    "pay_invoice": _plain(_call_pay_invoice),
    "pay_l402_challenge": _plain(_call_pay_l402_challenge),
    "access_l402_resource": _plain(_call_access_l402_resource),
    "settle_agent_service": _plain(_call_settle_agent_service),
    "create_lightning_enable_account": _account_call,
    "renew_lightning_enable_subscription": _renew_call,
}


@pytest.mark.asyncio
@pytest.mark.parametrize("tool", sorted(TOOLS))
async def test_a_first_payment_confirmation_names_the_rule(tool, tmp_path):
    budget = _budget("first_payment", Decimal("0.001"))
    raw, _ = await TOOLS[tool](budget, tmp_path)
    data = json.loads(raw)
    assert data["requiresConfirmation"] is True, raw
    assert data["confirmationReason"] == "first_payment"
    assert FIRST_RULE in data["message"] and SETTING in data["message"], data["message"]
    assert THRESHOLD not in data["message"]
    assert "$0.00" not in data["message"] and "under $0.01" in data["message"]
    summary = budget.request_confirmation.call_args[0][0].summary
    assert FIRST_RULE in summary and SETTING in summary, summary
    assert "$0.00" not in summary and "under $0.01" in summary


@pytest.mark.asyncio
@pytest.mark.parametrize("tool", sorted(TOOLS))
async def test_an_over_threshold_confirmation_keeps_the_threshold_wording(tool, tmp_path):
    budget = _budget("above_threshold", Decimal("5.00"))
    raw, _ = await TOOLS[tool](budget, tmp_path)
    data = json.loads(raw)
    assert data["requiresConfirmation"] is True, raw
    assert data["confirmationReason"] == "above_threshold"
    assert THRESHOLD in data["message"] and FIRST_RULE not in data["message"]
    assert "$5.00" in data["message"]
    summary = budget.request_confirmation.call_args[0][0].summary
    assert THRESHOLD in summary and "$5.00" in summary


def test_an_amount_under_one_cent_is_never_printed_as_zero():
    from lightning_enable_mcp.confirmation_text import usd_text

    assert usd_text(Decimal("0.004")) == "under $0.01"
    assert usd_text(Decimal("0.01")) == "$0.01"
    assert usd_text(Decimal("12.5")) == "$12.50"



@pytest.mark.asyncio
async def test_sell_url_relays_the_reason(env):  # noqa: F811
    from tests.confirmation_helpers import make_pending
    from tests.test_producer_sell_url import INVOICE, call, make_budget, queue_quote_and_challenge

    budget = make_budget(ApprovalLevel.FORM_CONFIRM)
    budget.check_approval_level.return_value.confirmation_reason = "first_payment"
    budget.check_approval_level.return_value.amount_usd = Decimal("0.15")
    setup_delivered(budget, pending=make_pending(
        amount_sats=150, tool_name="pay_l402_challenge", destination=INVOICE))
    env["budget"] = budget
    queue_quote_and_challenge(env)
    answer, raw = await call(env)
    assert answer["requiresConfirmation"] is True, raw
    assert answer["confirmationReason"] == "first_payment"
    assert FIRST_RULE in answer["message"]
