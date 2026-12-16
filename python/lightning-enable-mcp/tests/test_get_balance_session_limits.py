"""Issue #142: get_balance must never report 0 for an unknown limit.

With USD limits configured, ``get_balance`` reported no per-request / per-session sats
caps at all in Python (and 0 in .NET) until the first payment primed the USD->sats
conversion. 0 reads as "no budget". The session block must report the configured limits
in their own currency, compute the sats equivalents at read time, and on a price failure
report null plus a reason — never 0.

Reporting only: enforcement is pinned unchanged at the bottom of this file.

Mirrors ``dotnet/tests/LightningEnable.Mcp.Tests/Tools/GetBalanceSessionLimitsTests.cs``.
"""

import asyncio
import json
import time
from decimal import Decimal
from unittest.mock import AsyncMock, MagicMock

import pytest

from lightning_enable_mcp.budget_service import BudgetService
from lightning_enable_mcp.config import (
    PaymentLimits,
    SessionSettings,
    TierThresholds,
    UserBudgetConfiguration,
)
from lightning_enable_mcp.price_service import PriceUnavailableError
from lightning_enable_mcp.tools.get_balance import get_balance

SATS_ENV_VARS = (
    "LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS",
    "LIGHTNING_ENABLE_MAX_PER_SESSION_SATS",
    "LIGHTNING_ENABLE_AUTO_APPROVE_SATS",
)


@pytest.fixture(autouse=True)
def _no_ambient_sats_env(monkeypatch):
    for name in SATS_ENV_VARS:
        monkeypatch.delenv(name, raising=False)


def _price_service(available: bool = True):
    """1 USD <-> 1000 sats (BTC = $100,000), or a service where every source is down."""
    price = MagicMock()
    if available:
        price.usd_to_sats = AsyncMock(side_effect=lambda usd: int(Decimal(str(usd)) * 1000))
        price.sats_to_usd = AsyncMock(side_effect=lambda sats: Decimal(sats) / 1000)
        price.get_btc_price = AsyncMock(return_value=Decimal("100000"))
        price.get_cached_btc_price = MagicMock(return_value=Decimal("100000"))
    else:
        down = PriceUnavailableError("all price sources failed")
        price.usd_to_sats = AsyncMock(side_effect=down)
        price.sats_to_usd = AsyncMock(side_effect=down)
        price.get_btc_price = AsyncMock(side_effect=down)
        price.get_cached_btc_price = MagicMock(return_value=Decimal("0"))
    price.get_last_snapshot = MagicMock(return_value=None)
    return price


def _hanging_price_service():
    """A price source that never answers."""

    async def hang(*_args, **_kwargs):
        await asyncio.sleep(3600)

    price = MagicMock()
    price.get_btc_price = AsyncMock(side_effect=hang)
    price.usd_to_sats = AsyncMock(side_effect=hang)
    price.sats_to_usd = AsyncMock(side_effect=hang)
    price.get_cached_btc_price = MagicMock(return_value=Decimal("0"))
    price.get_last_snapshot = MagicMock(return_value=None)
    return price


def _config_service(limits: PaymentLimits, currency: str = "USD"):
    cfg = UserBudgetConfiguration(
        currency=currency,
        tiers=TierThresholds(),
        limits=limits,
        session=SessionSettings(require_approval_for_first_payment=False, cooldown_seconds=0),
    )
    svc = MagicMock()
    svc.configuration = cfg
    svc.config_file_path = "/tmp/config.json"
    svc.config_file_exists = True
    return svc


def _service(limits: PaymentLimits, price=None) -> BudgetService:
    return BudgetService(
        config_service=_config_service(limits),
        price_service=price if price is not None else _price_service(),
    )


def _usd_limits() -> PaymentLimits:
    """The issue's configuration: currency USD, maxPerPayment $500, maxPerSession $100."""
    return PaymentLimits(max_per_payment=Decimal("500"), max_per_session=Decimal("100"))


class _FakeNwcWallet:
    def __init__(self, sats=50_000):
        self.get_balance = AsyncMock(return_value=sats)
        self.get_info = AsyncMock(return_value=None)


async def _session_of(budget) -> dict:
    data = json.loads(await get_balance(wallet=_FakeNwcWallet(), budget_service=budget))
    assert data["success"] is True
    return data["session"]


