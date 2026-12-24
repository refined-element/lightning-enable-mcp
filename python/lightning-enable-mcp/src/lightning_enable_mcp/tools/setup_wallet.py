"""Wallet onboarding — the tool an agent reaches for BEFORE it can do anything else.

Called with no arguments it answers "is there a wallet, and where did it come from?"
and, when there is not, hands back the shortest path to one.

``action="connect"`` is the recommended way to add a wallet: the server generates the NWC
client key locally and returns a one-click approval link (Alby Hub, or a
``nostr+walletauth://`` URI for NWA wallets) that carries only the PUBLIC key. After the
user approves, ``action="status"`` finds the wallet's signed info event, probes the wallet
and saves the connection. The secret never passes through the conversation
(see :mod:`lightning_enable_mcp.nwc_connect`).

Called with an NWC connection string (direct configuration, for integrations that hold
the string themselves) it validates the string, proves it reaches a live wallet, and only
then writes it to ``~/.lightning-enable/config.json``. A conversational agent never asks a
person for that string: the manual route is the person setting ``NWC_CONNECTION_STRING`` in
the MCP server's configuration or environment themselves.

Two rules shape everything here:

1. **The credential never comes back.** Not in the report, not in an error, not in the
   probe result. Only the provider, the source, and what the wallet says about itself
   (engineering standard #5).
2. **Environment wins over the config file.** If an env var already selects a wallet,
   writing the config file would be a silent no-op, so the tool refuses and says which
   variable to unset rather than leaving the operator with a file that looks configured
   and a server that ignores it.

Mirrors the .NET ``SetupWalletTool`` / ``WalletOnboardingService``.
"""

from __future__ import annotations

import asyncio
import json
import logging
import os
import re
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from pathlib import Path
from typing import TYPE_CHECKING, Any
from urllib.parse import parse_qs

from mcp.types import Tool

from ..nwc_connect import (
    APP_NAME,
    POLL_INTERVAL_SECONDS,
    REQUEST_METHODS,
    WALLET_ALBY_HUB,
    WALLET_KINDS,
    WALLET_NWA,
    NwcConnectManager,
    clamp_wait_seconds,
    normalize_hub_url,
    validate_daily_budget,
    validate_relay_url,
)
from ..nwc_connect import get_manager as get_connect_manager

if TYPE_CHECKING:  # pragma: no cover - typing only
    from ..config import ConfigurationService

logger = logging.getLogger("lightning-enable-mcp.tools.setup_wallet")

#: Total budget for a live wallet probe. Long enough for a relay handshake plus a NIP-47
#: round trip, short enough that a wallet which never answers fails the setup call with a
#: clear message instead of stalling the agent.
PROBE_TIMEOUT_SECONDS = 10.0

#: A wallet pubkey and a client secret are both 32 bytes of hex.
_HEX_KEY_LENGTH = 64

_HEX_DIGITS = frozenset("0123456789abcdefABCDEF")

#: Added to every result of the direct connection-string path.
PASTE_SECURITY_WARNING = (
    "A connection string passed to this tool is visible in the conversation. Never ask a "
    'person to paste one in chat: use setup_wallet(action="connect"), which never exposes the '
    "secret, or have the person set NWC_CONNECTION_STRING in the MCP server's configuration "
    "or environment themselves."
)

ACTIONS: tuple[str, ...] = ("status", "connect", "cancel")

#: The config shape a person can write into the config file themselves, on the MCP server's
#: machine, instead of using this tool.
CONFIG_SHAPE = (
    '{ "wallets": { "nwcConnectionString": "nostr+walletconnect://<64-hex pubkey>'
    '?relay=wss://<relay>&secret=<64-hex>" } }'
)


@dataclass(frozen=True)
class NwcConnectionInfo:
    """A validated NWC connection string, split into its parts."""

    wallet_pubkey: str
    relays: tuple[str, ...]
    secret: str = field(repr=False)
    lud16: str | None = None

    @property
    def relay_url(self) -> str:
        """The primary relay — the first that passed validation."""
        return self.relays[0]


_SECRET_PARAM = re.compile(r"(secret=)[^&\s\"'<>]*", re.IGNORECASE)


