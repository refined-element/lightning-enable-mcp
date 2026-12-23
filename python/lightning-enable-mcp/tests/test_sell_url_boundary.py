"""``l402_producer(action="sell_url")`` and the credential boundary.

The new merchant API key never enters a result or a log record; it is stored (config slot
when free, else ``claim-<proxyId>.key``) and reported in ``apiKeyStorage``. Storage is
checked before anything is minted or paid, a paid claim always finishes, a claim with no
recovery contact is warned about, and a crash between the server's answer, the key write
and the final state update is recovered by replay without a second payment.
Contract: ``shared/credential-boundary.json``. Scripted claim endpoint, synthetic values.
"""

from __future__ import annotations

import json
import logging
from pathlib import Path

import pytest

from tests.key_file_blocker import block_key_files

from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    CLAIM_URL,
    MACAROON,
    PREIMAGE,
    assert_no_secrets,
    call,
    claimed_json,
    env,
    only_state,
    quote_json,
    queue_quote_and_challenge,
    save_state,
    state_files,
)

# Shaped so the pattern scrub does NOT recognise them.
KEY = "fixture-string-" + "claim-key-5Kx8"
ROTATED = "fixture-string-" + "claim-rotated-9Wq3"
OTHER = "fixture-string-" + "other-account-key"


def _find_shared(name: str) -> Path:
    for parent in Path(__file__).resolve().parents:
        candidate = parent / "shared" / name
        if candidate.exists():
            return candidate
    raise FileNotFoundError(name)


CONTRACT = json.loads(_find_shared("credential-boundary.json").read_text(encoding="utf-8"))
STORAGE_FIELDS = sorted(
    CONTRACT["apiKeyStorage"]["fields"] + CONTRACT["apiKeyStorage"]["sellUrlExtraFields"]
)


