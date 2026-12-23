"""Round 6: M1-M4, L1-L8 (``shared/credential-boundary.json`` signupState, retryDeadline,
redaction.scope, lock.heartbeatErrors)."""

from __future__ import annotations

import json
from pathlib import Path

import httpx
import pytest

from lightning_enable_mcp.tools import _signup_state as ss
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    MACAROON,
    PREIMAGE,
    call,
    env,
    save_state,
)
from tests.test_signup_state import (
    SignupServer,
    make_client,
    read_state,
    run,
    write_net_state,
)


# ── M1: the saved macaroon and preimage are literal secrets ─────────────────────────────


class TestSavedTokenIsRedacted:
    async def test_a_401_echoing_the_saved_token_does_not_print_it(self, tmp_path):
        """Probe P7."""
        server = SignupServer()
        client, _ = make_client(server)
        original = server.handler

        def handler(request):
            auth = request.headers.get("Authorization")
            if auth:
                server.requests.append(request)
                return httpx.Response(
                    401, json={"error": "invalid_token", "message": "rejected " + auth}
                )
            return original(request)

        client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(handler))
        write_net_state(tmp_path, "paid", server)
        saved = read_state(tmp_path)

        result, raw = await run(tmp_path, client)

        assert result["error"] == "invalid_l402_token", raw
        assert saved["preimage"] not in raw
        assert saved["macaroon"] not in raw

    async def test_a_paid_claim_401_echoing_the_token_does_not_print_it(self, env):
        from tests.test_producer_sell_url import problem

        save_state(env, sell.PAID, PREIMAGE)
        body = problem(401, "invalid_l402_token", f"rejected L402 {MACAROON}:{PREIMAGE}")
        env["stub"].posts.append((401, body, None))

        result, raw = await call(env)

        assert result["paid"] is True, raw
        assert PREIMAGE not in raw and MACAROON not in raw


def _key_from(raw_config_path) -> str:
    return json.loads(raw_config_path.read_text(encoding="utf-8"))["lightningEnableApiKey"]


# ── M2: already_activated reports storage only when the key is still at keyPath ─────────


class TestAlreadyActivatedChecksTheDisk:
    async def test_a_removed_key_is_the_no_key_form_with_dashboard_recovery(self, tmp_path):
        """Probe P5."""
        server = SignupServer()
        client, wallet = make_client(server)
        first, raw1 = await run(tmp_path, client)
        assert first["success"] is True, raw1
        (tmp_path / "config.json").write_text("{}", encoding="utf-8")  # operator removed it

        second, raw = await run(tmp_path, client)

        assert second["stage"] == "already_activated", raw
        assert second["success"] is False
        assert second["apiKeyStorage"]["written"] is False
        assert second["recovery"]["method"] == "dashboard"
        assert wallet.pay_invoice.await_count == 1

    async def test_a_key_still_in_place_is_reported(self, tmp_path):
        server = SignupServer()
        client, _ = make_client(server)
        await run(tmp_path, client)

        second, raw = await run(tmp_path, client)

        assert second["success"] is True and second["apiKeyStorage"]["written"] is True, raw


# ── M3: a 2xx with a key finishes the signup even when the key could not be stored ──────


class TestKeyNotSavedFinishesTheSignup:
    async def test_the_state_is_done_and_a_rerun_pays_nothing(self, tmp_path, monkeypatch):
        """Probe P8."""
        from lightning_enable_mcp.tools import _api_key_storage as keys

        server = SignupServer()
        client, wallet = make_client(server)
        real = keys.store_api_key

        def fail(config_file, key_file, api_key, location, attempt_errors=None):
            return keys.storage_result(False, keys.LOCATION_NONE, None, False, "fixture disk full")

        monkeypatch.setattr(keys, "store_api_key", fail)
        first, raw = await run(tmp_path, client)

        assert first["error"] == "api_key_not_saved", raw
        assert first["retryable"] is False
        assert "call again" not in first["message"].lower() or "do not" in first["message"].lower()
        assert read_state(tmp_path)["phase"] == "done"

        monkeypatch.setattr(keys, "store_api_key", real)
        requests_before = len(server.requests)
        second, raw2 = await run(tmp_path, client)

        assert second["stage"] == "already_activated", raw2
        assert second["apiKeyStorage"]["written"] is False
        assert wallet.pay_invoice.await_count == 1
        assert len(server.requests) == requests_before


