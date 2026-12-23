"""No dataclass holding a key, macaroon, preimage, invoice or connection string prints it in
``repr()`` or ``str()`` (a state or config object that reaches a log or an assertion message
must not carry the secret with it)."""

from __future__ import annotations

from pathlib import Path

import pytest

SECRET = "fixture-string-must-not-print-"


def _cases():
    from lightning_enable_mcp.config import ConfirmationSettings, WalletSettings
    from lightning_enable_mcp.l402_client import L402Challenge, L402Token, MppChallenge, MppToken
    from lightning_enable_mcp.lnd_wallet import LndConfig
    from lightning_enable_mcp.nwc_wallet import NWCConfig
    from lightning_enable_mcp.opennode_wallet import OpenNodeConfig
    from lightning_enable_mcp.strike_wallet import StrikeConfig
    from lightning_enable_mcp.tools import _signup_state as ss
    from lightning_enable_mcp.tools import producer_sell_url as sell
    from lightning_enable_mcp.tools.setup_wallet import NwcConnectionInfo
    from lightning_enable_mcp.x402_lnbtc import X402LnbtcOffer

    s = lambda n: SECRET + n  # noqa: E731
    signup = ss.SignupState(
        directory=Path("fixture-dir"), api_url="https://api.example.test",
        email="agent@example.test", payment_hash="aa" * 32,
    )
    signup.invoice, signup.macaroon, signup.preimage = s("inv"), s("mac"), s("pre")
    claim = sell.ClaimState(directory=Path("fixture-dir"), body="fixture-string-body")
    claim.invoice, claim.macaroon, claim.preimage = s("inv"), s("mac"), s("pre")
    return {
        "SignupState": signup,
        "ClaimState": claim,
        "WalletSettings": WalletSettings(
            nwc_connection_string=s("nwc"), strike_api_key=s("strike"),
            opennode_api_key=s("opennode"), lnd_macaroon_hex=s("lnd"),
        ),
        "ConfirmationSettings": ConfirmationSettings(webhook_secret=s("hook")),
        "L402Challenge": L402Challenge(macaroon=s("mac"), invoice=s("inv")),
        "MppChallenge": MppChallenge(invoice=s("inv")),
        "L402Token": L402Token(macaroon=s("mac"), preimage=s("pre")),
        "MppToken": MppToken(preimage=s("pre")),
        "LndConfig": LndConfig(rest_host="lnd.fixture.test", macaroon_hex=s("lnd")),
        "NWCConfig": NWCConfig(wallet_pubkey="ab" * 32, relay_url="wss://r.test", secret=s("nwc")),
        "OpenNodeConfig": OpenNodeConfig(api_key=s("opennode")),
        "StrikeConfig": StrikeConfig(api_key=s("strike")),
        "NwcConnectionInfo": NwcConnectionInfo(
            wallet_pubkey="ab" * 32, relays=("wss://r.test",), secret=s("nwc")
        ),
        "X402LnbtcOffer": X402LnbtcOffer(
            requirement={}, network="lnbtc", scheme="exact", invoice=s("inv"),
            amount_msat=1000, payment_hash="aa" * 32, pay_to="02" + "ab" * 32,
            request_hash="bb" * 32,
        ),
    }


@pytest.mark.parametrize("name", sorted(_cases()))
def test_repr_and_str_carry_no_secret(name):
    obj = _cases()[name]
    for shown in (repr(obj), str(obj)):
        assert SECRET not in shown, (name, shown.split(SECRET)[0][-40:])