def scrub_wallet_secret(value: Any, *literals: str | None, limit: int | None = None) -> str:
    """``value`` as text with every literal (a connection string, its secret) removed in any
    letter case, and any ``secret=`` value removed on its own, THEN capped at ``limit``
    characters. Redacting first means a cut can never leave part of a secret behind."""
    text = "" if value is None else str(value)
    for literal in literals:
        if literal:
            text = re.sub(re.escape(literal), "<redacted>", text, flags=re.IGNORECASE)
    text = _SECRET_PARAM.sub(r"\1<redacted>", text)
    if limit is not None and len(text) > limit:
        text = text[:limit] + "..."
    return text


def _is_hex_key(value: str | None) -> bool:
    return bool(value) and len(value) == _HEX_KEY_LENGTH and set(value) <= _HEX_DIGITS


def _is_valid_relay(relay: str) -> bool:
    """A relay must be an absolute ``ws://``/``wss://`` URL with a host.

    The comma check rejects a comma-joined value ("wss://a,wss://b") that a lenient URL
    parser would otherwise accept as one host — a real relay URL never contains a comma.
    """
    if "," in relay:
        return False
    for scheme in ("ws://", "wss://"):
        if relay.lower().startswith(scheme):
            return len(relay) > len(scheme)
    return False


def parse_nwc_connection_string(connection_string: str | None) -> NwcConnectionInfo:
    """Validate an NWC connection string, or raise ``ValueError`` naming the bad field.

    Splits scheme / authority / query BY HAND rather than going through a URL parser.
    The authority here is a 64-character hex pubkey, which is NOT a hostname: a parser
    that applies host rules to it rejects an all-digit pubkey as a malformed IPv4 literal
    (a legal x-only key — rare, but a wallet can mint one), and accepts any host-shaped
    64-character value in the other direction. The value is a fixed-shape opaque
    identifier, so validate it directly. Same reasoning as the .NET ``NwcConfig.Parse``
    fix and the Lightning Enable API's ``NwcConnectionConfig``.

    No message ever quotes the input: the string is a live wallet credential and a parse
    failure must be safe to log (engineering standard #5).
    """
    if not connection_string or not connection_string.strip():
        raise ValueError(
            "An NWC connection string is required; it starts with nostr+walletconnect://."
        )

    trimmed = connection_string.strip()

    scheme, separator, remainder = trimmed.partition("://")
    if not separator or scheme.lower() not in ("nostr+walletconnect", "nwc"):
        raise ValueError(
            "The connection string must start with nostr+walletconnect:// (or nwc://)."
        )

    wallet_pubkey, _, query_string = remainder.partition("?")

    if not _is_hex_key(wallet_pubkey):
        raise ValueError(
            f"The wallet public key must be {_HEX_KEY_LENGTH} hex characters."
        )

    # parse_qs, not a dict of first values: an Alby-style string advertises TWO relays for
    # redundancy, and collapsing them loses the failover target.
    params = parse_qs(query_string, keep_blank_values=False)

    advertised = [r.strip() for r in params.get("relay", []) if r and r.strip()]
    relays = tuple(r for r in advertised if _is_valid_relay(r))
    if not relays:
        raise ValueError(
            "The connection string must advertise at least one relay as an absolute "
            "ws:// or wss:// URL."
        )

    secret = next(iter(params.get("secret", [])), None)
    if not _is_hex_key(secret):
        raise ValueError(
            f"The 'secret' parameter must be {_HEX_KEY_LENGTH} hex characters."
        )

    lud16 = next(iter(params.get("lud16", [])), None)

    # Lowercased once here: every downstream use (event tags, relay filters, the ECDH peer
    # key) compares pubkeys as lowercase hex.
    return NwcConnectionInfo(
        wallet_pubkey=wallet_pubkey.lower(),
        relays=relays,
        secret=secret,  # type: ignore[arg-type]  # _is_hex_key proved it is a str
        lud16=lud16,
    )


def _env(name: str) -> str | None:
    """An env var counts only when set and actually expanded (not a literal ``${...}``)."""
    value = os.getenv(name)
    if not value or value.startswith("${"):
        return None
    return value