# ── L7: a 409 on a retry whose recorded key is on disk is already_activated ─────────────


class TestConflictWithAStoredKey:
    async def test_a_pending_fingerprint_found_in_the_config_slot(self, tmp_path):
        from lightning_enable_mcp.tools import _api_key_storage as keys

        server = SignupServer()
        client, wallet = make_client(server)
        key = "fixture-string-stored-key-0001"
        (tmp_path / "config.json").write_text(
            json.dumps({"lightningEnableApiKey": key}), encoding="utf-8"
        )
        write_net_state(tmp_path, "paid", server, pendingKeySha256=keys.fingerprint(key))
        from tests.test_signup_state import EMAIL

        server.accounts[EMAIL] = key
        result, raw = await run(tmp_path, client)

        assert result["stage"] == "already_activated", raw
        assert result["success"] is True
        assert result["apiKeyStorage"]["location"] == "config"
        assert result["apiKeyStorage"]["written"] is True
        assert wallet.pay_invoice.await_count == 0
        assert read_state(tmp_path)["phase"] == "done"

    async def test_a_recorded_key_found_at_its_key_path(self, tmp_path):
        from lightning_enable_mcp.tools import _api_key_storage as keys
        from tests.test_signup_state import EMAIL

        server = SignupServer()
        client, _ = make_client(server)
        key = "fixture-string-stored-key-0002"
        key_file = tmp_path / "account-m1.key"
        key_file.write_text(key, encoding="utf-8")
        write_net_state(
            tmp_path, "paid", server, keySha256=keys.fingerprint(key),
            keyLocation="key_file", keyPath=str(key_file),
        )
        server.accounts[EMAIL] = key

        result, raw = await run(tmp_path, client)

        assert result["stage"] == "already_activated", raw
        assert result["apiKeyStorage"]["path"] == str(key_file)

    async def test_without_a_stored_key_a_409_is_still_merchant_exists(self, tmp_path):
        from tests.test_signup_state import EMAIL

        server = SignupServer()
        client, _ = make_client(server)
        write_net_state(tmp_path, "paid", server)
        server.accounts[EMAIL] = "fixture-string-elsewhere"

        result, raw = await run(tmp_path, client)

        assert result["error"] == "merchant_exists", raw


# ── M4: the paid phase could not be saved ───────────────────────────────────────────────


def _paid_save_fails(monkeypatch, times: int = 10**6):
    real_save = ss.SignupState.save
    left = {"n": times}

    def save(self, allow_downgrade_from_paying=False):
        if self.phase == ss.PAID and left["n"] > 0:
            left["n"] -= 1
            raise OSError(28, "No space left on device")
        return real_save(self, allow_downgrade_from_paying)

    monkeypatch.setattr(ss.SignupState, "save", save)


class TestPaidSaveFailed:
    async def test_the_retry_is_still_sent_and_a_5xx_is_a_stable_final_answer(
        self, tmp_path, monkeypatch
    ):
        """Probe P3: never the legacy free-text answer (reference paid_save_failed_then_5xx)."""
        server = SignupServer()
        client, wallet = make_client(server)
        server.script = ["500"]
        _paid_save_fails(monkeypatch)

        result, raw = await run(tmp_path, client)

        assert server.paid_requests() == 1, "the retry was sent with the in-memory token"
        assert result["error"] == "payment_state_unknown", raw
        assert result["stage"] == "signup_retry"
        assert result["paid"] is True and result["paidThisCall"] is True
        assert result["httpStatus"] == 500
        assert "could not be saved" in result["stateNote"]
        assert result["retryable"] is False
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}
        assert "promptly" not in result["message"] and "Call create" not in result["message"]
        assert wallet.pay_invoice.await_count == 1

        second, raw2 = await run(tmp_path, client)
        assert second["error"] == "payment_state_unknown", raw2
        assert wallet.pay_invoice.await_count == 1

    async def test_a_save_that_works_on_the_second_try_keeps_the_retryable_answer(
        self, tmp_path, monkeypatch
    ):
        server = SignupServer()
        client, _ = make_client(server)
        server.script = ["500"]
        _paid_save_fails(monkeypatch, times=1)

        result, raw = await run(tmp_path, client)

        assert result["error"] == "signup_incomplete" and result["retryable"] is True, raw
        assert "stateNote" not in result
        assert read_state(tmp_path)["phase"] == "paid"

    async def test_the_retry_succeeding_stores_the_key(self, tmp_path, monkeypatch):
        server = SignupServer()
        client, _ = make_client(server)
        _paid_save_fails(monkeypatch)

        result, raw = await run(tmp_path, client)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["written"] is True


