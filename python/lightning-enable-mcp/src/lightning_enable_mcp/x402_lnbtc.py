"""
x402 ``exact`` scheme on Bitcoin Lightning (``lnbtc``) — buyer side.

Spec: https://github.com/x402-foundation/x402/blob/main/specs/schemes/exact/scheme_exact_lnbtc.md
(protocol version 2, HTTP transport). The seller's 402 carries a base64 JSON
``PAYMENT-REQUIRED`` header whose ``accepts[]`` may offer ``exact`` on
``lnbtc:000000000019d6689c085ae165831e93``. The client pays the fresh BOLT11 invoice in
``extra.invoice`` and retries the same request with a base64 JSON ``PAYMENT-SIGNATURE``
header carrying ``{x402Version: 2, accepted: <the requirement, unmodified>, payload: {preimage}}``.

Everything here runs BEFORE any payment and moves no money:

- ``select_offer`` decodes the challenge, picks the Lightning option and performs every
  client check of the spec's "Client Payment Construction" section: strict BOLT11 decode,
  exact msat amount, currency prefix, expiry == ``maxTimeoutSeconds``, creation time and
  expiry against the local clock, signer == ``payTo`` (``n`` field or key recovery), and the
  request binding: the invoice's description hash and ``extra.requestHash`` must both equal
  the SHA-256 of the JCS binding object this client builds ITSELF from the request it sends.
- ``verify_preimage`` / ``build_payment_signature`` run after the wallet returns.

The ``.NET`` port mirrors this module (``Services/X402/``); both run the shared vectors in
``shared/x402-exact-lnbtc-vectors.json``. Error reasons are the spec's stable strings.

Security: nothing here logs. Error messages never include the invoice, a preimage, or a
request header value.
"""

from __future__ import annotations

import base64
import binascii
import hashlib
import json
import math
import re
from dataclasses import dataclass, field
from typing import Any

# --------------------------------------------------------------------------------------
# Constants
# --------------------------------------------------------------------------------------

X402_VERSION = 2
SCHEME_EXACT = "exact"
ASSET_BTC = "BTC"
PAYMENT_REQUIRED_HEADER = "PAYMENT-REQUIRED"
PAYMENT_SIGNATURE_HEADER = "PAYMENT-SIGNATURE"
PAYMENT_RESPONSE_HEADER = "PAYMENT-RESPONSE"

LNBTC_MAINNET = "lnbtc:000000000019d6689c085ae165831e93"
LNBTC_TESTNET = "lnbtc:000000000933ea01ad0ee984209779ba"
LNBTC_NAMESPACE = "lnbtc:"

# Networks this client pays on, mapped to their BOLT11 currency prefix. Testnet is defined
# by the spec, but this server has no notion of a test network (the wallet decides), so a
# testnet offer is refused as unsupported rather than handed to a mainnet wallet.
SUPPORTED_NETWORKS: dict[str, str] = {LNBTC_MAINNET: "bc"}

PROFILE_HTTP = "http:1"
PROFILE_MCP = "mcp:1"
DOMAIN_PREFIX = "x402:exact:lnbtc:bolt11:"

DEFAULT_CLOCK_SKEW_SECONDS = 60

# Bound headers this client refuses BEFORE paying, because it cannot guarantee the paid retry
# carries the value it hashed: cookies (the client keeps a cookie jar for L402/MPP, and a 402
# may set a cookie that the retry then sends) and hop-by-hop / transport-managed fields. Same
# list in the .NET port.
UNREPRODUCIBLE_BOUND_HEADERS = frozenset({
    "cookie", "connection", "keep-alive", "proxy-authorization", "proxy-connection",
    "te", "trailer", "transfer-encoding", "upgrade", "expect",
    # Distributed-tracing headers some HTTP stacks add per request (the .NET handler does).
    "traceparent", "tracestate", "baggage", "request-id",
})
DEFAULT_INVOICE_EXPIRY_SECONDS = 3600  # BOLT11 default when there is no x field

# 21M BTC in msat — anything above is not a real amount.
MAX_MSAT = 21_000_000 * 100_000_000 * 1000

# JCS works on IEEE-754 doubles; integers outside the exactly representable range are
# refused (the spec's open "mcp-integer-range" question: this client picks "reject").
MAX_SAFE_INTEGER = 2**53 - 1


# --------------------------------------------------------------------------------------
# Errors
# --------------------------------------------------------------------------------------


class X402LnbtcError(Exception):
    """A pre-payment refusal (or a post-payment proof check) with the spec's stable reason.

    ``reason`` is one of the spec's error-vocabulary strings (for example
    ``invalid_exact_lnbtc_request_mismatch``); ``str(error)`` is a human-readable message
    that never contains the invoice, a preimage, or a header value.
    """

    def __init__(self, reason: str, message: str) -> None:
        super().__init__(message)
        self.reason = reason
        self.message = message


class X402NoLightningOptionError(X402LnbtcError):
    """The challenge is valid x402 but offers no ``lnbtc`` option at all."""


def _fail(reason: str, message: str) -> X402LnbtcError:
    return X402LnbtcError(reason, message)


# --------------------------------------------------------------------------------------
# JSON parsing (duplicate members refused) and JCS (RFC 8785)
# --------------------------------------------------------------------------------------


class _DuplicateKeyError(ValueError):
    pass


