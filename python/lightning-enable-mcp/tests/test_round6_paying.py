"""Round 6, C1: a ``paying`` state is never deleted, replaced, expired or stepped back, and
no new invoice is ever requested for it (``signupState.phases.paying``; the same rule for
``sell_url``'s claim). The ledger decision is read FROM DISK: a per-process cache can be
stale (another server process wrote the line), and only the SAME unexpired saved invoice may
be paid when the fresh ledger shows it was never submitted."""

from __future__ import annotations

import json
from datetime import datetime, timedelta
from unittest.mock import AsyncMock

import pytest

from lightning_enable_mcp.idempotent_wallet import _derive_operation_id
from lightning_enable_mcp.operation_ledger import OperationLedger
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    INVOICE,
    PREIMAGE,
    call,
    claimed_json,
    env,
    only_state,
    save_state,
)
from tests.test_signup_state import (
    NOW,
    SignupServer,
    make_client,
    read_state,
    run,
    write_net_state,
)


def _stamp(moment: datetime) -> str:
    return moment.strftime("%Y-%m-%dT%H:%M:%SZ")


EXPIRED = _stamp(NOW - timedelta(minutes=1))


def _another_process_recorded(path, invoice: str) -> None:
    """A second server process (its own ledger object) records the submission."""
    OperationLedger(path).record_submitted(_derive_operation_id(invoice), 100, "fixture")


def _stale_ledger(path) -> OperationLedger:
    """This process's ledger, its index loaded BEFORE the other process wrote."""
    ledger = OperationLedger(path)
    ledger.lookup("ln:fixture-string-warm")
    return ledger


# ── The ledger reads the file for this decision ─────────────────────────────────────────


class TestLedgerFromDisk:
    def test_a_line_another_process_wrote_is_seen(self, tmp_path):
        path = tmp_path / "operations.jsonl"
        stale = _stale_ledger(path)
        _another_process_recorded(path, "lnbc1u1ptestinput0001")

        assert stale.never_submitted_on_disk(_derive_operation_id("lnbc1u1ptestinput0001")) is False

    def test_a_failed_submitted_append_raises_and_records_nothing(self, tmp_path, monkeypatch):
        """Round 7 (operationLedger.write): the append failing is raised, so the wallet is
        never asked; nothing was submitted, and the ledger says so."""
        from lightning_enable_mcp.operation_ledger import LedgerWriteError

        ledger = OperationLedger(tmp_path / "operations.jsonl")
        monkeypatch.setattr(ledger, "_append", lambda line: (_ for _ in ()).throw(OSError(28, "full")))
        with pytest.raises(LedgerWriteError):
            ledger.record_submitted(_derive_operation_id("lnbc1u1ptestinput0002"), 100, "fixture")

        assert ledger.never_submitted_on_disk(_derive_operation_id("lnbc1u1ptestinput0002")) is True

    def test_an_unreadable_ledger_proves_nothing(self, tmp_path):
        path = tmp_path / "operations.jsonl"
        path.mkdir()  # a directory where the file should be: cannot be read

        assert OperationLedger(path).never_submitted_on_disk("ln:fixture-string-x") is False

    def test_no_file_and_no_record_is_never_submitted(self, tmp_path):
        ledger = OperationLedger(tmp_path / "operations.jsonl")

        assert ledger.never_submitted_on_disk("ln:fixture-string-x") is True


# ── Signup ──────────────────────────────────────────────────────────────────────────────


