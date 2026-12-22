"""One-click wallet connection: ``setup_wallet(action="connect"|"status"|"cancel")``.

No network: the relay query, the clock and the sleep are injected into the
``NwcConnectManager``. Wallet approvals are real, properly signed kind 13194 events, so
the signature/id checks are exercised for real.

Mirrors ``dotnet/tests/LightningEnable.Mcp.Tests/Tools/SetupWalletConnectTests.cs``.
"""

from __future__ import annotations

import json
from typing import Any
from urllib.parse import parse_qs, unquote, urlsplit

import pytest

from lightning_enable_mcp import nwc_connect
from lightning_enable_mcp import server as server_module
from lightning_enable_mcp.config import ConfigurationService
from lightning_enable_mcp.nostr_event import compute_event_id, sign_event_id, xonly_pubkey_hex
from lightning_enable_mcp.nostr_relay import RelayOutcome
from lightning_enable_mcp.nwc_connect import (
    DEFAULT_QUERY_RELAYS,
    NwcConnectManager,
    accept_info_event,
    normalize_hub_url,
)
from lightning_enable_mcp.tools.setup_wallet import parse_nwc_connection_string, setup_wallet

WALLET_ENV_VARS = (
    "NWC_CONNECTION_STRING",
    "STRIKE_API_KEY",
    "OPENNODE_API_KEY",
    "LND_REST_HOST",
    "LND_MACAROON_HEX",
    "WALLET_PRIORITY",
)

WALLET_KEY = bytes.fromhex("11" * 32)
OTHER_WALLET_KEY = bytes.fromhex("22" * 32)
T0 = 1_800_000_000


@pytest.fixture(autouse=True)
def _no_ambient_wallet_env(monkeypatch):
    for name in WALLET_ENV_VARS:
        monkeypatch.delenv(name, raising=False)


@pytest.fixture
def config_service(tmp_path, monkeypatch) -> ConfigurationService:
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path)
    return ConfigurationService()


class FakeRelays:
    """Serves events per relay URL; ``None`` for a relay means "unreachable"."""

    def __init__(self) -> None:
        self.events: dict[str, list[dict[str, Any]]] = {}
        self.down: set[str] = set()
        self.queries: list[tuple[dict[str, Any], str]] = []

    async def __call__(self, flt: dict[str, Any], relay: str, timeout: float) -> RelayOutcome:
        self.queries.append((flt, relay))
        if relay in self.down:
            return RelayOutcome(False, "connect_failed", relay, "Could not connect")
        return RelayOutcome(True, "complete", relay, "", list(self.events.get(relay, [])))


class Harness:
    def __init__(self) -> None:
        self.now = float(T0)
        self.relays = FakeRelays()
        self.sleeps: list[float] = []
        self.manager = NwcConnectManager(
            relay_query=self.relays, clock=lambda: self.now, sleep=self._sleep
        )
        self.outputs: list[str] = []

    async def _sleep(self, seconds: float) -> None:
        self.sleeps.append(seconds)
        self.now += seconds

    async def call(self, config_service, **kwargs) -> dict:
        raw = await setup_wallet(
            config_service=config_service, connect_manager=self.manager, **kwargs
        )
        self.outputs.append(raw)
        return json.loads(raw)

    @property
    def secret(self) -> str:
        assert self.manager.pending is not None
        return self.manager.pending.secret_hex


@pytest.fixture
def h() -> Harness:
    return Harness()


def info_event(
    app_pubkey: str,
    key: bytes = WALLET_KEY,
    kind: int = 13194,
    created_at: int = T0 + 5,
    content: str = "pay_invoice get_balance get_info make_invoice lookup_invoice",
    tags: list[list[str]] | None = None,
) -> dict[str, Any]:
    event: dict[str, Any] = {
        "pubkey": xonly_pubkey_hex(key),
        "created_at": created_at,
        "kind": kind,
        "tags": tags if tags is not None else [["p", app_pubkey], ["encryption", "nip44_v2 nip04"]],
        "content": content,
    }
    event["id"] = compute_event_id(event)
    event["sig"] = sign_event_id(event["id"], key)
    return event