def describe_wallet_state(config_service: ConfigurationService | None = None) -> dict:
    """Which wallet this server would use, and where that choice came from.

    Carries the PROVIDER and the SOURCE — never the credential itself.
    """
    if config_service is None:
        from ..config import get_config_service

        config_service = get_config_service()

    wallets = config_service.configuration.wallets
    config_path = config_service.config_file_path

    lnd_env = bool(_env("LND_REST_HOST") and _env("LND_MACAROON_HEX"))
    lnd_config = bool(wallets.lnd_rest_host and wallets.lnd_macaroon_hex)

    # In the L402-first default priority order.
    candidates: list[tuple[str, str, bool, bool]] = [
        ("LND", "LND_REST_HOST + LND_MACAROON_HEX", lnd_env, lnd_config),
        ("NWC", "NWC_CONNECTION_STRING", bool(_env("NWC_CONNECTION_STRING")),
         bool(wallets.nwc_connection_string)),
        ("Strike", "STRIKE_API_KEY", bool(_env("STRIKE_API_KEY")),
         bool(wallets.strike_api_key)),
        ("OpenNode", "OPENNODE_API_KEY", bool(_env("OPENNODE_API_KEY")),
         bool(wallets.opennode_api_key)),
    ]

    # Mirrors the server's selection: an explicit WALLET_PRIORITY wins if that wallet is
    # actually configured, otherwise the default order above.
    priority = (os.getenv("WALLET_PRIORITY") or wallets.priority or "").strip().lower()
    if priority:
        for index, candidate in enumerate(candidates):
            if candidate[0].lower() == priority and (candidate[2] or candidate[3]):
                candidates.insert(0, candidates.pop(index))
                break

    configured = [c for c in candidates if c[2] or c[3]]
    if not configured:
        return {
            "configured": False,
            "provider": None,
            "source": None,
            "fromEnvironment": False,
            "configuredProviders": [],
            "configFile": config_path,
            "priority": priority,
        }

    provider, env_var, from_env, _ = configured[0]
    return {
        "configured": True,
        "provider": provider,
        "source": f"environment ({env_var})" if from_env else f"config file ({config_path})",
        "fromEnvironment": from_env,
        "configuredProviders": [c[0] for c in configured],
        "configFile": config_path,
        "priority": priority,
    }


def save_nwc_connection_string(config_path: str | Path, connection_string: str) -> None:
    """Write ``wallets.nwcConnectionString``, leaving every other key untouched.

    Merges into the EXISTING document rather than serializing a fresh configuration: the
    file is the operator's, and it may carry limits, tiers, or keys this build does not
    know about. Runs under the config lock and through the one credential writer (atomic,
    owner-only before the secret goes in, read back) — it holds a live wallet credential.
    A config that does not parse, or parses to something other than an object, is never
    overwritten.
    """
    from ..credential_store import ConfigNotUpdatable, update_config

    path = Path(config_path)

    def mutate(data: dict[str, Any]) -> None:
        wallets = data.get("wallets")
        if not isinstance(wallets, dict):
            wallets = {}
            data["wallets"] = wallets
        wallets["nwcConnectionString"] = connection_string

    try:
        update_config(path, mutate)
    except ConfigNotUpdatable as ex:
        # A hand-edited file that no longer parses must not silently lose the operator's
        # limits: refuse rather than overwrite.
        shape = "not a JSON object" if "not a JSON object" in str(ex) else "not valid JSON"
        raise ValueError(
            f"{path} is {shape}, so it cannot be updated safely. Fix or remove the file and "
            "run setup_wallet again."
        ) from None


async def _default_probe(connection_string: str) -> dict:
    """Connect to the wallet the connection string names and ask what it can do.

    Bounded by :data:`PROBE_TIMEOUT_SECONDS` so a black-holed relay cannot hang setup.
    Returns the same shape a stub does, so the tool has one code path.
    """
    from ..nwc_wallet import NWCWallet

    wallet = NWCWallet(connection_string)
    methods: list[str] = []
    alias: str | None = None
    info_error: str | None = None
    balance_sats: int | None = None
    balance_error: str | None = None

    async def _probe() -> None:
        nonlocal methods, alias, info_error, balance_sats, balance_error
        await wallet.connect()
        try:
            info = await wallet.get_info()
            declared = info.get("methods")
            if isinstance(declared, list):
                methods = [m for m in declared if isinstance(m, str)]
            raw_alias = info.get("alias")
            alias = raw_alias if isinstance(raw_alias, str) else None
        except Exception as ex:  # noqa: BLE001 - reported, never raised at the agent
            # Some wallets do not implement get_info. Fall through to get_balance, the
            # more widely implemented method, and only report this if that fails too.
            info_error = str(ex)
        try:
            balance_sats = await wallet.get_balance()
        except Exception as ex:  # noqa: BLE001
            balance_error = str(ex)

    try:
        await asyncio.wait_for(_probe(), timeout=PROBE_TIMEOUT_SECONDS)
    except asyncio.TimeoutError:
        return {
            "success": False,
            "error": (
                f"The wallet did not answer within {PROBE_TIMEOUT_SECONDS:.0f} seconds. Check "
                "the relay URL in the connection string, and that the connection is still "
                "active in your wallet app."
            ),
        }
    except Exception as ex:  # noqa: BLE001
        return {"success": False, "error": f"The wallet could not be reached: {ex}"}
    finally:
        try:
            await wallet.disconnect()
        except Exception:  # noqa: BLE001 - teardown must never mask the probe result
            logger.debug("NWC probe disconnect failed", exc_info=True)

    if info_error is not None and balance_error is not None:
        return {
            "success": False,
            "error": (
                f"The wallet could not be reached: {info_error} "
                f"(get_balance also failed: {balance_error})"
            ),
        }

    return {
        "success": True,
        "error": balance_error,
        "methods": methods,
        "balanceSats": balance_sats,
        "alias": alias,
    }