def _no_duplicates(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise _DuplicateKeyError(f"duplicate object member {key!r}")
        result[key] = value
    return result


# Caps shared with the .NET port: header text length and JSON nesting depth.
MAX_PAYMENT_REQUIRED_LENGTH = 65536
MAX_PAYMENT_RESPONSE_LENGTH = 16384
MAX_JSON_DEPTH = 64


def _exceeds_depth(text: str, max_depth: int) -> bool:
    """True when the JSON text nests arrays/objects deeper than ``max_depth`` (strings are
    skipped). Checked BEFORE parsing so a hostile document cannot exhaust the recursion
    limit of the stdlib parser."""
    depth = 0
    in_string = False
    escaped = False
    for ch in text:
        if in_string:
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                in_string = False
        elif ch == '"':
            in_string = True
        elif ch in "[{":
            depth += 1
            if depth > max_depth:
                return True
        elif ch in "]}":
            depth -= 1
    return False


def parse_json_strict(text: str, max_depth: int = MAX_JSON_DEPTH) -> Any:
    """Parse JSON, refusing duplicate object members (outside the JCS data model, and a
    classic parser-differential trick), the non-standard NaN/Infinity literals, and nesting
    deeper than ``max_depth``. Every failure is a ValueError."""

    def _reject_constant(name: str) -> Any:
        raise ValueError(f"non-standard JSON literal {name}")

    def _finite_float(literal: str) -> float:
        value = float(literal)
        if math.isinf(value) or math.isnan(value):  # e.g. 1e400: valid JSON, not a double
            raise ValueError("a number is outside the IEEE-754 double range")
        return value

    if _exceeds_depth(text, max_depth):
        raise ValueError("JSON nesting is too deep")
    try:
        return json.loads(
            text, object_pairs_hook=_no_duplicates, parse_constant=_reject_constant, parse_float=_finite_float
        )
    except RecursionError as e:  # defence in depth; the depth pre-check should prevent it
        raise ValueError("JSON nesting is too deep") from e


_JCS_ESCAPES = {
    '"': '\\"',
    "\\": "\\\\",
    "\b": "\\b",
    "\f": "\\f",
    "\n": "\\n",
    "\r": "\\r",
    "\t": "\\t",
}


def _jcs_string(value: str) -> str:
    try:
        value.encode("utf-8")
    except UnicodeEncodeError as e:  # lone surrogate
        raise ValueError("string is not valid Unicode") from e
    out = ['"']
    for ch in value:
        escaped = _JCS_ESCAPES.get(ch)
        if escaped is not None:
            out.append(escaped)
        elif ord(ch) < 0x20:
            out.append(f"\\u{ord(ch):04x}")
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


def _es_number_from_digits(negative: bool, digits: str, n: int) -> str:
    """ECMAScript Number::toString for s = digits (k = len(digits), no trailing zeros) and
    exponent n (value = 0.digits * 10^n)."""
    k = len(digits)
    sign = "-" if negative else ""
    if k <= n <= 21:
        return sign + digits + "0" * (n - k)
    if 0 < n <= 21:
        return sign + digits[:n] + "." + digits[n:]
    if -6 < n <= 0:
        return sign + "0." + "0" * (-n) + digits
    e = n - 1
    exp = f"e{'+' if e >= 0 else '-'}{abs(e)}"
    if k == 1:
        return sign + digits + exp
    return sign + digits[0] + "." + digits[1:] + exp


def _jcs_float(value: float) -> str:
    if math.isnan(value) or math.isinf(value):
        raise ValueError("NaN and Infinity are outside the JCS data model")
    if value == 0:
        return "0"  # also -0
    text = repr(value)  # shortest round-trip digits
    negative = text.startswith("-")
    if negative:
        text = text[1:]
    mantissa, _, exponent = text.partition("e")
    exp10 = int(exponent) if exponent else 0
    int_part, _, frac_part = mantissa.partition(".")
    digits = (int_part + frac_part).lstrip("0")
    # Position of the decimal point relative to the first significant digit.
    leading_zeros = len(int_part + frac_part) - len((int_part + frac_part).lstrip("0"))
    n = len(int_part) - leading_zeros + exp10
    digits = digits.rstrip("0") or "0"
    return _es_number_from_digits(negative, digits, n)


def _jcs_number(value: int | float) -> str:
    if isinstance(value, int):
        if abs(value) > MAX_SAFE_INTEGER:
            raise ValueError("integer is outside the IEEE-754 exact range")
        return str(value)
    return _jcs_float(value)


def jcs_canonicalize(value: Any) -> str:
    """RFC 8785 canonical JSON text: members sorted by UTF-16 code units, JCS string
    escaping, ECMAScript number serialization. Raises ValueError for anything outside the
    JCS data model (lone surrogates, NaN/Infinity, unsafe integers, non-JSON types)."""
    if value is None:
        return "null"
    if value is True:
        return "true"
    if value is False:
        return "false"
    if isinstance(value, str):
        return _jcs_string(value)
    if isinstance(value, (int, float)):
        return _jcs_number(value)
    if isinstance(value, (list, tuple)):
        return "[" + ",".join(jcs_canonicalize(v) for v in value) + "]"
    if isinstance(value, dict):
        for key in value:
            if not isinstance(key, str):
                raise ValueError("object member names must be strings")
        keys = sorted(value.keys(), key=lambda k: k.encode("utf-16-be", "surrogatepass"))
        return "{" + ",".join(f"{_jcs_string(k)}:{jcs_canonicalize(value[k])}" for k in keys) + "}"
    raise ValueError(f"unsupported JSON type {type(value).__name__}")


# --------------------------------------------------------------------------------------
# http:1 request binding
# --------------------------------------------------------------------------------------

_TOKEN_RE = re.compile(r"^[!#$%&'*+\-.^_`|~0-9A-Za-z]+$")
_LOWER_TOKEN_RE = re.compile(r"^[!#$%&'*+\-.^_`|~0-9a-z]+$")
_HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
_UNRESERVED_SUBDELIMS = set(
    "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~!$&'()*+,;="
)
_PATH_QUERY_CHARS = _UNRESERVED_SUBDELIMS | set(":@/?")
_SHA256_ABSENT = hashlib.sha256(b"\x00").hexdigest()


def _valid_percent_escapes(text: str) -> bool:
    i = 0
    while i < len(text):
        if text[i] == "%":
            pair = text[i + 1 : i + 3]
            if len(pair) != 2 or any(c not in "0123456789abcdefABCDEF" for c in pair):
                return False
            i += 3
        else:
            i += 1
    return True


def validate_binding_url(url: str) -> None:
    """The ``http:1`` URL rules: an absolute http/https URL in ASCII URI syntax with the
    query, no fragment, no user information, valid percent escapes and a port in 1-65535
    (port 0 is the spec's open "http-port-zero" question; this client refuses it)."""
    bad = _fail("invalid_exact_lnbtc_request_binding", "the request URL cannot be bound")
    if not isinstance(url, str) or not url:
        raise bad
    if any(ord(c) < 0x21 or ord(c) > 0x7E for c in url):
        raise _fail("invalid_exact_lnbtc_request_binding", "the request URL is not ASCII URI syntax")
    match = re.match(r"^(https?)://", url)
    if not match:
        raise _fail("invalid_exact_lnbtc_request_binding", "the request URL must be absolute http or https")
    if "#" in url:
        raise _fail("invalid_exact_lnbtc_request_binding", "the request URL must not carry a fragment")
    rest = url[match.end():]
    split = len(rest)
    for i, c in enumerate(rest):
        if c in "/?":
            split = i
            break
    authority, path_query = rest[:split], rest[split:]
    if "@" in authority:
        raise _fail("invalid_exact_lnbtc_request_binding", "the request URL must not carry user information")
    if not authority:
        raise bad
    if authority.startswith("["):
        end = authority.find("]")
        if end < 0:
            raise bad
        host, port_part = authority[1:end], authority[end + 1 :]
        if not host or any(c not in "0123456789abcdefABCDEF:.vV" for c in host):
            raise bad
    else:
        host, sep, port = authority.partition(":")
        port_part = (sep + port) if sep else ""
        if not host or any(c not in _UNRESERVED_SUBDELIMS and c != "%" for c in host):
            raise bad
    if port_part:
        if not port_part.startswith(":") or not port_part[1:].isdigit():
            raise bad
        port_value = int(port_part[1:])
        if port_value < 1 or port_value > 65535:
            raise _fail("invalid_exact_lnbtc_request_binding", "the request URL port is out of range")
    if any(c not in _PATH_QUERY_CHARS and c != "%" for c in path_query):
        raise bad
    if not _valid_percent_escapes(authority + path_query):
        raise _fail("invalid_exact_lnbtc_request_binding", "the request URL has a malformed percent escape")


def validate_bound_header_names(names: Any) -> list[str]:
    """``extra.requestBindingParams.headers``: lowercase field-name tokens in strictly
    ascending ASCII byte order, no duplicates, never ``payment-signature``."""
    if not isinstance(names, list):
        raise _fail("invalid_exact_lnbtc_request_binding", "requestBindingParams.headers must be an array")
    previous: str | None = None
    for name in names:
        if not isinstance(name, str) or not _LOWER_TOKEN_RE.fullmatch(name):
            raise _fail(
                "invalid_exact_lnbtc_request_binding",
                "bound header names must be lowercase HTTP field-name tokens",
            )
        if name == "payment-signature":
            raise _fail("invalid_exact_lnbtc_request_binding", "payment-signature must not be a bound header")
        if previous is not None and name.encode("ascii") <= previous.encode("ascii"):
            raise _fail(
                "invalid_exact_lnbtc_request_binding",
                "bound header names must be sorted and unique",
            )
        previous = name
    return list(names)


def _field_value(name: str, header_lines: list[tuple[str, str]]) -> str | None:
    """RFC 9421 section 2.1 default field value: every field line with this name (case-
    insensitive), each trimmed of leading/trailing SP/HTAB, joined with ", ". None when
    absent. Values outside visible ASCII (plus SP/HTAB) are unsupported and refused."""
    values: list[str] = []
    for line_name, line_value in header_lines:
        if line_name.lower() != name:
            continue
        for ch in line_value:
            code = ord(ch)
            if not (code == 0x09 or 0x20 <= code <= 0x7E):
                raise _fail(
                    "invalid_exact_lnbtc_request_binding",
                    f"bound header {name} has a value this client cannot bind",
                )
        values.append(line_value.strip(" \t"))
    if not values:
        return None
    return ", ".join(values)


@dataclass(frozen=True)
class HttpRequestForBinding:
    """The request exactly as it goes on the wire (and as it will be replayed)."""

    method: str
    url: str
    body: bytes = b""
    header_lines: list[tuple[str, str]] = field(default_factory=list)


def http_binding_object(request: HttpRequestForBinding, bound_headers: list[str]) -> dict[str, Any]:
    """The ``http:1`` binding object for ``request`` (validated)."""
    if not isinstance(request.method, str) or not _TOKEN_RE.fullmatch(request.method):
        raise _fail("invalid_exact_lnbtc_request_binding", "the request method is not an HTTP token")
    validate_binding_url(request.url)
    names = validate_bound_header_names(bound_headers)
    headers = []
    for name in names:
        value = _field_value(name, request.header_lines)
        if value is None:
            value_hash = _SHA256_ABSENT
        else:
            value_hash = hashlib.sha256(b"\x01" + value.encode("ascii")).hexdigest()
        headers.append({"name": name, "valueHash": value_hash})
    return {
        "domain": DOMAIN_PREFIX + PROFILE_HTTP,
        "method": request.method,
        "url": request.url,
        "bodyHash": hashlib.sha256(request.body or b"").hexdigest(),
        "headers": headers,
    }


def compute_http_request_hash(request: HttpRequestForBinding, bound_headers: list[str]) -> tuple[str, str]:
    """Returns ``(request_hash_hex, canonical_description)`` for the ``http:1`` profile."""
    canonical = jcs_canonicalize(http_binding_object(request, bound_headers))
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest(), canonical


# --------------------------------------------------------------------------------------
# Strict BOLT11 decoding with signer recovery
# --------------------------------------------------------------------------------------

_BECH32_CHARSET = "qpzry9x8gf2tvdw0s3jn54khce6mua7l"
_BECH32_GEN = (0x3B6A57B2, 0x26508E6D, 0x1EA119FA, 0x3D4233DD, 0x2A1462B3)
_MAX_INVOICE_LENGTH = 7089
_CURRENCY_PREFIXES = ("bcrt", "tbs", "bc", "tb", "sb")  # longest match first per family


def _bech32_polymod(values: list[int]) -> int:
    chk = 1
    for v in values:
        top = chk >> 25
        chk = ((chk & 0x1FFFFFF) << 5) ^ v
        for i in range(5):
            if (top >> i) & 1:
                chk ^= _BECH32_GEN[i]
    return chk


def _hrp_expand(hrp: str) -> list[int]:
    return [ord(c) >> 5 for c in hrp] + [0] + [ord(c) & 31 for c in hrp]


def _words_to_int(words: list[int]) -> int:
    value = 0
    for w in words:
        value = (value << 5) | w
    return value


def _words_to_bytes_exact(words: list[int], nbytes: int) -> bytes | None:
    """Convert 5-bit words to exactly ``nbytes`` bytes; the left-over padding bits must be
    zero (strict). None when the word count does not fit or padding is non-zero."""
    total_bits = len(words) * 5
    if total_bits < nbytes * 8 or total_bits - nbytes * 8 >= 5:
        return None
    value = _words_to_int(words)
    pad = total_bits - nbytes * 8
    if value & ((1 << pad) - 1):
        return None
    return (value >> pad).to_bytes(nbytes, "big")


def _words_to_bytes_padded(words: list[int]) -> bytes:
    """BOLT11 signing data: 5-bit words to bytes, zero-padding the final partial byte."""
    total_bits = len(words) * 5
    value = _words_to_int(words)
    pad = (-total_bits) % 8
    return (value << pad).to_bytes((total_bits + pad) // 8, "big")


def _parse_hrp_amount_msat(amount: str) -> int | None:
    if not amount:
        return None
    multiplier = amount[-1]
    if multiplier in "munp":
        digits = amount[:-1]
    else:
        digits, multiplier = amount, ""
    if not digits or not digits.isdigit() or not digits.isascii() or digits[0] == "0" or len(digits) > 25:
        return None
    value = int(digits)
    if multiplier == "":
        msat = value * 100_000_000_000
    elif multiplier == "m":
        msat = value * 100_000_000
    elif multiplier == "u":
        msat = value * 100_000
    elif multiplier == "n":
        msat = value * 100
    else:  # pico: 0.1 msat — must be a whole number of msat
        if value % 10:
            return None
        msat = value // 10
    if msat <= 0 or msat > MAX_MSAT:
        return None
    return msat


@dataclass(frozen=True)
class DecodedInvoice:
    currency: str
    amount_msat: int
    timestamp: int
    expiry: int
    payment_hash: bytes
    description_hashes: list[bytes]
    description_count: int
    payee: bytes | None  # the n field, when present
    signer: bytes  # recovered compressed public key


def decode_bolt11_strict(invoice: str) -> DecodedInvoice:
    """Strictly decode and signature-check a BOLT11 invoice. Raises X402LnbtcError with
    ``invalid_exact_lnbtc_invoice_decode_failed`` on any structural, checksum, amount or
    signature problem. Description rules are left to the caller (they have their own
    reason), so every ``d``/``h`` field is reported."""

    def bad(detail: str) -> X402LnbtcError:
        return _fail("invalid_exact_lnbtc_invoice_decode_failed", f"the invoice is not a valid BOLT11 invoice ({detail})")

    if not isinstance(invoice, str) or not invoice or len(invoice) > _MAX_INVOICE_LENGTH:
        raise bad("empty or oversized")
    if any(ord(c) < 33 or ord(c) > 126 for c in invoice):
        raise bad("invalid characters")
    if invoice.lower() != invoice and invoice.upper() != invoice:
        raise bad("mixed case")
    text = invoice.lower()
    sep = text.rfind("1")
    if sep < 1:
        raise bad("no separator")
    hrp, data_part = text[:sep], text[sep + 1 :]
    if len(data_part) < 7 + 104 + 6:
        raise bad("too short")
    words: list[int] = []
    for c in data_part:
        idx = _BECH32_CHARSET.find(c)
        if idx < 0:
            raise bad("invalid character")
        words.append(idx)
    if _bech32_polymod(_hrp_expand(hrp) + words) != 1:
        raise bad("bad checksum")
    if not hrp.startswith("ln"):
        raise bad("not a Lightning invoice")
    after_ln = hrp[2:]
    currency = next((p for p in _CURRENCY_PREFIXES if after_ln.startswith(p)), None)
    if currency is None:
        raise bad("unknown currency")
    amount_msat = _parse_hrp_amount_msat(after_ln[len(currency):])
    if amount_msat is None:
        raise bad("missing or non-integral millisatoshi amount")

    data = words[:-6]
    signature_words = data[-104:]
    body = data[:-104]
    timestamp = _words_to_int(body[:7])

    payment_hashes: list[bytes] = []
    description_hashes: list[bytes] = []
    description_count = 0
    payees: list[bytes] = []
    expiries: list[int] = []
    i = 7
    while i < len(body):
        if i + 3 > len(body):
            raise bad("truncated tagged field")
        tag = body[i]
        length = body[i + 1] * 32 + body[i + 2]
        start, end = i + 3, i + 3 + length
        if end > len(body):
            raise bad("truncated tagged field")
        field_words = body[start:end]
        if tag == 1:  # p — payment hash
            value = _words_to_bytes_exact(field_words, 32) if length == 52 else None
            if value is None:
                raise bad("malformed payment hash")
            payment_hashes.append(value)
        elif tag == 23:  # h — description hash
            value = _words_to_bytes_exact(field_words, 32) if length == 52 else None
            if value is None:
                raise bad("malformed description hash")
            description_hashes.append(value)
        elif tag == 13:  # d — inline description
            description_count += 1
        elif tag == 19:  # n — payee public key
            value = _words_to_bytes_exact(field_words, 33) if length == 53 else None
            if value is None:
                raise bad("malformed payee field")
            payees.append(value)
        elif tag == 6:  # x — expiry seconds
            if length == 0 or length > 7:
                raise bad("malformed expiry")
            expiries.append(_words_to_int(field_words))
        i = end

    if len(payment_hashes) != 1:
        raise bad("must carry exactly one payment hash")
    if len(payees) > 1 or len(expiries) > 1:
        raise bad("duplicate field")

    sig = _words_to_bytes_exact(signature_words, 65)
    if sig is None:
        raise bad("malformed signature")
    recovery_id = sig[64]
    if recovery_id > 3:
        raise bad("bad recovery id")
    message = hrp.encode("ascii") + _words_to_bytes_padded(body)
    signer = _recover_signer(sig[:64], recovery_id, hashlib.sha256(message).digest())
    if signer is None:
        raise bad("signature does not verify")
    payee = payees[0] if payees else None
    if payee is not None and payee != signer:
        raise bad("signature does not match the n field")

    return DecodedInvoice(
        currency=currency,
        amount_msat=amount_msat,
        timestamp=timestamp,
        expiry=expiries[0] if expiries else DEFAULT_INVOICE_EXPIRY_SECONDS,
        payment_hash=payment_hashes[0],
        description_hashes=description_hashes,
        description_count=description_count,
        payee=payee,
        signer=signer,
    )


def _recover_signer(compact_sig: bytes, recovery_id: int, msg_hash: bytes) -> bytes | None:
    try:
        from coincurve import PublicKey

        key = PublicKey.from_signature_and_message(
            compact_sig + bytes([recovery_id]), msg_hash, hasher=None
        )
        return key.format(compressed=True)
    except Exception:
        return None


def _is_valid_compressed_pubkey(hex_key: str) -> bool:
    if not re.fullmatch(r"0[23][0-9a-f]{64}", hex_key):
        return False
    try:
        from coincurve import PublicKey

        PublicKey(bytes.fromhex(hex_key))
        return True
    except Exception:
        return False


# --------------------------------------------------------------------------------------
# Challenge decoding and requirement validation
# --------------------------------------------------------------------------------------


def _b64decode_lenient_padding(value: str) -> bytes:
    text = value.strip()
    text += "=" * ((4 - len(text) % 4) % 4)
    return base64.b64decode(text, validate=True)


def decode_payment_required(header_value: str) -> dict[str, Any]:
    """Decode the base64 JSON ``PAYMENT-REQUIRED`` header into the PaymentRequired object
    (structure checked; version checked)."""
    return _decode_payment_required_text(header_value)[0]


def _accepts_element_texts(text: str) -> list[str]:
    """The ORIGINAL JSON text of each top-level ``accepts[]`` element, in order. A small scan
    of the top-level object (strings and values are delimited by the stdlib decoder); the
    caller has already parsed the same text strictly, so any surprise here is a ValueError."""
    decoder = json.JSONDecoder()
    n = len(text)

    def skip(i: int) -> int:
        while i < n and text[i] in " \t\n\r":
            i += 1
        return i

    i = skip(0)
    if i >= n or text[i] != "{":
        raise ValueError("not an object")
    i += 1
    while True:
        i = skip(i)
        if i >= n or text[i] != '"':
            raise ValueError("no accepts member")
        key, i = json.decoder.scanstring(text, i + 1)
        i = skip(i)
        if i >= n or text[i] != ":":
            raise ValueError("malformed member")
        i = skip(i + 1)
        if key == "accepts":
            if i >= n or text[i] != "[":
                raise ValueError("accepts is not an array")
            i = skip(i + 1)
            elements: list[str] = []
            if i < n and text[i] == "]":
                return elements
            while True:
                _, end = decoder.raw_decode(text, i)
                elements.append(text[i:end])
                i = skip(end)
                if i < n and text[i] == ",":
                    i = skip(i + 1)
                    continue
                if i < n and text[i] == "]":
                    return elements
                raise ValueError("malformed accepts array")
        _, i = decoder.raw_decode(text, i)
        i = skip(i)
        if i < n and text[i] == ",":
            i += 1
            continue
        raise ValueError("malformed object")


def _decode_payment_required_text(header_value: str) -> tuple[dict[str, Any], str]:
    if not isinstance(header_value, str) or len(header_value) > MAX_PAYMENT_REQUIRED_LENGTH:
        raise _fail("invalid_payment_required", "the PAYMENT-REQUIRED header is missing or too large")
    try:
        raw = _b64decode_lenient_padding(header_value)
        text = raw.decode("utf-8")
        document = parse_json_strict(text)
    except (ValueError, binascii.Error, UnicodeDecodeError) as e:
        raise _fail(
            "invalid_payment_required",
            "the PAYMENT-REQUIRED header is not base64-encoded JSON",
        ) from e
    if not isinstance(document, dict):
        raise _fail("invalid_payment_required", "the PAYMENT-REQUIRED header is not a JSON object")
    version = document.get("x402Version")
    if type(version) is not int or version != X402_VERSION:
        raise _fail(
            "unsupported_x402_version",
            f"unsupported x402Version {version!r}: this client speaks x402 version {X402_VERSION} only",
        )
    accepts = document.get("accepts")
    if not isinstance(accepts, list) or not accepts:
        raise _fail("invalid_payment_required", "the PAYMENT-REQUIRED header lists no payment options")
    return document, text


@dataclass(frozen=True)
class X402LnbtcOffer:
    """A Lightning payment requirement that passed every pre-payment check."""

    requirement: dict[str, Any]  # unmodified — echoed as PaymentPayload.accepted
    network: str
    scheme: str
    invoice: str = field(repr=False)
    amount_msat: int
    payment_hash: str  # lowercase hex
    pay_to: str
    request_hash: str
    # The requirement serialized ONCE, before any payment, as the exact text echoed in
    # PaymentPayload.accepted (ASCII-only JSON: a lone surrogate the seller sent is echoed as
    # the same \uXXXX escape, so encoding can never fail after the wallet has paid).
    requirement_json: str = ""

    @property
    def amount_sats(self) -> int:
        """Budget amount: whole sats, rounded UP so every budget check is at or above what
        the wallet pays."""
        return -(-self.amount_msat // 1000)


def _validate_requirement(
    requirement: Any,
    resource_url: Any,
    request: HttpRequestForBinding,
    now: int,
    skew: int,
    requirement_text: str | None = None,
) -> X402LnbtcOffer:
    if not isinstance(requirement, dict):
        raise _fail("invalid_payment_required", "a payment option is not a JSON object")
    r = requirement

    # 1. Core fields.
    if r.get("scheme") != SCHEME_EXACT:
        raise _fail("unsupported_scheme", f"Lightning option uses scheme {r.get('scheme')!r}; only 'exact' is supported")
    network = r.get("network")
    if network not in SUPPORTED_NETWORKS:
        detail = "Bitcoin testnet is not supported by this client" if network == LNBTC_TESTNET else f"network {network!r} is not supported"
        raise _fail("unsupported_network", f"{detail}; only Lightning mainnet ({LNBTC_MAINNET}) is paid")
    if r.get("asset") != ASSET_BTC:
        raise _fail("invalid_exact_lnbtc_asset", f"asset must be 'BTC', got {r.get('asset')!r}")
    amount = r.get("amount")
    if not isinstance(amount, str) or len(amount) > 19 or not re.fullmatch(r"[1-9][0-9]*", amount) or int(amount) > MAX_MSAT:
        raise _fail("invalid_exact_lnbtc_amount", "amount must be a positive integer number of millisatoshis as a decimal string")
    max_timeout = r.get("maxTimeoutSeconds")
    if type(max_timeout) is not int or max_timeout <= 0:
        raise _fail("invalid_exact_lnbtc_max_timeout", "maxTimeoutSeconds must be a positive integer")
    pay_to = r.get("payTo")
    if not isinstance(pay_to, str) or not _is_valid_compressed_pubkey(pay_to):
        raise _fail("invalid_exact_lnbtc_pay_to_malformed", "payTo must be a compressed secp256k1 public key in lowercase hex")

    # 2. Flow, transfer method, invoice.
    extra = r.get("extra")
    if not isinstance(extra, dict):
        extra = {}
    if extra.get("paymentFlow") != "upfront":
        raise _fail("invalid_exact_lnbtc_payment_flow", "extra.paymentFlow must be 'upfront'")
    if "assetTransferMethod" in extra and extra.get("assetTransferMethod") != "bolt11":
        raise _fail("invalid_exact_lnbtc_asset_transfer_method", "extra.assetTransferMethod must be 'bolt11' when present")
    invoice = extra.get("invoice")
    if not isinstance(invoice, str) or not invoice:
        raise _fail("invalid_exact_lnbtc_invoice_missing", "extra.invoice is missing")

    # 4. Request binding — computed by THIS client from the request it sends.
    profile = extra.get("requestBindingProfile")
    if profile == PROFILE_MCP:
        raise _fail(
            "invalid_exact_lnbtc_request_mismatch",
            "the challenge binds an MCP tool call (mcp:1) but this is an HTTP request; refusing (no fallback between profiles)",
        )
    if profile != PROFILE_HTTP:
        raise _fail(
            "invalid_exact_lnbtc_request_binding",
            f"missing or unsupported requestBindingProfile {profile!r}; only http:1 is supported for HTTP",
        )
    request_hash = extra.get("requestHash")
    if not isinstance(request_hash, str) or not _HEX64_RE.fullmatch(request_hash):
        raise _fail("invalid_exact_lnbtc_request_binding", "extra.requestHash must be 64 lowercase hex characters")
    params = extra.get("requestBindingParams")
    if not isinstance(params, dict) or set(params.keys()) != {"headers"}:
        raise _fail("invalid_exact_lnbtc_request_binding", "requestBindingParams must contain exactly 'headers'")
    bound_headers = validate_bound_header_names(params["headers"])
    unreproducible = [h for h in bound_headers if h in UNREPRODUCIBLE_BOUND_HEADERS]
    if unreproducible:
        raise _fail(
            "invalid_exact_lnbtc_request_binding",
            f"the challenge binds the header(s) {', '.join(unreproducible)}, whose value on the paid "
            "retry this client cannot guarantee (cookies can be set by the 402 itself; the others "
            "are managed by the HTTP stack)",
        )
    computed_hash, _ = compute_http_request_hash(request, bound_headers)
    if resource_url != request.url:
        raise _fail(
            "invalid_exact_lnbtc_request_mismatch",
            "PaymentRequired.resource.url does not equal the URL of this request",
        )
    if computed_hash != request_hash:
        raise _fail(
            "invalid_exact_lnbtc_request_mismatch",
            "extra.requestHash does not match the request this client is sending",
        )

    # 3./4./5.-9. Invoice.
    decoded = decode_bolt11_strict(invoice)
    if len(decoded.description_hashes) != 1 or decoded.description_count:
        raise _fail(
            "invalid_exact_lnbtc_invoice_description",
            "the invoice must carry exactly one description hash and no inline description",
        )
    if decoded.description_hashes[0].hex() != computed_hash:
        raise _fail(
            "invalid_exact_lnbtc_invoice_request_mismatch",
            "the invoice's signed description hash does not commit to this request",
        )
    pay_to_bytes = bytes.fromhex(pay_to)
    if (decoded.payee is not None and decoded.payee != pay_to_bytes) or decoded.signer != pay_to_bytes:
        raise _fail("invalid_exact_lnbtc_invoice_payee_mismatch", "the invoice is not signed by payTo")
    if decoded.currency != SUPPORTED_NETWORKS[network]:
        raise _fail("invalid_exact_lnbtc_invoice_currency_mismatch", "the invoice currency does not match the network")
    if decoded.amount_msat != int(amount):
        raise _fail(
            "invalid_exact_lnbtc_invoice_amount_mismatch",
            f"the invoice is for {decoded.amount_msat} msat but the requirement quotes {amount} msat",
        )
    if decoded.expiry != max_timeout:
        raise _fail(
            "invalid_exact_lnbtc_invoice_expiry_mismatch",
            f"the invoice expiry ({decoded.expiry}s) does not equal maxTimeoutSeconds ({max_timeout}s)",
        )
    if decoded.timestamp > now + skew:
        raise _fail("invalid_exact_lnbtc_invoice_created_in_future", "the invoice was created in the future")
    # Open question "client-expiry-boundary": this client treats the invoice as expired once
    # now >= created + expiry (never pays at the last second).
    if now >= decoded.timestamp + decoded.expiry:
        raise _fail("invalid_exact_lnbtc_invoice_expired", "the invoice has expired")

    return X402LnbtcOffer(
        requirement=requirement,
        network=network,
        scheme=SCHEME_EXACT,
        invoice=invoice,
        amount_msat=decoded.amount_msat,
        payment_hash=decoded.payment_hash.hex(),
        pay_to=pay_to,
        request_hash=computed_hash,
        requirement_json=(
            requirement_text
            if requirement_text is not None
            else json.dumps(requirement, separators=(",", ":"), ensure_ascii=True, allow_nan=False)
        ),
    )


def select_offer_from_document(
    document: dict[str, Any],
    request: HttpRequestForBinding,
    *,
    now: int,
    skew: int = DEFAULT_CLOCK_SKEW_SECONDS,
    accepts_texts: list[str] | None = None,
) -> X402LnbtcOffer:
    """Pick the first Lightning (``lnbtc``) option that passes every pre-payment check.
    Non-Lightning options are ignored. When no Lightning option passes, the first
    Lightning option's refusal is raised. ``accepts_texts`` (the elements' original JSON
    text, from ``select_offer``) is what PaymentPayload.accepted echoes, byte for byte."""
    resource = document.get("resource")
    resource_url = resource.get("url") if isinstance(resource, dict) else None
    accepts = document.get("accepts", [])
    candidates = [
        (r, accepts_texts[index] if accepts_texts is not None else None)
        for index, r in enumerate(accepts)
        if isinstance(r, dict) and isinstance(r.get("network"), str) and r["network"].startswith(LNBTC_NAMESPACE)
    ]
    if not candidates:
        raise X402NoLightningOptionError(
            "unsupported_network",
            "the x402 challenge offers no Lightning (lnbtc) payment option; this client pays only over Lightning",
        )
    first_error: X402LnbtcError | None = None
    for candidate, candidate_text in candidates:
        try:
            return _validate_requirement(candidate, resource_url, request, now, skew, candidate_text)
        except X402LnbtcError as e:
            if first_error is None:
                first_error = e
    assert first_error is not None
    raise first_error


def select_offer(
    header_value: str,
    request: HttpRequestForBinding,
    *,
    now: int,
    skew: int = DEFAULT_CLOCK_SKEW_SECONDS,
) -> X402LnbtcOffer:
    """Decode a ``PAYMENT-REQUIRED`` header and return a fully validated Lightning offer."""
    document, text = _decode_payment_required_text(header_value)
    try:
        texts = _accepts_element_texts(text)
        if len(texts) != len(document["accepts"]) or any(
            parse_json_strict(t) != element for t, element in zip(texts, document["accepts"], strict=True)
        ):
            raise ValueError("accepts element text does not match the parsed element")
    except (ValueError, RecursionError) as e:
        raise _fail("invalid_payment_required", "the PAYMENT-REQUIRED accepts array could not be read") from e
    return select_offer_from_document(document, request, now=now, skew=skew, accepts_texts=texts)


# --------------------------------------------------------------------------------------
# After payment
# --------------------------------------------------------------------------------------


def verify_preimage(preimage: Any, payment_hash_hex: str) -> str:
    """Validate the wallet's preimage for the paid invoice and return it as the 64
    lowercase hex characters the payload requires. Some wallets return uppercase hex;
    that is normalized (it is the same 32 bytes), anything else is refused."""
    if not isinstance(preimage, str) or not preimage.strip():
        raise _fail("invalid_exact_lnbtc_payer_preimage_required", "the wallet returned no preimage")
    normalized = preimage.strip().lower()
    if not _HEX64_RE.fullmatch(normalized):
        raise _fail("invalid_exact_lnbtc_payer_preimage_malformed", "the wallet's preimage is not 32 bytes of hex")
    if hashlib.sha256(bytes.fromhex(normalized)).hexdigest() != payment_hash_hex:
        raise _fail(
            "invalid_exact_lnbtc_payer_preimage_hash_mismatch",
            "the wallet's preimage does not hash to the invoice's payment hash",
        )
    return normalized


def build_payment_signature(offer: X402LnbtcOffer, preimage_hex: str) -> str:
    """The ``PAYMENT-SIGNATURE`` header value: base64 of the PaymentPayload JSON, with the
    chosen requirement echoed unmodified as ``accepted`` (the text serialized at selection
    time). ``preimage_hex`` is already validated as 64 lowercase hex characters."""
    accepted = offer.requirement_json or json.dumps(
        offer.requirement, separators=(",", ":"), ensure_ascii=True, allow_nan=False
    )
    text = '{"x402Version":2,"accepted":' + accepted + ',"payload":{"preimage":"' + preimage_hex + '"}}'
    return base64.b64encode(text.encode("utf-8")).decode("ascii")


def parse_payment_response(header_value: str | None) -> dict[str, Any] | None:
    """Parse a ``PAYMENT-RESPONSE`` (SettlementResponse) header tolerantly: None when
    absent or malformed — a bad settlement header must never fail a paid request. Only the
    spec's fields are kept; the payment hash (``transaction``) is safe to surface."""
    try:
        if not isinstance(header_value, str) or not header_value.strip():
            return None
        if len(header_value) > MAX_PAYMENT_RESPONSE_LENGTH:
            return None
        document = parse_json_strict(_b64decode_lenient_padding(header_value).decode("utf-8"))
        if not isinstance(document, dict):
            return None
        result: dict[str, Any] = {}
        if isinstance(document.get("success"), bool):
            result["success"] = document["success"]
        for name in ("transaction", "network", "errorReason", "errorMessage", "payer", "amount"):
            value = document.get(name)
            if isinstance(value, str):
                value.encode("utf-8")  # a lone surrogate is dropped with the whole header
                result[name] = value
        return result
    except Exception:  # never raise: this runs after the payment settled
        return None
