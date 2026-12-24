"""Credential boundary, round 3 (final alignment) of the review fixes.

1. Leaks: a paid signup answered with an error body (1a), server copies on a success (1b),
   the 12-character floor for literal registration (1c), wider key forms (1d).
2. One claim-state meaning in both ports: ``keyLocation``/``keyPath``/``keySha256`` are the
   last key actually written, ``pendingKeySha256`` a key received but not stored, and state
   files written by the .NET port load and resume here.
3. Results and wording: ``stateNote`` (3a), ``configFallback`` (3b), key-file names (3c),
   a rotated key replacing the claim's own key file (3d), a keyless replay after a store (3e),
   a signup 2xx with no key (3f), ``api_key_not_returned`` fields (3g), ``claim_busy`` and
   ``claim_lock_failed`` (3h), ``apiKeyStorage`` members (3i), recovery wording (3j), the
   wallet hint (3k).
4. Locks: the claim-lock heartbeat (4a), permission work outside the config lock (4b), lock
   waits off the event loop (4c).

Temporary storage, scripted endpoints and synthetic values only. Real-shape keys are built
at runtime by :func:`real_shape_key`.
"""

from __future__ import annotations

import asyncio
import json
import logging
import os
import threading
import time
from pathlib import Path
from unittest.mock import AsyncMock

import httpx
import pytest

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.tools import sanitize_error
from tests.key_file_blocker import block_key_files
from tests.test_create_account_boundary import paid_client, payload, signup
from tests.test_credential_boundary_round4 import real_shape_key, sha
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    CLAIM_URL,
    INVOICE,
    MACAROON,
    PREIMAGE,
    assert_no_secrets,
    body_for_defaults,
    call,
    challenge_json,
    claimed_json,
    env,
    only_state,
    problem,
    queue_quote_and_challenge,
    quote_json,
    save_state,
)
from tests.test_sell_url_boundary import CONTRACT, STORAGE_FIELDS

ISSUED = real_shape_key(13)
NEVER_ISSUED = real_shape_key(14)
STORED = real_shape_key(16)
ROTATED = real_shape_key(18)
OTHER = real_shape_key(1)
HASH = "2859e1e143bc0000"
PROXY_ID = "claimed-weather-api"


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def aspnet_json(obj) -> str:
    """JSON the way ASP.NET's default encoder writes it: '+' as \\u002B."""
    return json.dumps(obj).replace("+", "\\u002B")


def key_forms(key: str) -> list[str]:
    return [
        key,
        key.replace("+", "\\u002B"),
        key.replace("+", "%2B").replace("/", "%2F").replace("=", "%3D"),
        json.dumps(key)[1:-1],
    ]


def assert_absent(text: str, *values: str) -> None:
    """No value appears raw, escaped or URL-encoded, nor as a prefix longer than 8
    characters (what a cut after a missed redaction would leave)."""
    from tests.secret_checks import searchable_texts

    for searched in searchable_texts(text):  # raw AND decoded: an escape is no false pass
        for value in values:
            for form in key_forms(value):
                assert form[:9] not in searched, f"a fragment of a key survived: {form[:4]}..."


def captured_text(caplog, capsys) -> str:
    out = capsys.readouterr()
    return caplog.text + out.out + out.err


# ══ 1a. A paid signup answered with an error body ═══════════════════════════════════


def real_signup_client(status: int, body: str):
    """The real L402Client: the first POST gets a 402, the paid retry gets ``status`` with
    ``body``. The challenge parse and the wallet are stubbed; nothing leaves the process."""
    from lightning_enable_mcp.l402_client import L402Challenge, L402Client

    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(return_value=PREIMAGE)
    client = L402Client(wallet=wallet)
    calls: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        calls.append(request)
        if len(calls) == 1:
            return httpx.Response(
                402, headers={"WWW-Authenticate": f'L402 macaroon="{MACAROON}", invoice="{INVOICE}"'}
            )
        return httpx.Response(
            status, content=body.encode("utf-8"), headers={"Content-Type": "application/json"}
        )

    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    client._select_best_challenge = lambda values: L402Challenge(
        macaroon=MACAROON, invoice=INVOICE, amount_msat=100_000
    )
    return client, calls