async def setup_wallet(
    nwc_connection_string: str | None = None,
    config_service: ConfigurationService | None = None,
    probe: Callable[[str], Awaitable[dict]] | None = None,
    config_path: str | Path | None = None,
    action: str | None = None,
    wallet: str | None = None,
    hub_url: str | None = None,
    relay_url: str | None = None,
    daily_budget_sats: Any = None,
    wait_seconds: Any = None,
    connect_manager: NwcConnectManager | None = None,
) -> str:
    """Report the wallet, connect one with a one-click link, or save a pasted string."""
    normalized_action = (action or "").strip().lower() or "status"
    if normalized_action not in ACTIONS:
        return _error(
            f"Unknown action '{_short(action)}'. Allowed values: {', '.join(ACTIONS)}."
        )

    has_string = bool(nwc_connection_string and nwc_connection_string.strip())
    if has_string and (action or "").strip():
        if normalized_action != "status":
            # Never act on an ambiguous request: one call must not both mint a new
            # connection and save a pasted one. Nothing is done and nothing is echoed.
            return _error(
                f'nwc_connection_string cannot be combined with action="{normalized_action}". '
                'Use action="connect" on its own (recommended), or pass only '
                "nwc_connection_string. Nothing was done.",
                security=PASTE_SECURITY_WARNING,
            )

    try:
        state = describe_wallet_state(config_service)
    except Exception as ex:  # noqa: BLE001
        return _error(f"Could not read the current wallet configuration: {ex}")

    manager = connect_manager or get_connect_manager()
    resolved_path = Path(config_path) if config_path else Path(state["configFile"])

    if normalized_action == "cancel":
        cancelled = manager.cancel()
        return json.dumps({
            "success": True,
            "cancelled": cancelled,
            "note": (
                "The pending connection was discarded. If you already approved it, delete "
                f'the unused "{APP_NAME}" connection in your wallet.'
                if cancelled
                else "There was no pending connection."
            ),
        }, indent=2)

    if normalized_action == "connect":
        return _start_connect(
            state, manager, wallet, hub_url, relay_url, daily_budget_sats
        )

    if has_string:
        return await _connect_nwc(
            nwc_connection_string.strip(),  # type: ignore[union-attr]
            state,
            probe or _default_probe,
            resolved_path,
            config_service,
        )

    if manager.pending is not None:
        return await _pending_status(
            manager, wait_seconds, probe or _default_probe, resolved_path, config_service
        )

    return _report(state)


def _error(message: str, **extra: Any) -> str:
    return json.dumps({"success": False, "error": message, **extra}, indent=2)


def _short(value: Any) -> str:
    """A caller-supplied value, cut short so an error never carries a long string."""
    text = str(value)
    return text if len(text) <= 32 else text[:32] + "..."


def _env_refusal(state: dict, *, nothing: str) -> dict:
    return {
        "success": False,
        "saved": False,
        "error": (
            f"A wallet is already selected by the environment ({state['source']}), and "
            f"environment variables take precedence over the config file. {nothing}"
        ),
        "wallet": state["provider"],
        "source": state["source"],
        "howToProceed": (
            "Unset that environment variable and call setup_wallet again, or keep using "
            "the wallet the environment selects."
        ),
    }