def probe_ok(alias="hub", methods=("pay_invoice", "get_balance"), balance=500):
    async def probe(connection_string: str) -> dict:
        probe.calls.append(connection_string)  # type: ignore[attr-defined]
        return {"success": True, "error": None, "methods": list(methods),
                "balanceSats": balance, "alias": alias}

    probe.calls = []  # type: ignore[attr-defined]
    return probe


def probe_fails(error: str):
    async def probe(connection_string: str) -> dict:
        probe.calls.append(connection_string)  # type: ignore[attr-defined]
        return {"success": False, "error": error}

    probe.calls = []  # type: ignore[attr-defined]
    return probe


def saved_nwc(config_service) -> str | None:
    path = config_service._config_file_path
    if not path.exists():
        return None
    return json.loads(path.read_text(encoding="utf-8")).get("wallets", {}).get(
        "nwcConnectionString"
    )


# ── connect ───────────────────────────────────────────────────────────────────


class TestConnect:
    @pytest.mark.asyncio
    async def test_alby_hub_link_carries_only_the_public_key(self, h, config_service):
        result = await h.call(config_service, action="connect")

        assert result["success"] is True
        assert result["status"] == "pending"
        assert result["wallet"] == "alby_hub"
        pending = h.manager.pending
        assert pending is not None
        assert result["appPubkey"] == pending.app_pubkey
        assert xonly_pubkey_hex(bytes.fromhex(pending.secret_hex)) == pending.app_pubkey

        url = result["approvalUrl"]
        assert url.startswith("https://my.albyhub.com/apps/new?")
        assert "name=Lightning%20Enable%20MCP" in url
        assert (
            "request_methods=pay_invoice%20get_balance%20get_info%20make_invoice"
            "%20lookup_invoice" in url
        )
        assert "+" not in url
        query = parse_qs(urlsplit(url).query)
        assert query["pubkey"] == [pending.app_pubkey]
        assert query["max_amount"] == ["10000000"], "10000 sats -> 10,000,000 msat"
        assert query["budget_renewal"] == ["daily"]

        assert result["requestedPermissions"] == [
            "pay_invoice", "get_balance", "get_info", "make_invoice", "lookup_invoice"
        ]
        assert result["dailyBudgetSats"] == 10_000
        assert result["expiresAt"] == "2027-01-15T08:15:00Z"  # T0 + 15 min
        assert "status" in result["nextStep"]
        assert pending.secret_hex not in json.dumps(result)
        assert "secret=" not in json.dumps(result)

    @pytest.mark.asyncio
    async def test_nwa_uri(self, h, config_service):
        result = await h.call(
            config_service, action="connect", wallet="nwa",
            relay_url="wss://relay.example.com", daily_budget_sats=2500,
        )

        uri = result["walletAuthUri"]
        pending = h.manager.pending
        assert uri.startswith(
            f"nostr+walletauth://{pending.app_pubkey}?request_methods=pay_invoice%20get_balance"
        )
        assert "name=Lightning%20Enable%20MCP" in uri
        assert "max_amount=2500000" in uri
        assert "budget_renewal=daily" in uri
        relays = [unquote(v) for k, v in
                  (p.split("=", 1) for p in uri.split("?", 1)[1].split("&")) if k == "relay"]
        assert relays == ["wss://relay.example.com", "wss://relay.getalby.com/v1"]
        assert "approvalUrl" not in result
        assert "Alby Go" in result["hint"]
        # Alby Go reads walletauth links only from Send; its connect screen wants a secret.
        assert "in Alby Go: Send" in result["hint"]
        assert "connect screen" not in result["hint"]
        assert pending.query_relays[0] == "wss://relay.example.com"
        assert set(DEFAULT_QUERY_RELAYS) <= set(pending.query_relays)

    @pytest.mark.asyncio
    async def test_self_hosted_hub_url_is_used_with_trailing_slash_trimmed(self, h, config_service):
        result = await h.call(config_service, action="connect", hub_url="http://192.168.1.5:8080/")
        assert result["approvalUrl"].startswith("http://192.168.1.5:8080/apps/new?")

    @pytest.mark.asyncio
    @pytest.mark.parametrize(
        "budget", [0, -1, 10_000_001, "abc", "10", True, 1.5]
    )
    async def test_budget_out_of_bounds_starts_nothing(self, h, config_service, budget):
        result = await h.call(config_service, action="connect", daily_budget_sats=budget)
        assert result["success"] is False
        assert "daily_budget_sats" in result["error"]
        assert h.manager.pending is None

    @pytest.mark.asyncio
    @pytest.mark.parametrize("budget,msat", [(1, "1000"), (10_000_000, "10000000000")])
    async def test_budget_bounds_accepted_in_msat(self, h, config_service, budget, msat):
        result = await h.call(config_service, action="connect", daily_budget_sats=budget)
        assert parse_qs(urlsplit(result["approvalUrl"]).query)["max_amount"] == [msat]

    @pytest.mark.asyncio
    @pytest.mark.parametrize("bad", [
        "http://example.com", "https://user:pw@hub.example.com", "https://hub.example.com/?a=1",
        "https://hub.example.com/#x", "javascript:alert(1)", "ftp://hub.example.com",
    ])
    async def test_bad_hub_url_starts_nothing(self, h, config_service, bad):
        result = await h.call(config_service, action="connect", hub_url=bad)
        assert result["success"] is False
        assert "hub_url" in result["error"]
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_bad_relay_url_starts_nothing(self, h, config_service):
        result = await h.call(config_service, action="connect", relay_url="https://relay.example.com")
        assert result["success"] is False
        assert "relay_url" in result["error"]
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_hub_url_with_nwa_is_refused(self, h, config_service):
        result = await h.call(config_service, action="connect", wallet="nwa",
                              hub_url="https://hub.example.com")
        assert result["success"] is False
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_unknown_wallet_and_action(self, h, config_service):
        bad_wallet = await h.call(config_service, action="connect", wallet="phoenix")
        assert "alby_hub" in bad_wallet["error"] and "nwa" in bad_wallet["error"]
        bad_action = await h.call(config_service, action="pair")
        assert "status, connect, cancel" in bad_action["error"]
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_env_selected_wallet_refuses_connect(self, h, config_service, monkeypatch):
        monkeypatch.setenv("STRIKE_API_KEY", "fixture-strike-value")
        result = await h.call(config_service, action="connect")
        assert result["success"] is False
        assert "STRIKE_API_KEY" in result["error"]
        assert "approvalUrl" not in result
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_env_nwc_string_refuses_connect(self, h, config_service, monkeypatch):
        monkeypatch.setenv(
            "NWC_CONNECTION_STRING",
            f"nostr+walletconnect://{'ab' * 32}?relay=wss://r.example.com&secret={'cd' * 32}",
        )
        result = await h.call(config_service, action="connect")
        assert result["success"] is False
        assert h.manager.pending is None

    @pytest.mark.asyncio
    async def test_config_file_wallet_is_replaced_and_says_so(self, h, config_service):
        from lightning_enable_mcp.tools.setup_wallet import save_nwc_connection_string

        save_nwc_connection_string(config_service.config_file_path, "nwc://old")
        config_service.reload()
        result = await h.call(config_service, action="connect")
        assert result["success"] is True
        assert result["replaces"] == "NWC"
        assert "warning" not in result

    @pytest.mark.asyncio
    @pytest.mark.parametrize("wallets,priority_env,outranks", [
        # NWC outranks Strike and OpenNode by default: no warning.
        ({"strikeApiKey": "fixture-strike-value"}, None, None),
        ({"openNodeApiKey": "fixture-opennode-value"}, None, None),
        # LND outranks NWC under the default order.
        ({"lndRestHost": "localhost:8080", "lndMacaroonHex": "ab" * 16}, None, "LND"),
        # An explicit priority naming another configured wallet outranks NWC.
        ({"strikeApiKey": "fixture-strike-value", "priority": "strike"}, None, "Strike"),
        ({"strikeApiKey": "fixture-strike-value"}, "strike", "Strike"),
        # A priority naming an unconfigured wallet is ignored (default order applies).
        ({"strikeApiKey": "fixture-strike-value", "priority": "lnd"}, None, None),
        # priority = nwc: nothing outranks it, not even LND.
        ({"lndRestHost": "localhost:8080", "lndMacaroonHex": "ab" * 16, "priority": "nwc"},
         None, None),
    ])
    async def test_warns_only_when_a_wallet_outranks_nwc(
        self, h, config_service, monkeypatch, wallets, priority_env, outranks
    ):
        path = config_service._config_file_path
        data = json.loads(path.read_text(encoding="utf-8"))
        data.setdefault("wallets", {}).update(wallets)
        path.write_text(json.dumps(data), encoding="utf-8")
        config_service.reload()
        if priority_env:
            monkeypatch.setenv("WALLET_PRIORITY", priority_env)

        result = await h.call(config_service, action="connect")

        assert result["success"] is True
        if outranks is None:
            assert "warning" not in result
        else:
            assert outranks in result["warning"]
            assert result["warning"].endswith(
                'Set wallets.priority to "nwc" in the config file (or WALLET_PRIORITY=nwc), '
                f"or remove the {outranks} credentials, so the new wallet is used."
            )

    @pytest.mark.asyncio
    async def test_string_and_connect_together_is_an_error(self, h, config_service):
        string = f"nostr+walletconnect://{'ab' * 32}?relay=wss://r.example.com&secret={'cd' * 32}"
        raw = await setup_wallet(string, config_service=config_service,
                                 connect_manager=h.manager, action="connect")
        result = json.loads(raw)
        assert result["success"] is False
        assert "Nothing was done" in result["error"]
        assert "cd" * 32 not in raw
        assert h.manager.pending is None
        assert saved_nwc(config_service) is None

    @pytest.mark.asyncio
    async def test_reconnect_replaces_the_pending_connection(self, h, config_service):
        first = await h.call(config_service, action="connect")
        first_pubkey = first["appPubkey"]
        second = await h.call(config_service, action="connect")
        assert second["appPubkey"] != first_pubkey
        assert h.manager.pending.app_pubkey == second["appPubkey"]

        # An approval for the discarded key is not accepted.
        h.relays.events["wss://relay.getalby.com"] = [info_event(first_pubkey)]
        probe = probe_ok()
        status = await h.call(config_service, probe=probe)
        assert status["status"] == "pending"
        assert probe.calls == []