class TestSignupErrorBody:
    @pytest.mark.parametrize("status", [500, 409])
    async def test_neither_the_issued_nor_another_key_reaches_the_result_or_logs(
        self, tmp_path, caplog, capsys, status
    ):
        caplog.set_level(logging.DEBUG)
        body = aspnet_json({
            "apiKey": ISSUED,
            "note": f"issued {ISSUED} earlier; also {NEVER_ISSUED}",
            "detail": "x" * 150 + NEVER_ISSUED,
        })
        client, calls = real_signup_client(status, body)

        result, raw = await signup(tmp_path, client=client)

        assert len(calls) == 2, "paid once, retried once"
        assert result["success"] is False and result["activation"]["paid"] is True
        assert_absent(raw + captured_text(caplog, capsys), ISSUED, NEVER_ISSUED)

    async def test_the_client_error_text_is_redacted_before_it_is_cut(self):
        from lightning_enable_mcp.l402_client import L402Error

        body = aspnet_json({"note": "y" * 180 + " " + NEVER_ISSUED})
        client, _ = real_signup_client(500, body)

        with cs.secret_scope():
            with pytest.raises(L402Error) as caught:
                await client.fetch(
                    url="https://api.example.test/api/signup/l402", method="POST",
                    body="{}", max_sats=1000, first_party_write=True,
                )
        assert_absent(str(caught.value), NEVER_ISSUED)
        assert caught.value.amount_paid == 100


# ══ 1b. Server copies on a success ═══════════════════════════════════════════════════


class TestSuccessServerCopies:
    async def test_warnings_and_receive_note_with_another_key_are_scrubbed(
        self, env, caplog, capsys
    ):
        caplog.set_level(logging.DEBUG)
        claimed = claimed_json(api_key=ISSUED)
        claimed["warnings"].append("previous key " + NEVER_ISSUED)
        claimed["receive"]["note"] = "old " + NEVER_ISSUED
        raw_body = aspnet_json(claimed)
        stub = env["stub"]
        stub.quotes.append((200, quote_json(), None))
        stub.posts.append((402, challenge_json(env["now"]), None))

        def handler(request: httpx.Request) -> httpx.Response:
            if request.method == "POST" and len(stub.post_requests) >= 1:
                stub.requests.append(request)
                return httpx.Response(200, content=raw_body.encode("utf-8"))
            return stub.handler(request)

        env["client"]._client = httpx.AsyncClient(transport=httpx.MockTransport(handler))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert_absent(raw + captured_text(caplog, capsys), ISSUED, NEVER_ISSUED)


# ══ 1c. Literal registration has a 12-character floor ═══════════════════════════════


class TestRegistrationFloor:
    def test_short_values_are_not_registered_and_long_ones_are(self):
        assert CONTRACT["redaction"]["exemptions"].count("12 characters") == 1
        with cs.secret_scope():
            cs.register_secret("none")
            cs.register_secret("x" * 11)
            cs.register_secret("fixture-string-twelve")
            text = cs.redact_secrets('{"recovery": "none", "a": "xxxxxxxxxxx", "b": "fixture-string-twelve"}')
        assert '"none"' in text and "xxxxxxxxxxx" in text
        assert "fixture-string-twelve" not in text

    def test_a_value_registered_in_a_worker_thread_is_redacted_by_the_caller(self):
        async def scenario():
            with cs.secret_scope():
                await asyncio.to_thread(cs.register_secret, "fixture-string-in-a-thread")
                return cs.redact_secrets("got fixture-string-in-a-thread")

        assert asyncio.run(scenario()) == "got " + cs.REDACTED


# ══ 1d. Wider forms of a key inside a server error string ═══════════════════════════


