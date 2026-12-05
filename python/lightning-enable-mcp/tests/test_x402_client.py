"""x402 ``exact``/``lnbtc`` through the REAL L402Client against a mock seller.

The seller is an ``httpx.MockTransport``: it answers the first request with a 402 carrying
a ``PAYMENT-REQUIRED`` header, then checks the ``PAYMENT-SIGNATURE`` header it receives on
the retry exactly as the spec's facilitator would (accepted echoed unmodified, preimage
hashes to the invoice's payment hash). No network, no real wallet, no real payment.
"""

from __future__ import annotations

import base64
import hashlib
import json
from unittest.mock import AsyncMock, MagicMock

import httpx
import pytest

from lightning_enable_mcp.budget_service import SpendReservationResult
from lightning_enable_mcp.l402_client import L402BudgetExceededError, L402Client, L402Error
from lightning_enable_mcp.wallet_errors import PreimageUnavailableError
from tests.x402_test_support import (
    ARTICLE_A_URL,
    LNBTC_MAINNET,
    SPEC_PREIMAGE,
    TEST_KEY_2,
    b64_json,
    encode_invoice,
    payment_required,
    requirement,
)

NOW = 1700000000
PAYMENT_HASH = hashlib.sha256(bytes.fromhex(SPEC_PREIMAGE)).hexdigest()


class MockSeller:
    """Records every request; 402 until a valid PAYMENT-SIGNATURE arrives."""

    def __init__(self, document=None, *, paid_status=200, paid_headers=None, raise_on_retry=None,
                 www_authenticate=None):
        self.document = document if document is not None else payment_required([requirement()])
        self.paid_status = paid_status
        self.paid_headers = paid_headers
        self.raise_on_retry = raise_on_retry
        self.www_authenticate = www_authenticate
        self.requests: list[httpx.Request] = []
        self.decoded_signature: dict | None = None

    def __call__(self, request: httpx.Request) -> httpx.Response:
        self.requests.append(request)
        signature = request.headers.get("payment-signature")
        if signature is None:
            headers = [("PAYMENT-REQUIRED", b64_json(self.document))]
            if self.www_authenticate:
                headers.append(("WWW-Authenticate", self.www_authenticate))
            return httpx.Response(402, headers=headers, content=b"{}")
        if self.raise_on_retry is not None:
            raise self.raise_on_retry
        self.decoded_signature = json.loads(base64.b64decode(signature))
        settlement = {"success": True, "transaction": PAYMENT_HASH, "network": LNBTC_MAINNET}
        headers = self.paid_headers if self.paid_headers is not None else {"PAYMENT-RESPONSE": b64_json(settlement)}
        return httpx.Response(self.paid_status, headers=headers, content=b'{"article":"A"}')


def _budget():
    budget = MagicMock()
    budget.try_reserve = AsyncMock(side_effect=lambda amt: SpendReservationResult.reserved("resv-1", amt))
    budget.commit_reservation = MagicMock()
    budget.release_reservation = MagicMock()
    budget.record_payment_time = MagicMock()
    return budget


def _client(seller: MockSeller, *, preimage=SPEC_PREIMAGE, wallet=None, budget=None, history=None):
    if wallet is None:
        wallet = AsyncMock()
        wallet.pay_invoice = AsyncMock(return_value=preimage)
    budget = budget or _budget()
    client = L402Client(wallet=wallet, budget_service=budget, payment_history_service=history, clock=lambda: NOW)
    client._http_client = httpx.AsyncClient(
        transport=httpx.MockTransport(seller),
        headers={"Accept-Encoding": "identity", "User-Agent": "test-agent"},
        follow_redirects=False,
    )
    return client, wallet, budget


