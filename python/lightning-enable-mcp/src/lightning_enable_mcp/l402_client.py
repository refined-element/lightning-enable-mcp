"""
L402 Client

Handles L402 protocol for HTTP requests with automatic payment.
"""

import asyncio
import base64
import hashlib
from contextvars import ContextVar
import json
import logging
import re
import time
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import datetime, timezone
from typing import TYPE_CHECKING, Any

import httpx
from bolt11 import decode as decode_bolt11

from . import x402_lnbtc
from ._redirect import resolve_redirect_location
from ._url_redact import redact_url_for_display
from ._version import USER_AGENT_PYTHON
from .credential_store import describe_response_body, parse_timestamp, scrub_server_text
from .ssrf_transport import build_ssrf_safe_async_transport
from .wallet_errors import PaymentProofUnavailableError

if TYPE_CHECKING:
    from .budget_service import BudgetService
    from .nwc_wallet import NWCWallet
    from .payment_history_service import PaymentHistoryService
    from .receipt_service import ReceiptService

logger = logging.getLogger("lightning-enable-mcp.l402")


class L402Error(Exception):
    """Exception for L402-related errors."""

    pass


class L402RedirectError(L402Error):
    """Raised when a fetch hits an unfollowed 3xx redirect.

    Redirects are deliberately NOT followed (httpx ``follow_redirects=False``). Parity
    with the .NET port, which reverted an ``AllowAutoRedirect=true`` experiment: following
    a redirect would (1) re-send agent-supplied custom headers (X-Api-Key, Cookie, ...) to
    a cross-origin target, and (2) on the L402 path, pay a provider that host-redirects
    before its 402 and then loses its ``Authorization: L402`` header on the host change —
    pay, receive nothing. Instead the caller surfaces ``location`` as an actionable
    "call this tool again with that URL" result. ``amount_paid`` is attached when a
    payment already settled before the redirect (paid retry), so the caller still records
    the real spend, and ``l402_token`` carries the paid credential so a well-behaved agent
    retries the redirect target WITH the token instead of paying again.

    KNOWN LIMITATION (same-host paid redirect): a redirect on the paid retry is NOT
    followed even to the same host — re-issuing the request could trigger a fresh 402 and a
    second payment, too risky in the money path. L402 providers SHOULD serve the resource
    directly on the paid retry rather than redirecting; when one redirects after payment we
    hand the paid token back (``l402_token``) for the agent to reuse against the target.
    """

    def __init__(self, location: str | None, status_code: int) -> None:
        self.location = location
        self.status_code = status_code
        # Attached by the paid-retry path when a payment already settled before the
        # redirect. Defaulted so callers can read them unconditionally.
        self.amount_paid: int | None = None
        self.l402_token: str | None = None
        # Set by the x402 path only ("x402" + scheme/network/settlement details), so the
        # tool can tell the agent which header to retry with. None for L402/MPP.
        self.protocol: str | None = None
        self.x402: dict | None = None
        if location:
            super().__init__(
                f"Resource redirected to {location}. Call this tool again with that URL."
            )
        else:
            super().__init__(
                f"Resource returned an HTTP {status_code} redirect with no Location header."
            )


class L402MethodNotAllowedError(L402Error):
    """Raised BEFORE any network request or payment when a fetch asks for an HTTP method
    outside the generic paid-HTTP allowlist (GET and HEAD).

    Generic paid HTTP replays the request after paying (402 -> pay -> retry) against a
    caller-chosen URL, so a state-changing method (POST/PUT/PATCH/DELETE) would let a
    prompt-injected agent pay to mutate arbitrary third-party resources. Reads are the
    only generic verbs; first-party writes go through an explicit internal allowance
    (see ``L402Client.fetch``'s ``first_party_write``), never a tool argument.
    """

    pass


class L402PaymentError(L402Error):
    """Exception for payment failures."""

    pass


class L402BudgetExceededError(L402Error):
    """Exception when payment would exceed budget."""

    pass


