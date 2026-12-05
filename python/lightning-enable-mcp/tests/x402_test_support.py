"""Test-only helpers for the x402 ``exact``/``lnbtc`` tests.

- A deliberately independent BOLT11 *encoder + signer* (coincurve RFC 6979 recoverable
  signatures), so hostile-seller invoices (wrong signer, wrong amount, wrong description
  hash, ...) can be minted on demand. It reproduces the spec's example invoice byte for
  byte, which pins it against the spec rather than against the production decoder.
- Loaders for the shared vectors in ``shared/`` (repo root; absent from the sdist, so the
  tests that need them skip).
- A minimal RFC 6902 JSON Patch (add/remove/replace on object members, as the vectors use).
"""

from __future__ import annotations

import copy
import hashlib
import json
from pathlib import Path
from typing import Any

CHARSET = "qpzry9x8gf2tvdw0s3jn54khce6mua7l"
TEST_KEY_1 = bytes.fromhex("00" * 31 + "01")  # spec test key; pubkey 0279be66...
TEST_KEY_2 = bytes.fromhex("00" * 31 + "02")
PAY_TO_1 = "0279be667ef9dcbbac55a06295ce870b07029bfcdb2dce28d959f2815b16f81798"
ARTICLE_A_URL = "https://api.example.com/article/A"
ARTICLE_A_HASH = "0d6623f775e025501fa7f0a30b54da25aad62b6ccfe35c85da38016711e6c018"
SPEC_PREIMAGE = "0001020304050607080900010203040506070809000102030405060708090102"
SPEC_SECRET = bytes([0x11] * 32)
LNBTC_MAINNET = "lnbtc:000000000019d6689c085ae165831e93"

_GEN = (0x3B6A57B2, 0x26508E6D, 0x1EA119FA, 0x3D4233DD, 0x2A1462B3)


def _polymod(values: list[int]) -> int:
    chk = 1
    for v in values:
        top = chk >> 25
        chk = ((chk & 0x1FFFFFF) << 5) ^ v
        for i in range(5):
            if (top >> i) & 1:
                chk ^= _GEN[i]
    return chk


def _checksum(hrp: str, data: list[int]) -> list[int]:
    values = [ord(c) >> 5 for c in hrp] + [0] + [ord(c) & 31 for c in hrp] + data
    pm = _polymod(values + [0] * 6) ^ 1
    return [(pm >> 5 * (5 - i)) & 31 for i in range(6)]


def bytes_to_words(data: bytes) -> list[int]:
    acc, bits, out = 0, 0, []
    for b in data:
        acc = (acc << 8) | b
        bits += 8
        while bits >= 5:
            bits -= 5
            out.append((acc >> bits) & 31)
    if bits:
        out.append((acc << (5 - bits)) & 31)
    return out


def int_to_words(value: int, length: int | None = None) -> list[int]:
    words = []
    while value:
        words.insert(0, value & 31)
        value >>= 5
    if length is not None:
        words = [0] * (length - len(words)) + words
    return words or [0]


def _words_to_bytes_padded(words: list[int]) -> bytes:
    value, bits = 0, 0
    for w in words:
        value = (value << 5) | w
        bits += 5
    pad = (-bits) % 8
    return (value << pad).to_bytes((bits + pad) // 8, "big")


def tagged(tag: str, words: list[int]) -> list[int]:
    return [CHARSET.index(tag), len(words) >> 5, len(words) & 31] + words


def encode_invoice(
    *,
    hrp: str = "lnbc250n",
    timestamp: int = 1700000000,
    payment_hash: bytes | None = None,
    description_hash: bytes | None = bytes.fromhex(ARTICLE_A_HASH),
    description: str | None = None,
    expiry: int | None = 300,
    payee: bytes | None = None,
    min_final_cltv: int | None = 18,
    key: bytes = TEST_KEY_1,
    secret: bytes | None = SPEC_SECRET,
) -> str:
    """Encode and sign a BOLT11 invoice. Field order matches the spec example: p, s, h, [n], x, c."""
    from coincurve import PrivateKey

    if payment_hash is None:
        payment_hash = hashlib.sha256(bytes.fromhex(SPEC_PREIMAGE)).digest()
    data = int_to_words(timestamp, 7)
    data += tagged("p", bytes_to_words(payment_hash))
    if secret is not None:
        data += tagged("s", bytes_to_words(secret))
    if description_hash is not None:
        data += tagged("h", bytes_to_words(description_hash))
    if description is not None:
        data += tagged("d", bytes_to_words(description.encode("utf-8")))
    if payee is not None:
        data += tagged("n", bytes_to_words(payee))
    if expiry is not None:
        data += tagged("x", int_to_words(expiry))
    if min_final_cltv is not None:
        data += tagged("c", int_to_words(min_final_cltv))
    message = hrp.encode("ascii") + _words_to_bytes_padded(data)
    sig = PrivateKey(key).sign_recoverable(hashlib.sha256(message).digest(), hasher=None)
    data += bytes_to_words(sig)  # 65 bytes = 104 words exactly
    return hrp + "1" + "".join(CHARSET[w] for w in data + _checksum(hrp, data))


def requirement(**overrides: Any) -> dict[str, Any]:
    """The spec's example requirement (GET article A), with optional overrides.
    Use ``extra`` to override the whole extra object."""
    req: dict[str, Any] = {
        "scheme": "exact",
        "network": LNBTC_MAINNET,
        "amount": "25000",
        "asset": "BTC",
        "payTo": PAY_TO_1,
        "maxTimeoutSeconds": 300,
        "extra": {
            "assetTransferMethod": "bolt11",
            "paymentFlow": "upfront",
            "requestHash": ARTICLE_A_HASH,
            "requestBindingProfile": "http:1",
            "requestBindingParams": {"headers": []},
            "invoice": encode_invoice(),
        },
    }
    req.update(overrides)
    return req


def payment_required(accepts: list[dict[str, Any]], url: str = ARTICLE_A_URL, version: Any = 2) -> dict[str, Any]:
    return {"x402Version": version, "resource": {"url": url}, "accepts": accepts}


def b64_json(document: Any) -> str:
    import base64

    return base64.b64encode(json.dumps(document).encode("utf-8")).decode("ascii")


# ---------------------------------------------------------------------------- shared
def shared_path(name: str) -> Path | None:
    for parent in Path(__file__).resolve().parents:
        candidate = parent / "shared" / name
        if candidate.is_file():
            return candidate
    return None


def load_shared(name: str) -> Any:
    import pytest

    path = shared_path(name)
    if path is None:
        pytest.skip(f"shared/{name} not available (sdist install)")
    return json.loads(path.read_text(encoding="utf-8"))


def _unescape(token: str) -> str:
    return token.replace("~1", "/").replace("~0", "~")


def apply_patch(document: Any, patch: list[dict[str, Any]]) -> Any:
    """RFC 6902 add/remove/replace on object members (all the vectors use)."""
    doc = copy.deepcopy(document)
    for op in patch:
        parts = [_unescape(p) for p in op["path"].split("/")[1:]]
        target = doc
        for part in parts[:-1]:
            target = target[part]
        last = parts[-1]
        if op["op"] == "remove":
            del target[last]
        elif op["op"] in ("add", "replace"):
            if op["op"] == "replace" and last not in target:
                raise KeyError(op["path"])
            target[last] = copy.deepcopy(op["value"])
        else:
            raise ValueError(op["op"])
    return doc
