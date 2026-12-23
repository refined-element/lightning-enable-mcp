"""Round 7, matching the .NET port's round 7.

- ``payment_state_unknown`` ``detail`` is one fixed sentence per verdict, copied exactly from
  the .NET port, in both tools; never text from the wallet or an exception.
- ``operationLedger.read`` rulings: a missing file or a torn last line is no record; a
  COMPLETE line naming this operation that cannot be decoded into a record is unreadable; a
  complete undecodable line naming another operation is skipped.
- The payment tools answer ``LEDGER_UNREADABLE`` / ``LEDGER_WRITE_FAILED`` and release the
  budget reservation; the wallet is not asked.
- The retry deadline without ``tokenExpiresAt`` is one clause.

Temporary storage only; the machine's variables are removed; no network, no payment.
"""

from __future__ import annotations

import json
from datetime import datetime, timedelta, timezone
from unittest.mock import AsyncMock

import pytest

from lightning_enable_mcp.idempotent_wallet import IdempotentWallet, _derive_operation_id
from lightning_enable_mcp.operation_ledger import LedgerReadError, OperationLedger
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_pay_invoice import _approving_budget, _patch_decode  # noqa: F401 (autouse)
from tests.test_producer_sell_url import INVOICE as CLAIM_INVOICE
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    call,
    env,
    make_budget,
    queue_quote_and_challenge,
    save_state,
)
from tests.test_round6_paying import _another_process_recorded
from tests.test_signup_result_parity import INVOICE, Server, make_client, run, write_state

LOOKUP_UNCLEAR = (
    "The wallet was asked about this payment hash and reported it as neither settled nor "
    "failed (it may still be in flight)."
)
OUTCOME_UNCLEAR = (
    "The wallet was asked to pay the saved invoice and did not report a clear outcome (the "
    "payment may have been made or may still be in flight)."
)
RECORDS = "The operation ledger records that the saved invoice was submitted to the wallet."
UNREADABLE = (
    "The operation ledger could not be read, so whether the saved invoice was submitted to "
    "the wallet is unknown."
)
NO_LEDGER = (
    "No operation ledger is available to show that the saved invoice never reached the wallet."
)
EXPIRED = (
    "The saved invoice has expired, and no new invoice is requested while a payment may be "
    "in flight."
)
STOPPED = "The call stopped unexpectedly after the state reached the payment step."

GOOD_LINE = '{"type":"operation","operationId":"ln:other","state":"settled","amountSats":1}'


def _unreadable_for(path, invoice: str) -> OperationLedger:
    """A complete line naming this invoice's operation that is not a record."""
    op = _derive_operation_id(invoice)
    path.write_bytes(
        GOOD_LINE.encode() + b"\n" + b'{"operationId":"' + op.encode() + b'",\xff\xfe}\n'
    )
    return OperationLedger(path)


def _assert_unknown(answer: dict, detail: str, paid_this_call=False) -> None:
    assert answer["error"] == "payment_state_unknown", answer
    assert answer["detail"] == detail
    assert answer["paid"] == "unknown" and answer["retryable"] is False
    assert answer["paidThisCall"] == paid_this_call


# ── the ledger read rulings ─────────────────────────────────────────────────────────────


OP = "ln:" + "c" * 64


def test_a_missing_file_is_no_record(tmp_path):
    assert OperationLedger(tmp_path / "missing.jsonl").lookup_durable(OP) is None


def test_a_torn_last_line_naming_the_operation_is_no_record(tmp_path):
    path = tmp_path / "torn.jsonl"
    path.write_text(GOOD_LINE + "\n" + '{"type":"operation","operationId":"' + OP + '","st',
                    encoding="utf-8")
    assert OperationLedger(path).lookup_durable(OP) is None
    assert OperationLedger(path).never_submitted_on_disk(OP) is True


def test_a_complete_undecodable_line_naming_the_operation_is_unreadable(tmp_path):
    path = tmp_path / "named.jsonl"
    path.write_bytes(GOOD_LINE.encode() + b"\n" + OP.encode() + b" \xff\xfe\n")
    with pytest.raises(LedgerReadError):
        OperationLedger(path).lookup_durable(OP)
    assert OperationLedger(path).never_submitted_on_disk(OP) is False


def test_a_complete_line_naming_the_operation_without_a_state_is_unreadable(tmp_path):
    path = tmp_path / "nostate.jsonl"
    path.write_text('{"type":"operation","operationId":"' + OP + '","state":"fixture-bad"}\n',
                    encoding="utf-8")
    with pytest.raises(LedgerReadError):
        OperationLedger(path).lookup_durable(OP)


def test_a_complete_undecodable_line_naming_another_operation_is_skipped(tmp_path):
    path = tmp_path / "other.jsonl"
    path.write_bytes(
        GOOD_LINE.encode() + b"\nfixture-string-not-json ln:other\n\xff\xfe\xfd\n"
        + GOOD_LINE.encode() + b"\n"
    )
    assert OperationLedger(path).lookup_durable(OP) is None
    assert OperationLedger(path).never_submitted_on_disk(OP) is True


