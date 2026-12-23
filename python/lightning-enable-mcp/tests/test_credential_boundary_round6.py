"""Credential boundary, round 4 of the review fixes.

1. ``redaction.scope``: exactly three mechanisms (literal, the padded key pattern in its
   raw, JSON-escaped and URL-encoded forms, sensitive members dropped from error bodies),
   nothing else. Ownership-verification tokens, paths, ids, hashes, invoices and long base64
   values are never touched, and nothing written to disk goes through redaction.
2. ``claimState``: ``pendingKeySha256`` is written BEFORE the key write, and a key matching
   it (or ``keySha256``) is this claim's own key, replaceable by a rotated one.
3. ``keylessReplayAfterStore``: needs ``keySha256`` matching disk and no pending key.
4. A cancelled call finishes storing the key before the claim lock is released.
5. Parity: signup ``api_key_not_returned`` carries ``phase`` and ``apiKeyStorage``; claim
   bodies normalise whitespace and IPv6 hosts the way the .NET port does.

Temporary storage, scripted endpoints and synthetic values only. Real-shape keys are built
at runtime by :func:`real_shape_key`; tokens by a seeded generator.
"""

from __future__ import annotations

import asyncio
import base64
import json
import logging
import random
import threading
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import quote

import pytest

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.tools import sanitize_error
from tests.test_create_account_boundary import paid_client, payload, signup
from tests.test_credential_boundary_round4 import real_shape_key, sha
from tests.test_credential_boundary_round5 import dotnet_state, rotated_claim
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    ADDRESS,
    PREIMAGE,
    TERMS,
    call,
    claimed_json,
    env,
    only_state,
    queue_quote_and_challenge,
    save_state,
)
from tests.test_sell_url_boundary import CONTRACT

SCOPE = CONTRACT["redaction"]["scope"]
ISSUED = real_shape_key(22)
NEVER_ISSUED = real_shape_key(29)
STORED = real_shape_key(32)
ROTATED = real_shape_key(38)
OTHER = real_shape_key(41)
PROXY_ID = "claimed-weather-api"
MEMBER_VALUE = "fixture-string-member+value/with=signs"


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def ownership_tokens(count: int, seed: int = 4) -> list[str]:
    """Base64url of 32 random bytes, no padding: what the server issues."""
    rng = random.Random(seed)
    return [
        base64.urlsafe_b64encode(rng.randbytes(32)).decode("ascii").rstrip("=")
        for _ in range(count)
    ]


def escaped_forms(value: str) -> dict[str, str]:
    """Every form ``redaction.scope`` (A) names, each applied on its own and all together."""
    return {
        "raw": value,
        "u002B": value.replace("+", "\\u002B"),
        "u002b": value.replace("+", "\\u002b"),
        "u002F": value.replace("/", "\\u002F"),
        "slash": value.replace("/", "\\/"),
        "u003D": value.replace("=", "\\u003D"),
        "all": value.replace("+", "\\u002B").replace("/", "\\/").replace("=", "\\u003D"),
        "url": quote(value, safe=""),
    }


# ══ 1. redaction.scope ════════════════════════════════════════════════════════════════


