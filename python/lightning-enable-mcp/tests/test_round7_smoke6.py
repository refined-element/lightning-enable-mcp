"""Round 7, smoke run 6.

1. ``payment_state_unknown`` after the wallet lookup answered neither settled nor failed carries
   .NET's fixed ``detail`` sentence (never wallet-supplied text).
2. The claim's ``payment_state_unknown`` carries ``paidThisCall`` by the signup's rule:
   "unknown" only on the call that asked the wallet, false on every other call.
"""

from __future__ import annotations

import hashlib
from unittest.mock import AsyncMock

from lightning_enable_mcp.operation_ledger import OperationLedger
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.wallet_errors import PaymentLookup
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    INVOICE as CLAIM_INVOICE,
)
from tests.test_producer_sell_url import (
    call,
    env,
    save_state,
)
from tests.test_round6_paying import _another_process_recorded, _LookupWallet
from tests.test_signup_result_parity import PREIMAGE, Server, make_client, run, write_state

UNCLEAR = (
    "The wallet was asked about this payment hash and reported it as neither settled nor "
    "failed (it may still be in flight)."
)


async def test_signup_unclear_lookup_has_the_fixed_detail(tmp_path):
    write_state(tmp_path, "paying", paymentHash=hashlib.sha256(bytes.fromhex(PREIMAGE)).hexdigest())
    client, _ = make_client(Server())
    client.wallet = _LookupWallet(PaymentLookup(PaymentLookup.UNKNOWN))
    answer = await run(tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    assert answer["error"] == "payment_state_unknown", answer
    assert answer["detail"] == UNCLEAR
    assert answer["paidThisCall"] is False


async def test_signup_ledger_unknown_has_the_ledger_detail(tmp_path):
    from tests.test_signup_result_parity import INVOICE

    write_state(tmp_path, "paying")
    ops = tmp_path / "ops.jsonl"
    _another_process_recorded(ops, INVOICE)
    client, _ = make_client(Server())
    answer = await run(tmp_path, client, operation_ledger=OperationLedger(ops))
    # Round 7 (.NET match): the ledger verdict has its own fixed sentence.
    assert answer["error"] == "payment_state_unknown", answer
    assert answer["detail"] == "The operation ledger records that the saved invoice was submitted to the wallet."


async def test_claim_unclear_lookup_has_the_fixed_detail_and_paid_this_call(env):
    save_state(env, sell.PAYING)
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    env["wallet"] = _LookupWallet(PaymentLookup(PaymentLookup.UNKNOWN))
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert answer["detail"] == UNCLEAR
    assert answer["paidThisCall"] is False


async def test_claim_ledger_unknown_paid_this_call_false(env):
    save_state(env, sell.PAYING)
    ops = env["dir"] / "ops.jsonl"
    _another_process_recorded(ops, CLAIM_INVOICE)
    env["ledger"] = OperationLedger(ops)
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert answer["paidThisCall"] is False
    assert answer["detail"] == "The operation ledger records that the saved invoice was submitted to the wallet."


async def test_claim_wallet_failure_on_this_call_paid_this_call_unknown(env):
    from tests.test_producer_sell_url import queue_quote_and_challenge

    queue_quote_and_challenge(env)
    env["wallet"].pay_invoice = AsyncMock(side_effect=RuntimeError("fixture-string wallet gone"))
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert answer["paidThisCall"] == "unknown"
