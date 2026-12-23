"""The signup's pending-payment record (``shared/credential-boundary.json`` ``signupState``).

No sequence of calls for the same API URL and email pays a second fee. Every test counts the
wallet's payments. The real ``L402Client`` runs against a scripted signup server over
``httpx.MockTransport``; the challenge parse is stubbed (fixture invoices are not BOLT11).
Temporary storage only; the machine's variables are removed.
"""

from __future__ import annotations

import asyncio
import base64
import hashlib
import json
import os
import stat
import sys
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import AsyncMock

import httpx
import pytest

from lightning_enable_mcp.tools import _signup_state as ss
from lightning_enable_mcp.tools import create_account as ca
from lightning_enable_mcp.tools.create_account import create_lightning_enable_account
from tests.test_credential_boundary_round4 import real_shape_key
from tests.test_sell_url_boundary import CONTRACT

EMAIL = "agent@example.test"
API = "https://api.lightningenable.com"
SIGNUP = API + "/api/signup/l402"
NOW = datetime.now(timezone.utc).replace(microsecond=0)


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def fixture_preimage(n: int) -> str:
    return hashlib.sha256(f"test-input-preimage-{n}".encode()).hexdigest()


def fixture_macaroon(n: int, expires: datetime) -> str:
    raw = f"test-input-macaroon-{n}\npath = /api/signup/l402\nexpires = {int(expires.timestamp())}\n"
    return base64.b64encode(raw.encode()).decode()


class SignupServer:
    """The signup endpoint, scripted: a POST without credentials gets a 402 (invoice,
    macaroon, payment hash, invoice expiry); a POST with a valid paid token creates the
    account once and answers 409 merchant_exists after that. ``script`` holds one-shot
    behaviours for the next paid requests: "500", "drop" (create the account, lose the
    response), "drop-before" (lose the request), "401", "nokey"."""

    def __init__(self) -> None:
        self.requests: list[httpx.Request] = []
        self.minted: dict[str, tuple[str, str, int]] = {}  # macaroon -> (hash, invoice, n)
        self.preimages: dict[str, str] = {}  # invoice -> preimage
        self.accounts: dict[str, str] = {}  # email -> key
        self.script: list[str] = []
        self.token_expiry = NOW + timedelta(hours=1)
        #: Whether the 402 states ``tokenExpiresAt`` (a newer server) or not (an older one).
        self.states_token_expiry = False

    def mint(self) -> tuple[str, str, str, int]:
        n = len(self.minted) + 1
        preimage = fixture_preimage(n)
        payment_hash = hashlib.sha256(bytes.fromhex(preimage)).hexdigest()
        invoice = f"lnbc1u1ptestinput{n:04d}"
        macaroon = fixture_macaroon(n, self.token_expiry)
        self.minted[macaroon] = (payment_hash, invoice, n)
        self.preimages[invoice] = preimage
        return macaroon, invoice, payment_hash, n

    def handler(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        email = json.loads(request.content)["email"].strip().lower()
        auth = request.headers.get("Authorization")
        if not auth:
            macaroon, invoice, payment_hash, _ = self.mint()
            return httpx.Response(
                402,
                headers={"WWW-Authenticate": f'L402 macaroon="{macaroon}", invoice="{invoice}"'},
                json={
                    "paymentHash": payment_hash,
                    "expiresAt": (NOW + timedelta(minutes=10)).strftime("%Y-%m-%dT%H:%M:%SZ"),
                    "priceSats": 100,
                    **(
                        {"tokenExpiresAt": self.token_expiry.strftime("%Y-%m-%dT%H:%M:%SZ")}
                        if self.states_token_expiry else {}
                    ),
                },
            )
        macaroon, _, preimage = auth.removeprefix("L402 ").partition(":")
        minted = self.minted.get(macaroon)
        if minted is None or hashlib.sha256(bytes.fromhex(preimage)).hexdigest() != minted[0]:
            return httpx.Response(401)
        action = self.script.pop(0) if self.script else None
        if action == "drop-before":
            raise httpx.ConnectError("lost", request=request)
        if action == "500":
            return httpx.Response(500, json={"error": "signup_failed"})
        if action == "401":
            return httpx.Response(401)
        if email in self.accounts:
            return httpx.Response(
                409, json={"error": "merchant_exists", "message": "Sign in via the dashboard."}
            )
        key = real_shape_key(60 + len(self.accounts))
        self.accounts[email] = key
        if action == "drop":
            raise httpx.ReadError("lost", request=request)
        body = {
            "status": "created", "merchantId": 700 + len(self.accounts), "email": email,
            "planTier": "individual", "subscriptionStatus": "trialing",
            "dashboardUrl": API + "/dashboard",
        }
        if action != "nokey":
            body["apiKey"] = key
        return httpx.Response(200, json=body)

    def paid_requests(self) -> int:
        return sum(1 for r in self.requests if r.headers.get("Authorization"))

    def challenges(self) -> int:
        return sum(1 for r in self.requests if not r.headers.get("Authorization"))


def make_client(server: SignupServer):
    from lightning_enable_mcp.l402_client import L402Challenge, L402Client

    wallet = AsyncMock()

    async def pay(invoice: str) -> str:
        return server.preimages[invoice]

    wallet.pay_invoice = AsyncMock(side_effect=pay)
    client = L402Client(wallet=wallet)
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(server.handler))

    def select(values):
        import re

        m = re.search(r'macaroon="([^"]+)", invoice="([^"]+)"', values[0])
        return L402Challenge(macaroon=m.group(1), invoice=m.group(2), amount_msat=100_000)

    client._select_best_challenge = select
    client._get_invoice_amount_msat = lambda invoice: 100_000
    return client, wallet