@pytest.mark.asyncio
async def test_pays_and_retries_with_spec_payment_signature():
    seller = MockSeller()
    history = MagicMock()
    client, wallet, budget = _client(seller, history=history)

    result = await client.fetch(ARTICLE_A_URL, max_sats=100)
    text, amount, receipt = result

    assert text == '{"article":"A"}'
    assert amount == 25
    assert receipt is None
    wallet.pay_invoice.assert_awaited_once_with(requirement()["extra"]["invoice"])
    budget.try_reserve.assert_awaited_once_with(25)
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    budget.record_payment_time.assert_called_once()
    history.record_payment.assert_called_once()

    assert len(seller.requests) == 2
    retry = seller.requests[1]
    assert retry.method == "GET" and str(retry.url) == ARTICLE_A_URL
    assert seller.decoded_signature == {
        "x402Version": 2,
        "accepted": requirement(),
        "payload": {"preimage": SPEC_PREIMAGE},
    }
    assert "authorization" not in retry.headers

    assert result.protocol == "x402"
    assert result.x402 == {
        "scheme": "exact",
        "network": LNBTC_MAINNET,
        "paymentHeader": "PAYMENT-SIGNATURE",
        "paymentResponse": {"success": True, "transaction": PAYMENT_HASH, "network": LNBTC_MAINNET},
    }


@pytest.mark.asyncio
async def test_uppercase_wallet_preimage_is_sent_lowercase():
    seller = MockSeller()
    client, _, _ = _client(seller, preimage=SPEC_PREIMAGE.upper())
    await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert seller.decoded_signature["payload"]["preimage"] == SPEC_PREIMAGE


@pytest.mark.asyncio
async def test_l402_still_chosen_when_both_are_offered():
    l402 = f'L402 macaroon="YWJj", invoice="{encode_invoice()}"'
    seller = MockSeller(www_authenticate=l402)

    def respond(request: httpx.Request) -> httpx.Response:
        seller.requests.append(request)
        if request.headers.get("authorization", "").startswith("L402 "):
            return httpx.Response(200, content=b"l402 ok")
        return httpx.Response(
            402,
            headers=[("WWW-Authenticate", l402), ("PAYMENT-REQUIRED", b64_json(seller.document))],
        )

    client, wallet, _ = _client(seller)
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(respond))
    result = await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert result[0] == "l402 ok"
    assert getattr(result, "protocol", None) != "x402"
    assert seller.requests[1].headers["authorization"] == f"L402 YWJj:{SPEC_PREIMAGE}"
    assert "payment-signature" not in seller.requests[1].headers
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_unparseable_www_authenticate_falls_through_to_x402():
    seller = MockSeller(www_authenticate='Bearer realm="api"')
    client, wallet, _ = _client(seller)
    result = await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert result.protocol == "x402"
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.parametrize(
    "mutate, reason",
    [
        (lambda r: r["extra"].__setitem__("invoice", encode_invoice(hrp="lnbc2500n")), "invalid_exact_lnbtc_invoice_amount_mismatch"),
        (lambda r: r["extra"].__setitem__("invoice", encode_invoice(key=TEST_KEY_2)), "invalid_exact_lnbtc_invoice_payee_mismatch"),
        (lambda r: r["extra"].__setitem__("invoice", encode_invoice(description_hash=b"\x01" * 32)), "invalid_exact_lnbtc_invoice_request_mismatch"),
        (lambda r: r["extra"].__setitem__("invoice", encode_invoice(expiry=3600)), "invalid_exact_lnbtc_invoice_expiry_mismatch"),
        (lambda r: r["extra"].__setitem__("requestHash", "4a99860f75eed1ea8178a5db488e044173bc570c8a6210f2c8590cdf8622d509"), "invalid_exact_lnbtc_request_mismatch"),
        (lambda r: r.__setitem__("network", "lnbtc:000000000933ea01ad0ee984209779ba"), "unsupported_network"),
    ],
)
@pytest.mark.asyncio
async def test_hostile_seller_is_refused_before_any_payment(mutate, reason):
    req = requirement()
    mutate(req)
    seller = MockSeller(payment_required([req]))
    client, wallet, budget = _client(seller)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100_000)

    assert reason in str(info.value)
    assert "nothing was paid" in str(info.value).lower()
    wallet.pay_invoice.assert_not_awaited()
    budget.try_reserve.assert_not_awaited()
    assert len(seller.requests) == 1