class TestSignupPaying:
    async def test_an_expired_paying_invoice_is_never_replaced_and_nothing_is_paid(self, tmp_path):
        """Probe P1: process A paid, died before ``paid``; this process's ledger never saw it."""
        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server, expiresAt=EXPIRED)

        result, raw = await run(
            tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
        )

        assert result["error"] == "payment_state_unknown", raw
        assert result["paidThisCall"] is False
        assert wallet.pay_invoice.await_count == 0
        assert server.requests == [], "no new 402 requested"
        on_disk = read_state(tmp_path)
        assert on_disk["phase"] == "paying" and on_disk["invoice"] == data["invoice"]

    async def test_a_stale_ledger_does_not_pay_what_another_process_submitted(self, tmp_path):
        """Probe P2: the line was written by another instance after this one loaded."""
        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server)
        path = tmp_path / "ops.jsonl"
        stale = _stale_ledger(path)
        _another_process_recorded(path, data["invoice"])

        result, raw = await run(tmp_path, client, operation_ledger=stale)

        assert result["error"] == "payment_state_unknown", raw
        assert wallet.pay_invoice.await_count == 0 and server.requests == []

    async def test_a_failed_append_never_reaches_the_wallet(self, tmp_path, monkeypatch):
        """Round 7 (operationLedger.write): the resumed paying state's same invoice is not
        submitted when its 'submitted' record cannot be written; the state stays paying."""
        from lightning_enable_mcp.idempotent_wallet import IdempotentWallet

        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paying", server)
        ledger = OperationLedger(tmp_path / "ops.jsonl")
        monkeypatch.setattr(ledger, "_append", lambda line: (_ for _ in ()).throw(OSError(28, "full")))
        client.wallet = IdempotentWallet(wallet, ledger)

        result, raw = await run(tmp_path, client, operation_ledger=ledger)

        assert result["error"] == "payment_refused" and result["retryable"] is True, raw
        assert result["paid"] is False
        assert wallet.pay_invoice.await_count == 0
        files = list((tmp_path / "signup").glob("signup-*.json"))
        assert [json.loads(f.read_text(encoding="utf-8"))["phase"] for f in files] == ["paying"]

    async def test_never_submitted_and_unexpired_pays_the_same_invoice_without_stepping_back(
        self, tmp_path, monkeypatch
    ):
        from lightning_enable_mcp.tools import _signup_state as ss

        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server)
        phases: list[str] = []
        real_save = ss.SignupState.save

        def spy(self, *a, **k):
            phases.append(self.phase)
            return real_save(self, *a, **k)

        monkeypatch.setattr(ss.SignupState, "save", spy)

        result, raw = await run(
            tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
        )

        assert result["success"] is True, raw
        assert wallet.pay_invoice.await_count == 1
        assert wallet.pay_invoice.await_args.args[0] == data["invoice"]
        assert server.challenges() == 0
        assert "challenge" not in phases, phases

    async def test_a_confirmation_request_leaves_the_state_paying(self, tmp_path, monkeypatch):
        from lightning_enable_mcp.tools import create_account as ca

        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server)

        async def needs_confirmation(*a, **k):
            return json.dumps({"success": False, "requiresConfirmation": True})

        monkeypatch.setattr(ca, "_gate_payment", needs_confirmation)

        result, raw = await run(
            tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
        )

        assert result.get("requiresConfirmation") is True, raw
        on_disk = read_state(tmp_path)
        assert on_disk["phase"] == "paying" and on_disk["invoice"] == data["invoice"]
        assert wallet.pay_invoice.await_count == 0

    async def test_payments_are_counted_across_two_processes(self, tmp_path):
        """Process A pays and is killed before ``paid``; process B, whose ledger was loaded
        earlier, is asked again with an expired invoice. One payment in total."""
        server = SignupServer()
        client, wallet = make_client(server)
        path = tmp_path / "ops.jsonl"
        b_ledger = _stale_ledger(path)
        data = write_net_state(tmp_path, "paying", server, expiresAt=EXPIRED)
        # A's wallet seam recorded the submission and paid once.
        _another_process_recorded(path, data["invoice"])
        payments_by_a = 1

        result, raw = await run(tmp_path, client, operation_ledger=b_ledger)

        assert payments_by_a + wallet.pay_invoice.await_count == 1, raw
        assert result["error"] == "payment_state_unknown"


# ── sell_url: the same rule for a paying claim ─────────────────────────────────────────


class TestSellUrlPaying:
    async def test_an_expired_paying_claim_is_not_paid(self, env, tmp_path):
        env["ledger"] = OperationLedger(tmp_path / "ops.jsonl")
        save_state(env, sell.PAYING)
        path = env["dir"] / "claim"
        state_path = next(path.glob("sell-*.json"))
        data = json.loads(state_path.read_text(encoding="utf-8"))
        data["expiresAt"] = (env["now"] - timedelta(minutes=1)).isoformat()
        state_path.write_text(json.dumps(data), encoding="utf-8")

        result, raw = await call(env)

        assert result["error"] == "payment_state_unknown", raw
        env["wallet"].pay_invoice.assert_not_called()
        assert env["stub"].requests == []
        assert only_state(env)["phase"] == "paying"

    async def test_a_stale_ledger_does_not_pay_a_claim_another_process_submitted(self, env, tmp_path):
        path = tmp_path / "ops.jsonl"
        env["ledger"] = _stale_ledger(path)
        save_state(env, sell.PAYING)
        _another_process_recorded(path, INVOICE)

        result, raw = await call(env)

        assert result["error"] == "payment_state_unknown", raw
        env["wallet"].pay_invoice.assert_not_called()

    async def test_never_submitted_pays_the_same_invoice_and_never_steps_back(
        self, env, tmp_path, monkeypatch
    ):
        env["ledger"] = OperationLedger(tmp_path / "ops.jsonl")
        save_state(env, sell.PAYING)
        env["stub"].posts.append((200, claimed_json(), None))
        phases: list[str] = []
        real_save = sell.ClaimState.save

        def spy(self, *a, **k):
            phases.append(self.phase)
            return real_save(self, *a, **k)

        monkeypatch.setattr(sell.ClaimState, "save", spy)

        result, raw = await call(env)

        assert result["success"] is True, raw
        env["wallet"].pay_invoice.assert_awaited_once()
        assert env["wallet"].pay_invoice.await_args.args[0] == INVOICE
        assert sell.CHALLENGE not in phases, phases
        assert env["stub"].quote_calls == 0