def test_a_record_for_the_operation_is_found_on_disk(tmp_path):
    path = tmp_path / "ops.jsonl"
    OperationLedger(path).record_submitted(OP, 5, "fixture")
    record = OperationLedger(path).lookup_durable(OP)
    assert record is not None and record.amount_sats == 5


# ── the payment tools ───────────────────────────────────────────────────────────────────


async def test_the_idempotent_wallet_never_asks_the_wallet_with_an_unreadable_ledger(tmp_path):
    inner = AsyncMock()
    inner.pay_invoice = AsyncMock(return_value="fixture-string-preimage")
    wallet = IdempotentWallet(inner, _unreadable_for(tmp_path / "ops.jsonl", "lnbc1fixture"))
    with pytest.raises(LedgerReadError):
        await wallet.pay_invoice("lnbc1fixture")
    inner.pay_invoice.assert_not_called()


async def test_pay_invoice_answers_ledger_unreadable_and_releases_the_reservation(tmp_path):
    from lightning_enable_mcp.tools.pay_invoice import pay_invoice

    invoice = "lnbc100n1fixture"
    inner = AsyncMock()
    inner.pay_invoice = AsyncMock(return_value="fixture-string-preimage")
    wallet = IdempotentWallet(inner, _unreadable_for(tmp_path / "ops.jsonl", invoice))
    budget = _approving_budget()
    answer = json.loads(await pay_invoice(invoice=invoice, wallet=wallet, budget_service=budget))
    assert answer["success"] is False
    assert answer["errorCode"] == "LEDGER_UNREADABLE", answer
    assert answer["paidThisCall"] is False and answer["retryable"] is True
    assert answer["ledgerFile"] == str(tmp_path / "ops.jsonl")
    assert answer["error"].startswith("Not sent to the wallet (the payment records could not")
    inner.pay_invoice.assert_not_called()
    budget.release_reservation.assert_called_once()


async def test_pay_l402_challenge_answers_ledger_unreadable(tmp_path, env):
    from lightning_enable_mcp.tools.pay_challenge import pay_l402_challenge

    invoice = "lnbc1500n1fixture"
    inner = AsyncMock()
    inner.pay_invoice = AsyncMock(return_value="fixture-string-preimage")
    wallet = IdempotentWallet(inner, _unreadable_for(tmp_path / "ops.jsonl", invoice))
    budget = make_budget()
    answer = json.loads(await pay_l402_challenge(
        invoice=invoice, macaroon="fixture-string-mac", max_sats=1000,
        wallet=wallet, budget_service=budget,
    ))
    assert answer["errorCode"] == "LEDGER_UNREADABLE", answer
    inner.pay_invoice.assert_not_called()
    budget.release_reservation.assert_called_once()


async def test_send_onchain_answers_ledger_unreadable(tmp_path):
    from tests.test_send_onchain_idempotency import StrikeFake, wrap
    from tests.test_send_onchain_idempotency import call as onchain_call
    from tests.test_send_onchain_idempotency import make_budget as onchain_budget

    # The ledger file is held by another program without sharing: every strict read fails.
    ledger = OperationLedger(tmp_path / "operations.jsonl")
    real = ledger._read_files

    def read_files(strict, operation_id=None):
        if strict:
            raise PermissionError("fixture-string held")
        return real(strict, operation_id)

    ledger._read_files = read_files
    fake = StrikeFake()
    wallet, _ = wrap(fake)
    budget = onchain_budget()
    answer = await onchain_call(wallet, budget, ledger)
    assert answer["errorCode"] == "LEDGER_UNREADABLE", answer
    assert fake.sends() == 0
    budget.release_reservation.assert_called_once()


# ── signup details ──────────────────────────────────────────────────────────────────────


async def test_signup_ledger_records_the_submission(tmp_path):
    write_state(tmp_path, "paying")
    ops = tmp_path / "ops.jsonl"
    _another_process_recorded(ops, INVOICE)
    answer = await run(tmp_path, make_client(Server())[0], operation_ledger=OperationLedger(ops))
    _assert_unknown(answer, RECORDS)


async def test_signup_ledger_unreadable(tmp_path):
    write_state(tmp_path, "paying")
    client, wallet = make_client(Server())
    answer = await run(tmp_path, client,
                       operation_ledger=_unreadable_for(tmp_path / "ops.jsonl", INVOICE))
    _assert_unknown(answer, UNREADABLE)
    wallet.pay_invoice.assert_not_called()


async def test_signup_no_ledger(tmp_path):
    write_state(tmp_path, "paying")
    answer = await run(tmp_path, make_client(Server())[0])
    _assert_unknown(answer, NO_LEDGER)