class TestWiderKeyForms:
    @pytest.mark.parametrize(
        "make",
        [
            lambda k: "see https://x.example/?k=" + k.replace("+", "%2B").replace("/", "%2F").replace("=", "%3D"),
            lambda k: '{"apiKey":"' + k.replace("+", "\\u002B") + '"}',
            lambda k: '{"apiKey":"' + k.replace("/", "\\/") + '"}',
        ],
        # Round 4 (``redaction.scope``): the after-slash, after-alnum, no-padding and glued
        # forms were heuristics outside the final scope and are gone; round 6's known-limit
        # test documents that they are NOT redacted for an unissued key.
        ids=["url-encoded", "u002B", "escaped-slash"],
    )
    def test_the_form_is_redacted(self, make):
        for key in (ISSUED, NEVER_ISSUED, STORED):
            assert_absent(sanitize_error(make(key), 10_000), key)

    def test_hashes_invoices_urls_and_proxy_ids_are_untouched(self):
        values = [
            "ab" * 32,
            "AB" * 32,
            "lnbc1500n1pjq8z9xpp5" + "q" * 200,
            "LNBC1500N1PJQ8Z9XPP5" + "Q" * 200,
            "https://api.example.test/l402/proxy/claimed-weather-api/openapi.json?page=2",
            "https://api.example.test/api/merchant/subscription/renew",
            "claimed-weather-api-" + "a" * 43,
            "a" * 43,
            HASH,
            MACAROON,
            "sell-9fb83ead81435168.json",
        ]
        for value in values:
            assert sanitize_error(value, 10_000) == value, value


# ══ 2. Claim state: one meaning in both ports ════════════════════════════════════════

#: What the contract allows in a state file (``claimState``): the claim, its token while
#: unredeemed, and the four key-tracking fields. Nothing else key-related.
STATE_FIELDS = {
    "version", "claimUrl", "body", "paymentHash", "expiresAt", "priceSats", "phase",
    "invoice", "macaroon", "preimage", "proxyId", "proxyUrl", "manifestUrl",
    "keyLocation", "keyPath", "keySha256", "pendingKeySha256", "challengedAt", "redeemedAt",
}


def _dotnet_string(value: str) -> str:
    """A string as System.Text.Json's default encoder writes it."""
    out = json.dumps(value)[1:-1].replace('\\"', "\\u0022")
    for ch, esc in (("+", "\\u002B"), ("'", "\\u0027"), ("<", "\\u003C"), (">", "\\u003E"),
                    ("&", "\\u0026")):
        out = out.replace(ch, esc)
    return '"' + out + '"'


def dotnet_json(obj, indent: int = 0) -> str:
    """Indented JSON in the .NET port's exact form (JsonObject.ToJsonString, Indented)."""
    pad = "  " * (indent + 1)
    if isinstance(obj, dict):
        items = [f"{pad}{_dotnet_string(k)}: {dotnet_json(v, indent + 1)}" for k, v in obj.items()]
        return "{\n" + ",\n".join(items) + "\n" + "  " * indent + "}"
    if isinstance(obj, str):
        return _dotnet_string(obj)
    return json.dumps(obj)


def dotnet_state(env, phase: str, **fields) -> Path:
    """A state file written as the .NET port writes it after round 3: contract fields only,
    in its field order, .NET round-trip timestamps (7 fractional digits)."""
    data = {
        "version": 1,
        "claimUrl": CLAIM_URL,
        "body": body_for_defaults(),
        "paymentHash": HASH,
        "expiresAt": "2026-12-22T10:05:00.0000000+00:00",
        "priceSats": 150,
        "phase": phase,
    }
    if phase != sell.REDEEMED:
        data.update(invoice=INVOICE, macaroon=MACAROON, preimage=PREIMAGE)
    data.update(fields)
    data.setdefault("challengedAt", "2026-12-22T10:00:00Z")
    directory = env["dir"] / "claim"
    directory.mkdir(parents=True, exist_ok=True)
    path = directory / sell.state_file_name(body_for_defaults())
    path.write_bytes(dotnet_json(data).encode("utf-8"))
    return path


def rotated_claim(key: str | None) -> dict:
    body = claimed_json(replayed=True, key_rotated=key is not None, api_key=key)
    return body