async def run(tmp_path, client, email=EMAIL, **kwargs) -> tuple[dict, str]:
    kwargs.setdefault("config_path", str(tmp_path / "config.json"))
    raw = await create_lightning_enable_account(email=email, l402_client=client, **kwargs)
    return json.loads(raw), raw


def state_dir(tmp_path) -> Path:
    return tmp_path / "signup"


def state_file(tmp_path, email=EMAIL, api=API) -> Path:
    return state_dir(tmp_path) / ss.state_file_name(api, email)


def read_state(tmp_path, email=EMAIL) -> dict:
    return json.loads(state_file(tmp_path, email).read_text(encoding="utf-8"))


def write_net_state(tmp_path, phase: str, server: SignupServer, **extra) -> dict:
    """A state file in the form the .NET port writes (System.Text.Json: camelCase, nulls
    written, a BOM-less UTF-8 file, round-trip timestamps with seven fractional digits)."""
    macaroon, invoice, payment_hash, n = server.mint()
    data = {
        "version": 1,
        "apiUrl": API,
        "email": EMAIL,
        "paymentHash": payment_hash,
        "expiresAt": (NOW + timedelta(minutes=10)).strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        "priceSats": 100,
        "phase": phase,
        "invoice": invoice,
        "macaroon": macaroon,
        "preimage": server.preimages[invoice] if phase == "paid" else None,
        "keyLocation": None,
        "keyPath": None,
        "keySha256": None,
        "pendingKeySha256": None,
        "challengedAt": NOW.strftime("%Y-%m-%dT%H:%M:%SZ"),
        "completedAt": None,
    }
    data.update(extra)
    path = state_file(tmp_path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return data


# ══ The file: name, hash, fields ══════════════════════════════════════════════════════


class TestTheFile:
    def test_name_and_hash_follow_the_contract(self):
        spec = CONTRACT["signupState"]
        assert spec["file"] == "signup/signup-{hash}.json"
        material = "https://api.lightningenable.com|agent@example.test"
        expected = hashlib.sha256(material.encode()).hexdigest()[:16]
        assert ss.signup_hash("HTTPS://API.LightningEnable.com/", "  Agent@Example.TEST ") == expected
        assert ss.state_file_name(API, EMAIL) == f"signup-{expected}.json"

    def test_the_path_is_kept_and_only_scheme_and_host_are_lowered(self):
        assert ss.normalize_api_url("HTTP://Dev.Example:8080/Base/") == "http://dev.example:8080/Base"

    @pytest.mark.parametrize(
        "content",
        ["{not json", "[1]", json.dumps({"version": 1, "apiUrl": API, "email": "x@y.test",
                                          "phase": "paid"}),
         json.dumps({"version": 1, "apiUrl": API, "email": EMAIL, "phase": "later"})],
        ids=["unparseable", "not-object", "other-email", "unknown-phase"],
    )
    async def test_an_unreadable_record_is_never_read_as_nothing_paid(self, tmp_path, content):
        server = SignupServer()
        client, wallet = make_client(server)
        path = state_file(tmp_path)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

        result, raw = await run(tmp_path, client)

        assert result["error"] == "signup_state_unreadable", raw
        assert result["paid"] == "unknown" and result["paidThisCall"] is False
        assert server.requests == [] and wallet.pay_invoice.await_count == 0
        assert path.read_text(encoding="utf-8") == content, "never overwritten"

    async def test_a_written_file_has_exactly_the_contract_fields(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["500"]
        await run(tmp_path, client)
        data = read_state(tmp_path)
        assert set(data) <= set(CONTRACT["signupState"]["fields"]) | {"tokenExpiresAt"}
        assert "tokenExpiresAt" not in data, "an older server's 402 states none"
        assert data["version"] == 1 and data["phase"] == "paid"
        assert data["apiUrl"] == API and data["email"] == EMAIL
        assert wallet.pay_invoice.await_count == 1


# ══ The phases ════════════════════════════════════════════════════════════════════════


class TestPhases:
    async def test_a_fresh_signup_ends_done_with_its_secrets_removed(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)

        result, raw = await run(tmp_path, client)

        assert result["success"] is True, raw
        data = read_state(tmp_path)
        assert data["phase"] == "done"
        for secret in ("invoice", "macaroon", "preimage"):
            assert data.get(secret) is None
        assert data["keySha256"] == hashlib.sha256(server.accounts[EMAIL].encode()).hexdigest()
        assert data["keyLocation"] == "config" and data.get("pendingKeySha256") is None
        assert data["completedAt"].endswith("Z") and data["paymentHash"]
        assert wallet.pay_invoice.await_count == 1

    async def test_challenge_and_paying_are_on_disk_before_the_wallet_is_asked(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        seen: list[dict] = []

        async def pay(invoice):
            seen.append(read_state(tmp_path))
            return server.preimages[invoice]

        wallet.pay_invoice.side_effect = pay
        original = client._http_client.request

        async def spy(*args, **kwargs):
            if (kwargs.get("headers") or {}).get("Authorization"):
                seen.append(read_state(tmp_path))
            return await original(*args, **kwargs)

        client._http_client.request = spy
        await run(tmp_path, client)

        assert seen[0]["phase"] == "paying" and seen[0]["invoice"] and seen[0]["macaroon"]
        assert seen[1]["phase"] == "paid" and seen[1]["preimage"]
        assert wallet.pay_invoice.await_count == 1

    async def test_a_challenge_is_on_disk_when_the_payment_is_refused_by_budget(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)

        result, _ = await run(tmp_path, client, max_sats=10)

        assert result["success"] is False
        assert wallet.pay_invoice.await_count == 0
        assert not state_file(tmp_path).exists() or read_state(tmp_path)["phase"] == "challenge"


class TestCrashAfterPayment:
    async def test_paid_state_written_by_net_retries_and_pays_nothing(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paid", server)

        result, raw = await run(tmp_path, client)

        assert result["success"] is True, raw
        assert wallet.pay_invoice.await_count == 0
        assert server.challenges() == 0 and server.paid_requests() == 1
        assert read_state(tmp_path)["phase"] == "done"

    async def test_a_lost_retry_is_retryable_and_the_next_call_finishes(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["drop-before"]

        first, raw = await run(tmp_path, client)

        assert first["success"] is False and first["paid"] is True
        assert first["retryable"] is True, raw
        assert first["error"] == "network_error" and first["stage"] == "signup_retry"
        assert "same email" in first["message"] and "pays nothing" in first["message"]
        assert read_state(tmp_path)["phase"] == "paid"

        second, raw = await run(tmp_path, client)

        assert second["success"] is True, raw
        assert wallet.pay_invoice.await_count == 1
        assert server.challenges() == 1


class TestLostResponseAfterCreation:
    async def test_409_then_already_activated_and_never_a_second_fee(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["drop"]

        first, raw = await run(tmp_path, client)
        assert first["paid"] is True and first["retryable"] is True, raw

        second, raw = await run(tmp_path, client)
        assert second["success"] is False, raw
        assert second["error"] == "merchant_exists"
        assert second["paid"] is True and second["retryable"] is False
        assert second["recovery"]["method"] == "dashboard"
        assert "do not pay again" in second["recovery"]["instructions"].lower()
        assert read_state(tmp_path)["phase"] == "done"

        before = len(server.requests)
        third, raw = await run(tmp_path, client)
        assert len(server.requests) == before, "no request that could charge"
        assert third["stage"] == "already_activated" and third["alreadyActivated"] is True
        assert third["paidThisCall"] is False
        assert wallet.pay_invoice.await_count == 1


class TestDone:
    async def test_done_answers_already_activated_with_the_stored_key(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        await run(tmp_path, client)

        before = len(server.requests)
        result, raw = await run(tmp_path, client)

        assert len(server.requests) == before
        assert result["success"] is True and result["stage"] == "already_activated", raw
        storage = result["apiKeyStorage"]
        assert storage["written"] is True and storage["location"] == "config"
        assert storage["active"] is True
        assert wallet.pay_invoice.await_count == 1

    async def test_done_written_by_net(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        key_file = tmp_path / "account-9.key"
        key_file.write_text("x\n", encoding="utf-8")
        write_net_state(
            tmp_path, "done", server, invoice=None, macaroon=None, preimage=None,
            keyLocation="key_file", keyPath=str(key_file),
            keySha256=hashlib.sha256(b"x").hexdigest(),
            completedAt=NOW.strftime("%Y-%m-%dT%H:%M:%S.0000000Z"),
        )

        result, raw = await run(tmp_path, client)

        assert result["stage"] == "already_activated", raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert server.requests == [] and wallet.pay_invoice.await_count == 0


class TestPaying:
    async def test_paying_with_no_ledger_is_payment_state_unknown(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paying", server)

        result, raw = await run(tmp_path, client)

        assert result["error"] == "payment_state_unknown", raw
        assert result["paid"] == "unknown" and result["retryable"] is False
        assert wallet.pay_invoice.await_count == 0 and server.requests == []

    async def test_paying_the_ledger_knows_is_payment_state_unknown(self, tmp_path):
        from lightning_enable_mcp.idempotent_wallet import _derive_operation_id
        from lightning_enable_mcp.operation_ledger import OperationLedger

        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server)
        ledger = OperationLedger(tmp_path / "ops.jsonl")
        ledger.record_submitted(_derive_operation_id(data["invoice"]), 100, "test")

        result, raw = await run(tmp_path, client, operation_ledger=ledger)

        assert result["error"] == "payment_state_unknown", raw
        assert wallet.pay_invoice.await_count == 0 and server.requests == []

    async def test_paying_the_ledger_never_saw_pays_the_saved_invoice_once(self, tmp_path):
        from lightning_enable_mcp.operation_ledger import OperationLedger

        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "paying", server)

        result, raw = await run(
            tmp_path, client, operation_ledger=OperationLedger(tmp_path / "ops.jsonl")
        )

        assert result["success"] is True, raw
        assert wallet.pay_invoice.await_count == 1
        assert wallet.pay_invoice.await_args.args[0] == data["invoice"]
        assert server.challenges() == 0


class TestChallenge:
    async def test_an_unexpired_challenge_is_reused(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        data = write_net_state(tmp_path, "challenge", server)

        result, raw = await run(tmp_path, client)

        assert result["success"] is True, raw
        assert server.challenges() == 0, "no new challenge requested"
        assert wallet.pay_invoice.await_args.args[0] == data["invoice"]
        assert wallet.pay_invoice.await_count == 1

    async def test_an_expired_challenge_is_replaced(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        old = write_net_state(
            tmp_path, "challenge", server,
            expiresAt=(NOW - timedelta(minutes=1)).strftime("%Y-%m-%dT%H:%M:%SZ"),
        )

        result, raw = await run(tmp_path, client)

        assert result["success"] is True, raw
        assert server.challenges() == 1
        assert wallet.pay_invoice.await_args.args[0] != old["invoice"]
        assert wallet.pay_invoice.await_count == 1


class TestPaidRetryAnswers:
    async def test_401_is_invalid_l402_token_and_the_state_stays_paid(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paid", server)
        server.script = ["401"]

        result, raw = await run(tmp_path, client)

        assert result["error"] == "invalid_l402_token", raw
        assert result["paid"] is True and result["retryable"] is False
        assert result["recovery"]["method"] == "dashboard"
        assert result["recovery"]["paymentHash"] == read_state(tmp_path)["paymentHash"]
        assert read_state(tmp_path)["phase"] == "paid"
        assert wallet.pay_invoice.await_count == 0

    async def test_500_is_retryable_with_the_hedged_deadline(self, tmp_path):
        # The signup 402 states no token deadline: limited-time wording, no timestamp (the
        # invoice's expiry is never named as the deadline).
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["500"]

        result, raw = await run(tmp_path, client)

        assert result["paid"] is True and result["retryable"] is True, raw
        assert result["recovery"]["tokenExpiresAt"] is None
        note = result["recovery"]["retryDeadlineNote"]
        assert (
            "for a limited time after the challenge (about an hour on current servers, set by "
            "the server)"
        ) in note
        assert (NOW + timedelta(minutes=10)).strftime("%Y-%m-%dT%H:%M") not in raw
        assert server.token_expiry.strftime("%Y-%m-%dT%H:%M") not in raw
        assert read_state(tmp_path)["phase"] == "paid"
        assert wallet.pay_invoice.await_count == 1

    async def test_2xx_without_a_key_is_key_not_returned_and_stays_paid(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["nokey"]

        result, raw = await run(tmp_path, client)

        assert result["error"] == "api_key_not_returned", raw
        assert result["phase"] == "paid"
        assert result["recovery"]["paymentHash"] == read_state(tmp_path)["paymentHash"]
        assert read_state(tmp_path)["phase"] == "paid"
        assert wallet.pay_invoice.await_count == 1

    async def test_a_stated_token_deadline_is_saved_and_named(self, tmp_path):
        server = SignupServer()
        server.states_token_expiry = True
        server.token_expiry = NOW + timedelta(days=3)
        client, wallet = make_client(server)
        server.script = ["500"]

        result, raw = await run(tmp_path, client)

        deadline = server.token_expiry.strftime("%Y-%m-%dT%H:%M:%SZ")
        assert read_state(tmp_path)["tokenExpiresAt"] == deadline
        assert result["recovery"]["tokenExpiresAt"] == deadline
        assert f"until {deadline}" in result["recovery"]["retryDeadlineNote"], raw
        assert "about an hour" not in result["recovery"]["retryDeadlineNote"]
        assert (NOW + timedelta(minutes=10)).strftime("%Y-%m-%dT%H:%M") not in raw
        assert wallet.pay_invoice.await_count == 1

        # A lock failure on the saved paid state names the same deadline.
        ss.lock_path(state_dir(tmp_path), API, EMAIL).mkdir()
        locked, raw = await run(tmp_path, client)
        assert locked["error"] == "signup_lock_failed"
        assert f"until {deadline}" in locked["recovery"]["retryDeadlineNote"], raw

    async def test_a_net_written_paid_state_with_token_expires_at(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paid", server, tokenExpiresAt="2026-12-29T04:04:48Z")
        server.script = ["500"]

        result, raw = await run(tmp_path, client)

        assert "until 2026-12-29T04:04:48Z" in result["recovery"]["retryDeadlineNote"], raw
        assert wallet.pay_invoice.await_count == 0

    def test_no_duration_is_hardcoded(self):
        import inspect

        source = inspect.getsource(ca)
        assert "7 days" not in source and "seven days" not in source.lower()

    def test_an_unreadable_token_expiry_gives_the_hedged_wording(self):
        note = ca.signup_retry_deadline_note(None)
        assert (
            "for a limited time after the challenge (about an hour on current servers, set by "
            "the server)"
        ) in note
        assert "Z" not in note.replace("LIGHTNING", "")


# ══ The lock ══════════════════════════════════════════════════════════════════════════


class TestLock:
    async def test_a_held_lock_answers_signup_busy(self, tmp_path, monkeypatch):
        from lightning_enable_mcp.credential_store import acquire_lock_file, release_lock_file

        monkeypatch.setattr(ca, "SIGNUP_LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)
        server = SignupServer()
        client, wallet = make_client(server)
        lock = ss.lock_path(state_dir(tmp_path), API, EMAIL)
        lock.parent.mkdir(parents=True, exist_ok=True)
        token = acquire_lock_file(lock, 1, 600)
        try:
            result, raw = await run(tmp_path, client)
        finally:
            release_lock_file(lock, token)

        assert result["error"] == "signup_busy" and result["stage"] == "signup_lock", raw
        assert result["retryable"] is True and result["paid"] == "unknown"
        assert result["paidThisCall"] is False
        # Decoded values: in the raw JSON a Windows path is escaped, so ``raw`` proves nothing.
        assert all(str(lock) not in value for _, value in _strings(result))
        assert server.requests == [] and wallet.pay_invoice.await_count == 0

    async def test_two_calls_at_once_one_is_busy_or_waits_and_one_fee(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)

        a, b = await asyncio.gather(run(tmp_path, client), run(tmp_path, client))

        stages = sorted([a[0].get("stage") or "", b[0].get("stage") or ""])
        assert wallet.pay_invoice.await_count == 1
        assert any(r[0]["success"] for r in (a, b))
        assert "already_activated" in stages or "signup_lock" in stages

    async def test_a_lock_that_cannot_be_created_answers_from_the_saved_state(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "paid", server)
        ss.lock_path(state_dir(tmp_path), API, EMAIL).mkdir()

        result, raw = await run(tmp_path, client)

        assert result["error"] == "signup_lock_failed", raw
        assert result["paid"] is True and result["paidThisCall"] is False
        assert result["retryable"] is True and "recovery" in result
        assert server.requests == [] and wallet.pay_invoice.await_count == 0

    async def test_lock_failed_with_done_is_already_activated(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        write_net_state(tmp_path, "done", server, invoice=None, macaroon=None, preimage=None)
        ss.lock_path(state_dir(tmp_path), API, EMAIL).mkdir()

        result, raw = await run(tmp_path, client)

        assert result["stage"] == "already_activated", raw
        assert wallet.pay_invoice.await_count == 0


# ══ Never in a result; owner-only; separate states ════════════════════════════════════


class TestBoundary:
    async def test_the_state_never_reaches_a_result(self, tmp_path):
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["500"]
        result, raw = await run(tmp_path, client)
        data = read_state(tmp_path)
        # The state's CONTENTS never reach a result. Its PATH does, by design, but only as
        # recovery.stateFile. Checked on the decoded values: in the raw JSON text a Windows
        # path's backslashes are escaped, so a substring test on ``raw`` proves nothing there.
        path = str(state_file(tmp_path))
        assert result["recovery"]["stateFile"] == path
        for where, value in _strings(result):
            for secret in (data["preimage"], data["macaroon"], data["invoice"]):
                assert secret not in value, where
            if path in value:
                assert where == ("recovery", "stateFile"), where
        for secret in (data["preimage"], data["macaroon"], data["invoice"]):
            assert secret not in raw
        assert wallet.pay_invoice.await_count == 1

    @pytest.mark.skipif(sys.platform == "win32", reason="POSIX permission bits")
    async def test_the_state_file_is_owner_only(self, tmp_path):
        server = SignupServer()
        client, _ = make_client(server)
        server.script = ["500"]
        await run(tmp_path, client)
        assert stat.S_IMODE(os.stat(state_file(tmp_path)).st_mode) == 0o600

    async def test_the_state_goes_through_the_one_writer(self, tmp_path, monkeypatch):
        from lightning_enable_mcp import credential_store as cs

        written: list[str] = []
        original = cs.write_credential_file

        def spy(path, contents, *a, **k):
            written.append(str(path))
            return original(path, contents, *a, **k)

        monkeypatch.setattr(ss, "write_credential_file", spy)
        server = SignupServer()
        client, _ = make_client(server)
        await run(tmp_path, client)
        assert str(state_file(tmp_path)) in written

    async def test_another_email_or_api_url_is_a_separate_state(self, tmp_path, monkeypatch):
        server = SignupServer()
        client, wallet = make_client(server)
        await run(tmp_path, client)
        await run(tmp_path, client, email="other@example.test")
        assert state_file(tmp_path).exists()
        assert state_file(tmp_path, "other@example.test").exists()
        assert wallet.pay_invoice.await_count == 2

        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "https://dev.example.test")
        await run(tmp_path, client)
        assert (state_dir(tmp_path) / ss.state_file_name("https://dev.example.test", EMAIL)).exists()
        assert wallet.pay_invoice.await_count == 3


# ══ Existing behaviour stays ══════════════════════════════════════════════════════════


class TestExistingBehaviour:
    async def test_the_storage_preflight_still_refuses_before_any_invoice(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        server = SignupServer()
        client, wallet = make_client(server)

        result, raw = await run(tmp_path, client)

        assert result["success"] is False and result["error"] == "storage_not_durable", raw
        assert server.requests == [] and wallet.pay_invoice.await_count == 0


def _strings(value, where=()):
    """Every string in a decoded result, with the member path that holds it."""
    if isinstance(value, str):
        yield where, value
    elif isinstance(value, dict):
        for key, item in value.items():
            yield from _strings(item, where + (key,))
    elif isinstance(value, list):
        for index, item in enumerate(value):
            yield from _strings(item, where + (index,))
