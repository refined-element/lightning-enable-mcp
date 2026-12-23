"""Round 7 M3 and L7 (contract ``signupState.phases.paying`` ORDER).

(1) wallet lookup when available; (2) the ledger rule; (3) only when the call is about to pay
or to redeem, the storage check (a settled payment about to be redeemed needs a WRITABLE
directory; durability is not required). A call that will neither pay nor redeem never answers
a storage refusal. The saved state is loaded before the wallet-availability check.
"""

from __future__ import annotations

import hashlib

from lightning_enable_mcp.operation_ledger import OperationLedger
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.wallet_errors import PaymentLookup
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    INVOICE as CLAIM_INVOICE,
    call,
    claimed_json,
    env,
    save_state,
)
from tests.test_round6_paying import _LookupWallet, _another_process_recorded
from tests.test_signup_result_parity import INVOICE, PREIMAGE, Server, make_client, run, write_state

HASH = hashlib.sha256(bytes.fromhex(PREIMAGE)).hexdigest()


def _block_writes(monkeypatch):
    from lightning_enable_mcp import credential_store as store

    monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")


# ── signup ──────────────────────────────────────────────────────────────────────────────


async def test_signup_unknown_never_answers_a_storage_refusal(tmp_path, monkeypatch):
    write_state(tmp_path, "paying")
    ops = tmp_path / "ops.jsonl"
    _another_process_recorded(ops, INVOICE)
    _block_writes(monkeypatch)
    client, wallet = make_client(Server())
    answer = await run(tmp_path, client, operation_ledger=OperationLedger(ops))
    assert answer["error"] == "payment_state_unknown", answer
    assert wallet.pay_invoice.await_count == 0


async def test_signup_settled_redeems_without_durable_storage(tmp_path, monkeypatch):
    monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
    write_state(tmp_path, "paying", paymentHash=HASH)
    server = Server()
    client, _ = make_client(server)
    client.wallet = _LookupWallet(PaymentLookup(PaymentLookup.SETTLED, PREIMAGE))
    answer = await run(tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    assert answer["success"] is True, answer
    assert client.wallet.paid == []


async def test_signup_settled_needs_a_writable_directory(tmp_path, monkeypatch):
    write_state(tmp_path, "paying", paymentHash=HASH)
    _block_writes(monkeypatch)
    server = Server()
    client, _ = make_client(server)
    client.wallet = _LookupWallet(PaymentLookup(PaymentLookup.SETTLED, PREIMAGE))
    answer = await run(tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    assert answer["error"] == "storage_not_writable", answer
    assert answer["paid"] is True and answer["recovery"]["paymentSpent"] is True
    assert server.requests == []


async def test_signup_paying_with_no_wallet_is_the_paying_rule(tmp_path):
    write_state(tmp_path, "paying")
    answer = await run(tmp_path, None, operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    assert answer["error"] == "payment_state_unknown", answer
    assert answer["paid"] == "unknown"


# ── sell_url ────────────────────────────────────────────────────────────────────────────


async def test_claim_unknown_never_answers_a_storage_refusal(env, monkeypatch):
    save_state(env, sell.PAYING)
    ops = env["dir"] / "ops.jsonl"
    _another_process_recorded(ops, CLAIM_INVOICE)
    env["ledger"] = OperationLedger(ops)
    _block_writes(monkeypatch)
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    env["wallet"].pay_invoice.assert_not_called()


async def test_claim_paying_with_no_wallet_is_the_paying_rule(env):
    save_state(env, sell.PAYING)
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    env["wallet"] = None
    answer, raw = await call(env)
    assert answer["error"] == "payment_state_unknown", raw
    assert answer["paid"] == "unknown"