@pytest.mark.asyncio
async def test_invoice_replayed_from_another_request_is_refused():
    """Seller hands us article B's (valid, signed) challenge while we request article A."""
    b_url = "https://api.example.com/article/B"
    b_hash = bytes.fromhex("4a99860f75eed1ea8178a5db488e044173bc570c8a6210f2c8590cdf8622d509")
    req = requirement()
    req["extra"]["requestHash"] = b_hash.hex()
    req["extra"]["invoice"] = encode_invoice(description_hash=b_hash)
    seller = MockSeller(payment_required([req], url=b_url))
    client, wallet, _ = _client(seller)

    with pytest.raises(L402Error):
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    wallet.pay_invoice.assert_not_awaited()


@pytest.mark.asyncio
async def test_non_lightning_only_challenge_is_refused():
    evm = {"scheme": "exact", "network": "eip155:8453", "amount": "1000", "asset": "0xabc", "payTo": "0xdef", "maxTimeoutSeconds": 60}
    seller = MockSeller(payment_required([evm]))
    client, wallet, _ = _client(seller)
    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert "no Lightning" in str(info.value)
    wallet.pay_invoice.assert_not_awaited()


@pytest.mark.asyncio
async def test_max_sats_applies_with_msat_rounded_up():
    req = requirement(amount="25001")
    req["extra"]["invoice"] = encode_invoice(hrp="lnbc250010p")  # 25.001 sats
    seller = MockSeller(payment_required([req]))
    client, wallet, budget = _client(seller)

    with pytest.raises(L402BudgetExceededError):
        await client.fetch(ARTICLE_A_URL, max_sats=25)
    wallet.pay_invoice.assert_not_awaited()

    seller2 = MockSeller(payment_required([req]))
    client2, wallet2, budget2 = _client(seller2)
    result = await client2.fetch(ARTICLE_A_URL, max_sats=26)
    assert result[1] == 26
    budget2.try_reserve.assert_awaited_once_with(26)


@pytest.mark.asyncio
async def test_budget_denial_refuses_before_paying():
    seller = MockSeller()
    budget = _budget()
    budget.try_reserve = AsyncMock(return_value=SpendReservationResult.denied("session cap reached"))
    client, wallet, _ = _client(seller, budget=budget)
    with pytest.raises(L402BudgetExceededError):
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    wallet.pay_invoice.assert_not_awaited()


@pytest.mark.asyncio
async def test_wallet_without_preimage_is_refused_before_paying():
    from lightning_enable_mcp.opennode_wallet import OpenNodeWallet

    seller = MockSeller()
    wallet = MagicMock(spec=OpenNodeWallet)
    wallet.pay_invoice = AsyncMock(return_value=SPEC_PREIMAGE)
    client, _, budget = _client(seller, wallet=wallet)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert "preimage" in str(info.value)
    wallet.pay_invoice.assert_not_awaited()
    budget.try_reserve.assert_not_awaited()


@pytest.mark.asyncio
async def test_settled_without_preimage_records_spend_and_does_not_retry():
    seller = MockSeller()
    wallet = AsyncMock()
    wallet.pay_invoice = AsyncMock(side_effect=PreimageUnavailableError("no proof", provider="Strike", tracking_id="t-1"))
    client, _, budget = _client(seller, wallet=wallet)

    with pytest.raises(PreimageUnavailableError) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert info.value.amount_paid == 25
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    assert len(seller.requests) == 1


@pytest.mark.asyncio
async def test_wrong_preimage_after_payment_is_not_sent():
    seller = MockSeller()
    client, _, budget = _client(seller, preimage="42" * 32)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert "invalid_exact_lnbtc_payer_preimage_hash_mismatch" in str(info.value)
    assert info.value.amount_paid == 25
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    assert len(seller.requests) == 1, "no payment payload may be built from a bad proof"


