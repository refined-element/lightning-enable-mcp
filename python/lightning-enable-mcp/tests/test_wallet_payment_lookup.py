"""``signupState.phases.paying``: a wallet that can report on a payment hash is asked first.

LND answers through routerrpc TrackPaymentV2 (``GET /v2/router/track/{hash}``). Every
answer that is not certain maps to ``unknown`` (never to a failure that would allow a pay).
No network: an httpx MockTransport stands in for the node.
"""

from __future__ import annotations

import base64
import hashlib
import json

import httpx
import pytest

from lightning_enable_mcp.lnd_wallet import LndWallet
from lightning_enable_mcp.wallet_errors import PaymentLookup

PREIMAGE = "ab" * 32
HASH = hashlib.sha256(bytes.fromhex(PREIMAGE)).hexdigest()


PADDED = base64.urlsafe_b64encode(bytes.fromhex(HASH)).decode()  # 44 chars, ends with "="


def wallet_with(handler) -> tuple[LndWallet, list[httpx.Request]]:
    """A node that, like the contract's ``lndLookup``, only understands the PADDED base64url
    form (percent-encoded padding accepted): any other form is a 400, so a test that passes
    proves the form."""
    from urllib.parse import unquote

    seen: list[httpx.Request] = []

    def record(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        segment = unquote(request.url.raw_path.decode().split("?")[0].rsplit("/", 1)[-1])
        if request.url.path.startswith("/v2/router/track/") and segment != PADDED:
            return httpx.Response(400, json={"code": 3, "message": "invalid hash"})
        return handler(request)

    wallet = LndWallet(rest_host="lnd.fixture.test:8080", macaroon_hex="00")
    wallet._client = httpx.AsyncClient(transport=httpx.MockTransport(record))
    wallet._connected = True
    return wallet, seen


def frame(**payment) -> httpx.Response:
    return httpx.Response(200, text=json.dumps({"result": payment}) + "\n")


class TestLndLookup:
    async def test_succeeded_with_the_matching_preimage_is_settled(self):
        wallet, seen = wallet_with(
            lambda r: frame(status="SUCCEEDED", payment_hash=HASH, payment_preimage=PREIMAGE)
        )

        outcome = await wallet.lookup_payment(HASH)

        assert outcome == PaymentLookup(PaymentLookup.SETTLED, PREIMAGE)
        url = str(seen[0].url)
        encoded = base64.urlsafe_b64encode(bytes.fromhex(HASH)).decode()
        assert seen[0].method == "GET" and f"/v2/router/track/{encoded}" in url
        assert "no_inflight_updates=true" in url

    async def test_a_preimage_for_another_hash_is_unknown(self):
        wallet, _ = wallet_with(
            lambda r: frame(status="SUCCEEDED", payment_hash=HASH, payment_preimage="cd" * 32)
        )
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    async def test_failed_is_failed(self):
        wallet, _ = wallet_with(lambda r: frame(status="FAILED", payment_hash=HASH))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.FAILED

    @pytest.mark.parametrize("status", ["IN_FLIGHT", "INITIATED", "UNKNOWN", ""])
    async def test_anything_in_flight_is_unknown(self, status):
        wallet, _ = wallet_with(lambda r: frame(status=status, payment_hash=HASH))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    async def test_lnds_not_found_error_is_not_found(self):
        body = {"code": 5, "message": "payment isn't initiated", "details": []}
        wallet, _ = wallet_with(lambda r: httpx.Response(404, json=body))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.NOT_FOUND

    async def test_a_not_found_frame_in_the_stream_is_not_found(self):
        text = json.dumps({"error": {"code": 5, "message": "payment isn't initiated"}}) + "\n"
        wallet, _ = wallet_with(lambda r: httpx.Response(200, text=text))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.NOT_FOUND

    def test_the_fixture_node_refuses_the_unpadded_form(self):
        assert len(PADDED) == 44 and PADDED.endswith("=")

    async def test_the_hash_is_sent_padded(self):
        wallet, seen = wallet_with(lambda r: frame(status="FAILED", payment_hash=HASH))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.FAILED
        from urllib.parse import unquote

        assert unquote(seen[0].url.raw_path.decode().split("?")[0]).endswith("/" + PADDED)

    async def test_a_grpc_not_found_for_the_route_is_unsupported(self):
        """``lndLookup``: NOT_FOUND only when the message says the payment isn't initiated;
        a route-level 404 / NOT_FOUND (no routerrpc) is unsupported."""
        body = {"code": 5, "message": "Not Found", "details": []}
        wallet, _ = wallet_with(lambda r: httpx.Response(404, json=body))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNSUPPORTED

    async def test_a_not_found_frame_without_the_message_is_unsupported(self):
        text = json.dumps({"error": {"code": 5, "message": "method not found"}}) + "\n"
        wallet, _ = wallet_with(lambda r: httpx.Response(200, text=text))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNSUPPORTED

    async def test_a_400_is_unknown(self):
        wallet, _ = wallet_with(lambda r: httpx.Response(400, json={"code": 3, "message": "x"}))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    async def test_connecting_counts_inside_the_bound(self, monkeypatch):
        import asyncio
        import time

        import lightning_enable_mcp.lnd_wallet as lnd

        monkeypatch.setattr(lnd, "PAYMENT_LOOKUP_TIMEOUT_SECONDS", 0.2)
        wallet = LndWallet(rest_host="lnd.fixture.test:8080", macaroon_hex="00")

        async def slow_connect():
            await asyncio.sleep(5)

        monkeypatch.setattr(wallet, "connect", slow_connect)
        started = time.monotonic()
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN
        assert time.monotonic() - started < 2

    async def test_a_route_that_is_absent_is_unsupported(self):
        # An old node without routerrpc cannot answer: the ledger rule decides, as for a
        # wallet with no lookup at all (the .NET port answers the same).
        wallet, _ = wallet_with(lambda r: httpx.Response(404, text="Not Found"))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNSUPPORTED

    async def test_not_initiated_by_message_alone_is_not_found(self):
        body = {"message": "payment isn't initiated"}
        wallet, _ = wallet_with(lambda r: httpx.Response(404, json=body))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.NOT_FOUND

    @pytest.mark.parametrize("code", [400, 401, 500, 503])
    async def test_other_errors_are_unknown(self, code):
        wallet, _ = wallet_with(lambda r: httpx.Response(code, json={"message": "fixture"}))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    async def test_a_transport_failure_is_unknown(self):
        def boom(request):
            raise httpx.ConnectError("fixture-string refused", request=request)

        wallet, _ = wallet_with(boom)
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    async def test_a_stream_that_never_answers_is_unknown(self, monkeypatch):
        import lightning_enable_mcp.lnd_wallet as lnd

        monkeypatch.setattr(lnd, "PAYMENT_LOOKUP_TIMEOUT_SECONDS", 0.2)

        class Stall(httpx.AsyncByteStream):
            async def __aiter__(self):
                import asyncio

                await asyncio.sleep(5)
                yield b""

        wallet, _ = wallet_with(lambda r: httpx.Response(200, stream=Stall()))
        assert (await wallet.lookup_payment(HASH)).status == PaymentLookup.UNKNOWN

    @pytest.mark.parametrize("value", ["", "zz", "ab" * 31, None])
    async def test_a_malformed_hash_is_unknown_and_sends_nothing(self, value):
        wallet, seen = wallet_with(lambda r: frame(status="FAILED"))
        assert (await wallet.lookup_payment(value)).status == PaymentLookup.UNKNOWN
        assert seen == []