class TestFreshSessionWithUsdLimits:
    @pytest.mark.asyncio
    async def test_reports_sats_equivalents_not_zero(self):
        session = await _session_of(_service(_usd_limits()))

        assert session["maxPerRequestSats"] == 500_000
        assert session["maxPerSessionSats"] == 100_000
        assert session["remainingBudgetSats"] == 100_000
        assert session["spentSats"] == 0
        assert session["requestCount"] == 0

    @pytest.mark.asyncio
    async def test_reports_limits_in_configured_currency(self):
        session = await _session_of(_service(_usd_limits()))

        assert session["currency"] == "USD"
        assert session["maxPerPaymentUsd"] == 500
        assert session["maxPerSessionUsd"] == 100
        assert session["spentUsd"] == 0
        assert session["remainingSessionUsd"] == 100
        assert session["satsEquivalentNote"] is None


class TestPriceFailure:
    @pytest.mark.asyncio
    async def test_sats_fields_are_null_with_reason_never_zero(self):
        session = await _session_of(_service(_usd_limits(), _price_service(available=False)))

        assert session["maxPerRequestSats"] is None
        assert session["maxPerSessionSats"] is None
        assert session["remainingBudgetSats"] is None
        assert "not yet computed" in session["satsEquivalentNote"]
        assert "BTC price unavailable" in session["satsEquivalentNote"]
        # The configured limits are still reported in their own currency.
        assert session["maxPerPaymentUsd"] == 500
        assert session["maxPerSessionUsd"] == 100
        # Nothing spent: remaining USD is known without a price.
        assert session["remainingSessionUsd"] == 100

    @pytest.mark.asyncio
    async def test_a_hanging_price_lookup_is_bounded(self):
        budget = _service(_usd_limits(), _hanging_price_service())
        budget.REPORT_PRICE_TIMEOUT_SECONDS = 0.05

        start = time.monotonic()
        session = await _session_of(budget)
        elapsed = time.monotonic() - start

        assert elapsed < 5
        assert session["maxPerRequestSats"] is None
        assert "BTC price unavailable" in session["satsEquivalentNote"]


class TestOtherLimitShapes:
    @pytest.mark.asyncio
    async def test_sats_only_limits_need_no_price(self):
        limits = PaymentLimits(
            max_per_payment=None,
            max_per_session=None,
            max_per_payment_sats=2_500,
            max_per_session_sats=40_000,
        )
        price = _price_service(available=False)
        session = await _session_of(_service(limits, price))

        assert session["maxPerRequestSats"] == 2_500
        assert session["maxPerSessionSats"] == 40_000
        assert session["remainingBudgetSats"] == 40_000
        assert session["maxPerPaymentUsd"] is None
        assert session["maxPerSessionUsd"] is None
        assert session["satsEquivalentNote"] is None
        price.get_btc_price.assert_not_called()
        price.usd_to_sats.assert_not_called()

    @pytest.mark.asyncio
    async def test_no_limits_configured_is_null_with_reason_not_zero(self):
        limits = PaymentLimits(max_per_payment=None, max_per_session=None)
        session = await _session_of(_service(limits))

        assert session["maxPerRequestSats"] is None
        assert session["maxPerSessionSats"] is None
        assert session["remainingBudgetSats"] is None
        assert "no limit configured" in session["satsEquivalentNote"]

    @pytest.mark.asyncio
    async def test_mixed_limits_report_the_stricter_cap(self):
        limits = PaymentLimits(
            max_per_payment=Decimal("500"),
            max_per_session=Decimal("100"),
            max_per_payment_sats=2_500,
            max_per_session_sats=400_000,
        )
        session = await _session_of(_service(limits))

        assert session["maxPerRequestSats"] == 2_500
        assert session["maxPerSessionSats"] == 100_000

    @pytest.mark.asyncio
    async def test_after_spend_remaining_reflects_spend_in_both_currencies(self):
        budget = _service(_usd_limits())
        budget.record_spend(30_000)  # $30 at the fake rate

        session = await _session_of(budget)

        assert session["spentSats"] == 30_000
        assert session["spentUsd"] == 30
        assert session["remainingSessionUsd"] == 70
        assert session["remainingBudgetSats"] == 70_000

    @pytest.mark.asyncio
    async def test_runtime_tighten_cap_is_reflected(self):
        budget = _service(_usd_limits())
        assert (await budget.configure_budget(1_000, 5_000)).success

        session = await _session_of(budget)

        assert session["maxPerRequestSats"] == 1_000
        assert session["maxPerSessionSats"] == 5_000
        assert session["remainingBudgetSats"] == 5_000


# ── Enforcement is unchanged: #142 is a reporting fix ────────────────────────