class TestSellUrlResumedPayingIsNeverSteppedBack:
    async def test_a_confirmation_request_on_a_resumed_paying_claim_keeps_it_paying(
        self, env, tmp_path
    ):
        from tests.test_producer_sell_url import make_budget, make_pending, setup_delivered
        from unittest.mock import MagicMock

        from lightning_enable_mcp.budget_service import ApprovalLevel

        env["ledger"] = OperationLedger(tmp_path / "ops.jsonl")
        budget = make_budget(ApprovalLevel.FORM_CONFIRM)
        pending = make_pending(
            nonce="ZZZ999", amount_sats=150, tool_name="pay_l402_challenge", destination=INVOICE
        )
        setup_delivered(budget, pending=pending)
        budget.validate_and_consume_confirmation = MagicMock(return_value=pending)
        env["budget"] = budget
        save_state(env, sell.PAYING)

        first, raw = await call(env)

        assert first.get("requiresConfirmation") is True, raw
        assert only_state(env)["phase"] == "paying"
        env["wallet"].pay_invoice.assert_not_called()

        env["stub"].posts.append((200, claimed_json(), None))
        second, raw2 = await call(env, confirmation_nonce="zzz999")

        assert second["success"] is True, raw2
        env["wallet"].pay_invoice.assert_awaited_once()
        assert env["wallet"].pay_invoice.await_args.args[0] == INVOICE
        assert env["stub"].quote_calls == 0

    async def test_a_budget_refusal_on_a_resumed_paying_claim_keeps_it_paying(self, env, tmp_path):
        from tests.test_producer_sell_url import make_budget

        from lightning_enable_mcp.budget_service import ApprovalLevel

        env["ledger"] = OperationLedger(tmp_path / "ops.jsonl")
        env["budget"] = make_budget(ApprovalLevel.DENY, denial="fixture limit")
        save_state(env, sell.PAYING)

        result, raw = await call(env)

        # Round 7 M4: refused by the budget before the wallet was asked -> payment_refused.
        assert result["error"] == "payment_refused", raw
        assert result["paid"] is False and result["retryable"] is True
        assert only_state(env)["phase"] == "paying"
        env["wallet"].pay_invoice.assert_not_called()


# ── Smoke 2: a wallet that can report on the hash is asked first ────────────────────────


class _LookupWallet:
    """A wallet with a payment lookup (like LND's TrackPaymentV2), scripted."""

    def __init__(self, outcome):
        from unittest.mock import AsyncMock

        self.outcome = outcome
        self.lookups: list[str] = []
        self.pay_invoice = AsyncMock(side_effect=self._pay)
        self.paid: list[str] = []

    async def _pay(self, invoice):
        from tests.test_signup_result_parity import PREIMAGE as SIGNUP_PREIMAGE

        self.paid.append(invoice)
        return SIGNUP_PREIMAGE

    async def lookup_payment(self, payment_hash):
        self.lookups.append(payment_hash)
        return self.outcome