def _start_connect(
    state: dict,
    manager: NwcConnectManager,
    wallet: str | None,
    hub_url: str | None,
    relay_url: str | None,
    daily_budget_sats: Any,
) -> str:
    """Mint a local client key and return the approval link. Never returns the secret."""
    kind = (wallet or "").strip().lower() or WALLET_ALBY_HUB
    if kind not in WALLET_KINDS:
        return _error(
            f"Unknown wallet '{_short(wallet)}'. Allowed values: {', '.join(WALLET_KINDS)}."
        )

    try:
        if kind != WALLET_ALBY_HUB and hub_url and hub_url.strip():
            raise ValueError('hub_url applies only to wallet="alby_hub".')
        hub_base = normalize_hub_url(hub_url) if kind == WALLET_ALBY_HUB else ""
        extra_relay = validate_relay_url(relay_url)
        budget = validate_daily_budget(daily_budget_sats)
    except ValueError as ex:
        return _error(f"{ex} Nothing was started.")

    # Environment wins over the config file: a wallet saved here would be ignored. An
    # NWC_CONNECTION_STRING in the environment would also shadow the saved one even when
    # a different wallet currently wins priority.
    if state["fromEnvironment"] or _env("NWC_CONNECTION_STRING"):
        if not state["fromEnvironment"]:
            state = {**state, "source": "environment (NWC_CONNECTION_STRING)",
                     "provider": "NWC"}
        return json.dumps(
            _env_refusal(state, nothing="Nothing was started and no link was created."),
            indent=2,
        )

    pending = manager.start(kind, hub_base, extra_relay, budget)

    result: dict[str, Any] = {
        "success": True,
        "status": "pending",
        "wallet": kind,
        pending.link_key: pending.link,
        "appPubkey": pending.app_pubkey,
        "requestedPermissions": list(REQUEST_METHODS),
        "dailyBudgetSats": budget,
        "expiresAt": pending.expires_at_iso,
        "instructions": (
            "Open the link, check the budget and permissions, and press Approve/Connect "
            "in your wallet."
        ),
        "nextStep": (
            'After approving, call setup_wallet with action="status" and wait_seconds=60.'
        ),
        "note": (
            "The wallet secret was generated on this machine and is never shown or sent "
            "anywhere except in signed NWC requests to your wallet."
        ),
    }
    if kind == WALLET_NWA:
        result["hint"] = (
            "Open this link on the device where your wallet app is installed, or scan or paste it "
            "where the wallet reads payment links (in Alby Go: Send). It is not a connection secret, so a "
            "screen that asks for a nostr+walletconnect:// string will refuse it."
        )
    if "NWC" in state["configuredProviders"]:
        result["replaces"] = "NWC"
        result["replacesNote"] = (
            "Approving replaces the NWC connection string currently in the config file."
        )
    outranking = _provider_outranking_nwc(state)
    if outranking is not None:
        result["warning"] = (
            f"{outranking} is configured and outranks NWC, so the server would keep using "
            f"{outranking}. Set wallets.priority to \"nwc\" in the config file (or "
            f"WALLET_PRIORITY=nwc), or remove the {outranking} credentials, so the new "
            "wallet is used."
        )
    return json.dumps(result, indent=2)


def _provider_outranking_nwc(state: dict[str, Any]) -> str | None:
    """The configured wallet the server would pick OVER a newly saved NWC string, if any.

    Mirrors the server's selection: an explicit priority (``WALLET_PRIORITY`` or
    ``wallets.priority``) wins when it names a configured wallet; otherwise the default
    order LND > NWC > Strike > OpenNode applies, so only LND outranks NWC.
    """
    configured = [p for p in state.get("configuredProviders", []) if p != "NWC"]
    priority = (state.get("priority") or "").lower()
    if priority == "nwc":
        return None
    for provider in configured:
        if provider.lower() == priority:
            return provider
    return "LND" if "LND" in configured else None