# ── L1: ASCII-only hash normalization (signupState.hash) ────────────────────────────────

# Written by hand from the rule (trim space/tab/CR/LF only; lowercase A-Z only; URL: strip
# trailing '/', lowercase scheme and authority, keep the path), not computed by the code.
_URL_MATERIAL = {
    "https://api.lightningenable.com": "https://api.lightningenable.com",
    "https://API.LightningEnable.com/": "https://api.lightningenable.com",
    "  https://api.lightningenable.com  ": "https://api.lightningenable.com",
    "https://api.lightningenable.com:443": "https://api.lightningenable.com:443",
    "https://api.lightningenable.com/v1/": "https://api.lightningenable.com/v1",
    "HTTPS://Api.Example.com/Path/": "https://api.example.com/Path",
    "http://localhost:5096": "http://localhost:5096",
    "https://İstanbul.example": "https://İstanbul.example",
    "https://bücher.example/": "https://bücher.example",
    "\thttps://API.example.test/A/\r\n": "https://api.example.test/A",
}
_EMAIL_MATERIAL = {
    "agent@example.test": "agent@example.test",
    "Agent@Example.TEST": "agent@example.test",
    " agent@example.test ": "agent@example.test",
    "agent+tag@example.test": "agent+tag@example.test",
    "ΟΔΟΣ@example.test": "ΟΔΟΣ@example.test",
    "İnci@example.test": "İnci@example.test",
    "\x1cagent@example.test": "\x1cagent@example.test",
    "agent@example.test ": "agent@example.test ",
    "\tagent@example.test\r\n": "agent@example.test",
    "straße@example.test": "straße@example.test",
    "A.B@EXAMPLE.test": "a.b@example.test",
    "ÉMILE@Example.test": "Émile@example.test",
}


class TestAsciiOnlyHash:
    @pytest.mark.parametrize("url", sorted(_URL_MATERIAL))
    @pytest.mark.parametrize("email", sorted(_EMAIL_MATERIAL))
    def test_the_hash_follows_the_ascii_rule(self, url, email):
        import hashlib

        material = f"{_URL_MATERIAL[url]}|{_EMAIL_MATERIAL[email]}"
        expected = hashlib.sha256(material.encode("utf-8")).hexdigest()[:16]

        assert ss.signup_hash(ss.resolve_api_base(url), email) == expected

    def test_the_api_url_is_trimmed_before_the_placeholder_check(self):
        assert ss.resolve_api_base("  ${LIGHTNING_ENABLE_API_URL}  ") == ss.DEFAULT_API_BASE
        assert ss.resolve_api_base(" \t ") == ss.DEFAULT_API_BASE
        assert ss.resolve_api_base(None) == ss.DEFAULT_API_BASE
        assert ss.resolve_api_base(" https://x.example.test/ ") == "https://x.example.test"

    def test_the_tool_uses_that_handling(self, monkeypatch):
        from lightning_enable_mcp.tools import create_account as ca

        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "  ${LIGHTNING_ENABLE_API_URL}")
        assert ca._api_base() == ss.DEFAULT_API_BASE
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", " https://x.example.test/ ")
        assert ca._api_base() == "https://x.example.test"


# ── L2: the heartbeat retries after an I/O error ────────────────────────────────────────


