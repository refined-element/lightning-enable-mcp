"""``signupState.resultParity``: the Python port answers every signup scenario with the .NET
port's error code, stage, member names and value types (recursively; wording excluded).

The reference answers in ``fixtures/signup_parity/answers`` were produced by the .NET port's
real tool with the fixed inputs below (machine paths neutralised, fingerprints zeroed).
``fixtures/signup_parity/states`` holds the four state files the .NET port wrote for the same
inputs; ``TestNetStateInterop`` loads each of them through this tool.

Everything runs against a scripted signup server over ``httpx.MockTransport`` and a stubbed
wallet: no network, no payment. Temporary storage only; the machine's variables are removed.
"""

from __future__ import annotations

import json
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Optional
from unittest.mock import AsyncMock

import httpx
import pytest

from lightning_enable_mcp.tools import _signup_state as ss
from lightning_enable_mcp.tools import create_account as ca
from lightning_enable_mcp.tools.create_account import create_lightning_enable_account
from tests.test_credential_boundary_round4 import real_shape_key

FIXTURES = Path(__file__).parent / "fixtures" / "signup_parity"

# The fixed inputs of the reference set.
EMAIL = "agent@example.test"
API = "https://api.lightningenable.com"
PRICE = 100
PAYMENT_HASH = "a" * 64
TOKEN_EXPIRES_AT = "2026-12-29T04:04:48Z"
MERCHANT_ID = 123
INVOICE = "lnbc1000n1fixturesignupinvoice"
MACAROON = "fixture-string-signup-macaroon"
PREIMAGE = "a1" * 32
ISSUED = real_shape_key(41)

#: Scenarios where this port deliberately answers differently (reported, not copied).
DECLINED: set = set()


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


# ── Shapes ───────────────────────────────────────────────────────────────────────────


def value_type(value: Any) -> str:
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "bool"
    if isinstance(value, (int, float)):
        return "number"
    if isinstance(value, str):
        return "string"
    if isinstance(value, list):
        return "array"
    return "object"


def shape(value: Any) -> Any:
    """Member names and value types, recursively; every value's wording dropped."""
    if isinstance(value, dict):
        return {k: shape(v) for k, v in value.items()}
    return value_type(value)


def reference(name: str) -> dict:
    return json.loads((FIXTURES / "answers" / f"{name}.json").read_text(encoding="utf-8"))


def assert_parity(name: str, ours: dict) -> None:
    ref = reference(name)
    assert ours.get("error") == ref.get("error"), (name, ours.get("error"), ref.get("error"))
    assert ours.get("stage") == ref.get("stage"), (name, ours.get("stage"), ref.get("stage"))
    if ref.get("error") == "payment_state_unknown" and ref.get("stage") == "payment":
        # The fixed sentence per verdict is copied exactly from the .NET port.
        assert ours.get("detail") == ref.get("detail"), (name, ours.get("detail"))
    for flag in ("paid", "paidThisCall", "retryable", "success"):
        assert ours.get(flag) == ref.get(flag), (name, flag, ours.get(flag), ref.get(flag))
    assert shape(ours) == shape(ref), (
        f"{name}: member names or value types differ\nours: {json.dumps(shape(ours))}\n"
        f"ref:  {json.dumps(shape(ref))}"
    )


# ── The scripted server and wallet ───────────────────────────────────────────────────