async def _pending_status(
    manager: NwcConnectManager,
    wait_seconds: Any,
    probe: Callable[[str], Awaitable[dict]],
    config_path: Path,
    config_service: ConfigurationService | None,
) -> str:
    """Look for the wallet's approval; on exactly one answer, probe and save."""
    pending = manager.pending
    assert pending is not None

    try:
        wait = clamp_wait_seconds(wait_seconds)
    except ValueError as ex:
        return _error(str(ex))

    if manager.is_expired(pending):
        manager.cancel()
        return json.dumps(_expired_body(), indent=2)

    deadline = manager.clock() + wait
    find = None
    while True:
        find = await manager.find_answers(pending)
        if find.answers:
            break
        if manager.pending is not pending:
            # Cancelled or replaced while we were waiting.
            return json.dumps(_cancelled_body(), indent=2)
        now = manager.clock()
        if now >= pending.expires_at:
            manager.cancel()
            return json.dumps(_expired_body(), indent=2)
        if now + POLL_INTERVAL_SECONDS > deadline:
            break
        await manager.sleep(POLL_INTERVAL_SECONDS)

    if len(find.answers) > 1:
        if manager.pending is pending:
            manager.cancel()
        return json.dumps({
            "success": False,
            "status": "failed",
            "saved": False,
            "error": (
                "More than one wallet answered this connection request; refusing to guess. "
                "Start again."
            ),
            "nextStep": (
                'Call setup_wallet(action="connect") again, and delete any unused '
                f'"{APP_NAME}" connections in your wallet.'
            ),
        }, indent=2)

    if not find.answers:
        body: dict[str, Any] = {
            "success": True,
            "status": "pending",
            "wallet": pending.wallet,
            pending.link_key: pending.link,
            "expiresAt": pending.expires_at_iso,
            "nextStep": (
                "Waiting for approval in your wallet. Call setup_wallet(action=\"status\", "
                "wait_seconds=60) again after approving."
            ),
        }
        if find.relays_answered == 0:
            body["relayWarning"] = (
                f"None of the {find.relays_queried} relays answered, so an approval could "
                "not be seen. Check this machine's network access to the relays."
            )
        return json.dumps(body, indent=2)

    answer = find.answers[0]
    connection_string = pending.connection_string(answer.wallet_pubkey, answer.relay)

    try:
        result = await probe(connection_string)
    except Exception as ex:  # noqa: BLE001
        result = {"success": False, "error": str(ex)}

    if not result.get("success"):
        # Keep the pending connection: a later status call retries until it expires.
        return json.dumps({
            "success": False,
            "status": "failed",
            "saved": False,
            "error": (
                "Your wallet approved the connection, but it could not be reached: "
                f"{pending.scrub(result.get('error'))}"
            ),
            "relay": answer.relay,
            "stillPending": True,
            "expiresAt": pending.expires_at_iso,
            "nextStep": (
                'Nothing was saved. Call setup_wallet(action="status", wait_seconds=60) to '
                "retry, or action=\"cancel\" to give up."
            ),
        }, indent=2)

    if manager.pending is not pending:
        return json.dumps(_cancelled_body(), indent=2)

    # Off the event loop: the config lock can be waited for, and the permission change on
    # Windows runs a subprocess.
    body = await asyncio.to_thread(
        _save_and_report,
        connection_string,
        answer.relay,
        result,
        config_path,
        config_service,
        scrub=pending.scrub,
    )
    if body.get("saved"):
        manager.cancel()
        body["status"] = "connected"
        body["walletPubkey"] = answer.wallet_pubkey
        body["confirmWithUser"] = (
            "Confirm with the user that the wallet name and balance above match the wallet "
            "they approved this connection in. If they do not, remove "
            "wallets.nwcConnectionString from the config file and delete the "
            f'"{APP_NAME}" connection in that wallet.'
        )
        body["connectedVia"] = pending.wallet
        body["dailyBudgetSats"] = pending.daily_budget_sats
        body["permittedMethods"] = answer.permitted_methods
        body["security"] = (
            "The wallet secret was generated on this machine, written only to the config "
            "file (permissions restricted to your user), and never shown in this "
            "conversation."
        )
    return json.dumps(body, indent=2)


def _cancelled_body() -> dict[str, Any]:
    return {
        "success": False,
        "status": "cancelled",
        "saved": False,
        "error": (
            "The connection request was cancelled or replaced while it was being checked. "
            "Nothing was saved."
        ),
    }


def _expired_body() -> dict:
    return {
        "success": False,
        "status": "expired",
        "error": (
            "The connection request expired before the wallet approved it. Nothing was "
            "saved."
        ),
        "nextStep": (
            'Call setup_wallet(action="connect") again. If you approved after expiry, delete '
            f'the unused "{APP_NAME}" connection in your wallet.'
        ),
    }


