"""Credential boundary, round 2: parity with the .NET port and the claim recovery deadline.

A. ``active`` with an equal environment key, lock release by token, the no-merchant-id key
   file, ``keySha256`` in the redeemed marker, full ``apiKeyStorage`` blocks, and
   ``directory`` + ``host`` on the preflight refusals.
B. A paid claim token is accepted for about an hour after the challenge (server-set), and the
   402's ``expiresAt`` is the INVOICE expiry. Recovery results say so (``retryDeadlineNote``),
   and a paid claim whose replay is refused as ``invalid_l402_token`` names the route that
   still works (dashboard with the recovery email, else support).
Temporary storage, a scripted claim endpoint and synthetic values only.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
import time
from pathlib import Path

import pytest

from tests.key_file_blocker import block_key_files

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_create_account_boundary import paid_client, payload, signup
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    ADDRESS,
    CLAIM_URL,
    INVOICE,
    MACAROON,
    PREIMAGE,
    TARGET_URL,
    TERMS,
    assert_no_secrets,
    call,
    claimed_json,
    env,
    only_state,
    problem,
    queue_quote_and_challenge,
    quote_json,
    save_state,
)
from tests.test_sell_url_boundary import KEY, STORAGE_FIELDS

SIGNUP_KEY = "fixture-string-" + "signup-key-7Q2xZ9"
RECOVERY_EMAIL = "owner@example.com"
HASH = "2859e1e143bc0000"


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def sha(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


# ── A1. An equal environment key does not make the stored key inactive ───────────────


class TestActiveWithEqualEnvironmentKey:
    async def test_signup_with_the_same_key_in_the_environment_is_active(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", SIGNUP_KEY)

        result, raw = await signup(tmp_path)

        storage = result["apiKeyStorage"]
        assert storage["location"] == "config" and storage["written"] is True
        assert storage["active"] is True
        assert SIGNUP_KEY not in raw

    def test_a_key_file_whose_key_equals_the_environment_is_active(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", KEY)
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))

        assert keys.is_active(keys.LOCATION_KEY_FILE, True, sha(KEY), config) is True

    def test_a_different_environment_key_makes_it_inactive(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", "fixture-string-different")
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": KEY}))

        assert keys.is_active(keys.LOCATION_CONFIG, True, sha(KEY), config) is False

    async def test_already_claimed_with_the_same_key_in_the_environment_is_active(
        self, env, monkeypatch
    ):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        await call(env)
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", KEY)

        result, _ = await call(env)

        assert result["alreadyClaimed"] is True
        assert result["apiKeyStorage"]["active"] is True


# ── A2. A lock holder taken over as stale never deletes the new holder's lock ────────


class TestLockReleaseByToken:
    def test_a_holder_taken_over_as_stale_leaves_the_new_holders_lock(self, tmp_path):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)

        holder_a = cs.config_lock(config)
        holder_a.__enter__()
        old = time.time() - (cs.LOCK_STALE_AFTER_SECONDS + 5)
        os.utime(lock, (old, old))

        holder_b = cs.config_lock(config, timeout_seconds=2)
        holder_b.__enter__()  # takes A's lock over as stale
        b_contents = lock.read_bytes()

        holder_a.__exit__(None, None, None)

        assert lock.exists(), "A's release must not delete B's lock"
        assert lock.read_bytes() == b_contents
        holder_b.__exit__(None, None, None)
        assert not lock.exists(), "B removes its own lock"

    def test_each_holder_writes_its_own_token(self, tmp_path):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        seen = []
        for _ in range(2):
            with cs.config_lock(config):
                seen.append(lock.read_bytes())
        assert seen[0] != seen[1]


# ── A3. Signup with no merchant id never overwrites a key file ───────────────────────


class TestSignupWithoutMerchantId:
    async def test_the_key_file_is_account_unknown_random(self, tmp_path):
        (tmp_path / "config.json").write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))
        earlier = tmp_path / "account-unknown.key"
        earlier.write_text("fixture-string-earlier-file\n")

        body = json.loads(payload())
        body.pop("merchantId")
        first, raw1 = await signup(tmp_path, client=paid_client(json.dumps(body)))
        # signupState: the same email again answers from ``done``; a person starting over on
        # purpose removes the state file.
        for record in (tmp_path / "signup").glob("signup-*.json"):
            record.unlink()
        second, _ = await signup(tmp_path, client=paid_client(json.dumps(body)))

        for result in (first, second):
            storage = result["apiKeyStorage"]
            assert storage["location"] == "key_file" and storage["written"] is True
            assert re.fullmatch(r"account-unknown-[0-9a-f]{8,}\.key", Path(storage["path"]).name)
        assert first["apiKeyStorage"]["path"] != second["apiKeyStorage"]["path"]
        assert earlier.read_text() == "fixture-string-earlier-file\n"
        assert SIGNUP_KEY not in raw1


# ── A4/A5. keySha256 kept in the marker; full apiKeyStorage blocks ───────────────────


class TestMarkerAndFullBlocks:
    async def test_the_redeemed_marker_keeps_the_key_fingerprint(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        await call(env)

        marker = only_state(env)
        assert marker["phase"] == "redeemed"
        assert marker["keySha256"] == sha(KEY)
        assert KEY not in json.dumps(marker)

    async def test_already_claimed_carries_the_full_block(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        await call(env)

        result, _ = await call(env)

        assert sorted(result["apiKeyStorage"]) == STORAGE_FIELDS

    async def test_replay_without_a_key_carries_the_full_block(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        claimed = claimed_json(replayed=True)
        claimed.pop("apiKey", None)
        env["stub"].posts.append((200, claimed, None))

        result, _ = await call(env)

        storage = result["apiKeyStorage"]
        assert sorted(storage) == STORAGE_FIELDS
        assert storage["written"] is False and storage["location"] == "none"
        assert storage["path"] is None and storage["host"] == "mcp_server"


# ── A6. Preflight refusals name the directory and the host ───────────────────────────


class TestPreflightDirectory:
    async def test_not_durable_names_the_config_directory(self, env, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env)

        assert result["error"] == "storage_not_durable"
        assert result["directory"] == str(env["config"].parent)
        assert result["host"] == "mcp_server"

    async def test_not_writable_names_the_directory_that_failed(self, tmp_path):
        blocker = tmp_path / "blocker"
        blocker.write_text("a file where the config directory should be")

        result, _ = await signup(tmp_path, config_path=str(blocker / "config.json"))

        assert result["error"] == "storage_not_writable"
        assert result["directory"] == str(blocker)
        assert result["host"] == "mcp_server"


# ── B1. api_key_not_saved says the retry window is limited ───────────────────────────


def _assert_deadline_note(block: dict) -> None:
    note = block["retryDeadlineNote"]
    # An older server states no tokenExpiresAt: the hedged window, no timestamp.
    assert "for a limited time after the challenge (about an hour on current servers" in note
    assert "invoice's expiry is not this deadline" in note
    assert "dashboard" in note and "support@lightningenable.com" in note
    assert "before the token expires" not in block["instructions"]


class TestKeyNotSavedDeadline:
    async def test_the_retry_window_is_stated_and_the_invoice_expiry_is_not_the_deadline(
        self, env, monkeypatch
    ):
        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved"
        recovery = result["keyRecovery"]
        # tokenExpiresAt is the server's token deadline; this 402 stated none, so it is null
        # and never the invoice's expiresAt.
        assert recovery["tokenExpiresAt"] is None
        _assert_deadline_note(recovery)
        assert "about an hour" in result["message"] and "promptly" in result["message"]
        assert "about an hour" in result["apiKeyNote"]
        assert "retryDeadlineNote" in recovery["instructions"]
        assert_no_secrets(raw)
        assert KEY not in raw


# ── B2. Other paid-claim recovery results do not promise an open-ended retry ─────────


class TestOtherPaidRecoveryDeadlines:
    async def test_payment_unproven(self, env):
        from unittest.mock import AsyncMock

        from lightning_enable_mcp.wallet_errors import PaymentPendingError

        env["wallet"].pay_invoice = AsyncMock(
            side_effect=PaymentPendingError("not settled yet", provider="nwc")
        )
        queue_quote_and_challenge(env)

        result, _ = await call(env)

        assert result["error"] == "payment_unproven"
        # A final answer (no preimage saved, a retry cannot redeem): the support block,
        # never a retry block or a retryDeadlineNote (phases.paying, resultParity).
        assert result["retryable"] is False
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}
        assert "payment history" in result["recovery"]["instructions"]

    async def test_payment_state_unknown(self, env):
        save_state(env, sell.PAYING)

        result, _ = await call(env)

        assert result["error"] == "payment_state_unknown"
        # A final answer (no preimage saved, a retry cannot redeem): the support block,
        # never a retry block or a retryDeadlineNote (phases.paying, resultParity).
        assert result["retryable"] is False
        assert set(result["recovery"]) == {"method", "paymentHash", "instructions"}
        assert "payment history" in result["recovery"]["instructions"]

    async def test_sell_url_failed_after_payment(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append(RuntimeError("fixture-string-unexpected"))

        result, _ = await call(env)

        assert result["error"] == "sell_url_failed" and result["paid"] is True
        _assert_deadline_note(result["recovery"])

    async def test_a_retryable_phase2_failure_after_payment(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((503, problem(503, "upstream_unavailable", "down"), None))

        result, _ = await call(env)

        assert result["paid"] is True
        _assert_deadline_note(result["recovery"])


# ── B3. A paid claim whose token is no longer accepted ───────────────────────────────


def _body(email=None) -> str:
    return sell.build_body(
        TARGET_URL, "api.example-weather.dev", "Weather for agents", 21, ADDRESS,
        email, None, False, TERMS,
    )


def _save_paid(env, email=None) -> None:
    state = sell.ClaimState(
        directory=env["dir"] / "claim",
        body=_body(email),
        claim_url=CLAIM_URL,
        invoice=INVOICE,
        macaroon=MACAROON,
        payment_hash=HASH,
        expires_at=env["now"].isoformat(),
        price_sats=150,
        phase=sell.PAID,
        preimage=PREIMAGE,
    )
    state.save()


EXPIRED = (401, problem(401, "invalid_l402_token", "The L402 token has expired."), None)


class TestExpiredPaidToken:
    async def test_with_a_recovery_email_the_route_is_the_dashboard(self, env, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "https://api.example.test")
        _save_paid(env, RECOVERY_EMAIL)
        env["stub"].posts.append(EXPIRED)

        result, raw = await call(env, recovery_email=RECOVERY_EMAIL)

        assert result["success"] is False
        assert result["error"] == "invalid_l402_token"
        assert result["paid"] is True and result["retryable"] is False
        recovery = result["recovery"]
        assert recovery["method"] == "dashboard"
        assert recovery["dashboardUrl"] == "https://api.example.test/dashboard"
        assert recovery["paymentHash"] == HASH
        text = recovery["instructions"]
        assert RECOVERY_EMAIL in text and "regenerat" in text
        assert "do not pay again" in text.lower() and "new claim" in text
        assert "no longer accepted" in result["message"]
        assert "A new claim is a new payment" not in raw
        assert env["wallet"].pay_invoice.await_count == 0
        assert_no_secrets(raw)

    async def test_without_a_recovery_email_the_route_is_support(self, env):
        _save_paid(env)
        env["stub"].posts.append(EXPIRED)

        result, raw = await call(env)

        recovery = result["recovery"]
        assert recovery["method"] == "support"
        assert "dashboardUrl" not in recovery
        assert recovery["paymentHash"] == HASH
        assert "support@lightningenable.com" in recovery["instructions"]
        assert HASH in recovery["instructions"]
        assert result["paid"] is True and result["retryable"] is False
        assert "A new claim is a new payment" not in raw

    async def test_an_unpaid_claim_keeps_todays_answer(self, env):
        env["stub"].quotes.append((200, quote_json(), None))
        env["stub"].posts.append(EXPIRED)

        result, _ = await call(env)

        assert result["error"] == "invalid_l402_token"
        assert result["paid"] is False
        assert "recovery" not in result
        assert result["message"] == sell.describe("invalid_l402_token", 401)[0]


# ── The shared contract names what these tests pin ───────────────────────────────────


def test_the_shared_contract_lists_the_round_two_fields():
    from tests.test_sell_url_boundary import CONTRACT

    assert CONTRACT["preflight"]["extraFields"] == ["directory", "host"]
    assert CONTRACT["keyNotSaved"]["sellUrl"]["deadlineField"] == "retryDeadlineNote"
    refused = CONTRACT["paidClaimRecovery"]["tokenRefused"]
    assert refused["error"] == "invalid_l402_token"
    assert refused["paid"] is True and refused["retryable"] is False
    assert refused["methods"] == {"withRecoveryEmail": "dashboard", "withoutRecoveryEmail": "support"}
    assert CONTRACT["keyFiles"]["accountWithoutMerchantId"] == "account-unknown-{random}.key"


# ── Round 3: challengedAt in the note, the expired-token answer, problem scrub ───────


def _iso(dt) -> str:
    from datetime import timezone

    return dt.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class TestChallengedAt:
    async def test_the_state_records_when_the_challenge_arrived_and_the_note_names_it(
        self, env, monkeypatch
    ):
        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, _ = await call(env)

        assert only_state(env)["challengedAt"] == _iso(env["now"])
        note = result["keyRecovery"]["retryDeadlineNote"]
        assert f"the challenge was issued at {_iso(env['now'])}" in note
        assert "invalid_l402_token" in note and "payment is not lost" in note
        assert "Never pay again for the same claim" in note
        assert "promptly (see retryDeadlineNote" in result["keyRecovery"]["instructions"]

    async def test_a_state_without_the_time_leaves_the_parenthesis_out(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append(RuntimeError("fixture-string-unexpected"))

        result, _ = await call(env)

        note = result["recovery"]["retryDeadlineNote"]
        assert "the challenge was issued at" not in note
        assert "about an hour" in note

    async def test_every_paid_retry_block_uses_the_same_note(self, env):
        save_state(env, sell.PAID, PREIMAGE, challenged_at="2026-12-22T10:00:00Z")
        env["stub"].posts.append(RuntimeError("fixture-string-unexpected"))

        result, _ = await call(env)

        assert result["error"] == "sell_url_failed" and result["retryable"] is True
        assert result["recovery"]["retryDeadlineNote"] == sell.retry_deadline_note(
            "2026-12-22T10:00:00Z"
        )


class TestExpiredPaidTokenFinalAnswer:
    async def test_the_claim_stays_paid_and_another_call_replays_once_for_the_same_answer(self, env):
        _save_paid(env)
        env["stub"].posts.append(EXPIRED)
        first, _ = await call(env)
        env["stub"].posts.append(EXPIRED)

        second, _ = await call(env)

        assert only_state(env)["phase"] == "paid"
        assert len(env["stub"].post_requests) == 2, "one replay per call, no automatic retry"
        assert first == second
        assert env["delays"] == []
        message = first["message"]
        assert "api_key_not_saved" in message and "limited time after the challenge" in message

    async def test_dashboard_instructions_name_the_environment_variable_and_a_restart(
        self, env, monkeypatch
    ):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "https://api.example.test")
        _save_paid(env, RECOVERY_EMAIL)
        env["stub"].posts.append(EXPIRED)

        result, _ = await call(env, recovery_email=RECOVERY_EMAIL)

        text = result["recovery"]["instructions"]
        assert "LIGHTNING_ENABLE_API_KEY" in text and "restart" in text

    async def test_support_instructions_never_ask_for_the_state_file(self, env):
        _save_paid(env)
        env["stub"].posts.append(EXPIRED)

        result, _ = await call(env)

        text = result["recovery"]["instructions"]
        assert "never the saved state file's contents" in text
        assert result["recovery"]["paymentHash"] == HASH


class TestProblemMembersArePatternScrubbed:
    async def test_a_pattern_shaped_value_in_a_nested_problem_member_is_redacted(self, env):
        shaped = "le_live_" + "fixturenested123"
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append(
            (409, problem(409, "claim_body_mismatch", "mismatch",
                          hint={"steps": [f"use {shaped}"], "more": shaped}), None)
        )

        result, raw = await call(env)

        assert shaped not in raw
        assert "[REDACTED]" in json.dumps(result["problem"])
