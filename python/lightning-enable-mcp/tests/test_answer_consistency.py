"""One walk per tool over the paid error answers: ``retryable`` is true if and only if a
same-argument call can make progress, and the recovery block matches it (retry block vs final
block). ``tests/conftest.py`` also checks every answer either tool returns in ANY test.
"""

from __future__ import annotations

from unittest.mock import AsyncMock

import pytest

from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.answer_consistency import FINAL_KEYS, RETRY_KEYS, problems
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    PREIMAGE,
    call,
    env,
    problem,
    queue_quote_and_challenge,
    save_state,
)
from tests.test_signup_result_parity import SCENARIOS, scenario


def _kind(answer: dict) -> str:
    recovery = answer.get("keyRecovery")
    if not isinstance(recovery, dict):
        recovery = answer.get("recovery")
    if not isinstance(recovery, dict):
        return "none"
    return "retry" if RETRY_KEYS <= set(recovery) else "final" if FINAL_KEYS <= set(recovery) else "?"


async def test_signup_every_paid_error_answer(tmp_path, monkeypatch):
    seen: dict[str, str] = {}
    for name in SCENARIOS:
        directory = tmp_path / name
        directory.mkdir()
        with monkeypatch.context() as patched:
            answer = await scenario(name, directory, patched)
        assert not problems(answer), (name, problems(answer))
        if answer.get("success") is not True and answer.get("paid") in (True, "unknown"):
            seen[name] = _kind(answer)
    assert "retry" in seen.values() and "final" in seen.values(), seen


def _phase2(status: int, code: str):
    def arrange(env):
        save_state(env, sell.PAID, PREIMAGE)
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((status, problem(status, code, "fixture detail"), None))

    return arrange


def _paying(env):
    save_state(env, sell.PAYING)


def _unproven(env):
    from lightning_enable_mcp.wallet_errors import PaymentPendingError

    env["wallet"].pay_invoice = AsyncMock(
        side_effect=PaymentPendingError("not settled yet", provider="nwc")
    )
    queue_quote_and_challenge(env)


def _stopped_after_payment(env):
    save_state(env, sell.PAID, PREIMAGE)
    env["stub"].posts.append(RuntimeError("fixture-string-unexpected"))


SELL_URL_PAID_ANSWERS = {
    "payment_state_unknown": (_paying, False),
    "payment_unproven": (_unproven, False),
    "sell_url_failed": (_stopped_after_payment, True),
    "upstream_unavailable": (_phase2(503, "upstream_unavailable"), True),
    "merchant_exists": (_phase2(409, "merchant_exists"), False),
    "invalid_l402_token": (_phase2(401, "invalid_l402_token"), False),
    "invalid_lightning_address": (_phase2(400, "invalid_lightning_address"), True),
    "receive_lane_already_configured": (_phase2(409, "receive_lane_already_configured"), False),
}


@pytest.mark.parametrize("name", sorted(SELL_URL_PAID_ANSWERS))
async def test_sell_url_every_paid_error_answer(env, name):
    arrange, retryable = SELL_URL_PAID_ANSWERS[name]
    arrange(env)

    answer, raw = await call(env)

    assert answer["error"] == name, raw
    assert answer["retryable"] is retryable, raw
    assert not problems(answer), problems(answer)
    assert _kind(answer) == ("retry" if retryable else "final"), raw


def test_rule_allows_an_unconfirmed_payment_refused_for_storage():
    """Coordinator ruling: a paying state refused by the storage check answers retryable true,
    paid "unknown" and NO recovery block (no paid token to retry with); the rule allows it,
    while a paid-true answer still needs a block."""
    from tests.answer_consistency import problems

    base = {"success": False, "error": "storage_not_writable", "stage": "preflight",
            "retryable": True, "paidThisCall": False}
    assert problems({**base, "paid": "unknown"}) == []
    assert problems({**base, "paid": True}) != []