@pytest.mark.asyncio
async def test_paid_retry_error_keeps_credential_and_never_pays_twice():
    seller = MockSeller(paid_status=402, paid_headers={"PAYMENT-RESPONSE": b64_json({"success": False, "errorReason": "duplicate_settlement", "transaction": "", "network": LNBTC_MAINNET})})
    client, wallet, budget = _client(seller)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)

    err = info.value
    assert err.amount_paid == 25
    assert err.protocol == "x402"
    assert json.loads(base64.b64decode(err.l402_token))["payload"]["preimage"] == SPEC_PREIMAGE
    assert err.x402["paymentResponse"]["errorReason"] == "duplicate_settlement"
    wallet.pay_invoice.assert_awaited_once()
    assert len(seller.requests) == 2
    budget.commit_reservation.assert_called_once()


@pytest.mark.asyncio
async def test_paid_retry_network_error_reports_settled_payment():
    seller = MockSeller(raise_on_retry=httpx.ConnectError("reset"))
    client, wallet, _ = _client(seller)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)

    err = info.value
    assert err.amount_paid == 25
    assert err.l402_token
    assert "Do NOT pay again" in str(err)
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_paid_retry_redirect_keeps_credential():
    seller = MockSeller(paid_status=302, paid_headers={"Location": "https://api.example.com/elsewhere"})
    client, _, _ = _client(seller)
    from lightning_enable_mcp.l402_client import L402RedirectError

    with pytest.raises(L402RedirectError) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert info.value.amount_paid == 25
    assert info.value.l402_token
    assert info.value.protocol == "x402"


@pytest.mark.asyncio
async def test_bound_headers_are_hashed_as_sent_and_replayed():
    """A seller binding accept + user-agent: the client hashes the values it actually
    sends (caller header + client default) and the retry carries the same values."""
    from lightning_enable_mcp import x402_lnbtc as x

    sent = x.HttpRequestForBinding(
        method="GET", url=ARTICLE_A_URL,
        header_lines=[("accept", "application/json"), ("user-agent", "test-agent")],
    )
    digest, _ = x.compute_http_request_hash(sent, ["accept", "user-agent"])
    req = requirement()
    req["extra"]["requestBindingParams"] = {"headers": ["accept", "user-agent"]}
    req["extra"]["requestHash"] = digest
    req["extra"]["invoice"] = encode_invoice(description_hash=bytes.fromhex(digest))
    seller = MockSeller(payment_required([req]))
    client, wallet, _ = _client(seller)

    result = await client.fetch(ARTICLE_A_URL, headers={"Accept": "application/json"}, max_sats=100)

    assert result.protocol == "x402"
    assert seller.requests[1].headers["accept"] == "application/json"
    assert seller.requests[1].headers["user-agent"] == "test-agent"


@pytest.mark.asyncio
async def test_access_tool_reports_x402_protocol():
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    seller = MockSeller()
    client, _, _ = _client(seller)
    out = json.loads(await access_l402_resource(url=ARTICLE_A_URL, max_sats=100, l402_client=client))

    assert out["success"] is True
    assert out["paid_sats"] == 25
    assert out["protocol"] == "x402"
    assert out["scheme"] == "exact"
    assert out["network"] == LNBTC_MAINNET
    assert out["paymentResponse"]["transaction"] == PAYMENT_HASH
    assert SPEC_PREIMAGE not in json.dumps(out)


@pytest.mark.asyncio
async def test_access_tool_paid_retry_failure_says_already_paid():
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    seller = MockSeller(paid_status=500, paid_headers={})
    client, _, _ = _client(seller)
    out = json.loads(await access_l402_resource(url=ARTICLE_A_URL, max_sats=100, l402_client=client))

    assert out["success"] is False
    assert out["alreadyPaid"] is True
    assert out["payment"]["amountSats"] == 25
    assert out["payment"]["protocol"] == "x402"
    assert out["payment"]["paymentHeader"] == "PAYMENT-SIGNATURE"
    assert out["payment"]["l402Token"]
    assert "PAYMENT-SIGNATURE" in out["message"]


