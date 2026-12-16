"""One-click wallet connection (NWC client-initiated connect) for ``setup_wallet``.

Pasting a ``nostr+walletconnect://...&secret=...`` string into the chat puts the spending
secret in the model context, the client transcript and the AI provider's logs. This module
does it the other way round:

1. The server generates the NWC client key HERE, in memory.
2. It hands the user an approval link that carries only the PUBLIC key (an Alby Hub
   ``/apps/new`` link, or a ``nostr+walletauth://`` URI for NWA wallets such as Alby Go).
3. The user presses Approve in the wallet, which publishes a kind 13194 NIP-47 info event
   signed by the new per-app wallet key and tagged ``["p", <client pubkey>]``.
4. ``setup_wallet(action="status")`` finds that event on the relays, checks it, and only
   then builds the connection string locally, probes it and saves it.

The secret never appears in a tool result, an error, a log line or a ``repr``.

State is ONE pending connection in a process-wide singleton (memory only, never disk). The
relay query and the clock are injectable so tests need no network.

Mirrors the .NET ``NwcConnectService``.
"""

from __future__ import annotations

import ipaddress
import re
import secrets
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from datetime import datetime, timezone
from typing import Any
from urllib.parse import quote, urlsplit

from .nostr_event import is_hex, verify_event, xonly_pubkey_hex
from .nostr_relay import query_events, relay_url_problem

#: Name the wallet shows for this connection.
APP_NAME = "Lightning Enable MCP"

#: Exactly the NIP-47 methods this server uses — least privilege.
REQUEST_METHODS: tuple[str, ...] = (
    "pay_invoice",
    "get_balance",
    "get_info",
    "make_invoice",
    "lookup_invoice",
)

WALLET_ALBY_HUB = "alby_hub"
WALLET_NWA = "nwa"
WALLET_KINDS: tuple[str, ...] = (WALLET_ALBY_HUB, WALLET_NWA)

DEFAULT_HUB_URL = "https://my.albyhub.com"
DEFAULT_NWA_RELAY = "wss://relay.getalby.com/v1"

#: Alby Hub's default relays, plus the legacy ``/v1`` path.
DEFAULT_QUERY_RELAYS: tuple[str, ...] = (
    "wss://relay.getalby.com",
    "wss://relay2.getalby.com",
    "wss://relay.getalby.com/v1",
)

INFO_EVENT_KIND = 13194

PENDING_TTL_SECONDS = 15 * 60
#: An info event may predate the pending connection by this much (clock skew).
CREATED_AT_SLACK_SECONDS = 120

DEFAULT_DAILY_BUDGET_SATS = 10_000
MIN_DAILY_BUDGET_SATS = 1
MAX_DAILY_BUDGET_SATS = 10_000_000

MAX_WAIT_SECONDS = 120
POLL_INTERVAL_SECONDS = 3.0
PER_RELAY_TIMEOUT_SECONDS = 5.0

#: secp256k1 group order: a valid secret key is 1 <= k < n.
_SECP256K1_N = 0xFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141

_PRIVATE_NETWORKS = tuple(
    ipaddress.ip_network(n)
    for n in (
        "127.0.0.0/8",
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "169.254.0.0/16",
        "::1/128",
        "fc00::/7",
        "fe80::/10",
    )
)

#: ``async (filter, relay_url, timeout) -> outcome`` where outcome has ``.events``.
RelayQuery = Callable[[dict[str, Any], str, float], Awaitable[Any]]


# ── Validation ────────────────────────────────────────────────────────────────