# ── status ────────────────────────────────────────────────────────────────────


class TestStatus:
    @pytest.mark.asyncio
    async def test_no_approval_yet_returns_the_same_link(self, h, config_service):
        started = await h.call(config_service, action="connect")
        result = await h.call(config_service, action="status")

        assert result["success"] is True
        assert result["status"] == "pending"
        assert result["approvalUrl"] == started["approvalUrl"]
        assert result["expiresAt"] == started["expiresAt"]
        assert "wait_seconds=60" in result["nextStep"]
        assert "relayWarning" not in result
        flt = h.relays.queries[0][0]
        assert flt == {"kinds": [13194], "#p": [started["appPubkey"]],
                       "since": T0 - 120, "limit": 10}
        assert {r for _, r in h.relays.queries} == set(DEFAULT_QUERY_RELAYS)

    @pytest.mark.asyncio
    async def test_all_relays_down_warns(self, h, config_service):
        await h.call(config_service, action="connect")
        h.relays.down = set(DEFAULT_QUERY_RELAYS)
        result = await h.call(config_service)
        assert result["status"] == "pending"
        assert "relayWarning" in result

    @pytest.mark.asyncio
    async def test_approved_connection_is_probed_saved_and_cleared(self, h, config_service):
        started = await h.call(config_service, action="connect")
        app = started["appPubkey"]
        secret = h.secret
        h.relays.events["wss://relay2.getalby.com"] = [info_event(app)]
        probe = probe_ok()

        result = await h.call(config_service, wait_seconds=0, probe=probe)

        assert result["success"] is True
        assert result["saved"] is True
        assert result["wallet"] == "NWC"
        assert result["connectedVia"] == "alby_hub"
        assert result["relay"] == "wss://relay2.getalby.com"
        assert result["permittedMethods"] == [
            "pay_invoice", "get_balance", "get_info", "make_invoice", "lookup_invoice"
        ]
        assert result["canPayL402"] is True
        assert result["walletAlias"] == "hub"
        assert result["balanceSats"] == 500
        assert "Restart" in result["nextStep"]
        assert result["restartRequired"] is True
        assert result["walletPubkey"] == xonly_pubkey_hex(WALLET_KEY)
        assert "confirm" in result["confirmWithUser"].lower()
        assert "wallets.nwcConnectionString" in result["confirmWithUser"]
        assert h.manager.pending is None

        assert len(probe.calls) == 1
        parsed = parse_nwc_connection_string(probe.calls[0])
        assert parsed.wallet_pubkey == xonly_pubkey_hex(WALLET_KEY)
        assert parsed.relay_url == "wss://relay2.getalby.com"
        assert parsed.secret == secret
        assert saved_nwc(config_service) == probe.calls[0]
        assert config_service.configuration.wallets.nwc_connection_string == probe.calls[0]

        # After success, status is the ordinary report.
        report = await h.call(config_service)
        assert report["configured"] is True and report["wallet"] == "NWC"

    @pytest.mark.asyncio
    async def test_same_wallet_on_two_relays_uses_the_first_in_query_order(self, h, config_service):
        started = await h.call(config_service, action="connect", wallet="nwa")
        ev = info_event(started["appPubkey"])
        h.relays.events["wss://relay.getalby.com"] = [ev]
        h.relays.events["wss://relay.getalby.com/v1"] = [ev]
        probe = probe_ok()
        result = await h.call(config_service, probe=probe)
        assert result["saved"] is True
        assert result["connectedVia"] == "nwa"
        assert result["relay"] == "wss://relay.getalby.com/v1"  # the NWA URI relay

    @pytest.mark.asyncio
    async def test_two_wallets_answering_fails_closed(self, h, config_service):
        started = await h.call(config_service, action="connect")
        app = started["appPubkey"]
        h.relays.events["wss://relay.getalby.com"] = [info_event(app)]
        h.relays.events["wss://relay2.getalby.com"] = [info_event(app, key=OTHER_WALLET_KEY)]
        probe = probe_ok()

        result = await h.call(config_service, probe=probe)

        assert result["success"] is False
        assert result["status"] == "failed"
        assert "More than one wallet" in result["error"]
        assert probe.calls == []
        assert h.manager.pending is None
        assert saved_nwc(config_service) is None

    @pytest.mark.asyncio
    @pytest.mark.parametrize("mutate", [
        "bad_sig", "tampered_content", "wrong_kind", "no_p_tag", "wrong_p_tag", "stale",
        "uppercase_pubkey",
    ])
    async def test_bad_events_are_ignored(self, h, config_service, mutate):
        started = await h.call(config_service, action="connect")
        app = started["appPubkey"]
        if mutate == "bad_sig":
            ev = info_event(app)
            ev["sig"] = ("00" if ev["sig"][:2] != "00" else "11") + ev["sig"][2:]
        elif mutate == "tampered_content":
            ev = info_event(app)
            ev["content"] = "pay_invoice pay_keysend"
        elif mutate == "wrong_kind":
            ev = info_event(app, kind=23194)
        elif mutate == "no_p_tag":
            ev = info_event(app, tags=[["encryption", "nip04"]])
        elif mutate == "wrong_p_tag":
            ev = info_event(app, tags=[["p", "ab" * 32]])
        elif mutate == "stale":
            ev = info_event(app, created_at=T0 - 121)
        else:
            ev = info_event(app)
            ev["pubkey"] = ev["pubkey"].upper()
        h.relays.events["wss://relay.getalby.com"] = [ev]
        probe = probe_ok()

        result = await h.call(config_service, probe=probe)

        assert result["status"] == "pending"
        assert probe.calls == []
        assert h.manager.pending is not None

    def test_event_at_the_slack_boundary_is_accepted(self):
        app = "ab" * 32
        assert accept_info_event(info_event(app, created_at=T0 - 120), app, T0 - 120)
        assert not accept_info_event(info_event(app, created_at=T0 - 121), app, T0 - 120)
        assert not accept_info_event("not an event", app, 0)

    @pytest.mark.asyncio
    async def test_probe_failure_keeps_pending_and_never_leaks_the_secret(self, h, config_service):
        started = await h.call(config_service, action="connect")
        secret = h.secret
        h.relays.events["wss://relay.getalby.com"] = [info_event(started["appPubkey"])]
        failing = probe_fails(f"relay said no for secret={secret}")

        raw_result = await h.call(config_service, probe=failing)

        assert raw_result["success"] is False
        assert raw_result["status"] == "failed"
        assert raw_result["saved"] is False
        assert "relay said no" in raw_result["error"]
        assert secret not in json.dumps(raw_result)
        assert raw_result["stillPending"] is True
        assert h.manager.pending is not None, "a later status call may retry"
        assert saved_nwc(config_service) is None

        retry = await h.call(config_service, probe=probe_ok())
        assert retry["saved"] is True

    @pytest.mark.asyncio
    async def test_expired_connection_is_cleared(self, h, config_service):
        await h.call(config_service, action="connect")
        h.now += 15 * 60
        result = await h.call(config_service)
        assert result["success"] is False
        assert result["status"] == "expired"
        assert "Lightning Enable MCP" in result["nextStep"]
        assert h.manager.pending is None
        assert h.relays.queries == []

        after = await h.call(config_service)
        assert "options" in after  # back to the ordinary report

    @pytest.mark.asyncio
    async def test_wait_seconds_polls_until_the_approval_arrives(self, h, config_service):
        started = await h.call(config_service, action="connect")
        app = started["appPubkey"]
        original_query = h.relays.__call__

        passes = {"n": 0}

        async def query(flt, relay, timeout):
            if relay == DEFAULT_QUERY_RELAYS[0]:
                passes["n"] += 1
                if passes["n"] == 3:
                    h.relays.events[relay] = [info_event(app)]
            return await original_query(flt, relay, timeout)

        h.manager.relay_query = query
        result = await h.call(config_service, wait_seconds=60, probe=probe_ok())

        assert result["saved"] is True
        assert passes["n"] == 3
        assert h.sleeps == [3.0, 3.0]

    @pytest.mark.asyncio
    @pytest.mark.parametrize("wait,expected_passes", [(0, 1), (-5, 1), (7, 3), (500, 41)])
    async def test_wait_is_bounded(self, h, config_service, wait, expected_passes):
        await h.call(config_service, action="connect")
        result = await h.call(config_service, wait_seconds=wait)
        assert result["status"] == "pending"
        relay_passes = sum(1 for _, r in h.relays.queries if r == DEFAULT_QUERY_RELAYS[0])
        assert relay_passes == expected_passes
        assert sum(h.sleeps) <= 120

    @pytest.mark.asyncio
    async def test_non_numeric_wait_is_an_error(self, h, config_service):
        await h.call(config_service, action="connect")
        result = await h.call(config_service, wait_seconds="soon")
        assert result["success"] is False
        assert "wait_seconds" in result["error"]


