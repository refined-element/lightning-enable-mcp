"""Wallet guidance never steers a person to put an NWC connection string in chat.

The preferred route is ``setup_wallet(action="connect")`` and its approval link; the manual
route is the PERSON setting ``NWC_CONNECTION_STRING`` in the MCP server's configuration or
environment themselves. The ``nwc_connection_string`` arguments still work (direct, non-
conversational integrations) but say the agent must not ask for the value in chat.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
from unittest.mock import patch

import pytest

from lightning_enable_mcp.config import ConfigurationService
import importlib

sw = importlib.import_module("lightning_enable_mcp.tools.setup_wallet")
from lightning_enable_mcp.tools.consolidated import L402_PRODUCER_TOOL
from lightning_enable_mcp.tools.producer_setup import configure_receive

GOOD = f"nostr+walletconnect://{'ab' * 32}?relay=wss://r.example.com&secret={'cd' * 32}"

#: Phrases that ask a person to copy or paste the secret into the conversation.
SOLICITING = (
    "copy it from your wallet app",
    "copy the nostr+walletconnect",
    "pass nwc_connection_string=",
    "setup_wallet with nwc_connection_string set to",
    "fallback; exposes",
    "copy the string again",
)


def _clean(text: str) -> None:
    lowered = text.lower()
    for phrase in SOLICITING:
        assert phrase not in lowered, phrase


@pytest.fixture
def config_service(tmp_path, monkeypatch):
    for name in ("NWC_CONNECTION_STRING", "LND_REST_HOST", "LND_MACAROON_HEX",
                 "STRIKE_API_KEY", "OPENNODE_API_KEY", "WALLET_PRIORITY",
                 "LIGHTNING_ENABLE_API_KEY"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path)
    return ConfigurationService()


class TestSetupWalletGuidance:
    def test_the_connection_string_argument_is_for_direct_configuration_only(self):
        description = sw.SETUP_WALLET_TOOL.inputSchema["properties"]["nwc_connection_string"][
            "description"
        ]
        _clean(description)
        assert "chat" in description.lower()
        assert "do not ask" in description.lower() or "never ask" in description.lower()

    async def test_the_status_report_sends_the_manual_route_out_of_band(self, config_service):
        raw = await sw.setup_wallet(config_service=config_service)
        result = json.loads(raw)
        _clean(raw)
        manual = result["options"][1]
        assert "NWC_CONNECTION_STRING" in manual["how"] + manual["then"]
        assert "chat" in (manual["how"] + manual["then"]).lower()
        assert 'action="connect"' in result["nextStep"]

    async def test_paste_results_still_warn_and_point_at_connect(self, config_service):
        async def ok(_s):
            return {"success": True, "methods": ["pay_invoice"], "balanceSats": 1, "alias": "a"}

        raw = await sw.setup_wallet(
            config_service=config_service, nwc_connection_string=GOOD, probe=ok
        )
        _clean(raw)
        result = json.loads(raw)
        assert 'action="connect"' in result["security"]
        assert "NWC_CONNECTION_STRING" in result["security"]

    async def test_a_probe_error_that_quotes_the_string_is_scrubbed(self, config_service):
        async def leaky(s):
            return {"success": False, "error": f"relay refused {s}"}

        raw = await sw.setup_wallet(
            config_service=config_service, nwc_connection_string=GOOD, probe=leaky
        )

        assert GOOD not in raw
        assert "cd" * 32 not in raw, "nor the secret on its own"
        assert json.loads(raw)["saved"] is False

    async def test_an_unparseable_string_is_not_answered_with_copy_it_again(self, config_service):
        raw = await sw.setup_wallet(
            config_service=config_service, nwc_connection_string="nostr+walletconnect://x"
        )
        _clean(raw)


class TestConfigureReceiveGuidance:
    def test_the_argument_description_says_never_ask_in_chat(self):
        description = L402_PRODUCER_TOOL.inputSchema["properties"]["nwc_connection_string"][
            "description"
        ]
        _clean(description)
        assert "configure_receive" in description
        assert "chat" in description.lower()

    @pytest.mark.parametrize(
        "wallets", [{}, {"strike_api_key": "fixture-strike"}], ids=["no-wallet", "strike"]
    )
    async def test_refusals_point_at_secret_free_routes(self, wallets):
        from tests.test_producer_setup import make_client, wallet_config

        client, stub = make_client({})
        with patch.dict(os.environ, {}, clear=True):
            raw = await configure_receive(api_client=client, config_service=wallet_config(**wallets))

        result = json.loads(raw)
        assert result["success"] is False
        _clean(raw)
        assert 'setup_wallet(action="connect")' in result["error"]
        assert "dashboard" in result["error"].lower()
        assert "Lightning Address" in result["error"]
        assert stub.requests == []


class TestReadmes:
    @pytest.mark.parametrize(
        "readme",
        [
            Path(__file__).resolve().parents[3] / "README.md",
            Path(__file__).resolve().parents[1] / "README.md",
        ],
        ids=["root", "python"],
    )
    def test_no_readme_tells_a_person_to_paste_the_string_into_chat(self, readme):
        text = readme.read_text(encoding="utf-8").lower()
        for phrase in (
            "paste the connection string",
            "paste a connection string",
            "pass it as nwc_connection_string",
            "setup_wallet with nwc_connection_string",
            'setup_wallet(nwc_connection_string="nostr',
            "copy it from your wallet app",
        ):
            assert phrase not in text, phrase