@pytest.fixture(autouse=True)
def _no_ambient_storage_settings(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "LIGHTNING_ENABLE_CONTAINER", "LIGHTNING_ENABLE_HOSTED",
        "LIGHTNING_ENABLE_PERSISTENT_STORAGE", "NWC_CONNECTION_STRING",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def assert_nowhere(raw: str, caplog, capsys, *values: str) -> None:
    captured = capsys.readouterr()
    for value in values or (KEY,):
        assert value not in raw, "the key never enters the tool result"
        assert value not in caplog.text, "nor a log record"
        assert value not in captured.err and value not in captured.out


class Crash(BaseException):
    """A process dying: not an Exception, so nothing in the tool catches it."""


# ── 2/6. Success: stored, reported, never returned ──────────────────────────────────


class TestSuccessContract:
    async def test_key_is_stored_and_reported_never_returned(self, env, caplog, capsys):
        caplog.set_level(logging.DEBUG)
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=KEY)
        claimed["warnings"].append(f"Store this key: {KEY}")
        claimed["receive"]["note"] = {"nested": [KEY]}
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        for field in CONTRACT["removedResultFields"]:
            assert field not in result
        storage = result["apiKeyStorage"]
        assert sorted(storage) == STORAGE_FIELDS
        assert storage == {
            "written": True, "location": "config", "path": str(env["config"]), "active": True,
            "host": "mcp_server", "error": None, "replacedRotatedKey": False,
        }
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == KEY
        note = result["apiKeyNote"]
        assert "machine running the MCP server" in note and str(env["config"]) in note
        assert "do not read it into this conversation" in note
        assert result["proxyUrl"].endswith("/claimed-weather-api/")
        assert result["claimPaidSats"] == 150
        assert "[REDACTED]" in raw
        assert_no_secrets(raw)
        assert_nowhere(raw, caplog, capsys)

    async def test_another_key_in_the_environment_sends_the_key_to_its_file(self, env, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", OTHER)
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, raw = await call(env)

        storage = result["apiKeyStorage"]
        assert storage["location"] == "key_file" and storage["active"] is False
        assert Path(storage["path"]).read_text().strip() == KEY
        assert not env["config"].exists()
        assert KEY not in raw

    async def test_already_claimed_reports_the_full_storage_block(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        await call(env)

        result, raw = await call(env)

        assert result["alreadyClaimed"] is True
        storage = result["apiKeyStorage"]
        assert sorted(storage) == STORAGE_FIELDS
        assert storage["written"] is True and storage["location"] == "config"
        assert storage["active"] is True and storage["host"] == "mcp_server"
        assert KEY not in raw

    async def test_key_not_saved_never_returns_the_key(self, env, caplog, capsys, monkeypatch):
        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved"
        assert result["paid"] is True and result["retryable"] is True
        assert sorted(result["apiKeyStorage"]) == STORAGE_FIELDS
        assert result["apiKeyStorage"]["location"] == "none"
        assert result["apiKeyStorage"]["path"] is None
        assert only_state(env)["phase"] == "paid"
        assert_nowhere(raw, caplog, capsys)

    async def test_write_errors_quoting_the_key_are_redacted(self, env, monkeypatch, caplog, capsys):
        from lightning_enable_mcp.credential_store import CredentialWriteError
        from lightning_enable_mcp.tools import create_account as ca

        def explode(*args, **kwargs):
            raise RuntimeError(f"disk exploded writing {KEY}")

        def refuse(path, contents):
            raise CredentialWriteError(f"could not write {contents.strip()} to {path}")

        monkeypatch.setattr(ca, "update_config", explode)
        monkeypatch.setattr(keys, "write_credential_file", refuse)
        caplog.set_level(logging.DEBUG)
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved"
        assert_nowhere(raw, caplog, capsys)


# ── 5/18. Preflight ──────────────────────────────────────────────────────────────────


class TestPreflight:
    async def test_container_without_persistent_storage_refuses_before_minting(
        self, env, monkeypatch
    ):
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env)

        assert result["success"] is False
        assert result["error"] == "storage_not_durable"
        assert result["stage"] == "preflight"
        assert result["paid"] is False and result["retryable"] is True
        assert env["stub"].post_requests == [], "no invoice was requested"
        env["wallet"].pay_invoice.assert_not_called()
        assert state_files(env) == []

    async def test_the_quote_still_works_in_a_container(self, env, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_HOSTED", "1")
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env, accept_terms=None)

        assert result["stage"] == "quote" and result["success"] is True

    async def test_declared_persistent_storage_proceeds(self, env, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        monkeypatch.setenv("LIGHTNING_ENABLE_PERSISTENT_STORAGE", "1")
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, _ = await call(env)

        assert result["success"] is True

    async def test_a_paid_claim_always_finishes_whatever_the_environment_says(
        self, env, monkeypatch
    ):
        save_state(env, sell.PAID, PREIMAGE)
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        env["stub"].posts.append((200, claimed_json(replayed=True, key_rotated=True, api_key=KEY), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["written"] is True
        env["wallet"].pay_invoice.assert_not_called()

    async def test_already_claimed_answers_in_a_container(self, env, monkeypatch):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        await call(env)
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")

        result, _ = await call(env)

        assert result["alreadyClaimed"] is True

    async def test_a_saved_challenge_is_not_paid_in_a_container(self, env, monkeypatch):
        save_state(env, sell.CHALLENGE)
        monkeypatch.setenv("LIGHTNING_ENABLE_HOSTED", "true")

        result, _ = await call(env)

        assert result["error"] == "storage_not_durable"
        env["wallet"].pay_invoice.assert_not_called()
        assert only_state(env)["phase"] == "challenge"

    async def test_unwritable_storage_refuses_before_minting(self, env):
        blocker = env["dir"] / "blocker"
        blocker.write_text("a file where the config directory should be", encoding="utf-8")
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env, config_path=str(blocker / "config.json"))

        assert result["error"] == "storage_not_writable"
        assert env["stub"].post_requests == []


# ── 8/19. Recovery warning ───────────────────────────────────────────────────────────


class TestRecoveryWarning:
    async def test_quote_without_a_recovery_contact_warns_the_key_is_the_only_copy(self, env):
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env, accept_terms=None)

        warning = result[CONTRACT["recoveryWarningField"]]
        assert "only" in warning and "recovery" in warning

    @pytest.mark.parametrize(
        "kwargs", [{"recovery_email": "op@example.com"}, {"recovery_nostr_pubkey": "a" * 64}]
    )
    async def test_quote_with_a_recovery_contact_has_no_warning(self, env, kwargs):
        env["stub"].quotes.append((200, quote_json(), None))

        result, _ = await call(env, accept_terms=None, **kwargs)

        assert CONTRACT["recoveryWarningField"] not in result
        if "recovery_email" in kwargs:
            assert "only after payment" in result["recoveryEmailWarning"]

    async def test_success_without_a_recovery_contact_repeats_the_warning(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        result, _ = await call(env)

        assert "only" in result[CONTRACT["recoveryWarningField"]]


# ── 6/9. Crash between the server's answer, the key write and the final state ───────


class TestCrashRecovery:
    async def test_crash_before_the_key_write_is_recovered_by_replay(self, env, monkeypatch):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        real_store = keys.store_api_key

        def die(*args, **kwargs):
            raise Crash()

        monkeypatch.setattr(keys, "store_api_key", die)
        with pytest.raises(Crash):
            await call(env)
        monkeypatch.setattr(keys, "store_api_key", real_store)

        state = only_state(env)
        assert state["phase"] == "paid" and state["preimage"] == PREIMAGE
        assert not env["config"].exists() or KEY not in env["config"].read_text()

        env["stub"].posts.append(
            (200, claimed_json(replayed=True, key_rotated=True, api_key=ROTATED), None)
        )
        result, raw = await call(env)

        assert result["success"] is True, raw
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ROTATED
        assert only_state(env)["phase"] == "redeemed"
        env["wallet"].pay_invoice.assert_awaited_once()
        assert ROTATED not in raw

    async def test_crash_after_the_key_write_before_the_final_state_is_recovered(
        self, env, monkeypatch
    ):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))

        def die(self, *args, **kwargs):
            raise Crash()

        real_mark = sell.ClaimState.mark_redeemed
        monkeypatch.setattr(sell.ClaimState, "mark_redeemed", die)
        with pytest.raises(Crash):
            await call(env)
        monkeypatch.setattr(sell.ClaimState, "mark_redeemed", real_mark)

        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == KEY
        assert only_state(env)["phase"] == "paid"

        env["stub"].posts.append(
            (200, claimed_json(replayed=True, key_rotated=True, api_key=ROTATED), None)
        )
        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["replacedRotatedKey"] is True
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == ROTATED, (
            "the dead key is replaced, never left looking active"
        )
        assert only_state(env)["phase"] == "redeemed"
        env["wallet"].pay_invoice.assert_awaited_once()

    async def test_a_rotated_key_never_replaces_another_accounts_key_that_arrived_meanwhile(
        self, env, monkeypatch
    ):
        # First redeem chose the (then empty) config slot, then the process died before the
        # write. Meanwhile another account's key was put in the slot.
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=KEY), None))
        real_store = keys.store_api_key
        monkeypatch.setattr(keys, "store_api_key", lambda *a, **k: (_ for _ in ()).throw(Crash()))
        with pytest.raises(Crash):
            await call(env)
        monkeypatch.setattr(keys, "store_api_key", real_store)
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")

        env["stub"].posts.append(
            (200, claimed_json(replayed=True, key_rotated=True, api_key=ROTATED), None)
        )
        result, _ = await call(env)

        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == OTHER
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert result["apiKeyStorage"]["replacedRotatedKey"] is False
        assert (env["dir"] / "claim-claimed-weather-api.key").read_text().strip() == ROTATED