class TestCrossPortState:
    async def test_stored_then_crashed_in_dotnet_resumes_and_replaces_its_own_key(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        dotnet_state(
            env, sell.PAID, keyLocation="config", keyPath=str(env["config"]), keySha256=sha(STORED)
        )
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "config"
        assert result["apiKeyStorage"]["replacedRotatedKey"] is True
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ROTATED
        state = only_state(env)
        assert state["phase"] == "redeemed" and state["keySha256"] == sha(ROTATED)
        assert set(state) <= STATE_FIELDS
        assert ROTATED not in raw and STORED not in raw

    async def test_received_not_stored_in_dotnet_resumes_and_stores_the_new_key(self, env):
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["written"] is True
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ROTATED
        state = only_state(env)
        assert state["phase"] == "redeemed"
        assert state["keySha256"] == sha(ROTATED)
        assert "pendingKeySha256" not in state, "stored now: nothing pending"

    def test_a_save_keeps_the_pending_fingerprint(self, env):
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        state = sell.ClaimState.load(env["dir"] / "claim", body_for_defaults())
        state.save()
        assert only_state(env)["pendingKeySha256"] == sha(STORED)

    async def test_redeemed_in_dotnet_answers_already_claimed(self, env):
        key_file = env["dir"] / f"claim-{PROXY_ID}.key"
        key_file.write_text(STORED + "\n", encoding="utf-8")
        dotnet_state(
            env, sell.REDEEMED, proxyId=PROXY_ID,
            proxyUrl="https://api.example.test/l402/proxy/claimed-weather-api/",
            manifestUrl="https://api.example.test/l402/proxy/claimed-weather-api/.well-known/l402-manifest.json",
            keyLocation="key_file", keyPath=str(key_file), keySha256=sha(STORED),
            redeemedAt="2026-12-22T10:01:00.0000000Z",
        )

        result, raw = await call(env)

        assert result["success"] is True and result["alreadyClaimed"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["written"] is True and storage["path"] == str(key_file)
        assert env["stub"].post_requests == []

    async def test_a_failed_save_records_only_the_pending_fingerprint(self, env, monkeypatch):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(STORED),
        )
        monkeypatch.setattr(
            "lightning_enable_mcp.tools.create_account._merge_api_key_into_config",
            lambda *a, **k: (False, str(env["config"]), "blocked by the test"),
        )
        block_key_files(monkeypatch)
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved", raw
        state = only_state(env)
        assert state["keySha256"] == sha(STORED) and state["keyLocation"] == "config"
        assert state["pendingKeySha256"] == sha(ROTATED)
        assert set(state) <= STATE_FIELDS


# ══ 3a. stateNote ════════════════════════════════════════════════════════════════════


class TestStateNote:
    async def test_the_note_says_not_to_call_again_unless_the_key_is_lost(self, env, monkeypatch):
        save_state(env, sell.PAID, PREIMAGE)

        def refuse(*a, **k):
            raise sell.ClaimStateConflict("fixture-string-conflict")

        monkeypatch.setattr(sell.ClaimState, "mark_redeemed", refuse)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        note = result["stateNote"]
        assert "stored" in note
        assert "do not call sell_url again" in note.lower()
        assert "unless the stored key is lost" in note.lower()
        assert "rotate" in note.lower()


# ══ 3b. configFallback ═══════════════════════════════════════════════════════════════

ANOTHER = "Another API key is already configured"


class TestConfigFallback:
    async def test_unparseable_config_sell_url(self, env):
        env["config"].write_text("{not json", encoding="utf-8")
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["location"] == "key_file" and storage["active"] is False
        assert ANOTHER not in raw
        assert "could not be updated" in result["apiKeyNote"]
        assert "unparseable" in result["apiKeyNote"]

    async def test_held_config_lock_signup(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        config.write_text("{}", encoding="utf-8")
        cs.lock_path_for(config).write_bytes(b"fixture-string-held 1\n")
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)

        result, raw = await signup(tmp_path)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert ANOTHER not in raw
        assert "could not be updated" in result["apiKeyNote"]
        assert "another account" not in json.dumps(result["config"]).lower()

    async def test_a_different_key_in_the_slot_still_says_so(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")

        result, raw = await signup(tmp_path)

        assert result["apiKeyStorage"]["location"] == "key_file"
        assert ANOTHER in result["apiKeyNote"]


# ══ 3c / 3d. Key files ═══════════════════════════════════════════════════════════════


class TestKeyFiles:
    async def test_a_directory_at_the_name_gets_a_suffix(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        (env["dir"] / f"claim-{PROXY_ID}.key").mkdir()
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        path = Path(result["apiKeyStorage"]["path"])
        assert path.name.startswith(f"claim-{PROXY_ID}-") and path.read_text().strip() == ISSUED

    async def test_a_rotated_key_replaces_the_claims_own_key_file(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        own = env["dir"] / f"claim-{PROXY_ID}.key"
        own.write_text(STORED + "\n", encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="key_file", key_path=str(own),
            key_sha256=sha(STORED),
        )
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["path"] == str(own) and storage["replacedRotatedKey"] is True
        assert own.read_text(encoding="utf-8").strip() == ROTATED
        assert not list(env["dir"].glob(f"claim-{PROXY_ID}-*.key")), "no suffixed copy"
        assert only_state(env)["keySha256"] == sha(ROTATED)

    async def test_a_key_file_with_another_key_is_never_replaced_by_a_rotation(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        own = env["dir"] / f"claim-{PROXY_ID}.key"
        own.write_text(OTHER + "\n", encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="key_file", key_path=str(own),
            key_sha256=sha(STORED),
        )
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["apiKeyStorage"]["replacedRotatedKey"] is False
        assert own.read_text(encoding="utf-8").strip() == OTHER


# ══ 3e. A keyless replay after this claim's key was stored ═══════════════════════════


class TestKeylessReplay:
    async def test_the_key_on_disk_is_reported_as_stored(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(STORED),
        )
        env["stub"].posts.append((200, rotated_claim(None), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["written"] is True and storage["location"] == "config"
        assert storage["path"] == str(env["config"]) and storage["active"] is True
        assert "earlier" in result["apiKeyNote"]
        assert "paymentHash" not in result

    async def test_a_key_no_longer_on_disk_is_not_reported_as_stored(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(STORED),
        )
        env["stub"].posts.append((200, rotated_claim(None), None))

        result, raw = await call(env)

        assert result["success"] is False, raw
        assert result["error"] == "api_key_not_returned"


# ══ 3f / 3g. api_key_not_returned ════════════════════════════════════════════════════


class TestKeyNotReturnedFields:
    async def test_sell_url_adds_no_top_level_payment_hash(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append((200, claimed_json(api_key=None), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_returned"
        assert "paymentHash" not in result
        assert result["recovery"]["paymentHash"] == HASH

    async def test_a_signup_2xx_without_a_key_is_api_key_not_returned(self, tmp_path):
        body = json.loads(payload())
        body.pop("apiKey")

        result, raw = await signup(tmp_path, client=paid_client(json.dumps(body)))

        spec = CONTRACT["keyNotReturned"]
        assert result["success"] is False
        for field in ("error", "stage", "paid", "accountCreated", "retryable"):
            assert result[field] == spec[field], field
        recovery = result[spec["recoveryField"]]
        assert recovery["method"] == "dashboard"
        assert sorted(recovery) == sorted(["method", "dashboardUrl", "paymentHash", "instructions"])
        assert "do not run" in result["warning"].lower() or "do not re-run" in result["warning"].lower()


# ══ 3h. claim_busy and claim_lock_failed ═════════════════════════════════════════════


class TestClaimLockAnswers:
    async def test_claim_busy_has_the_contract_fields_and_the_expiry(self, env, monkeypatch):
        save_state(env, sell.PAID, PREIMAGE)
        lock = sell.claim_lock_path(env["dir"] / "claim", body_for_defaults())
        lock.write_bytes(b"fixture-string-other-process 1\n")
        monkeypatch.setattr(sell, "CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)

        result, raw = await call(env)

        assert set(result) == {
            "success", "action", "error", "stage", "retryable", "paid", "paidThisCall", "message"
        }
        assert "ten minutes" in result["message"]
        from tests.test_signup_state import _strings

        # Decoded values: in the raw JSON a Windows path is escaped, so ``raw`` proves nothing.
        assert all(str(lock) not in value for _, value in _strings(result))

    def _deny_lock(self, monkeypatch):
        def refuse(*a, **k):
            raise cs.CredentialWriteError("cannot create the lock file in fixture: permission denied")

        monkeypatch.setattr(sell, "acquire_lock_file", refuse)

    async def test_paid_state(self, env, monkeypatch):
        save_state(env, sell.PAID, PREIMAGE)
        self._deny_lock(monkeypatch)

        result, raw = await call(env)

        spec = CONTRACT["claimLockFailed"]
        assert result["error"] == spec["error"] and result["stage"] == spec["stage"]
        assert result["retryable"] is True and result["paidThisCall"] is False
        assert result["paid"] is True and "recovery" in result
        assert env["stub"].post_requests == []
        assert_no_secrets(raw)

    async def test_paying_state(self, env, monkeypatch):
        save_state(env, sell.PAYING)
        self._deny_lock(monkeypatch)

        result, _ = await call(env)

        assert result["error"] == "claim_lock_failed" and result["paid"] == "unknown"
        assert result["paidThisCall"] is False

    async def test_challenge_state(self, env, monkeypatch):
        save_state(env, sell.CHALLENGE)
        self._deny_lock(monkeypatch)

        result, _ = await call(env)

        assert result["error"] == "claim_lock_failed" and result["paid"] is False
        assert result["paidThisCall"] is False and "recovery" not in result
        env["wallet"].pay_invoice.assert_not_awaited()

    async def test_no_saved_state_is_the_storage_refusal(self, env, monkeypatch):
        self._deny_lock(monkeypatch)

        result, _ = await call(env)

        assert result["error"] == CONTRACT["preflight"]["notWritable"]
        assert result["stage"] == "preflight" and result["paid"] is False
        assert env["stub"].quote_calls == 0

    async def test_redeemed_state_is_already_claimed(self, env, monkeypatch):
        save_state(env, sell.REDEEMED)
        self._deny_lock(monkeypatch)

        result, _ = await call(env)

        assert result["success"] is True and result["alreadyClaimed"] is True


# ══ 3i. apiKeyStorage members ════════════════════════════════════════════════════════


class TestStorageMembers:
    async def test_all_six_members_on_success_and_signup_config_omits_error(self, tmp_path):
        result, _ = await signup(tmp_path)

        storage = result["apiKeyStorage"]
        assert sorted(storage) == sorted(CONTRACT["apiKeyStorage"]["fields"])
        assert storage["error"] is None
        assert "error" not in result["config"]

    async def test_sell_url_storage_carries_replaced_rotated_key(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, _ = await call(env)

        assert sorted(result["apiKeyStorage"]) == STORAGE_FIELDS
        assert result["apiKeyStorage"]["error"] is None


# ══ 3j. Recovery wording; 3k. the wallet hint ════════════════════════════════════════


class TestWording:
    async def test_recovery_does_not_advertise_where_the_token_is(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((503, problem(503, "upstream_unavailable", "down"), None))

        result, raw = await call(env)

        instructions = result["recovery"]["instructions"]
        assert "macaroon" not in instructions.lower() and "preimage" not in instructions.lower()
        assert "paid token" not in instructions.lower()
        assert "do not open, edit or share" in instructions.lower()

    def test_the_wallet_save_hint_is_for_a_person_outside_the_chat(self, tmp_path, monkeypatch):
        import importlib

        sw = importlib.import_module("lightning_enable_mcp.tools.setup_wallet")

        def refuse(*a, **k):
            raise cs.CredentialWriteError("fixture-string-refused")

        monkeypatch.setattr(sw, "save_nwc_connection_string", refuse)
        body = sw._save_and_report(
            "nostr+walletconnect://fixture", "wss://relay.example.com", {"success": True},
            tmp_path / "config.json", None,
        )
        hint = body["hint"]
        assert "by hand" not in hint
        assert "person" in hint and "machine running the MCP server" in hint
        assert "never paste" in hint.lower()


# ══ 4a. Claim-lock heartbeat ═════════════════════════════════════════════════════════


class TestHeartbeat:
    def test_the_contract_interval(self):
        assert cs.CLAIM_LOCK_HEARTBEAT_SECONDS == CONTRACT["claimLock"]["heartbeatSeconds"]

    def test_a_live_holder_past_the_stale_limit_is_not_taken_over(self, tmp_path):
        lock = tmp_path / "sell-x.json.lock"
        token = cs.acquire_lock_file(lock, 1.0, 0.5)
        beat = cs.LockHeartbeat(lock, token, 0.1)
        beat.start()
        try:
            time.sleep(0.9)
            with pytest.raises(cs.ConfigLockTimeout):
                cs.acquire_lock_file(lock, 0.7, 0.5)
            assert lock.read_bytes() == token
        finally:
            beat.stop()
            cs.release_lock_file(lock, token)
        assert not beat.is_alive()
        assert not lock.exists()

    def test_a_dead_holder_is_taken_over(self, tmp_path):
        lock = tmp_path / "sell-x.json.lock"
        lock.write_bytes(b"fixture-string-dead 1\n")
        old = time.time() - 5
        os.utime(lock, (old, old))

        token = cs.acquire_lock_file(lock, 1.0, 0.5)

        assert lock.read_bytes() == token
        cs.release_lock_file(lock, token)

    def test_the_heartbeat_never_touches_a_lock_it_no_longer_holds(self, tmp_path):
        lock = tmp_path / "sell-x.json.lock"
        token = cs.acquire_lock_file(lock, 1.0, 600)
        lock.write_bytes(b"fixture-string-new-holder 1\n")
        old = time.time() - 100
        os.utime(lock, (old, old))
        beat = cs.LockHeartbeat(lock, token, 0.05)
        beat.start()
        time.sleep(0.3)
        beat.stop()
        assert time.time() - lock.stat().st_mtime > 50

    async def test_sell_url_beats_while_it_holds_the_claim_lock_and_stops_after(
        self, env, monkeypatch
    ):
        monkeypatch.setattr(sell, "CLAIM_LOCK_HEARTBEAT_SECONDS", 0.05)
        save_state(env, sell.PAID, PREIMAGE)
        lock = sell.claim_lock_path(env["dir"] / "claim", body_for_defaults())
        seen: list[float] = []

        async def slow_redeem(state, ctx):
            start = lock.stat().st_mtime
            await asyncio.sleep(0.4)
            seen.append(lock.stat().st_mtime - start)
            raise RuntimeError("fixture-string-stop")

        monkeypatch.setattr(sell, "_redeem", slow_redeem)

        result, _ = await call(env)

        assert seen and seen[0] > 0, "the lock file was refreshed while held"
        assert not lock.exists()
        time.sleep(0.2)
        assert not [t for t in threading.enumerate() if t.name == cs.HEARTBEAT_THREAD_NAME]


# ══ 4b. Permission work happens outside the config lock ══════════════════════════════


class TestLockHoldTime:
    def test_restricting_the_temporary_file_is_done_before_the_lock(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        config.write_text("{}", encoding="utf-8")
        lock = cs.lock_path_for(config)
        held_during: list[bool] = []
        real = cs.restrict_permissions

        def recording(path):
            held_during.append(lock.exists())
            return real(path)

        monkeypatch.setattr(cs, "restrict_permissions", recording)

        cs.update_config(config, lambda data: data.update(a=1))

        assert held_during and not any(held_during), "no permission change inside the lock"
        assert json.loads(config.read_text()) == {"a": 1}
        assert sorted(p.name for p in tmp_path.iterdir()) == ["config.json"]

    def test_an_abandoned_write_leaves_no_temporary_file(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text("{}", encoding="utf-8")

        def abandon(data):
            raise ValueError("fixture-string-abandon")

        with pytest.raises(ValueError):
            cs.update_config(config, abandon)
        assert sorted(p.name for p in tmp_path.iterdir()) == ["config.json"]


# ══ 4c. Lock waits run off the event loop ════════════════════════════════════════════


async def _max_tick_gap(work) -> float:
    gaps: list[float] = []
    done = asyncio.Event()

    async def ticker():
        last = time.monotonic()
        while not done.is_set():
            await asyncio.sleep(0.02)
            now = time.monotonic()
            gaps.append(now - last)
            last = now

    tick = asyncio.create_task(ticker())
    try:
        await work()
    finally:
        done.set()
        await tick
    return max(gaps)


class TestOffTheEventLoop:
    async def test_signup_waits_for_the_config_lock_off_the_loop(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        config.write_text("{}", encoding="utf-8")
        cs.lock_path_for(config).write_bytes(b"fixture-string-held 1\n")
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.6)

        gap = await _max_tick_gap(lambda: signup(tmp_path))

        assert gap < 0.3, f"the event loop stalled for {gap:.2f} s"

    async def test_sell_url_waits_for_the_config_lock_off_the_loop(self, env, monkeypatch):
        save_state(env, sell.PAID, PREIMAGE)
        env["config"].write_text("{}", encoding="utf-8")
        cs.lock_path_for(env["config"]).write_bytes(b"fixture-string-held 1\n")
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.6)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        gap = await _max_tick_gap(lambda: call(env))

        assert gap < 0.3, f"the event loop stalled for {gap:.2f} s"