# ── cancel + report ───────────────────────────────────────────────────────────


class TestCancelAndReport:
    @pytest.mark.asyncio
    async def test_cancel(self, h, config_service):
        await h.call(config_service, action="connect")
        first = await h.call(config_service, action="cancel")
        assert first == {**first, "success": True, "cancelled": True}
        assert h.manager.pending is None
        second = await h.call(config_service, action="cancel")
        assert second["cancelled"] is False

    @pytest.mark.asyncio
    async def test_report_offers_one_click_connect_first(self, h, config_service):
        result = await h.call(config_service)
        first, second = result["options"][0], result["options"][1]
        assert "One-click" in first["wallet"]
        assert 'action="connect"' in first["how"]
        assert "fallback" in second["wallet"]
        # The manual route is out of band: the person sets the variable themselves.
        assert "NWC_CONNECTION_STRING" in second["how"]
        assert "do not ask for it in this chat" in second["how"]
        assert 'action="connect"' in result["nextStep"]


class TestPasteSecurityNote:
    @pytest.mark.asyncio
    async def test_every_paste_result_carries_the_warning(self, h, config_service):
        good = f"nostr+walletconnect://{'ab' * 32}?relay=wss://r.example.com&secret={'cd' * 32}"
        ok = await h.call(config_service, nwc_connection_string=good, probe=probe_ok())
        bad = await h.call(config_service, nwc_connection_string="nostr+walletconnect://x")
        dead = await h.call(config_service, nwc_connection_string=good, probe=probe_fails("x"))
        for result in (ok, bad, dead):
            assert result["security"] == (
                "A connection string passed to this tool is visible in the conversation. Never "
                'ask a person to paste one in chat: use setup_wallet(action="connect"), which '
                "never exposes the secret, or have the person set NWC_CONNECTION_STRING in the "
                "MCP server's configuration or environment themselves."
            )
        assert "restricted to your user" in ok["storage"]