class TestSignupPayingAsksTheWallet:
    async def _run(self, tmp_path, outcome, ledger_lines=None):
        import hashlib

        from lightning_enable_mcp.operation_ledger import OperationLedger
        from tests.test_signup_result_parity import PREIMAGE as SIGNUP_PREIMAGE
        from tests.test_signup_result_parity import (
            Server, make_client, run as parity_run, write_state,
        )

        # The hash the preimage proves (a settled report is checked against it).
        self.payment_hash = hashlib.sha256(bytes.fromhex(SIGNUP_PREIMAGE)).hexdigest()
        path = write_state(tmp_path, "paying", paymentHash=self.payment_hash)
        ops = tmp_path / "ops.jsonl"
        if ledger_lines:
            ops.write_text(ledger_lines, encoding="utf-8")
        server = Server()
        client, _ = make_client(server)
        wallet = _LookupWallet(outcome)
        client.wallet = wallet
        result = await parity_run(tmp_path, client, operation_ledger=OperationLedger(ops))
        return result, server, wallet, path

    async def test_settled_becomes_paid_and_the_retry_proceeds_without_paying(self, tmp_path):
        from lightning_enable_mcp.wallet_errors import PaymentLookup
        from tests.test_signup_result_parity import MACAROON
        from tests.test_signup_result_parity import PREIMAGE as SIGNUP_PREIMAGE

        result, server, wallet, _ = await self._run(
            tmp_path, PaymentLookup(PaymentLookup.SETTLED, SIGNUP_PREIMAGE)
        )

        assert wallet.lookups == [self.payment_hash]
        assert wallet.paid == []
        assert result["success"] is True, result
        assert result["paidThisCall"] is False
        auth = server.requests[-1].headers["Authorization"]
        assert auth == f"L402 {MACAROON}:{SIGNUP_PREIMAGE}"

    async def test_not_found_with_a_clean_ledger_pays_the_same_invoice(self, tmp_path):
        from lightning_enable_mcp.wallet_errors import PaymentLookup
        from tests.test_signup_result_parity import INVOICE

        result, _, wallet, _ = await self._run(tmp_path, PaymentLookup(PaymentLookup.NOT_FOUND))

        assert wallet.paid == [INVOICE]
        assert result["success"] is True, result

    @pytest.mark.parametrize("status", ["unknown", "failed_but_ledger_submitted"])
    async def test_otherwise_unknown_with_a_final_recovery_and_no_free_retry_promise(
        self, tmp_path, status
    ):
        from lightning_enable_mcp.idempotent_wallet import _derive_operation_id
        from lightning_enable_mcp.operation_ledger import OperationLedger
        from lightning_enable_mcp.wallet_errors import PaymentLookup
        from tests.test_signup_result_parity import INVOICE

        lines = None
        outcome = PaymentLookup(PaymentLookup.UNKNOWN)
        if status != "unknown":
            outcome = PaymentLookup(PaymentLookup.FAILED)
            other = tmp_path / "recorded.jsonl"
            OperationLedger(other).record_submitted(_derive_operation_id(INVOICE), 100, "fixture")
            lines = other.read_text(encoding="utf-8")

        result, server, wallet, path = await self._run(tmp_path, outcome, lines)

        assert wallet.paid == [] and server.requests == [], result
        assert result["error"] == "payment_state_unknown"
        assert result["retryable"] is False
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}
        assert "retryDeadlineNote" not in json.dumps(result)
        assert "pays nothing" not in result["message"]
        assert json.loads(path.read_text(encoding="utf-8"))["phase"] == "paying"


class TestSellUrlPayingAsksTheWallet:
    def _arrange(self, env, outcome):
        import hashlib

        from lightning_enable_mcp.operation_ledger import OperationLedger
        from tests.test_producer_sell_url import save_state

        save_state(
            env, sell.PAYING, payment_hash=hashlib.sha256(bytes.fromhex(PREIMAGE)).hexdigest()
        )
        env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
        wallet = _LookupWallet(outcome)
        wallet.pay_invoice = AsyncMock(return_value=PREIMAGE)
        env["wallet"] = wallet
        return wallet

    async def test_settled_is_redeemed_without_paying(self, env):
        from lightning_enable_mcp.wallet_errors import PaymentLookup

        wallet = self._arrange(env, PaymentLookup(PaymentLookup.SETTLED, PREIMAGE))
        env["stub"].posts.append((200, claimed_json(), None))

        result, raw = await call(env)

        assert wallet.lookups and wallet.pay_invoice.await_count == 0
        assert result["success"] is True, raw
        assert env["stub"].post_requests[-1].headers["Authorization"].endswith(":" + PREIMAGE)

    @pytest.mark.parametrize("status", ["not_found", "failed", "unsupported"])
    async def test_certain_or_unsupported_falls_back_to_the_ledger_rule(self, env, status):
        from lightning_enable_mcp.wallet_errors import PaymentLookup

        wallet = self._arrange(env, PaymentLookup(status))
        env["stub"].posts.append((200, claimed_json(), None))

        result, raw = await call(env)

        assert wallet.pay_invoice.await_count == 1 and result["success"] is True, raw

    async def test_unknown_answers_payment_state_unknown_and_pays_nothing(self, env):
        from lightning_enable_mcp.wallet_errors import PaymentLookup

        wallet = self._arrange(env, PaymentLookup(PaymentLookup.UNKNOWN))

        result, raw = await call(env)

        assert wallet.pay_invoice.await_count == 0 and env["stub"].post_requests == []
        assert result["error"] == "payment_state_unknown" and result["retryable"] is False, raw
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}


