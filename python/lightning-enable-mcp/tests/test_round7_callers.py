"""Round 7 H2 (every caller of the idempotent wallet) and M4.

H2: a failed 'submitted' append means the wallet was NOT asked (``LedgerWriteError``).
signup and claim answer ``payment_refused`` (paid false, paidThisCall false, retryable true,
the ledger file named); ``pay_invoice``, ``pay_l402_challenge`` and ``send_onchain`` answer
``errorCode: LEDGER_WRITE_FAILED`` (the .NET code) with ``reason: ledger_write_failed``, release the budget
reservation and say nothing was paid; tools that pay through ``L402Client``
(``access_l402_resource``, the renewal) answer their unpaid failure with the error's text.
M4: a resumed ``paying`` state refused by the budget before the wallet is asked answers
``payment_refused`` (paid false, retryable true; the same saved invoice next time); the state
stays ``paying``.
"""

from __future__ import annotations

import json
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock

from lightning_enable_mcp.l402_client import L402BudgetExceededError
from lightning_enable_mcp.operation_ledger import LedgerWriteError
from lightning_enable_mcp.tools import _signup_state as ss
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_pay_invoice import _approving_budget, _patch_decode  # noqa: F401 (autouse)
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    call,
    env,
    make_budget,
    queue_quote_and_challenge,
    save_state,
)
from tests.test_signup_result_parity import API, EMAIL, Server, make_client, run, write_state

LEDGER = Path("fixture-dir") / "operations.jsonl"


def ledger_error() -> LedgerWriteError:
    return LedgerWriteError(LEDGER, "PermissionError")


def assert_refused(answer: dict) -> None:
    assert answer["success"] is False
    assert answer["paid"] is False and answer["paidThisCall"] is False
    assert answer["retryable"] is True
    assert answer["ledgerFile"] == str(LEDGER)
    assert "recovery" not in answer
    assert "was not asked" in answer["message"] or "was not asked" in answer.get("error", "")


# ── signup ──────────────────────────────────────────────────────────────────────────────


async def test_signup_ledger_write_failure_is_payment_refused(tmp_path):
    client, wallet = make_client(Server(), wallet_error=ledger_error())
    answer = await run(tmp_path, client)
    assert answer["error"] == "payment_refused" and answer["stage"] == "payment", answer
    assert_refused(answer)


async def test_signup_resumed_paying_refused_by_the_budget(tmp_path):
    from lightning_enable_mcp.operation_ledger import OperationLedger

    path = write_state(tmp_path, "paying")
    client, wallet = make_client(Server())
    client._reserve = AsyncMock(side_effect=L402BudgetExceededError("Budget check failed: fixture"))

    answer = await run(tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))

    assert answer["error"] == "payment_refused", answer
    assert answer["paid"] is False and answer["retryable"] is True
    assert "same saved invoice" in answer["hint"]
    assert wallet.pay_invoice.await_count == 0
    assert ss.SignupState.load(path.parent, API, EMAIL).phase == ss.PAYING


# ── sell_url ────────────────────────────────────────────────────────────────────────────


async def test_claim_ledger_write_failure_is_payment_refused(env):
    queue_quote_and_challenge(env)
    env["wallet"].pay_invoice = AsyncMock(side_effect=ledger_error())
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert_refused(answer)
    assert env["budget"].release_reservation.called
    files = sorted((env["dir"] / "claim").glob("sell-*.json"))
    assert [json.loads(f.read_text(encoding="utf-8"))["phase"] for f in files] == [sell.CHALLENGE]


async def test_claim_resumed_paying_ledger_failure_stays_paying(env):
    from lightning_enable_mcp.operation_ledger import OperationLedger

    path = save_state(env, sell.PAYING)
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    env["wallet"].pay_invoice = AsyncMock(side_effect=ledger_error())
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert_refused(answer)
    assert json.loads(path.read_text(encoding="utf-8"))["phase"] == sell.PAYING


async def test_claim_resumed_paying_refused_by_the_budget(env):
    from lightning_enable_mcp.operation_ledger import OperationLedger

    path = save_state(env, sell.PAYING)
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    from lightning_enable_mcp.config import ApprovalLevel

    env["budget"] = make_budget(level=ApprovalLevel.DENY, denial="fixture-string over budget")
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert answer["paid"] is False and answer["retryable"] is True
    assert "same saved invoice" in answer["nextStep"]
    assert env["wallet"].pay_invoice.await_count == 0
    assert json.loads(path.read_text(encoding="utf-8"))["phase"] == sell.PAYING


# ── the other payment tools ─────────────────────────────────────────────────────────────


async def test_pay_invoice_ledger_write_failure():
    from lightning_enable_mcp.tools.pay_invoice import pay_invoice

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(side_effect=ledger_error())
    budget = _approving_budget()
    answer = json.loads(await pay_invoice(invoice="lnbc100n1fixture", wallet=wallet,
                                          budget_service=budget))
    assert answer["errorCode"] == "LEDGER_WRITE_FAILED" and answer["reason"] == "ledger_write_failed"
    assert answer["paid"] is False and answer["retryable"] is True
    assert answer["ledgerFile"] == str(LEDGER) and answer["receipt_written"] is None
    budget.release_reservation.assert_called_once()


async def test_pay_l402_challenge_ledger_write_failure(env):
    from lightning_enable_mcp.tools.pay_challenge import pay_l402_challenge

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(side_effect=ledger_error())
    budget = make_budget()
    answer = json.loads(await pay_l402_challenge(
        invoice="lnbc1500n1fixture", macaroon="fixture-string-mac", max_sats=1000,
        wallet=wallet, budget_service=budget,
    ))
    assert answer["errorCode"] == "LEDGER_WRITE_FAILED" and answer["reason"] == "ledger_write_failed"
    assert answer["paid"] is False and answer["retryable"] is True
    budget.release_reservation.assert_called_once()


async def test_send_onchain_ledger_write_failure(tmp_path):
    from tests.test_send_onchain_idempotency import StrikeFake, call as onchain_call
    from tests.test_send_onchain_idempotency import make_budget as onchain_budget, wrap
    from lightning_enable_mcp.operation_ledger import OperationLedger

    blocker = tmp_path / "blk"
    blocker.write_text("fixture-string", encoding="utf-8")
    fake = StrikeFake()
    wallet, _ = wrap(fake)
    budget = onchain_budget()
    answer = await onchain_call(wallet, budget, OperationLedger(blocker / "operations.jsonl"))
    assert answer["errorCode"] == "LEDGER_WRITE_FAILED" and answer["reason"] == "ledger_write_failed"
    assert answer["paid"] is False and answer["retryable"] is True
    assert fake.sends() == 0
    budget.release_reservation.assert_called_once()


async def test_access_l402_resource_answers_unpaid_with_the_ledger_text(tmp_path):
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    client = MagicMock()
    client.fetch = AsyncMock(side_effect=ledger_error())
    answer = json.loads(await access_l402_resource(url="https://api.example.test/x",
                                                   l402_client=client))
    assert answer["success"] is False and answer["receipt_written"] is None
    assert "Nothing was paid" in answer["error"] and "was not asked" in answer["error"]