class Server:
    """The signup endpoint: a POST without credentials gets the fixed 402; a POST with the
    paid token gets ``paid`` ("ok", "nokey", "409", "401", "503", "302", "drop"). ``first``
    overrides the first answer ("drop", "nokey")."""

    def __init__(self, paid: str = "ok", first: Optional[str] = None, token_expiry: bool = True):
        self.paid = paid
        self.first = first
        self.token_expiry = token_expiry
        self.requests: list[httpx.Request] = []

    def handler(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        auth = request.headers.get("Authorization")
        if not auth:
            if self.first == "drop":
                raise httpx.ConnectError("fixture-string connection refused", request=request)
            if self.first == "nokey":
                return httpx.Response(200, json={"status": "created", "email": EMAIL})
            body = {
                "paymentHash": PAYMENT_HASH,
                "expiresAt": (datetime.now(timezone.utc) + timedelta(minutes=10)).strftime(
                    "%Y-%m-%dT%H:%M:%SZ"
                ),
                "priceSats": PRICE,
            }
            if self.token_expiry:
                body["tokenExpiresAt"] = TOKEN_EXPIRES_AT
            return httpx.Response(
                402,
                headers={"WWW-Authenticate": f'L402 macaroon="{MACAROON}", invoice="{INVOICE}"'},
                json=body,
            )
        if self.paid == "drop":
            raise httpx.ConnectError("fixture-string connection reset", request=request)
        if self.paid == "401":
            return httpx.Response(401, json={"error": "invalid_l402_token"})
        if self.paid == "409":
            return httpx.Response(409, json={"error": "merchant_exists"})
        if self.paid == "409-other":
            return httpx.Response(409, json={"error": "conflict", "message": "fixture conflict"})
        if self.paid == "503":
            return httpx.Response(503, json={"error": "unavailable", "message": "try again later"})
        if self.paid == "302":
            return httpx.Response(302, headers={"Location": API + "/elsewhere"})
        if self.paid == "403":
            return httpx.Response(403, json={"error": "forbidden", "message": "not allowed"})
        if self.paid == "html":
            return httpx.Response(200, text="<html>fixture-string</html>")
        body = {
            "status": "created", "merchantId": MERCHANT_ID, "email": EMAIL,
            "planTier": "individual", "subscriptionStatus": "trialing",
            "trialEndsAt": "2027-01-21T04:04:48Z", "dashboardUrl": API + "/dashboard",
        }
        if self.paid != "nokey":
            body["apiKey"] = ISSUED
        return httpx.Response(200, json=body)


def make_client(server: Server, wallet_error: Optional[Exception] = None):
    from lightning_enable_mcp.l402_client import L402Challenge, L402Client

    async def pay(invoice: str) -> str:
        if wallet_error is not None:
            raise wallet_error
        return PREIMAGE

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(side_effect=pay)
    client = L402Client(wallet=wallet)
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(server.handler))
    client._select_best_challenge = lambda values: L402Challenge(
        macaroon=MACAROON, invoice=INVOICE, amount_msat=PRICE * 1000
    )
    client._get_invoice_amount_msat = lambda invoice: PRICE * 1000
    return client, wallet


def write_state(tmp_path: Path, phase: str, **extra) -> Path:
    """A state file in the .NET port's form with the fixed inputs."""
    data: dict = {
        "version": 1,
        "apiUrl": API,
        "email": EMAIL,
        "paymentHash": PAYMENT_HASH,
        "expiresAt": (datetime.now(timezone.utc) + timedelta(minutes=10)).strftime(
            "%Y-%m-%dT%H:%M:%S.0000000Z"
        ),
        "priceSats": PRICE,
        "phase": phase,
        "invoice": INVOICE,
        "macaroon": MACAROON,
        "challengedAt": "2026-12-22T04:04:48.0000000Z",
        "tokenExpiresAt": TOKEN_EXPIRES_AT,
    }
    if phase == "paid":
        data["preimage"] = PREIMAGE
    if phase == "done":
        for k in ("invoice", "macaroon"):
            data.pop(k)
        data["completedAt"] = "2026-12-22T04:05:00.0000000Z"
    data.update(extra)
    path = tmp_path / "signup" / ss.state_file_name(API, EMAIL)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data), encoding="utf-8")
    return path


async def run(tmp_path: Path, client, **kwargs) -> dict:
    kwargs.setdefault("config_path", str(tmp_path / "config.json"))
    raw = await create_lightning_enable_account(email=EMAIL, l402_client=client, **kwargs)
    return json.loads(raw)