def _report(state: dict) -> str:
    """The no-arguments answer: what is configured, or how to configure something."""
    if state["configured"]:
        return json.dumps({
            "success": True,
            "configured": True,
            "wallet": state["provider"],
            "source": state["source"],
            "configuredWallets": state["configuredProviders"],
            "configFile": state["configFile"],
            "note": "The credential itself is never reported by this tool.",
            "nextStep": (
                "Run test_l402_payment to confirm the wallet can pay an L402 challenge end "
                "to end (~1 sat)."
            ),
        }, indent=2)

    return json.dumps({
        "success": True,
        "configured": False,
        "configFile": state["configFile"],
        "nextStep": (
            'Connect a wallet. The shortest path is setup_wallet with action="connect": it '
            "returns a one-click approval link and the wallet secret never passes through "
            "this conversation."
        ),
        "options": [
            {
                "wallet": "One-click connect (recommended - Alby Hub, Alby Go, or any NWA wallet)",
                "how": (
                    'Call setup_wallet with action="connect" (wallet="alby_hub" by default, '
                    'or wallet="nwa" for a nostr+walletauth:// link), open the link and '
                    "approve."
                ),
                "then": (
                    'setup_wallet with action="status" and wait_seconds=60. The key is made '
                    "on this machine and the secret is never shown."
                ),
                "l402": "Returns a preimage, so L402 works.",
            },
            {
                "wallet": "NWC connection string (fallback for wallets without connect links)",
                "how": (
                    "The person creates a Nostr Wallet Connect connection in their wallet app "
                    "and sets the nostr+walletconnect:// string as NWC_CONNECTION_STRING in "
                    "this MCP server's configuration or environment themselves. It is a "
                    "wallet secret: do not ask for it in this chat."
                ),
                "then": "Restart the server, then call setup_wallet again to check it.",
                "l402": "Returns a preimage, so L402 works.",
            },
            {
                "wallet": "LND",
                "how": (
                    "Set LND_REST_HOST (host:port) and LND_MACAROON_HEX (admin macaroon as hex)."
                ),
                "then": "Restart the server.",
                "l402": "Always returns a preimage, so L402 works.",
            },
            {
                "wallet": "Strike",
                "how": "Set STRIKE_API_KEY from https://dashboard.strike.me/.",
                "then": "Restart the server.",
                "l402": "Returns a preimage, so L402 works.",
            },
            {
                "wallet": "OpenNode",
                "how": "Set OPENNODE_API_KEY.",
                "then": "Restart the server.",
                "l402": (
                    "Receiving and invoicing only - OpenNode does not return a preimage, so "
                    "it CANNOT pay L402 challenges."
                ),
            },
        ],
        "configFileShape": CONFIG_SHAPE,
        "priority": (
            "When several wallets are configured: LND > NWC > Strike > OpenNode. Environment "
            "variables win over the config file."
        ),
    }, indent=2)


async def _connect_nwc(
    connection_string: str,
    state: dict,
    probe: Callable[[str], Awaitable[dict]],
    config_path: Path,
    config_service: ConfigurationService | None,
) -> str:
    """Validate, refuse-if-env-wins, probe, save (the manual paste path)."""
    # 1. Parse only. A malformed string never reaches a relay, and the failure names the
    #    malformed field without echoing it.
    try:
        parsed = parse_nwc_connection_string(connection_string)
    except ValueError as ex:
        return json.dumps({
            "success": False,
            "error": f"That is not a valid NWC connection string: {ex}",
            "expectedShape": (
                "nostr+walletconnect://<64-hex wallet pubkey>?relay=wss://<relay>"
                "&secret=<64-hex client secret>"
            ),
            "hint": (
                "The string must be complete, including the relay and secret parameters. "
                'Prefer setup_wallet(action="connect"); do not ask a person to paste the '
                "string in chat."
            ),
            "security": PASTE_SECURITY_WARNING,
        }, indent=2)

    # 2. Environment wins over the config file, so writing the file here would leave the
    #    operator with a config that looks right and a server that ignores it.
    if state["fromEnvironment"]:
        body = _env_refusal(state, nothing="Nothing was written.")
        body["security"] = PASTE_SECURITY_WARNING
        return json.dumps(body, indent=2)

    # 3. Prove the string reaches a live wallet BEFORE persisting it — a saved-but-dead
    #    credential fails later, at a payment, where it is far more expensive to diagnose.
    try:
        result = await probe(connection_string)
    except Exception as ex:  # noqa: BLE001
        result = {"success": False, "error": str(ex)}

    def scrub(value: Any) -> str:
        """The probe's own error can quote the string or its secret: never echo either."""
        return scrub_wallet_secret(value, connection_string, parsed.secret, limit=300)

    if not result.get("success"):
        return json.dumps({
            "success": False,
            "saved": False,
            "error": (
                "The connection string is well-formed but the wallet could not be reached: "
                f"{scrub(result.get('error'))}"
            ),
            "relay": parsed.relay_url,
            "hint": (
                "Check that the relay is reachable and that this connection is still active "
                "in your wallet app. Nothing was saved."
            ),
            "security": PASTE_SECURITY_WARNING,
        }, indent=2)

    body = await asyncio.to_thread(
        _save_and_report,
        connection_string, parsed.relay_url, result, config_path, config_service, scrub=scrub,
    )
    body["security"] = PASTE_SECURITY_WARNING
    if body.get("saved"):
        body["storage"] = (
            "The connection string was written to the config file and the file's "
            "permissions were restricted to your user. It is never returned by this tool."
        )
    return json.dumps(body, indent=2)