async def test_a_settled_report_whose_preimage_does_not_match_the_hash_is_unknown():
    from lightning_enable_mcp.tools.create_account import ask_wallet_about_payment
    from lightning_enable_mcp.wallet_errors import PaymentLookup

    wallet = _LookupWallet(PaymentLookup(PaymentLookup.SETTLED, "cd" * 32))
    outcome = await ask_wallet_about_payment(wallet, "aa" * 32)
    assert outcome.status == PaymentLookup.UNKNOWN


# ── A paying state refused by the storage preflight: no free-retry promise ──────────────


def _assert_paying_wording(answer: dict, subject: str, again: str) -> None:
    """The coordinator's ruled shape (both ports): the ordinary refusal's members, paid
    "unknown", paidThisCall false, retryable true, NO recovery block, the .NET wording."""
    text = json.dumps(answer)
    assert "pays nothing" not in text and "retries with the saved payment" not in text, text
    assert answer["stage"] == "preflight" and answer["host"] == "mcp_server"
    assert answer["paid"] == "unknown" and answer["paidThisCall"] is False
    assert answer["retryable"] is True
    assert "recovery" not in answer and "keyRecovery" not in answer
    directory = answer["directory"]
    assert answer["message"] == (
        f"The MCP server cannot create an owner-only file in {directory}, so a new API key could "
        f"not be saved. This call paid nothing and sent nothing, but this {subject} was already "
        "at the payment step, so its saved invoice may have reached the wallet. Do not pay "
        "again. A person can fix that directory's permissions on the machine running the MCP "
        f"server; then {again}. The next call asks the wallet (when the wallet can answer) or "
        f"the operation ledger about this payment: it never pays this {subject} a second time, "
        "and it finishes only if the payment can be confirmed."
    )


async def test_signup_paying_refused_for_storage_is_worded_truthfully(tmp_path, monkeypatch):
    from lightning_enable_mcp import credential_store as store
    from tests.test_signup_result_parity import Server, make_client, run as parity_run, write_state

    write_state(tmp_path, "paying")
    monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")
    client, wallet = make_client(Server())

    answer = await parity_run(
        tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
    )

    assert answer["error"] == "storage_not_writable", answer
    _assert_paying_wording(
        answer, "signup", "call create_lightning_enable_account again with the same email"
    )
    assert wallet.pay_invoice.await_count == 0


async def test_sell_url_paying_refused_for_storage_is_worded_truthfully(env, monkeypatch):
    from lightning_enable_mcp import credential_store as store
    from tests.test_producer_sell_url import save_state

    save_state(env, sell.PAYING)
    # A ledger that has never seen the invoice: the call would pay it, so storage is checked.
    env["ledger"] = OperationLedger(env["dir"] / "ops.jsonl")
    monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")

    answer, raw = await call(env)

    assert answer["error"] == "storage_not_writable", raw
    _assert_paying_wording(
        answer, "claim", "call sell_url again with exactly the same arguments"
    )
    assert env["wallet"].pay_invoice.await_count == 0


async def test_signup_paying_refused_not_durable_has_the_container_wording(tmp_path, monkeypatch):
    from lightning_enable_mcp import credential_store as store
    from tests.test_signup_result_parity import Server, make_client, run as parity_run, write_state

    write_state(tmp_path, "paying")
    monkeypatch.setattr(store, "storage_is_durable", lambda: False)
    client, wallet = make_client(Server())

    answer = await parity_run(
        tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
    )

    assert answer["error"] == "storage_not_durable", answer
    assert answer["paid"] == "unknown" and answer["retryable"] is True
    assert "recovery" not in answer
    assert answer["message"].startswith(
        "This MCP server runs in a container or a hosted deployment without "
        "LIGHTNING_ENABLE_PERSISTENT_STORAGE=1, so a new API key could not be saved safely. "
        "This call paid nothing and sent nothing, but this signup was already at the payment step"
    )
    assert "Mount persistent storage at the config directory" in answer["message"]
    assert "never pays this signup a second time" in answer["message"]
    assert wallet.pay_invoice.await_count == 0