# ── the secret never leaves ───────────────────────────────────────────────────


@pytest.mark.asyncio
async def test_secret_never_appears_in_any_result(h, config_service, caplog):
    caplog.set_level("DEBUG")
    started = await h.call(config_service, action="connect")
    secret = h.secret
    pending_repr = repr(h.manager.pending)
    await h.call(config_service)  # pending
    await h.call(config_service, action="connect", wallet="nwa")
    secret2 = h.secret
    started = h.manager.pending.app_pubkey
    h.relays.events["wss://relay.getalby.com"] = [info_event(started)]
    await h.call(config_service, probe=probe_fails(f"boom {secret2.upper()}"))
    await h.call(config_service, probe=probe_ok())
    await h.call(config_service, action="cancel")
    await h.call(config_service)

    for raw in h.outputs:
        for s in (secret, secret2):
            assert s not in raw.lower()
        assert "secret=" not in raw
    assert secret not in pending_repr
    assert secret2 not in caplog.text and secret not in caplog.text


# ── hub_url validation ────────────────────────────────────────────────────────


@pytest.mark.parametrize("url,expected", [
    (None, "https://my.albyhub.com"),
    ("https://hub.example.com", "https://hub.example.com"),
    ("https://hub.example.com/sub/", "https://hub.example.com/sub"),
    ("http://localhost:8080", "http://localhost:8080"),
    ("http://127.0.0.1:8080", "http://127.0.0.1:8080"),
    ("http://192.168.1.5:8080", "http://192.168.1.5:8080"),
    ("http://10.0.0.2", "http://10.0.0.2"),
    ("http://172.16.4.4", "http://172.16.4.4"),
    ("http://169.254.1.1", "http://169.254.1.1"),
    ("http://albyhub.local:8080", "http://albyhub.local:8080"),
    ("http://[::1]:8080", "http://[::1]:8080"),
    ("http://[::ffff:127.0.0.1]:8080", "http://[::ffff:127.0.0.1]:8080"),
    ("http://[::ffff:192.168.1.5]", "http://[::ffff:192.168.1.5]"),
    ("http://[fd00::5]", "http://[fd00::5]"),
])
def test_hub_url_accepted(url, expected):
    assert normalize_hub_url(url) == expected