class TestEnforcementUnchanged:
    @pytest.mark.asyncio
    @pytest.mark.parametrize("amount_sats", [50_000, 100_001, 600_000])
    async def test_decisions_identical_with_or_without_get_balance(self, amount_sats):
        untouched = _service(_usd_limits())
        after_balance = _service(_usd_limits())

        await _session_of(after_balance)

        expected = await untouched.check_approval_level(amount_sats)
        actual = await after_balance.check_approval_level(amount_sats)

        assert actual.level == expected.level
        assert actual.denial_reason == expected.denial_reason

    @pytest.mark.asyncio
    async def test_over_the_usd_session_cap_is_still_denied_after_get_balance(self):
        from lightning_enable_mcp.config import ApprovalLevel

        budget = _service(_usd_limits())
        await _session_of(budget)

        result = await budget.check_approval_level(100_001)

        assert result.level == ApprovalLevel.DENY

    @pytest.mark.asyncio
    async def test_get_balance_does_not_mutate_budget_state(self):
        budget = _service(_usd_limits())
        before = (
            budget._max_per_payment_sats,
            budget._max_per_session_sats,
            budget._thresholds_cache_expiry,
            budget.session_spent_sats,
            budget.session_spent_usd,
            budget.request_count,
        )
        status_before = budget.get_status()

        await _session_of(budget)

        after = (
            budget._max_per_payment_sats,
            budget._max_per_session_sats,
            budget._thresholds_cache_expiry,
            budget.session_spent_sats,
            budget.session_spent_usd,
            budget.request_count,
        )
        assert after == before
        assert budget.get_status() == status_before


# ── Review of PR #144: the report must agree with the reservation gate ───────────────


def _real_rounding_price(btc_usd: str = "100000"):
    """A fake price with the REAL conversions: usd_to_sats rounds up, sats_to_usd rounds
    to cents (as ``PriceService`` does)."""
    import math

    price = Decimal(btc_usd)
    p = MagicMock()
    p.get_btc_price = AsyncMock(return_value=price)
    p.usd_to_sats = AsyncMock(
        side_effect=lambda usd: math.ceil(Decimal(str(usd)) / price * 100_000_000)
    )
    p.sats_to_usd = AsyncMock(
        side_effect=lambda sats: round(Decimal(sats) / Decimal(100_000_000) * price, 2)
    )
    p.get_cached_btc_price = MagicMock(return_value=price)
    p.get_last_snapshot = MagicMock(return_value=None)
    return p


async def _pay(budget: BudgetService, sats: int) -> None:
    r = await budget.try_reserve(sats)
    assert r.success, r.denial_reason
    budget.commit_reservation(r.reservation_id, sats)


class TestReportMatchesTheReservationGate:
    @pytest.mark.asyncio
    async def test_many_small_payments_are_counted(self):
        # 4,000 payments of 4 sats: each is under a cent, so a per-payment cent-rounded
        # USD tally would count none of them. The gate counts sats.
        budget = _service(_usd_limits(), _real_rounding_price())
        for _ in range(4_000):
            await _pay(budget, 4)

        session = await _session_of(budget)

        assert session["spentSats"] == 16_000
        assert session["remainingBudgetSats"] == 84_000
        assert session["spentUsd"] == 16.0
        assert session["remainingSessionUsd"] == 84.0

    @pytest.mark.asyncio
    async def test_a_sub_cent_payment_is_not_rounded_away(self):
        budget = _service(_usd_limits(), _real_rounding_price())
        await _pay(budget, 4)

        session = await _session_of(budget)

        assert session["remainingBudgetSats"] == 99_996

    @pytest.mark.asyncio
    async def test_in_flight_reservations_are_subtracted(self):
        budget = _service(_usd_limits(), _real_rounding_price())
        r = await budget.try_reserve(10_000)  # reserved, not yet committed
        assert r.success

        session = await _session_of(budget)

        assert session["spentSats"] == 0
        assert session["spentUsd"] == 0.0
        assert session["remainingBudgetSats"] == 90_000
        assert session["remainingSessionUsd"] == 90.0

    @pytest.mark.asyncio
    @pytest.mark.parametrize("btc_usd", ["100000", "97531.17"])
    async def test_remaining_is_exactly_what_try_reserve_will_allow(self, btc_usd):
        budget = _service(_usd_limits(), _real_rounding_price(btc_usd))
        for _ in range(250):
            await _pay(budget, 7)
        await _pay(budget, 12_345)
        in_flight = await budget.try_reserve(3_333)
        assert in_flight.success

        session = await _session_of(budget)
        remaining = session["remainingBudgetSats"]
        assert remaining is not None and remaining > 0

        over = await budget.try_reserve(remaining + 1)
        assert not over.success
        exact = await budget.try_reserve(remaining)
        assert exact.success, exact.denial_reason

    @pytest.mark.asyncio
    async def test_blank_currency_falls_back_to_usd(self):
        budget = BudgetService(
            config_service=_config_service(_usd_limits(), currency="   "),
            price_service=_price_service(),
        )

        session = await _session_of(budget)

        assert session["currency"] == "USD"
