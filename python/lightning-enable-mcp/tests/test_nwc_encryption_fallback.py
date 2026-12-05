"""
Encryption fallback: a wallet that advertises one NIP-47 scheme but answers only the
other must still work, payments must never be sent under two schemes, and a wallet that
answers neither must be reported as offline/revoked rather than as an encryption problem.
Mirror of the .NET NwcWalletServiceTests "Encryption fallback" region.
"""

from unittest.mock import AsyncMock, patch

import pytest

from lightning_enable_mcp import nwc_wallet as nw
from lightning_enable_mcp.nwc_wallet import NWCError, NWCWallet

_URI = (
    "nostr+walletconnect://"
    "b889ff5b1513b641e2a139f661a661364979c5beee91842f8f0ef42ab558e9d4"
    "?relay=wss://relay.example.com/v1"
    "&secret=71a8c14c1407c113601079c4302dab36460f0ccd0ad506f1f2dc73b5100e4f3c"
)
_PREIMAGE = "ab" * 32


def _make_wallet(monkeypatch, advertised, answered, pinned=None):
    """Wallet whose relay round-trip is faked: only ``answered`` schemes get a reply."""
    if pinned:
        monkeypatch.setenv("NWC_ENCRYPTION", pinned)
    else:
        monkeypatch.delenv("NWC_ENCRYPTION", raising=False)
    with patch("lightning_enable_mcp.nwc_wallet._get_pubkey", return_value="aa" * 32):
        wallet = NWCWallet(_URI)
    wallet._resolve_auto_encryption = AsyncMock(return_value=advertised)
    sent = []

    async def fake_send_once(method, params, scheme, timeout):
        sent.append((method, scheme))
        if scheme not in answered:
            raise nw._NWCNoResponse("silent")
        if method == "pay_invoice":
            return {"result_type": method, "result": {"preimage": _PREIMAGE}}
        if method == "get_balance":
            return {"result_type": method, "result": {"balance": 21_000_000}}
        return {"result_type": method, "result": {"methods": ["pay_invoice"]}}

    wallet._send_once = fake_send_once
    return wallet, sent


async def test_advertises_nip44_answers_nip04_falls_back_and_remembers(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip44_v2", {"nip04"})
    assert await wallet.get_balance() == 21_000
    assert wallet.verified_encryption == "nip04"
    await wallet.get_balance()
    assert sent == [("get_balance", "nip44_v2"), ("get_balance", "nip04"), ("get_balance", "nip04")]


async def test_advertises_nip04_answers_nip44_falls_back(monkeypatch):
    wallet, _ = _make_wallet(monkeypatch, "nip04", {"nip44_v2"})
    assert await wallet.get_balance() == 21_000
    assert wallet.verified_encryption == "nip44_v2"


async def test_pay_negotiates_with_get_info_and_sends_payment_once(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip44_v2", {"nip04"})
    assert await wallet.pay_invoice("lnbc100n1p3xyztest") == _PREIMAGE
    assert sent == [("get_info", "nip44_v2"), ("get_info", "nip04"), ("pay_invoice", "nip04")]


async def test_silent_under_both_schemes_says_not_encryption(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip44_v2", set())
    with pytest.raises(NWCError) as exc:
        await wallet.get_balance()
    msg = str(exc.value)
    assert "not an encryption mismatch" in msg and "revoked" in msg
    assert "try setting NWC_ENCRYPTION" not in msg
    assert [s for _, s in sent] == ["nip44_v2", "nip04"]
    assert wallet.verified_encryption is None


async def test_pay_when_silent_never_sends_payment(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip44_v2", set())
    with pytest.raises(NWCError) as exc:
        await wallet.pay_invoice("lnbc100n1p3xyztest")
    assert "No payment was sent" in str(exc.value)
    assert all(m != "pay_invoice" for m, _ in sent)


async def test_verified_scheme_goes_silent_on_pay_does_not_retry_payment(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip04", {"nip04"})
    await wallet.get_balance()

    async def silent_for_pay(method, params, scheme, timeout):
        sent.append((method, scheme))
        raise nw._NWCNoResponse("silent")

    wallet._send_once = silent_for_pay
    with pytest.raises(NWCError) as exc:
        await wallet.pay_invoice("lnbc100n1p3xyztest")
    assert "may still settle" in str(exc.value)
    assert [x for x in sent if x[0] == "pay_invoice"] == [("pay_invoice", "nip04")]
    assert wallet.verified_encryption is None


async def test_pinned_scheme_does_not_fall_back(monkeypatch):
    wallet, sent = _make_wallet(monkeypatch, "nip04", {"nip04"}, pinned="nip44_v2")
    with pytest.raises(NWCError) as exc:
        await wallet.get_balance()
    assert "Unset NWC_ENCRYPTION" in str(exc.value)
    assert sent == [("get_balance", "nip44_v2")]