@pytest.mark.parametrize("url", [
    "http://example.com",
    "http://8.8.8.8",
    "http://172.32.0.1",
    "https://user@hub.example.com",
    "https://user:pw@hub.example.com",
    "https://hub.example.com?x=1",
    "https://hub.example.com#frag",
    "javascript:alert(1)",
    "ftp://hub.example.com",
    "hub.example.com",
    "https://",
    "https://hub example.com",
    "https://hub.example.com:99999",
    "http://evil.com\\.local",
    "https://hub.example.com\\path",
    "http://[::ffff:8.8.8.8]",
])
def test_hub_url_refused(url):
    with pytest.raises(ValueError):
        normalize_hub_url(url)


# ── server dispatch ───────────────────────────────────────────────────────────


@pytest.mark.asyncio
async def test_server_passes_every_argument_through(monkeypatch):
    from mcp.types import CallToolRequest, CallToolRequestParams

    seen: dict[str, Any] = {}

    async def fake_setup_wallet(**kwargs):
        seen.update(kwargs)
        return json.dumps({"success": True})

    monkeypatch.setattr(server_module, "setup_wallet", fake_setup_wallet)
    server = server_module.LightningEnableServer()
    handler = server.server.request_handlers[CallToolRequest]
    args = {
        "action": "connect", "wallet": "nwa",
        "relay_url": "wss://relay.example.com", "daily_budget_sats": 5000, "wait_seconds": 0,
    }
    await handler(CallToolRequest(
        method="tools/call", params=CallToolRequestParams(name="setup_wallet", arguments=args)
    ))
    for key, value in args.items():
        assert seen[key] == value
    assert seen["nwc_connection_string"] is None