async def test_signup_saved_invoice_expired(tmp_path):
    past = (datetime.now(timezone.utc) - timedelta(minutes=1)).strftime("%Y-%m-%dT%H:%M:%SZ")
    write_state(tmp_path, "paying", expiresAt=past)
    client, wallet = make_client(Server())
    answer = await run(tmp_path, client,
                       operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    _assert_unknown(answer, EXPIRED)
    wallet.pay_invoice.assert_not_called()


async def test_signup_no_wallet_takes_the_ledger_detail(tmp_path):
    write_state(tmp_path, "paying")
    ops = tmp_path / "ops.jsonl"
    _another_process_recorded(ops, INVOICE)
    answer = await run(tmp_path, None, operation_ledger=OperationLedger(ops))
    _assert_unknown(answer, RECORDS)


async def test_signup_this_calls_pay_without_a_clear_outcome(tmp_path):
    client, _ = make_client(Server(), wallet_error=RuntimeError("fixture-string wallet gone"))
    answer = await run(tmp_path, client)
    _assert_unknown(answer, OUTCOME_UNCLEAR, "unknown")
    assert "fixture-string" not in answer["detail"]


async def test_signup_unexpected_stop_in_paying(tmp_path, monkeypatch):
    from lightning_enable_mcp.tools import create_account as ca

    write_state(tmp_path, "paying")

    async def boom(*args, **kwargs):
        raise RuntimeError("fixture-string internal")

    monkeypatch.setattr(ca, "_create_account", boom)
    answer = await run(tmp_path, make_client(Server())[0])
    assert answer["error"] == "payment_state_unknown", answer
    assert answer["detail"] == STOPPED


# ── claim details ───────────────────────────────────────────────────────────────────────


async def test_claim_ledger_records_the_submission(env):
    save_state(env, sell.PAYING)
    ops = env["dir"] / "ops.jsonl"
    _another_process_recorded(ops, CLAIM_INVOICE)
    env["ledger"] = OperationLedger(ops)
    answer, raw = await call(env)
    _assert_unknown(answer, RECORDS)


async def test_claim_ledger_unreadable(env):
    save_state(env, sell.PAYING)
    env["ledger"] = _unreadable_for(env["dir"] / "ops.jsonl", CLAIM_INVOICE)
    answer, raw = await call(env)
    _assert_unknown(answer, UNREADABLE)
    env["wallet"].pay_invoice.assert_not_called()


async def test_claim_no_ledger(env):
    save_state(env, sell.PAYING)
    env["ledger"] = None
    answer, raw = await call(env)
    _assert_unknown(answer, NO_LEDGER)


async def test_claim_saved_invoice_expired(env):
    save_state(env, sell.PAYING, expires_at=(env["now"] - timedelta(minutes=1)).isoformat())
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    answer, raw = await call(env)
    _assert_unknown(answer, EXPIRED)
    env["wallet"].pay_invoice.assert_not_called()


async def test_claim_this_calls_pay_without_a_clear_outcome(env):
    queue_quote_and_challenge(env)
    env["wallet"].pay_invoice = AsyncMock(side_effect=RuntimeError("fixture-string wallet gone"))
    answer, raw = await call(env)
    _assert_unknown(answer, OUTCOME_UNCLEAR, "unknown")


async def test_claim_pay_refused_by_an_unreadable_ledger_is_payment_refused(env):
    # Round 8 H2 supersedes round 7 here: a FRESH claim refused before the wallet (the ledger
    # unreadable) goes back to challenge with payment_refused, never payment_state_unknown.
    queue_quote_and_challenge(env)
    env["ledger"] = _unreadable_for(env["dir"] / "ops.jsonl", CLAIM_INVOICE)
    env["wallet"] = IdempotentWallet(env["wallet"], env["ledger"])
    answer, raw = await call(env)
    assert answer["error"] == "payment_refused", raw
    assert answer["retryable"] is True and answer["paidThisCall"] is False


async def test_claim_unexpected_stop_in_paying(env, monkeypatch):
    save_state(env, sell.PAYING)

    def boom(*args, **kwargs):
        raise RuntimeError("fixture-string internal")

    monkeypatch.setattr(sell, "_claim_paying_detail", boom)
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert answer["detail"] == STOPPED and answer["paidThisCall"] is False


# ── the retry deadline without tokenExpiresAt ───────────────────────────────────────────


def test_the_claim_deadline_without_token_expiry_is_one_clause(env):
    from lightning_enable_mcp.tools.producer_sell_url import retry_deadline_note

    note = retry_deadline_note("2026-12-22T04:04:48Z", None)
    assert ("(about an hour on current servers, set by the server; the challenge was issued "
            "at 2026-12-22T04:04:48Z)") in note
    assert note.count("(") == note.count(")") and ") (" not in note


async def test_the_signup_deadline_without_token_expiry_names_the_server(tmp_path):
    answer = await run(tmp_path, make_client(Server("503", token_expiry=False))[0])
    assert ("(about an hour on current servers, set by the server)"
            in answer["recovery"]["retryDeadlineNote"])


# ── the claim's 401 carries redeemAttempts like the other phase-2 answers ───────────────


async def test_a_paid_claim_401_carries_redeem_attempts(env):
    from tests.test_producer_sell_url import PREIMAGE, problem

    save_state(env, sell.PAID, PREIMAGE)
    env["stub"].posts.append((401, problem(401, "invalid_l402_token", "token expired"), None))
    answer, raw = await call(env)
    assert answer["error"] == "invalid_l402_token" and answer["paid"] is True, raw
    assert answer["redeemAttempts"] == 1