def normalize_hub_url(hub_url: str | None) -> str:
    """The Alby Hub base URL to link to, or raise ``ValueError`` saying why not.

    Absolute http(s), no userinfo, no query, no fragment. Plain ``http`` only for a host
    on the local network (loopback, RFC 1918 / link-local / ULA literal, ``localhost`` or
    ``*.local``) — a self-hosted hub on the LAN. The server never fetches this URL; it
    only builds the approval link from it. Trailing slashes are trimmed.
    """
    if hub_url is None or not hub_url.strip():
        return DEFAULT_HUB_URL
    value = hub_url.strip()
    if any(ord(c) < 0x21 or ord(c) == 0x7F for c in value):
        raise ValueError("hub_url must not contain spaces or control characters.")
    if "\\" in value:
        # Parsers disagree about a backslash (browsers treat it as "/"), so
        # "http://evil.com\.local" could pass as a local host here and open evil.com.
        raise ValueError("hub_url must not contain a backslash.")
    if "#" in value:
        raise ValueError("hub_url must not contain a fragment (#...).")
    if "?" in value:
        raise ValueError("hub_url must not contain a query string (?...).")
    try:
        parts = urlsplit(value)
        port = parts.port  # raises on a malformed port
    except ValueError as ex:
        raise ValueError("hub_url is not a valid URL.") from ex
    del port
    scheme = parts.scheme.lower()
    if scheme not in ("http", "https"):
        raise ValueError("hub_url must be an absolute https:// URL.")
    if "@" in parts.netloc:
        raise ValueError("hub_url must not contain a user name or password.")
    host = (parts.hostname or "").lower()
    if not host:
        raise ValueError("hub_url must include a host.")
    if scheme == "http" and not _is_local_host(host):
        raise ValueError(
            "hub_url must use https://. Plain http:// is allowed only for a hub on this "
            "machine or the local network (localhost, *.local, or a private IP address)."
        )
    return value.rstrip("/")


def _is_local_host(host: str) -> bool:
    if host == "localhost" or host.endswith(".localhost") or host.endswith(".local"):
        return True
    try:
        ip = ipaddress.ip_address(host.strip("[]"))
    except ValueError:
        return False
    mapped = getattr(ip, "ipv4_mapped", None)
    if mapped is not None:  # ::ffff:a.b.c.d is judged as a.b.c.d
        ip = mapped
    return any(ip in network for network in _PRIVATE_NETWORKS)


def validate_relay_url(relay_url: str | None) -> str | None:
    """The extra relay to use, or None; raise ``ValueError`` for a bad one."""
    if relay_url is None or not relay_url.strip():
        return None
    value = relay_url.strip()
    problem = relay_url_problem(value)
    if problem or "," in value or any(c.isspace() for c in value):
        raise ValueError(
            f"relay_url must be a wss:// relay URL ({problem or 'malformed'})."
        )
    return value


def validate_daily_budget(value: Any) -> int:
    if value is None:
        return DEFAULT_DAILY_BUDGET_SATS
    if isinstance(value, bool) or not isinstance(value, (int, float)) or value != int(value):
        raise ValueError("daily_budget_sats must be a whole number of sats.")
    sats = int(value)
    if not MIN_DAILY_BUDGET_SATS <= sats <= MAX_DAILY_BUDGET_SATS:
        raise ValueError(
            f"daily_budget_sats must be between {MIN_DAILY_BUDGET_SATS} and "
            f"{MAX_DAILY_BUDGET_SATS:,} sats."
        )
    return sats


def clamp_wait_seconds(value: Any) -> int:
    if value is None:
        return 0
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ValueError("wait_seconds must be a number of seconds (0-120).")
    return max(0, min(MAX_WAIT_SECONDS, int(value)))


# ── Links ─────────────────────────────────────────────────────────────────────


def _enc(value: str) -> str:
    """Percent-encode a query value: spaces as %20 (never +), ':' and '/' encoded."""
    return quote(value, safe="")


def build_alby_hub_url(hub_base: str, app_pubkey: str, daily_budget_sats: int) -> str:
    """Alby Hub's ``/apps/new`` deep link. ``max_amount`` is in MSAT."""
    return (
        f"{hub_base}/apps/new"
        f"?name={_enc(APP_NAME)}"
        f"&pubkey={app_pubkey}"
        f"&request_methods={_enc(' '.join(REQUEST_METHODS))}"
        f"&max_amount={daily_budget_sats * 1000}"
        "&budget_renewal=daily"
    )


def build_nwa_uri(app_pubkey: str, relays: list[str], daily_budget_sats: int) -> str:
    """A ``nostr+walletauth://`` URI (NWA). ``max_amount`` is in MSAT."""
    relay_params = "".join(f"&relay={_enc(r)}" for r in relays)
    return (
        f"nostr+walletauth://{app_pubkey}"
        f"?request_methods={_enc(' '.join(REQUEST_METHODS))}"
        f"&name={_enc(APP_NAME)}"
        f"&max_amount={daily_budget_sats * 1000}"
        "&budget_renewal=daily"
        f"{relay_params}"
    )