def wallet_pending() -> Exception:
    from lightning_enable_mcp.wallet_errors import PaymentProofUnavailableError

    return PaymentProofUnavailableError(
        "Payment has not settled yet (tracking ID: fixture-1).", provider="fixture",
        tracking_id="fixture-1",
    )


# ── The scenarios ────────────────────────────────────────────────────────────────────


async def scenario(name: str, tmp_path: Path, monkeypatch) -> dict:
    from tests.key_file_blocker import block_key_files

    if name == "success_fresh":
        return await run(tmp_path, make_client(Server())[0])
    if name == "success_resumed_from_paid":
        write_state(tmp_path, "paid")
        return await run(tmp_path, make_client(Server())[0])
    if name in ("already_activated", "already_activated_no_key"):
        if name == "already_activated":
            (tmp_path / "config.json").write_text(
                json.dumps({"lightningEnableApiKey": ISSUED}), encoding="utf-8"
            )
            from lightning_enable_mcp.tools import _api_key_storage as keys

            write_state(
                tmp_path, "done", keyLocation="config", keyPath=str(tmp_path / "config.json"),
                keySha256=keys.fingerprint(ISSUED),
            )
        else:
            write_state(tmp_path, "done")
        return await run(tmp_path, make_client(Server())[0])
    if name == "merchant_exists_after_paid_retry":
        write_state(tmp_path, "paid")
        return await run(tmp_path, make_client(Server("409"))[0])
    if name == "paying_resume_unknown":
        write_state(tmp_path, "paying")
        return await run(tmp_path, make_client(Server())[0])
    if name == "paying_wallet_outcome_unknown":
        client, _ = make_client(
            Server(), wallet_error=RuntimeError("fixture-string wallet did not answer")
        )
        return await run(tmp_path, client)
    if name == "payment_unproven":
        return await run(tmp_path, make_client(Server(), wallet_error=wallet_pending())[0])
    if name == "signup_busy":
        from lightning_enable_mcp.credential_store import acquire_lock_file, release_lock_file

        monkeypatch.setattr(ca, "SIGNUP_LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)
        lock = ss.lock_path(tmp_path / "signup", API, EMAIL)
        lock.parent.mkdir(parents=True, exist_ok=True)
        token = acquire_lock_file(lock, 1, 600)
        try:
            return await run(tmp_path, make_client(Server())[0])
        finally:
            release_lock_file(lock, token)
    if name in ("signup_lock_failed_paid", "signup_lock_failed_no_state"):
        if name == "signup_lock_failed_paid":
            write_state(tmp_path, "paid")
        ss.lock_path(tmp_path / "signup", API, EMAIL).mkdir(parents=True)
        return await run(tmp_path, make_client(Server())[0])
    if name == "signup_state_unreadable":
        path = tmp_path / "signup" / ss.state_file_name(API, EMAIL)
        path.parent.mkdir(parents=True)
        path.write_text("fixture-string-not-json {", encoding="utf-8")
        return await run(tmp_path, make_client(Server())[0])
    if name == "invalid_l402_token_on_paying_call":
        return await run(tmp_path, make_client(Server("401"))[0])
    if name == "invalid_l402_token_resumed":
        write_state(tmp_path, "paid")
        return await run(tmp_path, make_client(Server("401"))[0])
    if name == "paid_retry_5xx":
        return await run(tmp_path, make_client(Server("503"))[0])
    if name == "paid_retry_5xx_no_token_deadline":
        return await run(tmp_path, make_client(Server("503", token_expiry=False))[0])
    if name == "paid_retry_network":
        return await run(tmp_path, make_client(Server("drop"))[0])
    if name == "api_key_not_returned":
        return await run(tmp_path, make_client(Server("nokey"))[0])
    if name == "api_key_not_saved":
        (tmp_path / "config.json").write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        return await run(tmp_path, make_client(Server())[0])
    if name == "unexpected_redirect":
        return await run(tmp_path, make_client(Server("302"))[0])
    if name == "key_missing_unpaid_2xx":
        return await run(tmp_path, make_client(Server(first="nokey"))[0])
    if name == "storage_refusal_with_paid_state":
        write_state(tmp_path, "paid")
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        return await run(tmp_path, make_client(Server())[0])
    if name == "conflict_409_not_merchant_exists":
        write_state(tmp_path, "paid")
        return await run(tmp_path, make_client(Server("409-other"))[0])
    if name == "paid_state_not_writable":
        from lightning_enable_mcp import credential_store as store

        write_state(tmp_path, "paid")
        monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")
        return await run(tmp_path, make_client(Server())[0])
    if name == "first_request_transport_failure":
        return await run(tmp_path, make_client(Server(first="drop"))[0])
    if name == "already_activated_key_gone":
        from lightning_enable_mcp.tools import _api_key_storage as keys

        # The recorded key is no longer where the state says it was.
        write_state(
            tmp_path, "done", keyLocation="config", keyPath=str(tmp_path / "config.json"),
            keySha256=keys.fingerprint(ISSUED),
        )
        return await run(tmp_path, make_client(Server())[0])
    if name == "merchant_exists_with_key_on_disk":
        from lightning_enable_mcp.tools import _api_key_storage as keys

        (tmp_path / "config.json").write_text(
            json.dumps({"lightningEnableApiKey": ISSUED}), encoding="utf-8"
        )
        write_state(tmp_path, "paid", pendingKeySha256=keys.fingerprint(ISSUED))
        return await run(tmp_path, make_client(Server("409"))[0])
    if name == "paid_retry_5xx_token_expired":
        write_state(tmp_path, "paid", tokenExpiresAt="2020-01-01T00:00:00Z")
        return await run(tmp_path, make_client(Server("503"))[0])
    if name == "paid_save_failed_then_5xx":
        real_save = ss.SignupState.save

        def save(self, allow_downgrade_from_paying=False):
            if self.phase == ss.PAID:
                raise OSError(28, "fixture-string disk full")
            return real_save(self, allow_downgrade_from_paying)

        monkeypatch.setattr(ss.SignupState, "save", save)
        return await run(tmp_path, make_client(Server("503"))[0])
    if name == "paying_state_storage_refused":
        from lightning_enable_mcp import credential_store as store

        from lightning_enable_mcp.operation_ledger import OperationLedger

        # A ledger that never saw the invoice: the paying rule is about to pay it, so the
        # storage check runs (contract phases.paying ORDER).
        write_state(tmp_path, "paying")
        monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")
        return await run(tmp_path, make_client(Server())[0],
                         operation_ledger=OperationLedger(tmp_path / "ops.jsonl"))
    if name in ("paying_lookup_unclear", "paying_ledger_records_submission",
                "paying_ledger_unreadable", "paying_invoice_expired", "paying_budget_refused"):
        from lightning_enable_mcp.idempotent_wallet import _derive_operation_id
        from lightning_enable_mcp.operation_ledger import OperationLedger
        from lightning_enable_mcp.wallet_errors import PaymentLookup
        from tests.test_round6_paying import _LookupWallet

        extra = {}
        if name == "paying_invoice_expired":
            extra["expiresAt"] = (datetime.now(timezone.utc) - timedelta(minutes=1)).strftime(
                "%Y-%m-%dT%H:%M:%S.0000000Z"
            )
        write_state(tmp_path, "paying", **extra)
        ops = tmp_path / "ops.jsonl"
        if name == "paying_ledger_records_submission":
            OperationLedger(ops).record_submitted(_derive_operation_id(INVOICE), PRICE, "fixture")
        if name == "paying_ledger_unreadable":
            # A complete line naming this invoice's operation that is not a record.
            op = _derive_operation_id(INVOICE).encode()
            ops.write_bytes(b'{"operationId":"' + op + b'",\xff}\n')
        client, _ = make_client(Server())
        if name == "paying_lookup_unclear":
            client.wallet = _LookupWallet(PaymentLookup(PaymentLookup.UNKNOWN))
        if name == "paying_budget_refused":
            from lightning_enable_mcp.l402_client import L402BudgetExceededError

            client._reserve = AsyncMock(
                side_effect=L402BudgetExceededError("Budget check failed: fixture-string limit")
            )
        return await run(tmp_path, client, operation_ledger=OperationLedger(ops))
    if name == "paying_ledger_write_refused":
        from lightning_enable_mcp.operation_ledger import LedgerWriteError

        client, _ = make_client(
            Server(), wallet_error=LedgerWriteError(tmp_path / "operations.jsonl", "OSError")
        )
        return await run(tmp_path, client)
    raise AssertionError(f"no scenario {name}")


SCENARIOS = sorted(p.stem for p in (FIXTURES / "answers").glob("*.json"))


def test_the_reference_set_is_complete():
    assert len(SCENARIOS) == 36
    assert "success_fresh" in SCENARIOS and "first_request_transport_failure" in SCENARIOS


@pytest.mark.parametrize("name", [n for n in SCENARIOS if n not in DECLINED])
async def test_same_error_stage_members_and_types_as_the_net_port(name, tmp_path, monkeypatch):
    ours = await scenario(name, tmp_path, monkeypatch)
    assert_parity(name, ours)


class TestStableCodesAfterPayment:
    """The coordinator's stable names (the server's text moves to detail/message)."""

    async def test_another_refusal_of_the_paid_token_is_signup_refused(self, tmp_path):
        ours = await run(tmp_path, make_client(Server("403"))[0])
        assert ours["error"] == "signup_refused" and ours["stage"] == "signup_retry", ours
        assert ours["httpStatus"] == 403 and ours["detail"] == "not allowed"
        assert ours["paid"] is True and ours["retryable"] is False
        assert ours["recovery"]["method"] == "support"

    async def test_a_non_json_2xx_after_payment_is_invalid_response(self, tmp_path):
        ours = await run(tmp_path, make_client(Server("html"))[0])
        assert ours["error"] == "invalid_response", ours
        assert ours["stage"] == "signup_retry"
        assert ours["paid"] is True and ours["retryable"] is True
        assert ours["recovery"]["paymentSpent"] is True


async def test_a_paid_state_in_an_unwritable_directory_is_not_redeemed(tmp_path, monkeypatch):
    """Kept on purpose beyond the .NET port: the preflight's not-durable refusal does not stop
    a paid state (it finishes, as in .NET), but a directory where nothing can be written does:
    a key issued now would be lost for good, while the token stays redeemable after the fix."""
    from lightning_enable_mcp import credential_store as store

    server = Server()
    write_state(tmp_path, "paid")
    monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")

    ours = await run(tmp_path, make_client(server)[0])

    assert ours["error"] == "storage_not_writable" and ours["stage"] == "preflight", ours
    assert ours["paid"] is True and ours["paidThisCall"] is False
    assert ours["recovery"]["paymentSpent"] is True
    assert server.requests == [], "the paid token was not sent"


# ── State interop: the .NET port's files through this tool ──────────────────────────


def net_state(phase: str) -> dict:
    return json.loads((FIXTURES / "states" / f"dotnet-{phase}.json").read_text(encoding="utf-8"))


def place_net_state(tmp_path: Path, phase: str, **override) -> Path:
    data = {**net_state(phase), **override}
    path = tmp_path / "signup" / ss.state_file_name(API, EMAIL)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return path


class TestNetStateInterop:
    def test_the_file_name_hash_is_the_net_ports(self):
        assert ss.state_file_name(API, EMAIL) == "signup-a3be3f55d5d4d722.json"

    @pytest.mark.parametrize("phase", ["challenge", "paying", "paid", "done"])
    def test_every_net_phase_loads(self, phase, tmp_path):
        place_net_state(tmp_path, phase)
        state = ss.SignupState.load(tmp_path / "signup", API, EMAIL)
        assert state.phase == phase
        assert state.payment_hash == PAYMENT_HASH and state.price_sats == PRICE
        assert state.token_expires_at == TOKEN_EXPIRES_AT

    async def test_challenge_expired_is_replaced_and_paid_once(self, tmp_path):
        place_net_state(tmp_path, "challenge")  # its invoice expired at write time
        server = Server()
        client, wallet = make_client(server)

        result = await run(tmp_path, client)

        assert result["success"] is True, result
        assert wallet.pay_invoice.await_count == 1
        assert sum(1 for r in server.requests if not r.headers.get("Authorization")) == 1

    async def test_challenge_unexpired_is_reused_without_a_new_402(self, tmp_path):
        place_net_state(
            tmp_path, "challenge",
            expiresAt=(datetime.now(timezone.utc) + timedelta(minutes=5)).strftime(
                "%Y-%m-%dT%H:%M:%S.1234567Z"
            ),
        )
        server = Server()
        client, wallet = make_client(server)

        result = await run(tmp_path, client)

        assert result["success"] is True, result
        assert wallet.pay_invoice.await_count == 1
        assert all(r.headers.get("Authorization") for r in server.requests), "no new 402"

    async def test_paying_answers_unknown_and_pays_nothing(self, tmp_path):
        place_net_state(tmp_path, "paying")
        client, wallet = make_client(Server())

        result = await run(tmp_path, client)

        assert result["error"] == "payment_state_unknown" and result["paidThisCall"] is False
        # A final answer: the support block with the hash, no retry block (resultParity).
        assert result["retryable"] is False
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}
        assert result["recovery"]["paymentHash"] == PAYMENT_HASH
        assert wallet.pay_invoice.await_count == 0

    async def test_paid_is_redeemed_with_the_saved_token_and_pays_nothing(self, tmp_path):
        place_net_state(tmp_path, "paid")
        server = Server()
        client, wallet = make_client(server)

        result = await run(tmp_path, client)

        assert result["success"] is True and result["paidThisCall"] is False, result
        assert wallet.pay_invoice.await_count == 0
        assert server.requests[0].headers["Authorization"] == f"L402 {MACAROON}:{PREIMAGE}"
        path = tmp_path / "signup" / ss.state_file_name(API, EMAIL)
        assert json.loads(path.read_text(encoding="utf-8"))["phase"] == "done"

    async def test_done_answers_already_activated(self, tmp_path):
        place_net_state(tmp_path, "done", keyPath=str(tmp_path / "config.json"))
        client, wallet = make_client(Server())

        result = await run(tmp_path, client)

        assert result["stage"] == "already_activated" and result["paid"] is True
        assert wallet.pay_invoice.await_count == 0