class TestRedactionScope:
    def test_the_contract_names_three_mechanisms_and_the_known_limit(self):
        assert "Exactly three mechanisms" in SCOPE["_rule"]
        assert "padded forms" in SCOPE["knownLimit"]

    def test_two_thousand_ownership_tokens_survive_every_redaction_step(self):
        tokens = ownership_tokens(2000)
        with cs.secret_scope():
            cs.register_secret(ISSUED)
            for token in tokens:
                text = f'{{"token": "{token}", "note": "publish {token}"}}'
                assert cs.scrub_text(text) == text, token
                assert sanitize_error(text, 10_000) == text, token
                assert token in cs.describe_response_body(json.dumps({"note": token}), 10_000)
                assert not cs._needs_redaction(text), token

    async def test_ownership_tokens_survive_in_the_sell_url_result_and_the_file(
        self, env, monkeypatch
    ):
        from lightning_enable_mcp.tools import producer_verify as pv

        # The owner-only permission change (a subprocess on Windows) is not what is tested.
        monkeypatch.setattr(cs, "restrict_permissions", lambda path: None)
        for token in ownership_tokens(40, seed=9):
            for path in (env["dir"] / "claim").glob("sell-*.json"):
                path.unlink()
            queue_quote_and_challenge(env)
            claimed = claimed_json(api_key=ISSUED)
            claimed["verification"] = {
                "token": token,
                "instructions": {"tokenPlaceholder": "<token>", "methods": []},
                "verifyEndpoint": f"/api/proxy/{PROXY_ID}/verify",
            }
            env["stub"].posts.append((200, claimed, None))

            result, raw = await call(env)

            assert result["success"] is True, raw
            assert result["verification"]["token"] == token
            assert pv.load_token(str(env["config"]), PROXY_ID)["token"] == token

    def test_a_token_in_the_verification_block_is_never_scrubbed_before_it_is_stored(
        self, tmp_path, monkeypatch
    ):
        """Every token, including the ones the round-3 heuristics matched (about one in
        four), reaches the result and the file unchanged."""
        from lightning_enable_mcp.tools import producer_verify as pv

        monkeypatch.setattr(cs, "restrict_permissions", lambda path: None)
        config = tmp_path / "config.json"
        with cs.secret_scope():
            cs.register_secret(ISSUED)
            for i, token in enumerate(ownership_tokens(2000, seed=11)):
                proxy = f"p{i}"
                block = sell._verification_block(
                    {"token": token, "instructions": {"tokenPlaceholder": "<token>"}},
                    str(config), proxy,
                )
                shown = json.loads(cs.redact_secrets(json.dumps(block)))
                assert shown["token"] == token
                assert pv.load_token(str(config), proxy)["token"] == token

    @pytest.mark.parametrize(
        "value",
        [
            "C:\\Users\\agent\\AppData\\" + "Ab3dE" * 8 + "fG9" + "\\config.json",
            "https://api.example.test/l402/proxy/" + "Ab3dE" * 8 + "fG9" + "/openapi.json",
            '{"id": "' + "Zx7Qp" * 8 + "Lm2" + '"}',
            "ab" * 32,
            "lnbc1500n1pjq8z9xpp5" + "q" * 200,
            base64.b64encode(bytes(range(88))).decode(),
            base64.b64encode(bytes(range(89))).decode(),
            base64.b64encode(bytes(range(90))).decode(),
        ],
        ids=["windows-path", "url-segment", "quoted-id", "hex-hash", "bolt11",
             "base64-120-two-pad", "base64-120-one-pad", "base64-120-no-pad"],
    )
    def test_values_that_are_not_keys_are_intact(self, value):
        with cs.secret_scope():
            cs.register_secret(ISSUED)
            assert cs.scrub_text(value) == value
            assert sanitize_error(value, 10_000) == value
            assert not cs._needs_redaction(value)

    async def test_values_that_are_not_keys_are_intact_in_a_sell_url_result(self, env):
        segment = "Ab3dE" * 8 + "fG9"
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=ISSUED)
        claimed["warnings"] = [
            "path C:\\data\\" + segment + "\\x", "hash " + "cd" * 32,
            "blob " + base64.b64encode(bytes(range(88))).decode(),
        ]
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["warnings"] == claimed["warnings"]

    @pytest.mark.parametrize("form", list(escaped_forms(ISSUED)))
    def test_the_issued_key_is_removed_in_every_form(self, form):
        with cs.secret_scope():
            cs.register_secret(ISSUED)
            text = "issued " + escaped_forms(ISSUED)[form] + " end"
            assert cs.redact_secrets(text) == "issued " + cs.REDACTED + " end"
            assert cs._needs_redaction(text)

    @pytest.mark.parametrize("form", list(escaped_forms(MEMBER_VALUE)))
    def test_a_registered_member_value_is_removed_in_every_form(self, form):
        with cs.secret_scope():
            cs.register_sensitive_members({"clientSecret": MEMBER_VALUE})
            text = "x " + escaped_forms(MEMBER_VALUE)[form] + " y"
            assert cs.redact_secrets(text) == "x " + cs.REDACTED + " y"

    @pytest.mark.parametrize("form", list(escaped_forms(NEVER_ISSUED)))
    def test_an_unissued_padded_key_is_removed_in_every_form(self, form):
        text = "key: " + escaped_forms(NEVER_ISSUED)[form] + " end"
        assert cs.scrub_text(text) == "key: " + cs.REDACTED + " end"
        assert cs._needs_redaction(text)

    def test_an_unissued_padded_key_is_removed_in_a_url_query(self):
        text = "https://x.example/?k=" + quote(NEVER_ISSUED, safe="") + "&page=2"
        assert cs.scrub_text(text) == "https://x.example/?k=" + cs.REDACTED + "&page=2"

    @pytest.mark.parametrize(
        "make",
        [
            lambda k: "key: " + k.rstrip("=") + " end",
            lambda k: "x" + k,
            lambda k: "https://x.example/keys/" + k,
            lambda k: k + "x9",
            lambda k: "<p>" + k.replace("+", "&#43;") + "</p>",
        ],
        ids=["no-padding", "glued", "after-slash", "followed-by-alnum", "html-entity"],
    )
    def test_known_limit_an_unissued_key_outside_the_padded_forms_is_not_removed(self, make):
        """``redaction.scope.knownLimit``: documented so nobody claims more."""
        text = make(NEVER_ISSUED)
        assert cs.scrub_text(text) == text

    def test_the_issued_key_is_removed_even_without_padding_or_glued(self):
        with cs.secret_scope():
            cs.register_secret(ISSUED)
            for text in ("k " + ISSUED + " e", "x" + ISSUED, "/keys/" + ISSUED):
                assert ISSUED not in cs.redact_secrets(text)

    def test_the_verification_block_equal_to_the_api_key_is_not_shown_or_stored(
        self, tmp_path, monkeypatch
    ):
        from lightning_enable_mcp.tools import producer_verify as pv

        claimed = claimed_json(api_key=ISSUED)
        claimed["verification"] = {"token": ISSUED, "instructions": {}}
        config = tmp_path / "config.json"
        state = sell.ClaimState(directory=tmp_path / "claim", body="{}", phase=sell.PAID)
        with cs.secret_scope():
            raw = cs.redact_secrets(
                sell._success_result(claimed, state, str(config), datetime.now(timezone.utc))
            )
        assert ISSUED not in raw
        stored = pv.load_token(str(config), PROXY_ID)
        assert stored is None or stored.get("token") != ISSUED