def iso_utc(unix_seconds: float) -> str:
    return datetime.fromtimestamp(int(unix_seconds), tz=timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%SZ"
    )


def _dedupe(items: list[str]) -> list[str]:
    seen: set[str] = set()
    out: list[str] = []
    for item in items:
        key = item.rstrip("/").lower()
        if key not in seen:
            seen.add(key)
            out.append(item)
    return out


# ── State ─────────────────────────────────────────────────────────────────────


@dataclass
class PendingConnection:
    """A connection the user has been asked to approve. The secret is excluded from
    ``repr`` so an accidental log of this object cannot leak it."""

    secret_hex: str = field(repr=False)
    app_pubkey: str
    wallet: str
    link: str
    query_relays: list[str]
    created_at: int
    expires_at: int
    daily_budget_sats: int

    @property
    def link_key(self) -> str:
        return "approvalUrl" if self.wallet == WALLET_ALBY_HUB else "walletAuthUri"

    @property
    def expires_at_iso(self) -> str:
        return iso_utc(self.expires_at)

    def connection_string(self, wallet_pubkey: str, relay: str) -> str:
        return (
            f"nostr+walletconnect://{wallet_pubkey}?relay={_enc(relay)}"
            f"&secret={self.secret_hex}"
        )

    def scrub(self, text: Any) -> str:
        """``text`` with the secret (and any ``secret=`` value) removed."""
        s = "" if text is None else str(text)
        if self.secret_hex:
            s = re.sub(re.escape(self.secret_hex), "[redacted]", s, flags=re.IGNORECASE)
        # Anything after "secret=" may be (part of) a connection string: cut it all.
        marker = s.lower().find("secret=")
        if marker >= 0:
            s = s[: marker + len("secret=")] + "[redacted]"
        return s


@dataclass(frozen=True)
class WalletAnswer:
    wallet_pubkey: str
    relay: str
    permitted_methods: list[str]


@dataclass(frozen=True)
class FindResult:
    """``answers`` holds one entry per DISTINCT wallet pubkey (first relay seen)."""

    answers: list[WalletAnswer]
    relays_answered: int
    relays_queried: int


def generate_secret() -> bytes:
    while True:
        candidate = secrets.token_bytes(32)
        if 0 < int.from_bytes(candidate, "big") < _SECP256K1_N:
            return candidate


def accept_info_event(event: Any, app_pubkey: str, min_created_at: int) -> bool:
    """Whether ``event`` is a wallet's NIP-47 info event answering ``app_pubkey``.

    Requires a valid NIP-01 id AND BIP-340 signature, kind 13194, a 64-char lowercase hex
    pubkey, a ``p`` tag equal to ``app_pubkey``, and ``created_at >= min_created_at``.
    """
    if not isinstance(event, dict):
        return False
    if event.get("kind") != INFO_EVENT_KIND or isinstance(event.get("kind"), bool):
        return False
    pubkey = event.get("pubkey")
    if not isinstance(pubkey, str) or not is_hex(pubkey, 64) or pubkey != pubkey.lower():
        return False
    if pubkey == app_pubkey:
        return False
    created_at = event.get("created_at")
    if isinstance(created_at, bool) or not isinstance(created_at, int):
        return False
    if created_at < min_created_at:
        return False
    tags = event.get("tags")
    if not isinstance(tags, list) or not isinstance(event.get("content"), str):
        return False
    if not any(
        isinstance(t, list) and len(t) >= 2 and t[0] == "p" and t[1] == app_pubkey
        for t in tags
    ):
        return False
    return verify_event(event)


def permitted_methods(content: str) -> list[str]:
    out: list[str] = []
    for token in content.split():
        if 0 < len(token) <= 64 and all(c.isalnum() or c == "_" for c in token):
            if token not in out:
                out.append(token)
        if len(out) >= 32:
            break
    return out