def _save_and_report(
    connection_string: str,
    relay: str,
    result: dict,
    config_path: Path,
    config_service: ConfigurationService | None,
    scrub: Callable[[Any], str] = lambda v: "" if v is None else str(v),
) -> dict:
    """Persist a probed connection string and build the success shape (shared by the
    paste path and one-click connect). Never includes the string itself."""
    try:
        save_nwc_connection_string(config_path, connection_string)
        if config_service is not None:
            config_service.reload()
    except Exception as ex:  # noqa: BLE001
        return {
            "success": False,
            "saved": False,
            "error": (
                "The wallet answered, but the connection string could not be saved: "
                f"{scrub(ex)}"
            ),
            "configFile": str(config_path),
            "configFileShape": CONFIG_SHAPE,
            "hint": (
                "Nothing was saved. A person can add the connection string to the config file "
                "themselves, on the machine running the MCP server and outside this "
                "conversation, using the shape above; never paste it into the chat or send it "
                "to the agent. Or fix the reason above and connect again."
            ),
        }

    methods = result.get("methods") or []
    can_pay = any(str(m).lower() == "pay_invoice" for m in methods)
    balance_note = result.get("error")

    return {
        "success": True,
        "saved": True,
        "wallet": "NWC",
        "walletAlias": result.get("alias"),
        "relay": relay,
        "configFile": str(config_path),
        "methods": methods,
        "balanceSats": result.get("balanceSats"),
        "balanceNote": scrub(balance_note) if balance_note is not None else None,
        "canPayL402": can_pay,
        # The running server selects its wallet once, at startup (no test proves a
        # freshly saved string is picked up live), so a restart is always required here.
        "restartRequired": True,
        "note": (
            "The wallet declares pay_invoice, so it can pay L402 challenges."
            if can_pay
            else "The wallet did not declare pay_invoice in get_info. If payments fail, check "
                 "what this connection is permitted to do in your wallet app."
        ),
        "nextStep": (
            "Restart the MCP server so it picks up the new wallet, then run test_l402_payment "
            "to confirm it can pay an L402 challenge end to end (~1 sat)."
        ),
    }


# MCP tool schema (lives beside its handler; registered in tools/registry.py).
#
# The description is deliberately terse: it is re-sent to the model every session, while
# the guided setup path costs nothing until the tool is actually called.
SETUP_WALLET_TOOL = Tool(
    name="setup_wallet",
    description=(
        "Report the wallet this server pays from, or connect one. action=\"connect\" "
        "returns a one-click approval link (Alby Hub or any NWA wallet); call with no "
        "arguments first."
    ),
    inputSchema={
        "type": "object",
        "properties": {
            "action": {"type": "string", "enum": list(ACTIONS)},
            "wallet": {"type": "string", "enum": list(WALLET_KINDS)},
            "hub_url": {"type": "string"},
            "relay_url": {"type": "string"},
            "daily_budget_sats": {"type": "integer"},
            "wait_seconds": {"type": "integer"},
            "nwc_connection_string": {
                "type": "string",
                "description": (
                    "Direct configuration only; visible in chat. Do not ask a person for it: "
                    'use action="connect"'
                ),
            },
        },
    },
)