def test_singleton_is_process_wide():
    nwc_connect.reset_manager()
    try:
        assert nwc_connect.get_manager() is nwc_connect.get_manager()
    finally:
        nwc_connect.reset_manager()


# ── review fixes ──────────────────────────────────────────────────────────────


def test_scrub_cuts_everything_after_secret_equals():
    from lightning_enable_mcp.nwc_connect import PendingConnection

    p = PendingConnection(
        secret_hex="ab" * 32, app_pubkey="cd" * 32, wallet="alby_hub", link="x",
        query_relays=[], created_at=0, expires_at=1, daily_budget_sats=1,
    )
    other = "ef" * 32
    assert p.scrub(f"failed for nostr+walletconnect://x?relay=r&SECRET={other} tail") == (
        "failed for nostr+walletconnect://x?relay=r&SECRET=[redacted]"
    )
    assert other not in p.scrub(f"secret={other}")
    assert p.scrub(None) == ""


CANCELLED_BODY = {
    "success": False,
    "status": "cancelled",
    "saved": False,
    "error": (
        "The connection request was cancelled or replaced while it was being checked. "
        "Nothing was saved."
    ),
}


@pytest.mark.asyncio
async def test_cancelled_during_probe_result_is_exact(h, config_service):
    started = await h.call(config_service, action="connect")
    h.relays.events["wss://relay.getalby.com"] = [info_event(started["appPubkey"])]

    async def probe(connection_string: str) -> dict:
        h.manager.cancel()
        return {"success": True, "error": None, "methods": ["pay_invoice"],
                "balanceSats": 1, "alias": "x"}

    result = await h.call(config_service, probe=probe)
    assert result == CANCELLED_BODY
    assert saved_nwc(config_service) is None


@pytest.mark.asyncio
async def test_cancelled_while_waiting_result_is_exact(h, config_service):
    await h.call(config_service, action="connect")
    original = h.manager.relay_query

    async def query(flt, relay, timeout):
        h.manager.cancel()
        return await original(flt, relay, timeout)

    h.manager.relay_query = query
    result = await h.call(config_service, wait_seconds=10)
    assert result == CANCELLED_BODY