class NwcConnectManager:
    """Holds at most one pending connection. Process-wide via :func:`get_manager`."""

    def __init__(
        self,
        relay_query: RelayQuery | None = None,
        clock: Callable[[], float] | None = None,
        sleep: Callable[[float], Awaitable[None]] | None = None,
    ) -> None:
        self.relay_query: RelayQuery = relay_query or _default_relay_query
        self.clock: Callable[[], float] = clock or time.time
        self.sleep: Callable[[float], Awaitable[None]] = sleep or _default_sleep
        self.pending: PendingConnection | None = None

    def start(
        self,
        wallet: str,
        hub_base: str,
        extra_relay: str | None,
        daily_budget_sats: int,
    ) -> PendingConnection:
        """Mint a fresh client key and replace any previous pending connection."""
        secret = generate_secret()
        app_pubkey = xonly_pubkey_hex(secret)
        created_at = int(self.clock())

        if wallet == WALLET_NWA:
            uri_relays = _dedupe([r for r in (extra_relay, DEFAULT_NWA_RELAY) if r])
            link = build_nwa_uri(app_pubkey, uri_relays, daily_budget_sats)
            query_relays = _dedupe([*uri_relays, *DEFAULT_QUERY_RELAYS])
        else:
            link = build_alby_hub_url(hub_base, app_pubkey, daily_budget_sats)
            query_relays = _dedupe(
                [r for r in (extra_relay, *DEFAULT_QUERY_RELAYS) if r]
            )

        self.pending = PendingConnection(
            secret_hex=secret.hex(),
            app_pubkey=app_pubkey,
            wallet=wallet,
            link=link,
            query_relays=query_relays,
            created_at=created_at,
            expires_at=created_at + PENDING_TTL_SECONDS,
            daily_budget_sats=daily_budget_sats,
        )
        return self.pending

    def cancel(self) -> bool:
        had = self.pending is not None
        self.pending = None
        return had

    def is_expired(self, pending: PendingConnection) -> bool:
        return self.clock() >= pending.expires_at

    async def find_answers(self, pending: PendingConnection) -> FindResult:
        """Query every relay once (concurrently, each bounded) for the info event."""
        import asyncio

        since = pending.created_at - CREATED_AT_SLACK_SECONDS
        flt = {
            "kinds": [INFO_EVENT_KIND],
            "#p": [pending.app_pubkey],
            "since": since,
            "limit": 10,
        }

        async def one(relay: str) -> tuple[str, Any]:
            try:
                outcome = await asyncio.wait_for(
                    self.relay_query(dict(flt), relay, PER_RELAY_TIMEOUT_SECONDS),
                    timeout=PER_RELAY_TIMEOUT_SECONDS + 1,
                )
            except Exception:  # noqa: BLE001 - one bad relay never ends the search
                return relay, None
            return relay, outcome

        results = await asyncio.gather(*(one(r) for r in pending.query_relays))

        answers: dict[str, WalletAnswer] = {}
        answered = 0
        for relay, outcome in results:  # query order: preferred relay first
            if outcome is None:
                continue
            events = getattr(outcome, "events", None) or []
            if getattr(outcome, "ok", False) or events:
                answered += 1
            for event in events:
                if not accept_info_event(event, pending.app_pubkey, since):
                    continue
                pubkey = event["pubkey"]
                if pubkey not in answers:
                    answers[pubkey] = WalletAnswer(
                        wallet_pubkey=pubkey,
                        relay=relay,
                        permitted_methods=permitted_methods(event["content"]),
                    )
        return FindResult(list(answers.values()), answered, len(pending.query_relays))


async def _default_relay_query(flt: dict[str, Any], relay: str, timeout: float) -> Any:
    return await query_events(flt, relay, timeout=timeout, max_events=10)


async def _default_sleep(seconds: float) -> None:
    import asyncio

    await asyncio.sleep(seconds)


_MANAGER: NwcConnectManager | None = None


def get_manager() -> NwcConnectManager:
    global _MANAGER
    if _MANAGER is None:
        _MANAGER = NwcConnectManager()
    return _MANAGER


def reset_manager(manager: NwcConnectManager | None = None) -> None:
    """Replace the singleton (tests)."""
    global _MANAGER
    _MANAGER = manager