class TestPythonStateForTheNetPort:
    """The four phases as this port writes them (the .NET side loads the same shape)."""

    async def test_the_written_files_carry_the_net_ports_members(self, tmp_path):
        net_members = {
            phase: set(net_state(phase)) for phase in ("challenge", "paying", "paid", "done")
        }
        state = ss.SignupState(directory=tmp_path / "signup", api_url=API, email=EMAIL)
        state.payment_hash, state.expires_at = PAYMENT_HASH, "2026-12-22T05:00:00Z"
        state.price_sats, state.token_expires_at = PRICE, TOKEN_EXPIRES_AT
        state.invoice, state.macaroon = INVOICE, MACAROON
        state.challenged_at = "2026-12-22T04:04:48Z"
        written: dict = {}
        for phase in ("challenge", "paying", "paid"):
            state.phase = phase
            if phase == "paid":
                state.preimage = PREIMAGE
            state.save()
            written[phase] = json.loads(state.file_path.read_text(encoding="utf-8"))
        state.key_location, state.key_path, state.key_sha256 = "config", "fixture-dir", "0" * 64
        state.mark_done()
        written["done"] = json.loads(state.file_path.read_text(encoding="utf-8"))
        for phase, data in written.items():
            assert set(data) == net_members[phase], (phase, set(data) ^ net_members[phase])
            assert state.file_path.name == "signup-a3be3f55d5d4d722.json"