class TestHeartbeatRetries:
    def test_a_sharing_violation_is_retried_on_the_next_beat(self, tmp_path, monkeypatch):
        import os
        import pathlib
        import time

        from lightning_enable_mcp.credential_store import LockHeartbeat

        lock = tmp_path / "x.lock"
        token = b"fixture-string-token\n"
        lock.write_bytes(token)
        os.utime(lock, (1_000_000, 1_000_000))
        real = pathlib.Path.read_bytes
        failures = {"n": 2}

        def flaky(self):
            if self == lock and failures["n"] > 0:
                failures["n"] -= 1
                raise PermissionError(13, "sharing violation (fixture)")
            return real(self)

        monkeypatch.setattr(pathlib.Path, "read_bytes", flaky)
        beat = LockHeartbeat(lock, token, 0.02).start()
        try:
            deadline = time.monotonic() + 3
            while time.monotonic() < deadline and lock.stat().st_mtime < 2_000_000:
                time.sleep(0.02)
            assert lock.stat().st_mtime > 2_000_000, "refreshed after the errors"
            assert beat.is_alive()
        finally:
            beat.stop()
        assert not beat.is_alive()

    def test_a_removed_lock_stops_the_heartbeat(self, tmp_path):
        import time

        from lightning_enable_mcp.credential_store import LockHeartbeat

        lock = tmp_path / "y.lock"
        lock.write_bytes(b"fixture-string-token\n")
        beat = LockHeartbeat(lock, b"fixture-string-token\n", 0.02).start()
        lock.unlink()
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline and beat.is_alive():
            time.sleep(0.02)
        assert not beat.is_alive()


# ── L3: the timestamp test is exactly the contract's definition ─────────────────────────


class TestStrictTimestamp:
    @pytest.mark.parametrize("value", [
        "2026-12-22T10:00:00Z",
        "2026-12-22T10:00:00.5Z",
        "2026-12-22T10:00:00.1234567Z",
        "2026-12-22T10:00:00+00:00",
        "2026-12-22T10:00:00-05:30",
        "2026-12-22T10:00:00.123+01:00",
    ])
    def test_accepted(self, value):
        from lightning_enable_mcp.credential_store import is_timestamp

        assert is_timestamp(value)

    @pytest.mark.parametrize("value", [
        "2026-12-22T10:00Z",               # no seconds
        "2026-12-22T10:00:00",             # no zone
        "2026-12-22T10:00:00z",            # lowercase z
        "2026-12-22T10:00:00+0000",        # offset without colon
        "2026-12-22T10:00:00+00",          # offset without minutes
        "2026-12-22 10:00:00Z",            # space instead of T
        " 2026-12-22T10:00:00Z",           # surrounding whitespace
        "2026-12-22T10:00:00Z ",
        "2026-12-22T10:00:00Z\n",
        "2026-12-22T10:00:00.Z",           # empty fraction
        "٢٠٢٦-12-22T10:00:00Z",   # Arabic-Indic digits
        "2026-12-22T10:00:00Ｚ",       # fullwidth Z
        "２026-12-22T10:00:00Z",       # fullwidth digit
    ])
    def test_refused(self, value):
        from lightning_enable_mcp.credential_store import is_timestamp

        assert not is_timestamp(value)


# ── L5: the credential-prefix patterns on server text, in both tools ────────────────────


def _prefixed() -> list[str]:
    # Built at runtime so no literal in the source has a real key prefix.
    return [
        "Bearer " + "fixture-string-bearer-01",
        "sk_" + "live_" + "fixturestring01",
        "sk_" + "test_" + "fixturestring02",
        "shp" + "at_" + "fixturestring03",
        "le_" + "live_" + "fixturestring04",
        "le_" + "test_" + "fixturestring05",
    ]