# ══ 2. pendingKeySha256 ═══════════════════════════════════════════════════════════════


class TestPendingKey:
    async def test_pending_only_with_the_key_in_the_config_is_replaced(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["location"] == "config" and storage["active"] is True
        assert storage["replacedRotatedKey"] is True
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ROTATED
        state = only_state(env)
        assert state["keySha256"] == sha(ROTATED) and "pendingKeySha256" not in state

    async def test_pending_only_with_the_key_in_the_claims_key_file_is_replaced(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        own = env["dir"] / f"claim-{PROXY_ID}.key"
        own.write_text(STORED + "\n", encoding="utf-8")
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert storage["path"] == str(own) and storage["replacedRotatedKey"] is True
        assert own.read_text(encoding="utf-8").strip() == ROTATED
        assert not list(env["dir"].glob(f"claim-{PROXY_ID}-*.key"))
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == OTHER

    async def test_pending_only_with_the_key_in_the_claims_key_file_and_a_free_config(self, env):
        own = env["dir"] / f"claim-{PROXY_ID}.key"
        own.write_text(STORED + "\n", encoding="utf-8")
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["replacedRotatedKey"] is True
        assert own.read_text(encoding="utf-8").strip() == ROTATED

    async def test_a_config_key_matching_neither_fingerprint_is_never_replaced(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        dotnet_state(
            env, sell.PAID, keyLocation="config", keyPath=str(env["config"]),
            keySha256=sha(STORED), pendingKeySha256=sha(NEVER_ISSUED),
        )
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert result["apiKeyStorage"]["replacedRotatedKey"] is False
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == OTHER

    async def test_the_pending_fingerprint_is_on_disk_before_the_key_write(
        self, env, monkeypatch
    ):
        seen: list[dict] = []
        real = keys.store_api_key

        def watching(*args, **kwargs):
            seen.append(only_state(env))
            return real(*args, **kwargs)

        monkeypatch.setattr(keys, "store_api_key", watching)
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert seen and seen[0].get("pendingKeySha256") == sha(ISSUED)
        assert "keySha256" not in seen[0]
        final = only_state(env)
        assert final["keySha256"] == sha(ISSUED) and "pendingKeySha256" not in final


# ══ 3. keylessReplayAfterStore ════════════════════════════════════════════════════════


class TestKeylessReplayRules:
    async def test_no_fingerprint_is_key_not_returned(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        save_state(env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]))
        env["stub"].posts.append((200, rotated_claim(None), None))

        result, raw = await call(env)

        assert result["success"] is False and result["error"] == "api_key_not_returned", raw

    async def test_a_pending_key_is_key_not_returned(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(STORED), pending_key_sha256=sha(ROTATED),
        )
        env["stub"].posts.append((200, rotated_claim(None), None))

        result, raw = await call(env)

        assert result["success"] is False and result["error"] == "api_key_not_returned", raw

    async def test_matching_and_no_pending_is_a_success(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": STORED}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(STORED),
        )
        env["stub"].posts.append((200, rotated_claim(None), None))

        result, raw = await call(env)

        assert result["success"] is True, raw


# ══ 4. Cancellation while the key is being stored ═════════════════════════════════════


class TestCancellation:
    async def test_sell_url_holds_the_claim_lock_until_the_store_finishes(
        self, env, monkeypatch
    ):
        started, release = threading.Event(), threading.Event()
        real = keys.store_api_key
        lock_seen_during: list[bool] = []

        def slow(*args, **kwargs):
            started.set()
            release.wait(10)
            lock_seen_during.append(bool(list((env["dir"] / "claim").glob("*.lock"))))
            return real(*args, **kwargs)

        monkeypatch.setattr(keys, "store_api_key", slow)
        save_state(env, sell.PAID, PREIMAGE)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        task = asyncio.ensure_future(call(env))
        while not started.is_set():
            await asyncio.sleep(0.01)
        task.cancel()
        await asyncio.sleep(0.2)
        assert list((env["dir"] / "claim").glob("*.lock")), "the lock is still held"
        release.set()
        with pytest.raises(asyncio.CancelledError):
            await task

        assert lock_seen_during == [True]
        assert not list((env["dir"] / "claim").glob("*.lock")), "released after the store"
        state = only_state(env)
        assert state["keySha256"] == sha(ISSUED) and "pendingKeySha256" not in state
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ISSUED

    async def test_signup_finishes_the_store_when_cancelled(self, tmp_path, monkeypatch):
        from lightning_enable_mcp.tools import create_account as ca

        started, release = threading.Event(), threading.Event()
        real = ca._store_and_report
        finished: list[bool] = []

        def slow(*args, **kwargs):
            started.set()
            release.wait(10)
            out = real(*args, **kwargs)
            finished.append(True)
            return out

        monkeypatch.setattr(ca, "_store_and_report", slow)
        task = asyncio.ensure_future(signup(tmp_path))
        while not started.is_set():
            await asyncio.sleep(0.01)
        task.cancel()
        await asyncio.sleep(0.2)
        assert not task.done(), "the call waits for the store"
        release.set()
        with pytest.raises(asyncio.CancelledError):
            await task
        assert finished == [True]


# ══ 5. Parity ═════════════════════════════════════════════════════════════════════════


class TestParity:
    async def test_signup_key_not_returned_has_phase_and_storage(self, tmp_path):
        body = json.loads(payload())
        body.pop("apiKey")
        result, raw = await signup(tmp_path, client=paid_client(json.dumps(body)))

        assert result["error"] == "api_key_not_returned", raw
        assert result["phase"] == "paid" and result["paid"] is True
        storage = result["apiKeyStorage"]
        assert storage["written"] is False and storage["location"] == "none"
        assert sorted(storage) == sorted(CONTRACT["apiKeyStorage"]["fields"])

    def test_control_separators_are_kept_like_dotnet_trim(self):
        ordinary = sell.build_body(
            "https://api.example.test", "Weather", "Weather for agents", 21, ADDRESS,
            None, None, False, TERMS,
        )
        assert sell.net_trim("\x1fWeather\x1f") == "\x1fWeather\x1f"
        assert sell.net_trim(" \t\u3000Weather\u2028\n") == "Weather"
        assert json.loads(ordinary)["name"] == "Weather"

    def test_an_ipv6_host_is_bracketed_like_dotnet(self):
        assert sell.default_service_name("https://[2001:DB8::1]:8443/x") == "[2001:db8::1]"
        assert sell.default_service_name("https://api.example-weather.dev/") == (
            "api.example-weather.dev"
        )

    async def test_a_fractional_price_is_refused_locally(self, env):
        result, raw = await call(env, default_price_sats=21.5)
        assert result["error"] == "invalid_price", raw
        assert env["stub"].post_requests == []


# ══ 7. A directory in the lock file's place ═══════════════════════════════════════════


class TestDirectoryAtTheLockPath:
    """Through the real acquire: a directory never expires, so it is the cannot-create
    rule, answered at once, never ``claim_busy`` after the wait."""

    def _directory_lock(self, env, monkeypatch):
        from tests.test_producer_sell_url import body_for_defaults

        lock = sell.claim_lock_path(env["dir"] / "claim", body_for_defaults())
        lock.mkdir(parents=True)
        monkeypatch.setattr(sell, "CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS", 3.0)
        return lock

    async def test_paid_state_is_claim_lock_failed_with_recovery(self, env, monkeypatch):
        save_state(env, sell.PAID, PREIMAGE)
        self._directory_lock(env, monkeypatch)
        started = asyncio.get_running_loop().time()

        result, raw = await call(env)

        assert asyncio.get_running_loop().time() - started < 2.0, "no wait for a directory"
        assert result["error"] == "claim_lock_failed", raw
        assert result["paid"] is True and "recovery" in result
        assert "ten minutes" not in raw and "directory" in result["detail"]
        assert env["stub"].post_requests == []

    async def test_redeemed_state_is_already_claimed(self, env, monkeypatch):
        save_state(env, sell.REDEEMED)
        self._directory_lock(env, monkeypatch)

        result, raw = await call(env)

        assert result["success"] is True and result["alreadyClaimed"] is True, raw

    async def test_no_saved_state_is_the_storage_refusal(self, env, monkeypatch):
        self._directory_lock(env, monkeypatch)

        result, raw = await call(env)

        assert result["error"] == CONTRACT["preflight"]["notWritable"], raw
        assert result["paid"] is False and env["stub"].quote_calls == 0

    def test_the_config_lock_refuses_at_once(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        cs.lock_path_for(config).mkdir(parents=True)
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 3.0)
        with pytest.raises(cs.CredentialWriteError, match="directory"):
            with cs.config_lock(config):
                pass

    async def test_signup_falls_back_to_a_key_file_with_a_truthful_note(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        cs.lock_path_for(config).mkdir(parents=True)
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 3.0)

        result, raw = await signup(tmp_path)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert "could not be updated" in result["apiKeyNote"]
        assert "already has" not in result["message"]


# ══ 8. Signup message when the config could not be written ════════════════════════════


class TestSignupMessage:
    async def test_held_config_lock_with_no_other_key(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        config.write_text("{}", encoding="utf-8")
        cs.lock_path_for(config).write_bytes(b"fixture-string-held 1\n")
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)

        result, raw = await signup(tmp_path)

        assert result["success"] is True, raw
        assert "already has" not in result["message"]
        assert "config file could not be updated" in result["message"]

    async def test_a_different_key_in_the_slot_keeps_the_sentence(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")

        result, raw = await signup(tmp_path)

        assert "keeps using the API key it already has" in result["message"]

    async def test_sell_url_own_key_file_with_a_free_slot_never_says_another_key(self, env):
        own = env["dir"] / f"claim-{PROXY_ID}.key"
        own.write_text(STORED + "\n", encoding="utf-8")
        dotnet_state(env, sell.PAID, pendingKeySha256=sha(STORED))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert "Another API key is already configured" not in result["apiKeyNote"]
        assert "own key file" in result["apiKeyNote"]


class TestSignupPaymentHash:
    async def test_the_paid_invoice_hash_is_named_without_a_receipt(self, tmp_path):
        import hashlib

        from tests.test_credential_boundary_round5 import real_signup_client

        body = json.loads(payload())
        body.pop("apiKey")
        client, _ = real_signup_client(200, json.dumps(body))

        result, raw = await signup(tmp_path, client=client)

        assert result["error"] == "api_key_not_returned", raw
        expected = hashlib.sha256(bytes.fromhex(PREIMAGE)).hexdigest()
        assert result["recovery"]["paymentHash"] == expected
        assert PREIMAGE not in raw
