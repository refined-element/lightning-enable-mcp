"""``create_lightning_enable_account`` never returns the merchant API key.

It stores the key (config slot when free, else ``account-<merchantId>.key``), reports where
in ``apiKeyStorage``, refuses before paying when storage is not durable or not writable, and,
when the key cannot be saved after payment, reports paid-and-created with dashboard recovery.
Contract: ``shared/credential-boundary.json``. Temporary storage and synthetic values only.
"""

from __future__ import annotations

import json
import logging
from pathlib import Path
from unittest.mock import AsyncMock

import pytest

from tests.key_file_blocker import block_key_files

from lightning_enable_mcp.config import ApprovalLevel, ApprovalCheckResult
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools.create_account import create_lightning_enable_account

# Shaped so the pattern scrub does NOT recognise it: only the literal redactor can catch it.
KEY = "fixture-string-" + "signup-key-7Q2xZ9"
OTHER_KEY = "fixture-string-" + "other-account-key"
EMAIL = "agent@example.com"
MERCHANT = 123  # a JSON number, as the server sends it


def _find_shared(name: str) -> Path:
    for parent in Path(__file__).resolve().parents:
        candidate = parent / "shared" / name
        if candidate.exists():
            return candidate
    raise FileNotFoundError(name)


CONTRACT = json.loads(_find_shared("credential-boundary.json").read_text(encoding="utf-8"))


def payload(**extra) -> str:
    body = {
        "status": "active",
        "merchantId": MERCHANT,
        "apiKey": KEY,
        "email": EMAIL,
        "planTier": "individual",
        "subscriptionStatus": "trialing",
        "trialEndsAt": "2026-08-05T00:00:00Z",
        "dashboardUrl": "https://api.example.test/dashboard",
    }
    body.update(extra)
    return json.dumps(body)


def paid_client(body: str | None = None):
    client = AsyncMock()
    client.fetch = AsyncMock(return_value=(body or payload(), 100, None))
    return client


@pytest.fixture(autouse=True)
def isolated(tmp_path, monkeypatch):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


async def signup(tmp_path, client=None, **kwargs) -> tuple[dict, str]:
    kwargs.setdefault("config_path", str(tmp_path / "config.json"))
    raw = await create_lightning_enable_account(
        email=EMAIL, l402_client=client or paid_client(), **kwargs
    )
    return json.loads(raw), raw


def assert_nowhere(raw: str, caplog, capsys, value: str = KEY) -> None:
    assert value not in raw, "the key never enters the tool result"
    assert value not in caplog.text, "nor a log record"
    captured = capsys.readouterr()
    assert value not in captured.err and value not in captured.out


def assert_storage_shape(storage: dict) -> None:
    assert sorted(storage) == sorted(CONTRACT["apiKeyStorage"]["fields"])
    assert storage["host"] == CONTRACT["apiKeyStorage"]["host"]
    assert storage["location"] in CONTRACT["apiKeyStorage"]["locations"]