class TestCredentialPrefixesOnServerText:
    def test_scrub_server_text_applies_them(self):
        from lightning_enable_mcp.credential_store import scrub_server_text

        for value in _prefixed():
            assert value.split()[-1] not in scrub_server_text(f"upstream said {value} ok"), value

    async def test_the_signup_paid_detail_gets_them(self, tmp_path):
        server = SignupServer()
        client, _ = make_client(server)
        original = server.handler
        values = _prefixed()

        def handler(request):
            if request.headers.get("Authorization"):
                server.requests.append(request)
                return httpx.Response(403, json={"message": "refused: " + " ".join(values)})
            return original(request)

        client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(handler))
        write_net_state(tmp_path, "paid", server)

        result, raw = await run(tmp_path, client)

        assert result["error"] == "signup_refused", raw
        for value in values:
            assert value.split()[-1] not in raw, value

    async def test_the_sell_url_problem_detail_gets_them(self, env):
        from tests.test_producer_sell_url import problem, quote_json

        values = _prefixed()
        env["stub"].quotes.append((200, quote_json(), None))
        env["stub"].posts.append((400, problem(400, "invalid_target_url", " ".join(values)), None))

        result, raw = await call(env)

        assert result["paid"] is False, raw
        for value in values:
            assert value.split()[-1] not in raw, value


# ── L6: a past tokenExpiresAt is worded as expired ──────────────────────────────────────


class TestPastDeadlineIsExpired:
    PAST = "2020-01-01T00:00:00Z"
    FUTURE = "2999-01-01T00:00:00Z"

    def test_signup_note(self):
        from lightning_enable_mcp.tools.create_account import signup_retry_deadline_note

        past = signup_retry_deadline_note(self.PAST)
        assert f"expired at {self.PAST}" in past and "until" not in past, past
        assert f"until {self.FUTURE}" in signup_retry_deadline_note(self.FUTURE)

    def test_claim_note_and_sentence(self):
        past = sell.retry_deadline_note(None, self.PAST)
        assert f"expired at {self.PAST}" in past and "until" not in past, past
        assert f"until {self.FUTURE}" in sell.retry_deadline_note(None, self.FUTURE)

        state = sell.ClaimState(directory=Path("fixture-dir"), body="fixture-string-body")
        state.token_expires_at = self.PAST
        sentence = sell.retry_window_sentence(state)
        assert f"expired at {self.PAST}" in sentence and "until" not in sentence, sentence


# ── L8: an unrecognised earlier key is named as no longer working ───────────────────────