@pytest.mark.asyncio
async def test_access_tool_l402_output_has_no_x402_fields():
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    l402 = f'L402 macaroon="YWJj", invoice="{encode_invoice()}"'

    def respond(request: httpx.Request) -> httpx.Response:
        if request.headers.get("authorization", "").startswith("L402 "):
            return httpx.Response(200, content=b"l402 ok")
        return httpx.Response(402, headers=[("WWW-Authenticate", l402), ("PAYMENT-REQUIRED", b64_json(payment_required([requirement()])))])

    client, _, _ = _client(MockSeller())
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(respond))
    out = json.loads(await access_l402_resource(url=ARTICLE_A_URL, max_sats=100, l402_client=client))

    assert list(out) == ["success", "url", "method", "paid_sats", "response", "message", "receipt_written", "paymentReceipt"]


# ------------------------------------------------- once paid, never reads as unpaid
HOSTILE_PAYMENT_RESPONSES = {
    "deeply-nested": base64.b64encode(("[" * 5000).encode()).decode(),
    "huge": base64.b64encode(b'{"transaction":"' + b"a" * 1_000_000 + b'"}').decode(),
    "non-utf8": base64.b64encode(b'{"transaction":"\xff\xfe"}').decode(),
    "lone-surrogate": base64.b64encode(b'{"transaction":"\\ud800"}').decode(),
    "malformed": "!!!not base64!!!",
}


@pytest.mark.parametrize("name", sorted(HOSTILE_PAYMENT_RESPONSES))
@pytest.mark.parametrize("status", [200, 500])
@pytest.mark.asyncio
async def test_hostile_payment_response_never_reads_as_unpaid(name, status):
    seller = MockSeller(paid_status=status, paid_headers={"PAYMENT-RESPONSE": HOSTILE_PAYMENT_RESPONSES[name]})
    history = MagicMock()
    client, wallet, budget = _client(seller, history=history)

    if status == 200:
        result = await client.fetch(ARTICLE_A_URL, max_sats=100)
        assert result[1] == 25 and result.protocol == "x402"
    else:
        with pytest.raises(L402Error) as info:
            await client.fetch(ARTICLE_A_URL, max_sats=100)
        assert info.value.amount_paid == 25
        assert info.value.l402_token
        assert info.value.protocol == "x402"
    wallet.pay_invoice.assert_awaited_once()
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    history.record_payment.assert_called_once()


@pytest.mark.asyncio
async def test_lone_surrogate_in_requirement_is_paid_and_echoed():
    req = requirement()
    req["extra"]["note"] = "\ud800"
    seller = MockSeller(payment_required([req]))
    client, wallet, _ = _client(seller)

    result = await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert result.protocol == "x402"
    assert seller.decoded_signature["accepted"]["extra"]["note"] == "\ud800"
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_history_recorder_failure_does_not_stop_delivery():
    seller = MockSeller()
    history = MagicMock()
    history.record_payment.side_effect = RuntimeError("disk full")
    client, wallet, budget = _client(seller, history=history)

    result = await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert result[0] == '{"article":"A"}' and result[1] == 25
    assert len(seller.requests) == 2
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_receipt_recorder_failure_does_not_stop_delivery():
    seller = MockSeller()
    receipts = MagicMock()
    receipts.log_exchange_digest.side_effect = RuntimeError("receipt log locked")
    client, wallet, _ = _client(seller)
    client._receipt_service = receipts

    result = await client.fetch(ARTICLE_A_URL, max_sats=100)

    assert result[1] == 25 and result.protocol == "x402"
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_body_read_failure_after_payment_reads_as_paid():
    class BrokenStream(httpx.AsyncByteStream):
        async def __aiter__(self):
            yield b'{"art'
            raise httpx.ReadError("connection reset mid-body")

    seller = MockSeller()

    def respond(request: httpx.Request) -> httpx.Response:
        if "payment-signature" in request.headers:
            seller.requests.append(request)
            return httpx.Response(200, stream=BrokenStream())
        return seller(request)

    client, wallet, _ = _client(seller)
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(respond))

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert info.value.amount_paid == 25
    assert info.value.l402_token
    assert "Do NOT pay again" in str(info.value)
    wallet.pay_invoice.assert_awaited_once()