class TestSuccess:
    async def test_stores_the_key_reports_where_and_never_returns_it(self, tmp_path, caplog, capsys):
        caplog.set_level(logging.DEBUG)
        config = tmp_path / "config.json"

        result, raw = await signup(tmp_path)

        assert result["success"] is True
        for field in CONTRACT["removedResultFields"]:
            assert field not in result
        storage = result["apiKeyStorage"]
        assert_storage_shape(storage)
        assert storage == {
            "written": True, "location": "config", "path": str(config), "active": True,
            "host": "mcp_server", "error": None,
        }
        assert result["config"] == {"written": True, "path": str(config), "key": CONTRACT["configKey"]}
        assert json.loads(config.read_text(encoding="utf-8"))[CONTRACT["configKey"]] == KEY
        note = result["apiKeyNote"]
        assert str(config) in note and "machine running the MCP server" in note
        assert "not shown" in note
        assert "do not read it into this conversation" in note
        assert result["merchantId"] == MERCHANT and result["activation"]["paid"] is True
        assert_nowhere(raw, caplog, capsys)

    async def test_the_key_planted_elsewhere_in_the_server_body_is_redacted(
        self, tmp_path, caplog, capsys
    ):
        body = payload(
            dashboardUrl=f"https://api.example.test/dashboard?k={KEY}",
            trialEndsAt=KEY,
            nested={"echo": {"deeper": [KEY]}},
        )

        result, raw = await signup(tmp_path, client=paid_client(body))

        assert result["success"] is True
        assert "[REDACTED]" in raw
        assert_nowhere(raw, caplog, capsys)

    async def test_same_key_already_in_the_slot_is_config_and_active(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": KEY}), encoding="utf-8")

        result, _ = await signup(tmp_path)

        assert result["apiKeyStorage"]["location"] == "config"
        assert result["apiKeyStorage"]["active"] is True


class TestNeverOverwritesAnotherKey:
    async def test_another_key_in_the_slot_stays_and_the_new_key_gets_its_own_file(
        self, tmp_path, caplog, capsys
    ):
        config = tmp_path / "config.json"
        config.write_text(
            json.dumps({"lightningEnableApiKey": OTHER_KEY, "tiers": {"autoApprove": 1.0}}),
            encoding="utf-8",
        )

        result, raw = await signup(tmp_path)

        key_file = tmp_path / CONTRACT["keyFiles"]["account"].replace("{merchantId}", str(MERCHANT))
        assert result["success"] is True
        assert result["apiKeyStorage"] == {
            "written": True, "location": "key_file", "path": str(key_file), "active": False,
            "host": "mcp_server", "error": None,
        }
        assert key_file.read_text(encoding="utf-8").strip() == KEY
        saved = json.loads(config.read_text(encoding="utf-8"))
        assert saved == {"lightningEnableApiKey": OTHER_KEY, "tiers": {"autoApprove": 1.0}}
        assert result["config"]["written"] is False
        assert "not active" in result["apiKeyNote"]
        assert str(key_file) in result["apiKeyNote"]
        assert_nowhere(raw, caplog, capsys)

    async def test_a_key_in_the_environment_counts_as_another_account(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", OTHER_KEY)

        result, _ = await signup(tmp_path)

        assert result["apiKeyStorage"]["location"] == "key_file"
        assert result["apiKeyStorage"]["active"] is False
        assert not (tmp_path / "config.json").exists()

    async def test_another_key_written_between_planning_and_writing_is_not_overwritten(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        real_plan = keys.plan_key_target

        def plan_then_race(*args, **kwargs):
            planned = real_plan(*args, **kwargs)
            config.write_text(json.dumps({"lightningEnableApiKey": OTHER_KEY}), encoding="utf-8")
            return planned

        monkeypatch.setattr(keys, "plan_key_target", plan_then_race)

        result, _ = await signup(tmp_path)

        assert json.loads(config.read_text(encoding="utf-8"))["lightningEnableApiKey"] == OTHER_KEY
        assert result["apiKeyStorage"]["location"] == "key_file"

    async def test_an_unparseable_config_is_kept_and_the_key_falls_back_to_its_file(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text("{ not json", encoding="utf-8")

        result, _ = await signup(tmp_path)

        assert result["success"] is True
        assert result["apiKeyStorage"]["location"] == "key_file"
        assert result["apiKeyStorage"]["written"] is True
        assert config.read_text(encoding="utf-8") == "{ not json"
        assert "unparseable" in result["config"]["error"]


class TestKeyNotSaved:
    async def test_paid_and_created_with_dashboard_recovery_and_never_pay_again(
        self, tmp_path, caplog, capsys, monkeypatch
    ):
        config = tmp_path / "config.json"
        config.write_text("[1, 2]", encoding="utf-8")
        block_key_files(monkeypatch)  # the fallback is blocked too

        result, raw = await signup(tmp_path)

        spec = CONTRACT["keyNotSaved"]
        assert result["success"] is False
        assert result["error"] == spec["error"]
        assert result["stage"] == spec["stage"]
        assert result["paid"] is spec["paid"]
        assert result["accountCreated"] is spec["accountCreated"]
        assert result["retryable"] is spec["createAccount"]["retryable"]
        recovery = result[spec["createAccount"]["recoveryField"]]
        assert recovery["method"] == spec["createAccount"]["recoveryMethod"]
        assert recovery["dashboardUrl"] == "https://api.example.test/dashboard"
        instructions = recovery["instructions"]
        assert EMAIL in instructions or "signup email" in instructions
        assert "Settings" in instructions and "regenerate" in instructions.lower()
        assert "do not pay again" in instructions.lower()
        assert_storage_shape(result["apiKeyStorage"])
        assert result["apiKeyStorage"]["written"] is False
        assert result["apiKeyStorage"]["location"] == "none"
        assert result["apiKeyStorage"]["error"]
        assert result["merchantId"] == MERCHANT
        assert result["activation"] == {"paid": True, "amountSats": 100}
        assert config.read_text(encoding="utf-8") == "[1, 2]"
        lowered = raw.lower()
        assert "pay again" not in lowered.replace("do not pay again", "")
        assert_nowhere(raw, caplog, capsys)

    async def test_write_errors_that_quote_the_key_are_redacted(
        self, tmp_path, monkeypatch, caplog, capsys
    ):
        from lightning_enable_mcp.credential_store import CredentialWriteError
        from lightning_enable_mcp.tools import create_account as ca

        def explode(*args, **kwargs):
            raise RuntimeError(f"disk exploded while writing {KEY}")

        def refuse(path, contents):
            raise CredentialWriteError(f"could not write {contents.strip()} to {path}")

        monkeypatch.setattr(ca, "update_config", explode)
        monkeypatch.setattr(keys, "write_credential_file", refuse)
        caplog.set_level(logging.DEBUG)

        result, raw = await signup(tmp_path)

        assert result["error"] == "api_key_not_saved"
        assert_nowhere(raw, caplog, capsys)


class TestPreflight:
    @pytest.mark.parametrize("flag", ["LIGHTNING_ENABLE_CONTAINER", "LIGHTNING_ENABLE_HOSTED"])
    async def test_not_durable_refuses_before_any_request(self, tmp_path, monkeypatch, flag):
        monkeypatch.setenv(flag, "1")
        client = paid_client()
        budget = AsyncMock()

        result, _ = await signup(tmp_path, client=client, budget_service=budget)

        assert result["success"] is False
        assert result["error"] == CONTRACT["preflight"]["notDurable"]
        assert result["stage"] == "preflight"
        assert result["paid"] is False and result["retryable"] is True
        assert "LIGHTNING_ENABLE_PERSISTENT_STORAGE=1" in result["message"]
        client.fetch.assert_not_called()
        budget.check_approval_level.assert_not_called()

    async def test_declared_persistent_storage_proceeds(self, tmp_path, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        monkeypatch.setenv("LIGHTNING_ENABLE_PERSISTENT_STORAGE", "1")

        result, _ = await signup(tmp_path)

        assert result["success"] is True

    async def test_unwritable_storage_refuses_before_any_request(self, tmp_path):
        blocker = tmp_path / "blocker"
        blocker.write_text("a file where the config directory should be", encoding="utf-8")
        client = paid_client()

        result, _ = await signup(tmp_path, client=client, config_path=str(blocker / "config.json"))

        assert result["error"] == CONTRACT["preflight"]["notWritable"]
        assert result["paid"] is False
        client.fetch.assert_not_called()


class TestLeaksClosed:
    async def test_no_api_key_in_the_response_does_not_echo_the_server_body(
        self, tmp_path, caplog, capsys
    ):
        body = json.dumps({"merchantId": "m1", "debug": {"token": KEY}})

        result, raw = await signup(tmp_path, client=paid_client(body))

        assert result["success"] is False
        assert "server" not in result
        assert KEY not in raw

    async def test_the_logged_exception_is_scrubbed(self, tmp_path, caplog):
        shaped = "le_live_" + "fixtureabc123"
        client = AsyncMock()
        client.fetch = AsyncMock(side_effect=RuntimeError(f"upstream said {shaped}"))
        caplog.set_level(logging.DEBUG)

        result, raw = await signup(tmp_path, client=client)

        assert result["success"] is False
        assert shaped not in raw
        assert shaped not in caplog.text