class TestUnrecognisedEarlierKey:
    @pytest.mark.parametrize("slot", [None, "fixture-string-another-account-key"])
    async def test_the_note_says_the_earlier_key_no_longer_works(self, env, slot):
        from tests.test_producer_sell_url import claimed_json

        if slot:
            env["config"].write_text(json.dumps({"lightningEnableApiKey": slot}), encoding="utf-8")
        # A claim state with no fingerprint of its earlier key (written by 2.6.1).
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append((200, claimed_json(replayed=True, key_rotated=True), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        note = result["apiKeyNote"]
        assert "earlier" in note and "no longer works" in note, note


# ── Smoke 1: a paid state whose key is already on disk finishes locally ─────────────────


class TestPaidStateWithKeyOnDisk:
    @pytest.mark.parametrize("field", ["pendingKeySha256", "keySha256"])
    async def test_no_request_and_already_activated_with_that_storage(self, tmp_path, field):
        from lightning_enable_mcp.tools import _api_key_storage as keys
        from tests.test_signup_result_parity import (
            ISSUED, Server, make_client, run as parity_run, write_state,
        )

        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": ISSUED}), encoding="utf-8")
        path = write_state(tmp_path, "paid", **{field: keys.fingerprint(ISSUED)})
        server = Server("409")
        client, wallet = make_client(server)

        result = await parity_run(tmp_path, client)

        assert server.requests == [], "no request is sent"
        assert result["success"] is True and result["stage"] == "already_activated", result
        assert result["paidThisCall"] is False
        assert result["apiKeyStorage"]["written"] is True
        assert result["apiKeyStorage"]["location"] == "config"
        saved = json.loads(path.read_text(encoding="utf-8"))
        assert saved["phase"] == "done"
        assert saved.get("keySha256") == keys.fingerprint(ISSUED)
        assert not saved.get("pendingKeySha256")
        assert not saved.get("preimage") and not saved.get("macaroon")
        assert wallet.pay_invoice.await_count == 0

    async def test_a_key_not_on_disk_still_sends_the_token(self, tmp_path):
        from lightning_enable_mcp.tools import _api_key_storage as keys
        from tests.test_signup_result_parity import Server, make_client, run as parity_run, write_state

        write_state(tmp_path, "paid", pendingKeySha256=keys.fingerprint("fixture-string-other"))
        server = Server()
        client, _ = make_client(server)

        result = await parity_run(tmp_path, client)

        assert len(server.requests) == 1 and result["success"] is True, result


# ── Smoke 3: every server error member gets the glued pass, whatever its name ───────────


class TestAnyErrorMember:
    @staticmethod
    def _glued() -> tuple[str, str]:
        from tests.test_credential_boundary_round4 import real_shape_key

        key = real_shape_key(40)
        return key, "7" + key + "x"

    @pytest.mark.parametrize("status", [403, 409, 503])
    async def test_signup(self, tmp_path, status):
        key, glued = self._glued()
        server = SignupServer()
        client, _ = make_client(server)
        original = server.handler

        def handler(request):
            if request.headers.get("Authorization"):
                server.requests.append(request)
                return httpx.Response(
                    status, json={"error": "fixture_refusal", "message": glued, "hint": glued}
                )
            return original(request)

        client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(handler))
        write_net_state(tmp_path, "paid", server)

        result, raw = await run(tmp_path, client)

        assert result["success"] is False, raw
        assert key not in raw and key[:20] not in raw

    @pytest.mark.parametrize("status", [400, 409, 503])
    async def test_sell_url(self, env, status):
        from tests.test_producer_sell_url import problem, quote_json

        key, glued = self._glued()
        body = problem(status, "fixture_refusal", glued)
        body["hint"] = glued
        body["nested"] = {"hint": glued}
        env["stub"].quotes.append((200, quote_json(), None))
        env["stub"].posts.append((status, body, None))

        result, raw = await call(env)

        assert result["success"] is False, raw
        assert key not in raw and key[:20] not in raw


# ── .NET parity 3: a done state never keeps pendingKeySha256 ────────────────────────────


def test_a_done_state_never_keeps_a_pending_fingerprint(tmp_path):
    state = ss.SignupState(
        directory=tmp_path, api_url="https://api.lightningenable.com",
        email="agent@example.test", payment_hash="aa" * 32,
    )
    state.phase = ss.PAID
    state.pending_key_sha256 = "bb" * 32
    state.mark_done()
    assert state.pending_key_sha256 is None
    assert json.loads(state.file_path.read_text(encoding="utf-8")).get("pendingKeySha256") is None


# ── .NET parity 1: the server's own error CODE is server text ───────────────────────────


class TestServerErrorCodeIsScrubbed:
    @pytest.mark.parametrize("paid", [False, True])
    async def test_sell_url_scrubs_a_key_in_the_code(self, env, paid):
        from tests.test_producer_sell_url import problem, quote_json

        key, glued = TestAnyErrorMember._glued()
        body = problem(400, "x", "fixture detail")
        body["error"] = glued
        if paid:
            save_state(env, sell.PAID, PREIMAGE)
        else:
            env["stub"].quotes.append((200, quote_json(), None))
        env["stub"].posts.append((400, body, None))

        result, raw = await call(env)

        assert result["success"] is False, raw
        assert key not in raw and key[:20] not in raw
        assert key not in json.dumps(result["error"])

    async def test_a_known_code_is_unchanged(self, env):
        from tests.test_producer_sell_url import problem, quote_json

        env["stub"].quotes.append((200, quote_json(), None))
        env["stub"].posts.append((400, problem(400, "invalid_target_url", "fixture"), None))

        result, _ = await call(env)

        assert result["error"] == "invalid_target_url"


# ── .NET parity 7: the challenge time in the claim note is whole seconds Z ──────────────


@pytest.mark.parametrize(
    "stored", ["2026-12-22T10:00:00.1234567Z", "2026-12-22T10:00:00+00:00", "2026-12-22T10:00:00Z"]
)
def test_the_claim_note_prints_the_challenge_time_to_whole_seconds(stored):
    note = sell.retry_deadline_note(stored)
    assert "issued at 2026-12-22T10:00:00Z)" in note, note