@dataclass
class L402Challenge:
    """Parsed L402 challenge from WWW-Authenticate header."""

    macaroon: str = field(repr=False)
    invoice: str = field(repr=False)
    amount_msat: int | None = None

    @property
    def amount_sats(self) -> int | None:
        """Return amount in satoshis (ceiling division to avoid sub-sat amounts rounding to 0)."""
        if self.amount_msat is not None:
            return -(-self.amount_msat // 1000)  # ceil division
        return None


@dataclass
class MppChallenge:
    """Parsed MPP (Machine Payments Protocol) challenge from WWW-Authenticate header.

    Two profiles share the "Payment" scheme:
    - Legacy: invoice/amount/currency as top-level auth params (existing behavior).
    - Modern draft-00 (draft-httpauth-payment-00 + draft-lightning-charge-00): a
      base64url ``request`` param carrying JCS JSON with the invoice inside, answered
      with a single-use ``Authorization: Payment <base64url(JSON)>`` credential.
    Modern challenges set ``is_modern`` and preserve every received param byte-exact
    for the credential echo (``request_encoded`` is never decoded/re-encoded).
    """

    invoice: str = field(repr=False)
    amount: str | None = None
    realm: str | None = None
    amount_msat: int | None = None
    # Modern draft-00 fields (None for the legacy profile).
    is_modern: bool = False
    id: str | None = None
    method: str | None = None
    intent: str | None = None
    request_encoded: str | None = None
    expires: str | None = None
    digest: str | None = None
    description: str | None = None
    opaque: str | None = None
    payment_hash: str | None = None
    network: str | None = None

    @property
    def amount_sats(self) -> int | None:
        """Return amount in satoshis (ceiling division to avoid sub-sat amounts rounding to 0)."""
        if self.amount_msat is not None:
            return -(-self.amount_msat // 1000)  # ceil division
        return None

    def is_expired(self, now: "datetime | None" = None) -> bool:
        """True when the challenge's expires timestamp is already past — an expired
        challenge must never be paid. No expires means the challenge does not expire;
        an unparseable expires fails closed (treated as expired): this is the money path."""
        if not self.expires:
            return False
        value = self.expires.strip()
        # The contract's forms (any fractional length) read the same on every supported
        # Python; anything else keeps the interpreter's own reading, and fails closed.
        expires_at = parse_timestamp(value, naive_utc=True)
        if expires_at is None:
            try:
                expires_at = datetime.fromisoformat(
                    value[:-1] + "+00:00" if value.endswith(("Z", "z")) else value
                )
            except ValueError:
                return True
        if expires_at.tzinfo is None:
            expires_at = expires_at.replace(tzinfo=timezone.utc)
        current = now or datetime.now(timezone.utc)
        return current >= expires_at

    def build_modern_credential(self, preimage: str) -> str:
        """Build the modern draft-00 credential: base64url (no padding) of
        ``{"challenge": {...byte-exact echo...}, "payload": {"preimage": "<64 lowercase hex>"}}``.

        Every spec-defined challenge param received is echoed byte-exact — the encoded
        request string is NEVER decoded/re-encoded — while legacy superset extras
        (invoice/amount/currency) are unknown params and are never echoed. Credentials
        are SINGLE-USE server-side: never cache or replay the returned value."""
        if not self.is_modern or self.request_encoded is None:
            raise L402Error("Modern credentials can only be built for draft-00 Payment challenges.")

        challenge: dict[str, str] = {}
        if self.id is not None:
            challenge["id"] = self.id
        if self.realm is not None:
            challenge["realm"] = self.realm
        if self.method is not None:
            challenge["method"] = self.method
        if self.intent is not None:
            challenge["intent"] = self.intent
        challenge["request"] = self.request_encoded
        if self.expires is not None:
            challenge["expires"] = self.expires
        if self.digest is not None:
            challenge["digest"] = self.digest
        if self.opaque is not None:
            challenge["opaque"] = self.opaque
        if self.description is not None:
            challenge["description"] = self.description

        credential = {
            "challenge": challenge,
            # Wallets sometimes return uppercase hex; the spec requires lowercase.
            "payload": {"preimage": preimage.strip().lower()},
        }
        payload = json.dumps(credential, separators=(",", ":")).encode("utf-8")
        return base64.urlsafe_b64encode(payload).decode("ascii").rstrip("=")


@dataclass
class L402Token:
    """L402 authorization token (macaroon + preimage)."""

    macaroon: str = field(repr=False)
    preimage: str = field(repr=False)

    def to_header(self) -> str:
        """Format as Authorization header value."""
        return f"L402 {self.macaroon}:{self.preimage}"


@dataclass
class MppToken:
    """MPP authorization token (preimage only, no macaroon)."""

    preimage: str = field(repr=False)

    def to_header(self) -> str:
        """Format as Authorization header value."""
        return f'Payment method="lightning", preimage="{self.preimage}"'


@dataclass
class MppModernToken:
    """Modern draft-00 authorization token: a single-use base64url credential that
    echoes the challenge byte-exact with the preimage in the payload. Never cache or
    replay it — the server accepts each credential exactly once."""

    credential: str

    def to_header(self) -> str:
        """Format as Authorization header value."""
        return f"Payment {self.credential}"


def _b64url_decode(value: str) -> bytes:
    """Decode base64url input, tolerating both padded and unpadded forms.
    Raises ValueError (binascii.Error) on invalid input."""
    normalized = value.strip().replace("-", "+").replace("_", "/")
    padded = normalized + "=" * ((4 - len(normalized) % 4) % 4)
    return base64.b64decode(padded, validate=True)


#: The payment hash (SHA-256 of the preimage) of the last invoice :meth:`L402Client.fetch`
#: paid in the CURRENT task, so a caller can name the payment even when the server sent no
#: Payment-Receipt. Task-local: concurrent calls never see each other's value. Never the
#: preimage.
last_paid_payment_hash: ContextVar["str | None"] = ContextVar(
    "le_last_paid_payment_hash", default=None
)


def _note_paid_hash(preimage: "str | None") -> None:
    try:
        last_paid_payment_hash.set(hashlib.sha256(bytes.fromhex(str(preimage).strip())).hexdigest())
    except (ValueError, TypeError):
        last_paid_payment_hash.set(None)


class PaymentProgress:
    """Optional hooks a first-party caller passes to :meth:`L402Client.fetch` to record a
    payment's progress durably (``signupState``). Called only for an L402 challenge:

    * :meth:`on_challenge` after the challenge passed every check, BEFORE the wallet is asked
      (a failure here stops the call; nothing is paid);
    * :meth:`on_paying` immediately before the wallet is asked (a failure stops the call);
    * :meth:`on_paid` immediately after the wallet returned the preimage, before the retry
      request (a failure is logged, never raised past the payment).
    """

    async def on_challenge(self, challenge: "L402Challenge", response_text: "str | None") -> None:
        return None

    async def on_paying(self, challenge: "L402Challenge") -> None:
        return None

    async def on_paid(self, challenge: "L402Challenge", preimage: str) -> None:
        return None


def _response_error_code(text: "str | None") -> "str | None":
    """The ``error`` member of a JSON error body (a short code), else None."""
    try:
        data = json.loads(text or "")
    except (ValueError, TypeError):
        return None
    code = data.get("error") if isinstance(data, dict) else None
    if isinstance(code, str) and re.fullmatch(r"[A-Za-z0-9_.-]{1,64}", code):
        return code
    return None


def _response_error_detail(text: "str | None", limit: int = 300) -> "str | None":
    """The ``message`` (else ``detail``, else ``error``) member of a JSON error body, its sensitive members
    registered first and the text scrubbed BEFORE the cut; else None."""
    from .credential_store import register_sensitive_members

    try:
        data = json.loads(text or "")
    except (ValueError, TypeError):
        return None
    if not isinstance(data, dict):
        return None
    register_sensitive_members(data)
    # The server's own words: its message, else its detail, else its error code.
    for name in ("message", "detail", "error"):
        value = data.get(name)
        if isinstance(value, str) and value:
            # Beyond the anchored key pattern: the key shape ANYWHERE in this copy, so a key
            # glued to other base64 characters (which no anchored pattern can see) is
            # redacted too. A false positive in a server message costs nothing.
            clean = scrub_server_text(value)
            return clean if len(clean) <= limit else clean[:limit] + "..."
    return None


#: The padded merchant-key shape with no boundary on either side.


def parse_payment_receipt(header_value: str | None) -> dict | None:
    """Parse a Payment-Receipt response header (draft-00) tolerantly.

    Returns a dict with challengeId/method/reference/status/timestamp (missing fields
    are None), or None when the header is absent or malformed — a bad receipt must
    never fail a successful payment. The receipt carries only the payment hash
    (reference), never the preimage, so it is safe to store and surface."""
    if header_value is None or not header_value.strip():
        return None
    try:
        payload = json.loads(_b64url_decode(header_value).decode("utf-8"))
    except (ValueError, UnicodeDecodeError):
        return None
    if not isinstance(payload, dict):
        return None
    fields = ("challengeId", "method", "reference", "status", "timestamp")
    return {
        name: payload.get(name) if isinstance(payload.get(name), str) else None
        for name in fields
    }


def _extract_auth_param(params_str: str, name: str) -> str | None:
    """Extract a quoted auth-param value, tolerating OWS around '=' (RFC 9110).

    The param name must start the string or follow a comma/whitespace delimiter — a
    quoted VALUE that happens to end with e.g. ``id=`` (``description="client-id="``)
    must never be mistaken for the ``id`` param, or the byte-exact credential echo
    would be corrupted and rejected AFTER the invoice was paid."""
    match = re.search(rf'(?<![^,\s]){name}\s*=\s*"([^"]*)"', params_str, re.IGNORECASE)
    return match.group(1) if match else None


def parse_payment_challenge(www_authenticate: str) -> MppChallenge:
    """Parse a Payment-scheme WWW-Authenticate value (legacy or modern draft-00)
    without an L402Client instance. Used by tools handed the raw challenge value.

    Raises:
        L402Error: If the value is not a valid Payment challenge
    """
    return _parse_mpp_challenge_value(www_authenticate, _invoice_amount_msat)


def _invoice_amount_msat(bolt11: str) -> int | None:
    """Extract the amount in millisatoshis from a BOLT11 invoice (None if unspecified)."""
    try:
        decoded = decode_bolt11(bolt11)
        if hasattr(decoded, "amount_msat") and decoded.amount_msat:
            return decoded.amount_msat
        return None
    except Exception as e:
        logger.warning(f"Failed to decode invoice: {e}")
        return None


def _parse_mpp_challenge_value(www_authenticate: str, get_amount_msat) -> MppChallenge:
    """Shared Payment-challenge parser (see L402Client.parse_mpp_challenge for the
    format). ``get_amount_msat`` resolves an invoice's amount, so the instance method
    can keep routing through ``self._get_invoice_amount_msat`` (patchable in tests)."""
    www_authenticate = www_authenticate.strip()
    parts = www_authenticate.split(None, 1)
    if not parts or parts[0].lower() != "payment":
        raise L402Error(f"Invalid MPP challenge: {www_authenticate[:50]}")

    params_str = parts[1] if len(parts) > 1 else ""

    method = _extract_auth_param(params_str, "method")
    if method is None or method.lower() != "lightning":
        raise L402Error("MPP challenge method must be 'lightning'")

    # Modern draft-00 detection: a non-empty request param.
    request_encoded = _extract_auth_param(params_str, "request")
    if request_encoded:
        try:
            return _parse_modern_mpp_challenge(params_str, method, request_encoded, get_amount_msat)
        except L402Error:
            # Malformed modern part: fall back to the legacy profile ONLY when the same
            # header also carries a legacy invoice= param (intentional superset
            # fallback). Otherwise the challenge is invalid — never silently legacy.
            if not _extract_auth_param(params_str, "invoice"):
                raise

    invoice = _extract_auth_param(params_str, "invoice")
    if not invoice:
        raise L402Error("Missing invoice in MPP challenge")

    amount = _extract_auth_param(params_str, "amount")
    realm = _extract_auth_param(params_str, "realm")

    amount_msat = get_amount_msat(invoice)

    return MppChallenge(invoice=invoice, amount=amount, realm=realm, amount_msat=amount_msat)


def _parse_modern_mpp_challenge(
    params_str: str, method: str, request_encoded: str, get_amount_msat
) -> MppChallenge:
    """Parse the modern draft-00 profile. Raises L402Error when the challenge is
    malformed (bad base64url, bad JSON, missing invoice) or fails a client-side
    sanity check (intent != charge, currency != sat). Error messages never include
    the challenge contents."""
    # intent="charge" is the only intent this client can pay — anything else
    # (or a missing intent) must not be treated as a payable challenge.
    intent = _extract_auth_param(params_str, "intent")
    if intent is None or intent.lower() != "charge":
        raise L402Error("Modern Payment challenge intent must be 'charge'")

    try:
        request_obj = json.loads(_b64url_decode(request_encoded).decode("utf-8"))
    except (ValueError, UnicodeDecodeError) as e:
        raise L402Error(
            "Malformed modern Payment challenge: request param is not valid base64url JSON"
        ) from e

    if not isinstance(request_obj, dict):
        raise L402Error("Malformed modern Payment challenge: request must be a JSON object")

    method_details = request_obj.get("methodDetails")
    invoice = method_details.get("invoice") if isinstance(method_details, dict) else None
    if not invoice or not isinstance(invoice, str):
        raise L402Error("Malformed modern Payment challenge: missing invoice in request")

    # currency, when present, must be sat (draft-lightning-charge-00).
    currency = request_obj.get("currency")
    if currency is not None and str(currency).lower() != "sat":
        raise L402Error("Modern Payment challenge currency must be 'sat'")

    amount = request_obj.get("amount")
    payment_hash = method_details.get("paymentHash") if isinstance(method_details, dict) else None
    network = method_details.get("network") if isinstance(method_details, dict) else None

    return MppChallenge(
        invoice=invoice,
        amount=str(amount) if amount is not None else None,
        realm=_extract_auth_param(params_str, "realm"),
        amount_msat=get_amount_msat(invoice),
        is_modern=True,
        id=_extract_auth_param(params_str, "id"),
        method=method,
        intent=intent,
        request_encoded=request_encoded,
        expires=_extract_auth_param(params_str, "expires"),
        digest=_extract_auth_param(params_str, "digest"),
        description=_extract_auth_param(params_str, "description"),
        opaque=_extract_auth_param(params_str, "opaque"),
        payment_hash=payment_hash if isinstance(payment_hash, str) else None,
        network=network if isinstance(network, str) else None,
    )


class FetchResult(tuple):
    """``(text, amount_paid_sats, payment_receipt)`` — still unpacks as the 3-tuple every
    caller destructures — plus the protocol details of an x402 payment.

    ``protocol`` is ``"x402"`` and ``x402`` holds ``scheme``, ``network``, ``paymentHeader``
    and the parsed ``paymentResponse`` (SettlementResponse) when the payment went over
    x402; both are None for L402/MPP, whose results stay plain tuples.
    """

    protocol: str | None = None
    x402: dict | None = None
    #: The HTTP status of the answer returned (the unpaid answer, or the paid retry's).
    status_code: int | None = None

    def __new__(cls, text: str, amount_paid: int | None, payment_receipt: dict | None,
                *, protocol: str | None = None, x402: dict | None = None,
                status_code: int | None = None) -> "FetchResult":
        instance = super().__new__(cls, (text, amount_paid, payment_receipt))
        instance.protocol = protocol
        instance.x402 = x402
        instance.status_code = status_code
        return instance


def _x402_refusal(error: x402_lnbtc.X402LnbtcError) -> L402Error:
    """A pre-payment x402 refusal as the client's L402Error, naming the spec reason."""
    refusal = L402Error(
        f"x402 payment refused ({error.reason}): {error.message}. Nothing was paid."
    )
    refusal.reason = error.reason  # type: ignore[attr-defined]
    return refusal


# Generic paid HTTP is read-only: these are the only methods a caller-chosen URL may be
# fetched (and paid for) with. See L402MethodNotAllowedError for the rationale.
GENERIC_PAID_HTTP_METHODS: frozenset[str] = frozenset({"GET", "HEAD"})

# The single write verb the first-party bootstrap (create_account -> fixed signup origin)
# is allowed to use, and only via ``fetch(..., first_party_write=True)``.
_FIRST_PARTY_WRITE_METHODS: frozenset[str] = frozenset({"POST"})


def normalize_http_method(method: object) -> str:
    """Canonical HTTP method token: stripped of surrounding whitespace and upper-cased,
    so ``" post "`` / ``"Post"`` can never slip past an allowlist comparison."""
    return str(method if method is not None else "").strip().upper()


def enforce_paid_http_method(method: object, *, first_party_write: bool = False) -> str:
    """Validate ``method`` against the paid-HTTP allowlist and return its canonical form.

    Raises L402MethodNotAllowedError (an L402Error) for anything outside GET/HEAD — or
    outside GET/HEAD/POST when ``first_party_write`` is set by trusted internal code.
    Shared by the L402Client boundary and the tool layer so the two can never disagree.
    """
    normalized = normalize_http_method(method)
    allowed = GENERIC_PAID_HTTP_METHODS | (_FIRST_PARTY_WRITE_METHODS if first_party_write else frozenset())
    if normalized not in allowed:
        shown = normalized or "<empty>"
        raise L402MethodNotAllowedError(
            f"HTTP method {shown} is not allowed for paid requests. Paid HTTP is read-only: "
            "only GET and HEAD are supported, because the request is replayed after payment "
            "against a caller-chosen URL and a state-changing method could pay to mutate a "
            "third-party resource."
        )
    return normalized


class L402Client:
    """HTTP client with L402 payment support."""

    def __init__(
        self,
        wallet: "NWCWallet",
        budget_service: "BudgetService | None" = None,
        payment_history_service: "PaymentHistoryService | None" = None,
        receipt_service: "ReceiptService | None" = None,
        *,
        clock: "Callable[[], float] | None" = None,
    ) -> None:
        """
        Initialize L402 client.

        Args:
            wallet: NWC wallet for paying invoices
            budget_service: BudgetService — the client records the spend and arms the
                payment cooldown here (single source of truth), so the consuming tools stay
                passive. Optional (None in unit tests that only exercise parsing / redirects).
            payment_history_service: PaymentHistoryService — the client writes the session
                audit record here on a settled payment. Optional.
            receipt_service: ReceiptService — after a paid retry returns, the client appends
                the request/response SHA-256 of the exchange (hashes only, never bodies) so a
                later attestation can reference them. Optional.
            clock: Unix-seconds clock for the x402 invoice expiry/creation checks. Defaults
                to ``time.time``; tests pin it.
        """
        self.wallet = wallet
        self._clock = clock or time.time
        self._budget_service = budget_service
        self._payment_history_service = payment_history_service
        self._receipt_service = receipt_service
        self._http_client = httpx.AsyncClient(
            timeout=30.0,
            # User-Agent identifies the server on the initial request AND the paid retry
            # (both go through this client). A caller-supplied User-Agent in the per-request
            # headers still overrides it.
            headers={"Accept-Encoding": "identity", "User-Agent": USER_AGENT_PYTHON},
            # Do NOT auto-follow redirects (this is httpx's default; pinned explicitly so a
            # future default change can't silently re-enable it). A 3xx is surfaced as an
            # actionable L402RedirectError, never followed — see L402RedirectError for why.
            follow_redirects=False,
            # Connect-time SSRF pin (MCP-03): the fetched URL is agent-supplied. The cheap
            # validate_url_allowed pre-check is resolve-then-validate; this transport is the
            # authoritative gate — it validates the ACTUAL connect-time IP and pins the
            # socket to it, closing the DNS-rebind TOCTOU window. TLS/SNI preserved.
            transport=build_ssrf_safe_async_transport(),
        )

    def _record_exchange_digest(
        self, preimage: str, method: str, url: str, content: bytes | None, response: Any
    ) -> None:
        """Append the paid exchange's salted request/response digests to the receipt log.

        Keyed by SHA-256(preimage), the same payment hash the wallet seam's receipt line
        carries. Digests only (see ``receipt_service.request_digest``); never the bodies.
        Best-effort: a failure here must never affect the paid response.
        """
        if self._receipt_service is None:
            return
        try:
            payment_hash = hashlib.sha256(bytes.fromhex(preimage.strip())).hexdigest()
            self._receipt_service.log_exchange_digest(
                payment_hash, method, url, content, response.content
            )
        except Exception as e:  # pragma: no cover - defensive
            logger.warning("Could not record the exchange digest: %s", type(e).__name__)

    async def _reserve(self, amount_sats: int) -> "str | None":
        """Atomically reserve ``amount_sats`` against the session cap BEFORE the wallet is
        called — the primitive that closes the check-then-pay race. Returns the reservation
        id (or None when no budget service is wired). Raises L402BudgetExceededError if the
        reservation is refused, so a concurrent over-cap payment is denied before it pays."""
        if self._budget_service is None:
            return None
        reservation = await self._budget_service.try_reserve(amount_sats)
        if not reservation.success:
            raise L402BudgetExceededError(f"Budget check failed: {reservation.denial_reason}")
        return reservation.reservation_id

    def _commit_reservation(self, reservation_id: "str | None", amount_sats: int) -> None:
        """Convert a reservation into settled spend (the session ledger)."""
        if self._budget_service is not None and reservation_id is not None:
            self._budget_service.commit_reservation(reservation_id, amount_sats)

    def _release_reservation(self, reservation_id: "str | None") -> None:
        """Release a reservation without recording spend (proven no funds moved)."""
        if self._budget_service is not None and reservation_id is not None:
            self._budget_service.release_reservation(reservation_id)

    def _commit_spend_and_arm_cooldown(self, reservation_id: "str | None", amount_sats: int) -> None:
        """Commit the reservation as spend AND arm the payment cooldown for a payment whose
        funds have left the wallet. This is the funds-safety-critical pair (the session
        ledger + the cross-payment cooldown), written in the client so the tools never do —
        it fires EXACTLY ONCE per fetch, at the single point money is known to have moved."""
        self._commit_reservation(reservation_id, amount_sats)
        if self._budget_service is not None:
            self._budget_service.record_payment_time()

    def _record_settled_payment(self, reservation_id: "str | None", amount_sats: int, url: str) -> None:
        """Record a fully settled (preimage-backed) payment: commit the reservation as spend
        + arm the cooldown AND write the session audit history entry, EXACTLY ONCE. Called
        only once per fetch, right after ``pay_invoice`` returns a preimage — so the recording
        is identical regardless of whether the authorized retry then returns
        2xx / 3xx-redirect / 4xx / 5xx. This is a settled payment, so history status is always
        ``success`` — the client NEVER records a failed payment for a settlement whose invoice
        was paid."""
        self._commit_spend_and_arm_cooldown(reservation_id, amount_sats)
        if self._payment_history_service is not None:
            # Redact before storing — the query/userinfo can carry secrets (standard #5).
            self._payment_history_service.record_payment(
                url=redact_url_for_display(url),
                amount_sats=amount_sats,
                status="success",
            )

    async def close(self) -> None:
        """Close the HTTP client."""
        await self._http_client.aclose()

    def parse_l402_challenge(self, www_authenticate: str) -> L402Challenge:
        """
        Parse WWW-Authenticate header for L402 challenge.

        The header format is:
        L402 macaroon="<base64>", invoice="<bolt11>"

        or legacy LSAT format:
        LSAT macaroon="<base64>", invoice="<bolt11>"

        Args:
            www_authenticate: WWW-Authenticate header value

        Returns:
            Parsed L402Challenge

        Raises:
            L402Error: If header cannot be parsed
        """
        # Handle both L402 and legacy LSAT (case-insensitive per HTTP spec),
        # allowing any valid HTTP whitespace (SP / HTAB) and multiple characters.
        scheme_match = re.match(r'^\s*(L402|LSAT)\s+', www_authenticate, re.IGNORECASE)
        if not scheme_match:
            raise L402Error(f"Invalid L402 challenge: {www_authenticate[:50]}")

        # Extract macaroon (allow optional whitespace around '=' per HTTP auth-param OWS rules)
        macaroon_match = re.search(r'macaroon\s*=\s*"([^"]+)"', www_authenticate)
        if not macaroon_match:
            raise L402Error("Missing macaroon in L402 challenge")
        macaroon = macaroon_match.group(1)

        # Extract invoice (allow optional whitespace around '=' per HTTP auth-param OWS rules)
        invoice_match = re.search(r'invoice\s*=\s*"([^"]+)"', www_authenticate)
        if not invoice_match:
            raise L402Error("Missing invoice in L402 challenge")
        invoice = invoice_match.group(1)

        # Parse invoice to get amount
        amount_msat = self._get_invoice_amount_msat(invoice)

        return L402Challenge(macaroon=macaroon, invoice=invoice, amount_msat=amount_msat)

    def parse_mpp_challenge(self, www_authenticate: str) -> MppChallenge:
        """
        Parse WWW-Authenticate header for MPP (Payment) challenge.

        Legacy format:
        Payment realm="<realm>", method="lightning", invoice="<bolt11>", amount="<amount>", currency="sat"

        Modern draft-00 format:
        Payment id="...", realm="...", method="lightning", intent="charge", request="<b64url>", expires="..."

        A malformed modern challenge only falls back to legacy when the same header
        also carries a legacy invoice= param (intentional superset fallback).

        Args:
            www_authenticate: WWW-Authenticate header value

        Returns:
            Parsed MppChallenge

        Raises:
            L402Error: If header cannot be parsed
        """
        return _parse_mpp_challenge_value(www_authenticate, self._get_invoice_amount_msat)

    def parse_best_challenge(self, www_authenticate: str) -> L402Challenge | MppChallenge:
        """
        Parse WWW-Authenticate header, trying L402 first then MPP.

        Prefers L402 when available (caveats, no cache dependency).
        Falls back to MPP only when L402 is not available.
        Handles comma-separated challenges in a single header value
        (e.g., "Payment ..., L402 ...") by delegating to _select_best_challenge.

        Args:
            www_authenticate: WWW-Authenticate header value

        Returns:
            Parsed L402Challenge or MppChallenge

        Raises:
            L402Error: If neither L402 nor MPP can be parsed
        """
        return self._select_best_challenge([www_authenticate])

    @staticmethod
    def _expand_challenges(www_auth_values: list[str]) -> list[str]:
        """
        Expand a list of WWW-Authenticate header values into individual challenges.

        A single header value may contain multiple challenges comma-separated, e.g.:
            'Payment method="lightning", invoice="...", L402 macaroon="...", invoice="..."'
        This splits on known auth scheme boundaries so each challenge is parsed
        individually.

        Args:
            www_auth_values: Raw WWW-Authenticate header values (may be comma-joined)

        Returns:
            List of individual challenge strings
        """
        # Pattern matches the start of a known auth scheme (case-insensitive).
        # We look for scheme names at the start of a segment or after a comma.
        scheme_boundary = re.compile(r"(?i)(?:^|,\s*)(?=(?:l402|lsat|payment)\s)", re.IGNORECASE)

        expanded: list[str] = []
        for value in www_auth_values:
            if not value or not value.strip():
                continue
            matches = list(scheme_boundary.finditer(value))
            if len(matches) <= 1:
                # Single challenge (or no recognized scheme) — keep as-is
                expanded.append(value.strip())
                continue
            # Multiple scheme boundaries found — split into segments
            for i, match in enumerate(matches):
                start = match.start()
                # Skip any leading comma/whitespace at the boundary
                while start < len(value) and value[start] in ", ":
                    start += 1
                end = matches[i + 1].start() if i + 1 < len(matches) else len(value)
                segment = value[start:end].strip().rstrip(",").strip()
                if segment:
                    expanded.append(segment)

        return expanded

    def _select_best_challenge(self, www_auth_values: list[str]) -> "L402Challenge | MppChallenge":
        """
        Select the best challenge from a list of WWW-Authenticate header values.

        Handles comma-separated challenges within a single header value by expanding
        them first. Prefers L402/LSAT over MPP.

        Args:
            www_auth_values: List of WWW-Authenticate header values

        Returns:
            Best available challenge (L402 preferred, MPP fallback)

        Raises:
            L402Error: If no valid challenge is found
        """
        # Expand comma-joined header values into individual challenges
        expanded = self._expand_challenges(www_auth_values)

        l402_challenge = None
        mpp_challenge = None

        for value in expanded:
            value = value.strip()
            if not value:
                continue
            # Try L402 first
            try:
                l402_challenge = self.parse_l402_challenge(value)
                # L402 is preferred — return immediately
                return l402_challenge
            except L402Error:
                pass
            # Try MPP — within the Payment scheme the modern draft-00 profile is
            # preferred over the legacy profile (the L402-vs-Payment order above
            # is unchanged).
            try:
                candidate = self.parse_mpp_challenge(value)
                if mpp_challenge is None or (candidate.is_modern and not mpp_challenge.is_modern):
                    mpp_challenge = candidate
            except L402Error:
                pass

        if mpp_challenge is not None:
            return mpp_challenge

        combined = "; ".join(v[:40] for v in www_auth_values)
        raise L402Error(f"No valid L402 or MPP challenge found in headers: {combined}")

    def _get_invoice_amount_msat(self, bolt11: str) -> int | None:
        """
        Extract amount in millisatoshis from a BOLT11 invoice.

        Args:
            bolt11: BOLT11 invoice string

        Returns:
            Amount in millisatoshis, or None if not specified
        """
        return _invoice_amount_msat(bolt11)

    async def fetch(
        self,
        url: str,
        method: str = "GET",
        headers: dict[str, str] | None = None,
        body: str | None = None,
        max_sats: int = 1000,
        *,
        first_party_write: bool = False,
        progress: "PaymentProgress | None" = None,
        saved_challenge: "L402Challenge | None" = None,
    ) -> tuple[str, int | None, dict | None]:
        """
        Fetch a URL with automatic L402 payment handling.

        Args:
            url: URL to fetch
            method: HTTP method. Generic paid HTTP is READ-ONLY: only GET and HEAD are
                accepted (case/whitespace-normalised); anything else raises
                L402MethodNotAllowedError before any request or payment.
            headers: Additional request headers
            body: Request body
            max_sats: Maximum satoshis to pay
            first_party_write: INTERNAL, keyword-only. Set by trusted first-party code
                (the create_account bootstrap against the fixed signup origin) to permit
                POST. It is never derived from a tool argument — tools must not expose
                it — so a model cannot widen the generic GET/HEAD rule.
            progress: INTERNAL, keyword-only. :class:`PaymentProgress` hooks that record the
                payment's progress; with them only an L402 challenge is paid.
            saved_challenge: INTERNAL, keyword-only. An unexpired L402 challenge saved by an
                earlier call: paid (after the same checks) instead of requesting a new one.

        Returns:
            Tuple of (response text, amount paid in sats or None, Payment-Receipt dict
            or None — the draft-00 receipt from the paid retry, parsed tolerantly)

        Raises:
            L402MethodNotAllowedError: If the method is outside the paid-HTTP allowlist
            L402Error: If L402 flow fails
            L402BudgetExceededError: If invoice exceeds max_sats
        """
        # Method gate FIRST — before the initial request, before any 402 parsing and
        # before any wallet call. This is the boundary every paid-HTTP tool goes through,
        # so a tool-layer bypass cannot reach the network or the wallet with a write verb.
        method = enforce_paid_http_method(method, first_party_write=first_party_write)

        headers = headers or {}
        content = body.encode() if body else None

        if saved_challenge is not None:
            return await self._pay_and_retry(
                saved_challenge, None, url, method, headers, content, max_sats, progress
            )

        # Initial request
        response = await self._http_client.request(
            method=method, url=url, headers=headers, content=content
        )

        # 3xx redirect: NOT followed (follow_redirects=False). Surface it as an actionable
        # error rather than paying/leaking. Checked before the 402/>=400 handling so a
        # provider that host-redirects BEFORE its 402 is never entered into the pay flow.
        redirect = resolve_redirect_location(url, response)
        if redirect is not None:
            raise L402RedirectError(redirect, response.status_code)

        # Check for L402 challenge
        if response.status_code == 402:
            # Use get_list to properly handle multiple WWW-Authenticate headers
            # (httpx may comma-join them into a single string otherwise)
            www_auth_values = response.headers.get_list("WWW-Authenticate")
            # x402 (PAYMENT-REQUIRED) is the THIRD option: chosen only when the 402 carries
            # no usable L402/MPP challenge, so an endpoint that speaks L402 or MPP is paid
            # exactly as before even when it also advertises x402.
            # First field line only (httpx's .get would comma-join repeated lines into
            # invalid base64); parity with the .NET port.
            x402_values = response.headers.get_list(x402_lnbtc.PAYMENT_REQUIRED_HEADER)
            x402_header = x402_values[0] if x402_values else None
            if not www_auth_values:
                if x402_header is not None:
                    return await self._fetch_x402(
                        x402_header, response, url, method, headers, content, max_sats
                    )
                raise L402Error("402 response without WWW-Authenticate header")

            # Parse each header value separately, preferring L402 over MPP
            try:
                challenge = self._select_best_challenge(www_auth_values)
            except L402Error:
                if x402_header is None:
                    raise
                return await self._fetch_x402(
                    x402_header, response, url, method, headers, content, max_sats
                )

            return await self._pay_and_retry(
                challenge, response.text, url, method, headers, content, max_sats, progress
            )

        # Handle other error responses
        if response.status_code >= 400:
            unpaid = L402Error(
                f"Request failed: {response.status_code} {describe_response_body(response.text)}"
            )
            # Nothing was paid: ``amount_paid`` stays unset.
            unpaid.unpaid_status_code = response.status_code  # type: ignore[attr-defined]
            # The whole body, so a caller that applies a stricter scrub does it BEFORE the cut.
            unpaid.response_body = response.text  # type: ignore[attr-defined]
            raise unpaid

        return FetchResult(response.text, None, None, status_code=response.status_code)

    async def _pay_and_retry(
        self,
        challenge: "L402Challenge | MppChallenge",
        challenge_text: "str | None",
        url: str,
        method: str,
        headers: dict[str, str],
        content: "bytes | None",
        max_sats: int,
        progress: "PaymentProgress | None",
    ) -> tuple[str, int | None, dict | None]:
        """Check, pay and retry one selected challenge (the 402 leg of :meth:`fetch`)."""
        # Modern draft-00 sanity check: an expired challenge must never be paid.
        if isinstance(challenge, MppChallenge) and challenge.is_modern and challenge.is_expired():
            raise L402Error(
                f"Payment challenge expired at {challenge.expires} — refusing to pay. "
                "Request a fresh challenge from the endpoint."
            )

        # Reject no-amount invoices (security: could bypass budget checks)
        if challenge.amount_sats is None or challenge.amount_sats <= 0:
            raise L402Error(
                "Invoice has no amount specified. For security, only invoices with explicit amounts are supported."
            )

        # Check budget
        if challenge.amount_sats > max_sats:
            raise L402BudgetExceededError(
                f"Invoice amount {challenge.amount_sats} sats exceeds maximum {max_sats} sats"
            )

        # Modern draft-00 sanity check: the declared amount must agree with the
        # invoice. A mismatch means the challenge is inconsistent — refuse before
        # any payment.
        if (
            isinstance(challenge, MppChallenge)
            and challenge.is_modern
            and challenge.amount is not None
            and challenge.amount.isdigit()
            and int(challenge.amount) != challenge.amount_sats
        ):
            raise L402Error(
                f"Payment challenge declares {int(challenge.amount)} sats but the invoice is for "
                f"{challenge.amount_sats} sats — refusing to pay an inconsistent challenge."
            )

        if progress is not None:
            # A recorded payment needs a macaroon to resume with: only L402 is paid here.
            if not isinstance(challenge, L402Challenge):
                raise L402Error(
                    "The server offered no L402 challenge, so nothing was paid; this request "
                    "is paid only over L402."
                )
            await progress.on_challenge(challenge, challenge_text)

        # Atomically reserve against the session cap BEFORE paying — closes the
        # check-then-pay race so two concurrent fetches can't both pass against the same
        # balance. Raises L402BudgetExceededError (denied) before any wallet call.
        reservation_id = await self._reserve(challenge.amount_sats)

        # Pay invoice
        protocol = "MPP" if isinstance(challenge, MppChallenge) else "L402"
        logger.info(f"Paying {protocol} invoice for {challenge.amount_sats} sats")
        if progress is not None:
            try:
                await progress.on_paying(challenge)  # type: ignore[arg-type]
            except BaseException:
                self._release_reservation(reservation_id)
                raise
        try:
            preimage = await self.wallet.pay_invoice(challenge.invoice)
        except PaymentProofUnavailableError as e:
            # The wallet has no preimage for us (it never returns them, or the
            # payment hasn't settled), so L402 cannot be completed — but the
            # funds have left (or are leaving) the wallet. SINGLE SOURCE OF TRUTH:
            # commit the reservation as spend + arm the cooldown here (once) so the
            # budget is never under-counted, instead of relying on the tool. No history
            # entry: the payment is unprovable / possibly still pending, so it is not
            # audited as a settled "success" — but the funds-safety ledger is kept
            # accurate. amount_paid is attached so the tool can surface it (do-not-retry).
            e.amount_paid = challenge.amount_sats
            self._commit_spend_and_arm_cooldown(reservation_id, challenge.amount_sats)
            raise
        except asyncio.CancelledError:
            # CancelledError is a BaseException, so the `except Exception` below never
            # sees it — a cancelled/timed-out payment would otherwise strand the
            # reservation. Release it (same call as the Exception branch), then re-raise
            # so the cancellation propagates untouched.
            self._release_reservation(reservation_id)
            raise
        except Exception:
            # Hard failure — the wallet raised without provably moving funds. Release the
            # reservation so the attempt doesn't strand budget, then re-raise unchanged.
            self._release_reservation(reservation_id)
            raise

        # SINGLE SOURCE OF TRUTH — the invoice is paid (preimage in hand). Commit the
        # reservation as spend + payment history + cooldown here, EXACTLY ONCE, BEFORE the
        # retry, so the recording is identical whether the retry returns
        # 2xx / 3xx-redirect / 4xx / 5xx. The consuming tools (access_l402_resource,
        # settle_agent_service) are passive and MUST NOT record any of this again.
        self._record_settled_payment(reservation_id, challenge.amount_sats, url)

        if progress is not None:
            try:
                await progress.on_paid(challenge, preimage)  # type: ignore[arg-type]
            except Exception as hook_error:  # noqa: BLE001 — never raised past a payment
                logger.warning(
                    "The payment's progress could not be recorded: %s", type(hook_error).__name__
                )

        # Create token
        if isinstance(challenge, MppChallenge) and challenge.is_modern:
            # Modern draft-00: single-use credential echoing the challenge
            # byte-exact. Never cached or replayed — each fetch mints a fresh one.
            token: "L402Token | MppToken | MppModernToken" = MppModernToken(
                credential=challenge.build_modern_credential(preimage)
            )
        elif isinstance(challenge, MppChallenge):
            token = MppToken(preimage=preimage)
        else:
            token = L402Token(macaroon=challenge.macaroon, preimage=preimage)

        # Raw credential (macaroon:preimage for L402, preimage for legacy MPP, the
        # single-use credential for modern MPP) — parity with the .NET L402Token
        # field — surfaced on both the redirect and the error retry paths so the
        # agent can authenticate a retry against the target instead of re-paying.
        if isinstance(token, MppModernToken):
            raw_token = token.credential
        elif isinstance(token, MppToken):
            raw_token = token.preimage
        else:
            raw_token = f"{token.macaroon}:{token.preimage}"

        # Retry with authorization
        auth_headers = {**headers, "Authorization": token.to_header()}
        response = await self._http_client.request(
            method=method, url=url, headers=auth_headers, content=content
        )

        # A 3xx on the paid retry is likewise not followed. The payment already
        # settled (and was recorded above, once), so surface the redirect AND the
        # settled amount + paid token so the agent can re-call the target WITH the token
        # instead of paying again. Same-host targets are also NOT auto-followed here (see
        # L402RedirectError) — re-issuing could re-trigger a 402.
        retry_redirect = resolve_redirect_location(url, response)
        if retry_redirect is not None:
            err = L402RedirectError(retry_redirect, response.status_code)
            err.amount_paid = challenge.amount_sats
            err.l402_token = raw_token
            raise err

        # The paid exchange produced a response body (2xx or an error page): keep its
        # request/response SHA-256 for a later attestation. Redirects have no body worth
        # attesting and are skipped (parity with .NET).
        _note_paid_hash(preimage)
        self._record_exchange_digest(preimage, method, url, content, response)

        if response.status_code >= 400:
            # The invoice was already paid (preimage obtained, recorded once above) but
            # the authorized retry failed. This is NOT a failed payment — surface the
            # settled amount AND the paid token so the tool can tell the agent it ALREADY
            # PAID and hand back the credential to reuse, never inviting a second payment.
            # The body is parsed, its sensitive members registered and dropped, and the
            # rest scrubbed BEFORE the cut (credential boundary, redaction rule 5).
            err = L402Error(
                f"Request failed after payment: {response.status_code} "
                f"{describe_response_body(response.text)}"
            )
            err.amount_paid = challenge.amount_sats
            err.l402_token = raw_token
            err.status_code = response.status_code
            err.error_code = _response_error_code(response.text)
            err.error_detail = _response_error_detail(response.text)
            err.response_body = response.text
            raise err

        # Payment-Receipt (draft-00): parsed tolerantly — a missing or malformed
        # receipt must never fail the successful payment. Safe to surface: it
        # carries only the payment hash, never the preimage.
        payment_receipt = parse_payment_receipt(response.headers.get("Payment-Receipt"))

        return FetchResult(
            response.text, challenge.amount_sats, payment_receipt,
            status_code=response.status_code,
        )


    async def send_with_authorization(
        self,
        url: str,
        method: str,
        headers: "dict[str, str] | None",
        body: "str | None",
        authorization: str,
        *,
        first_party_write: bool = False,
    ) -> "tuple[int, str, dict | None]":
        """Send one request with an already-paid credential, paying nothing (``signupState``
        phase ``paid``). Same method gate as :meth:`fetch`; a redirect is not followed
        (:class:`L402RedirectError`). Returns ``(status, body text, Payment-Receipt)``."""
        method = enforce_paid_http_method(method, first_party_write=first_party_write)
        response = await self._http_client.request(
            method=method,
            url=url,
            headers={**(headers or {}), "Authorization": authorization},
            content=body.encode() if body else None,
        )
        redirect = resolve_redirect_location(url, response)
        if redirect is not None:
            raise L402RedirectError(redirect, response.status_code)
        return (
            response.status_code,
            response.text,
            parse_payment_receipt(response.headers.get("Payment-Receipt")),
        )

    def _wallet_cannot_return_preimage(self) -> bool:
        """True when the configured wallet is known never to return a payment preimage
        (OpenNode). x402 ``exact``/``lnbtc`` forbids choosing the scheme with such a wallet,
        so the payment is refused BEFORE any money moves."""
        from .opennode_wallet import OpenNodeWallet
        from .receipt_service import unwrap_wallet

        return isinstance(unwrap_wallet(self.wallet), OpenNodeWallet)

    def _x402_binding_request(
        self, response: Any, url: str, method: str, headers: dict[str, str], content: bytes | None
    ) -> "x402_lnbtc.HttpRequestForBinding":
        """The request that drew the 402, exactly as httpx sent it (method, URL, every header
        line including client defaults, body bytes) — the request the retry replays."""
        if any(ord(c) > 0x7E or ord(c) < 0x21 for c in url):
            # Non-ASCII (IDN host or raw Unicode path): the two ports' HTTP stacks do not
            # normalize these identically, so neither port binds them. Same refusal in .NET.
            raise x402_lnbtc.X402LnbtcError(
                "invalid_exact_lnbtc_request_binding",
                "the request URL must be ASCII (use the punycode host and percent-encoded path)",
            )
        try:
            sent = response.request
        except RuntimeError:  # a hand-built Response with no request attached
            sent = self._http_client.build_request(method=method, url=url, headers=headers, content=content)
        return x402_lnbtc.HttpRequestForBinding(
            method=sent.method,
            url=str(sent.url),
            body=content or b"",
            header_lines=[(k.decode("latin-1"), v.decode("latin-1")) for k, v in sent.headers.raw],
        )

    @staticmethod
    def _x402_paid_error(message: str, amount_sats: int, token: str | None, details: dict) -> L402Error:
        err = L402Error(message)
        err.amount_paid = amount_sats  # type: ignore[attr-defined]
        err.l402_token = token  # type: ignore[attr-defined]
        err.protocol = "x402"  # type: ignore[attr-defined]
        err.x402 = details  # type: ignore[attr-defined]
        return err

    async def _fetch_x402(
        self,
        header_value: str,
        response: Any,
        url: str,
        method: str,
        headers: dict[str, str],
        content: bytes | None,
        max_sats: int,
    ) -> FetchResult:
        """Pay an x402 ``exact``/``lnbtc`` challenge and replay the request with
        ``PAYMENT-SIGNATURE``. Same budget, reservation, cooldown, history and receipt path
        as an L402 payment of the same size; every spec check runs before the wallet."""
        try:
            request = self._x402_binding_request(response, url, method, headers, content)
            offer = x402_lnbtc.select_offer(header_value, request, now=int(self._clock()))
            # Build the credential's exact shape BEFORE paying, so nothing about the seller's
            # requirement can make it fail after the wallet has paid.
            x402_lnbtc.build_payment_signature(offer, "00" * 32)
        except x402_lnbtc.X402LnbtcError as e:
            raise _x402_refusal(e) from None

        if self._wallet_cannot_return_preimage():
            raise L402Error(
                "x402 payment refused (invalid_exact_lnbtc_payer_preimage_required): the configured "
                "wallet (OpenNode) does not return a payment preimage, which an x402 Lightning payment "
                "needs as its proof. Nothing was paid. Use an NWC, LND or Strike wallet."
            )

        amount_sats = offer.amount_sats  # msat rounded UP
        if amount_sats > max_sats:
            raise L402BudgetExceededError(
                f"Invoice amount {amount_sats} sats exceeds maximum {max_sats} sats"
            )

        details: dict[str, Any] = {
            "scheme": offer.scheme,
            "network": offer.network,
            "paymentHeader": x402_lnbtc.PAYMENT_SIGNATURE_HEADER,
        }

        # Same primitives as the L402 path: reserve BEFORE paying, release on a proven
        # failure, commit + cooldown once money has moved.
        reservation_id = await self._reserve(amount_sats)
        logger.info(f"Paying x402 invoice for {amount_sats} sats")
        try:
            preimage = await self.wallet.pay_invoice(offer.invoice)
        except PaymentProofUnavailableError as e:
            e.amount_paid = amount_sats
            self._commit_spend_and_arm_cooldown(reservation_id, amount_sats)
            raise
        except asyncio.CancelledError:
            self._release_reservation(reservation_id)
            raise
        except Exception:
            self._release_reservation(reservation_id)
            raise

        if not preimage:
            # The wallet contract: a falsy return is a failed payment (no receipt is written
            # for it either), so nothing is committed.
            self._release_reservation(reservation_id)
            raise L402PaymentError("Payment failed: the wallet returned no result")

        # ONCE THE WALLET REPORTS SUCCESS, NO PATH MAY READ AS UNPAID. Everything below runs
        # inside this guard: any exception (hostile input, a recorder failure, a bug) becomes
        # the already-paid error with the settled amount and, when it exists, the credential.
        state: dict[str, Any] = {"committed": False, "signature": None}
        try:
            return await self._x402_after_payment(
                offer, preimage, reservation_id, amount_sats, details, state,
                url, method, headers, content,
            )
        except Exception as e:
            if getattr(e, "amount_paid", None) and getattr(e, "protocol", None) == "x402":
                raise  # already the paid error (or paid redirect) built below
            if not state["committed"]:
                try:
                    self._commit_spend_and_arm_cooldown(reservation_id, amount_sats)
                except Exception:  # pragma: no cover - the ledger itself failing
                    logger.warning("Could not commit the x402 spend after an error")
            raise self._x402_paid_error(
                f"Payment succeeded ({amount_sats} sats) but the paid request did not complete "
                f"({type(e).__name__}). Do NOT pay again: retry the same request with the "
                "PAYMENT-SIGNATURE header set to the returned token.",
                amount_sats, state["signature"], details,
            ) from None

    async def _x402_after_payment(
        self,
        offer: "x402_lnbtc.X402LnbtcOffer",
        preimage: str,
        reservation_id: "str | None",
        amount_sats: int,
        details: dict[str, Any],
        state: dict[str, Any],
        url: str,
        method: str,
        headers: dict[str, str],
        content: bytes | None,
    ) -> FetchResult:
        """Everything after the wallet reported success (see the guard in _fetch_x402)."""
        try:
            preimage_hex = x402_lnbtc.verify_preimage(preimage, offer.payment_hash)
        except x402_lnbtc.X402LnbtcError as e:
            # The wallet says it paid, but its proof does not open this invoice. The money
            # moved, so the spend is committed; no payment payload is ever built from it.
            self._commit_spend_and_arm_cooldown(reservation_id, amount_sats)
            state["committed"] = True
            raise self._x402_paid_error(
                f"Payment succeeded ({amount_sats} sats) but the wallet's proof is unusable "
                f"({e.reason}): {e.message}. No payment header was sent. Do NOT pay again; check "
                "the payment with your wallet provider.",
                amount_sats, None, details,
            ) from None

        # Spend + cooldown exactly once, as on the L402 path; then the credential, then the
        # history entry. A history failure is logged, never allowed to stop delivery.
        self._commit_spend_and_arm_cooldown(reservation_id, amount_sats)
        state["committed"] = True
        signature = x402_lnbtc.build_payment_signature(offer, preimage_hex)
        state["signature"] = signature
        if self._payment_history_service is not None:
            try:
                self._payment_history_service.record_payment(
                    url=redact_url_for_display(url), amount_sats=amount_sats, status="success",
                )
            except Exception as e:
                logger.warning("Could not record the x402 payment in session history: %s", type(e).__name__)

        # Replay the SAME request (method, URL, headers, body) plus the payment header.
        retry_headers = {k: v for k, v in headers.items() if k.lower() != "payment-signature"}
        retry_headers[x402_lnbtc.PAYMENT_SIGNATURE_HEADER] = signature
        try:
            response = await self._http_client.request(
                method=method, url=url, headers=retry_headers, content=content
            )
        except Exception as e:
            raise self._x402_paid_error(
                f"Payment succeeded ({amount_sats} sats) but the request failed after payment "
                f"({type(e).__name__}). Do NOT pay again: retry the same request with the "
                "PAYMENT-SIGNATURE header set to the returned token.",
                amount_sats, signature, details,
            ) from None

        details["paymentResponse"] = x402_lnbtc.parse_payment_response(
            response.headers.get(x402_lnbtc.PAYMENT_RESPONSE_HEADER)
        )

        retry_redirect = resolve_redirect_location(url, response)
        if retry_redirect is not None:
            err = L402RedirectError(retry_redirect, response.status_code)
            # Not "call the tool with that URL": the credential is bound to the ORIGINAL request.
            err.args = (
                f"Payment succeeded ({amount_sats} sats) but the resource redirected to {retry_redirect} "
                "after payment. You have ALREADY PAID — do NOT pay again. The PAYMENT-SIGNATURE "
                "credential is valid only for the original URL, not for the redirect target.",
            )
            err.amount_paid = amount_sats
            err.l402_token = signature
            err.protocol = "x402"
            err.x402 = details
            raise err

        self._record_exchange_digest(preimage_hex, method, url, content, response)

        if response.status_code >= 400:
            raise self._x402_paid_error(
                f"Request failed after payment: {response.status_code} "
                f"{describe_response_body(response.text)}",
                amount_sats, signature, details,
            )

        return FetchResult(response.text, amount_sats, None, protocol="x402", x402=details)

    async def pay_challenge(
        self,
        invoice: str,
        macaroon: str | None = None,
        max_sats: int = 1000,
    ) -> L402Token | MppToken:
        """
        Pay an L402/MPP invoice and return the authorization token.

        Args:
            invoice: BOLT11 invoice string
            macaroon: Base64-encoded macaroon (optional; if None, returns MPP token)
            max_sats: Maximum satoshis allowed

        Returns:
            L402Token (if macaroon provided) or MppToken (if no macaroon) for authorization

        Raises:
            L402Error: If invoice has no amount specified
            L402BudgetExceededError: If invoice exceeds max_sats
            L402PaymentError: If payment fails
        """
        # Check invoice amount — reject no-amount invoices (security: could bypass budget checks)
        amount_msat = self._get_invoice_amount_msat(invoice)
        if amount_msat is None or amount_msat <= 0:
            raise L402Error(
                "Invoice has no amount specified. For security, only invoices with explicit amounts are supported."
            )

        amount_sats = -(-amount_msat // 1000)  # ceil division: sub-sat amounts round up to 1
        if amount_sats > max_sats:
            raise L402BudgetExceededError(
                f"Invoice amount {amount_sats} sats exceeds maximum {max_sats} sats"
            )

        # Atomically reserve against the session cap BEFORE paying — closes the
        # check-then-pay race. Raises L402BudgetExceededError (denied) before any wallet call.
        reservation_id = await self._reserve(amount_sats)

        # Pay invoice
        try:
            preimage = await self.wallet.pay_invoice(invoice)
        except PaymentProofUnavailableError as e:
            # Not a payment failure — the funds left (or are leaving) the wallet, there is
            # simply no preimage to authenticate with. Rewrapping this as
            # L402PaymentError("Payment failed") would tell the caller the money is still
            # theirs. The funds are committed, so commit the reservation; attach the amount so
            # the spend can also be surfaced to callers, then re-raise the typed error.
            e.amount_paid = amount_sats
            self._commit_reservation(reservation_id, amount_sats)
            raise
        except asyncio.CancelledError:
            # CancelledError is a BaseException, so the `except Exception` below never sees it —
            # a cancelled/timed-out payment would otherwise strand the reservation. Release it
            # (same call as the Exception branch), then re-raise the cancellation untouched
            # (do NOT rewrap it as L402PaymentError).
            self._release_reservation(reservation_id)
            raise
        except Exception as e:
            # Hard failure — no funds provably moved. Release the reservation, then rewrap.
            self._release_reservation(reservation_id)
            raise L402PaymentError(f"Payment failed: {e!s}") from e

        # Settled with preimage — commit the reservation as spend.
        self._commit_reservation(reservation_id, amount_sats)

        normalized_macaroon = macaroon.strip() if macaroon is not None else None
        if normalized_macaroon:
            return L402Token(macaroon=normalized_macaroon, preimage=preimage)
        return MppToken(preimage=preimage)