@pytest.mark.asyncio
async def test_unexpected_exception_after_payment_reads_as_paid(monkeypatch):
    from lightning_enable_mcp import x402_lnbtc

    def boom(_value):
        raise RuntimeError("unexpected bug")

    monkeypatch.setattr(x402_lnbtc, "parse_payment_response", boom)
    seller = MockSeller()
    client, wallet, budget = _client(seller)

    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert info.value.amount_paid == 25
    assert info.value.l402_token
    assert info.value.protocol == "x402"
    budget.commit_reservation.assert_called_once_with("resv-1", 25)
    wallet.pay_invoice.assert_awaited_once()

    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    seller2 = MockSeller()
    client2, _, _ = _client(seller2)
    out = json.loads(await access_l402_resource(url=ARTICLE_A_URL, max_sats=100, l402_client=client2))
    assert out["alreadyPaid"] is True and out["payment"]["amountSats"] == 25 and out["payment"]["l402Token"]


# ---------------------------------------------------------------- redirect wording
@pytest.mark.asyncio
async def test_paid_redirect_does_not_send_credential_to_target():
    from lightning_enable_mcp.tools.access_resource import access_l402_resource

    seller = MockSeller(paid_status=302, paid_headers={"Location": "https://other.example.com/x"})
    client, _, _ = _client(seller)
    out = json.loads(await access_l402_resource(url=ARTICLE_A_URL, max_sats=100, l402_client=client))

    assert out["alreadyPaid"] is True
    assert "valid only for the original URL" in out["message"]
    assert "Retry https://other.example.com/x" not in out["message"]
    assert "Call this tool again with that URL" not in out["error"]


# ----------------------------------------------------------- cookies / IDN / parity
@pytest.mark.asyncio
async def test_cookie_binding_is_refused_before_paying_even_when_seller_sets_one():
    from lightning_enable_mcp import x402_lnbtc as x
    from tests.x402_test_support import encode_invoice as enc

    sent = x.HttpRequestForBinding(method="GET", url=ARTICLE_A_URL)
    digest, _ = x.compute_http_request_hash(sent, ["cookie"])
    req = requirement()
    req["extra"]["requestBindingParams"] = {"headers": ["cookie"]}
    req["extra"]["requestHash"] = digest
    req["extra"]["invoice"] = enc(description_hash=bytes.fromhex(digest))
    seller = MockSeller(payment_required([req]))

    def respond(request: httpx.Request) -> httpx.Response:
        response = seller(request)
        response.headers["Set-Cookie"] = "session=abc"
        return response

    client, wallet, _ = _client(seller)
    client._http_client = httpx.AsyncClient(transport=httpx.MockTransport(respond))
    with pytest.raises(L402Error) as info:
        await client.fetch(ARTICLE_A_URL, max_sats=100)
    assert "cookie" in str(info.value)
    wallet.pay_invoice.assert_not_awaited()


@pytest.mark.asyncio
async def test_non_ascii_url_is_refused_before_paying():
    seller = MockSeller(payment_required([requirement()], url="https://xn--bcher-kva.example/a"))
    client, wallet, _ = _client(seller)
    with pytest.raises(L402Error) as info:
        await client.fetch("https://bücher.example/a", max_sats=100)
    assert "invalid_exact_lnbtc_request_binding" in str(info.value)
    wallet.pay_invoice.assert_not_awaited()
