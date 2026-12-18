"""
Tests for renew_lightning_enable_subscription (MONEY PATH).

Mirrors test_create_account.py (budget gate, out-of-band confirmation that never
leaks the code, passive spend recording, paid-but-failed signalling, scrubbing) plus
the two things this tool adds: it needs the merchant API key, and that key must
never reach a model-visible result or a log line. Parity target: the .NET
RenewSubscriptionToolTests.
"""

import hashlib
import json
import logging
from decimal import Decimal
from types import SimpleNamespace
from unittest.mock import AsyncMock, MagicMock

import pytest

from lightning_enable_mcp.config import ApprovalCheckResult, ApprovalLevel
from lightning_enable_mcp.l402_client import L402Error
from lightning_enable_mcp.lightning_enable_api import PRODUCER_API_KEY_REQUIRED
from lightning_enable_mcp.receipt_seam import PaymentReceiptScope
from lightning_enable_mcp.tools.renew_subscription import (
    RENEW_LIGHTNING_ENABLE_SUBSCRIPTION_TOOL,
    renew_lightning_enable_subscription,
)
from lightning_enable_mcp.wallet_errors import PaymentPendingError
from tests.confirmation_helpers import (
    DELIVERING_CHANNELS,
    make_pending,
    setup_delivered,
    setup_refused,
)

TOOL = "renew_lightning_enable_subscription"

# Neutral fixture names (gitleaks generic-api-key). Not shaped like a real key, so the
# shared le_live_ scrub pattern can NOT catch it — the tool must redact the configured
# key itself.
FIXTURE_KEY = "fixture-string-key"
FIXTURE_PREIMAGE = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0"
FIXTURE_MACAROON = "fixture-string-macaroon"
SERVER_PAYMENT_HASH = "fixture-string-payment-hash"
DEFAULT_RENEW_URL = "https://api.lightningenable.com/api/merchant/subscription/renew"
WIRE_RENEW_URL = "https://api.example.test/api/merchant/subscription/renew"

_RENEWED = json.dumps({
    "success": True,
    "alreadyCredited": False,
    "planTier": "individual",
    "currentPeriodEnd": "2026-11-10T00:00:00Z",
    "paidSats": 25000,
    "paymentHash": SERVER_PAYMENT_HASH,
})


def _expected_hash() -> str:
    return hashlib.sha256(bytes.fromhex(FIXTURE_PREIMAGE)).hexdigest()


def _api(configured: bool = True, key: "str | None" = FIXTURE_KEY):
    return SimpleNamespace(is_configured=configured, api_key=key)


def _approval(level, **kwargs):
    return ApprovalCheckResult(
        level=level,
        amount_sats=kwargs.get("amount_sats", 50000),
        amount_usd=kwargs.get("amount_usd", Decimal("25.00")),
        denial_reason=kwargs.get("denial_reason"),
        remaining_session_budget_usd=kwargs.get("remaining_session_budget_usd", Decimal("50.00")),
    )


def _budget_with(level, **kwargs):
    budget = MagicMock()
    budget.check_approval_level = AsyncMock(return_value=_approval(level, **kwargs))
    budget.record_spend = MagicMock()
    budget.record_payment_time = MagicMock()
    pending = make_pending(nonce="ABC123", tool_name=TOOL)
    setup_delivered(budget, pending=pending)
    budget.validate_and_consume_confirmation = MagicMock(return_value=pending)
    return budget


def _paid_client(paid_sats: "int | None" = 25000, body: str = _RENEWED):
    client = AsyncMock()
    client.fetch = AsyncMock(return_value=(body, paid_sats, None))
    return client


def _raising_client(err: BaseException):
    client = AsyncMock()
    client.fetch = AsyncMock(side_effect=err)
    return client


def _paid_error(message: str, amount: int = 25000, token: "str | None" = None) -> L402Error:
    err = L402Error(message)
    err.amount_paid = amount
    err.l402_token = token
    return err


async def _renew(**kwargs) -> str:
    kwargs.setdefault("api_client", _api())
    kwargs.setdefault("l402_client", _paid_client())
    return await renew_lightning_enable_subscription(**kwargs)


# ── API key ─────────────────────────────────────────────────────────────────


class TestApiKeyGate:
    @pytest.mark.asyncio
    async def test_no_api_client_points_at_create_account_and_does_not_fetch(self):
        client = _paid_client()
        result = json.loads(await renew_lightning_enable_subscription(l402_client=client, api_client=None))
        assert result["success"] is False
        assert result["error"] == PRODUCER_API_KEY_REQUIRED
        assert "create_lightning_enable_account" in result["error"]
        client.fetch.assert_not_called()

    @pytest.mark.asyncio
    @pytest.mark.parametrize("configured,key", [(False, None), (False, FIXTURE_KEY), (True, ""), (True, "   "), (True, None)])
    async def test_unconfigured_or_blank_key_refuses_before_any_fetch(self, configured, key):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.AUTO_APPROVE)
        result = json.loads(await renew_lightning_enable_subscription(
            l402_client=client, budget_service=budget, api_client=_api(configured, key),
        ))
        assert result["success"] is False
        assert "create_lightning_enable_account" in result["error"]
        client.fetch.assert_not_called()
        budget.check_approval_level.assert_not_called()

    @pytest.mark.asyncio
    async def test_missing_wallet_returns_error(self):
        result = json.loads(await renew_lightning_enable_subscription(l402_client=None, api_client=_api()))
        assert result["success"] is False
        assert "No wallet configured" in result["error"]


# ── Budget / confirmation ───────────────────────────────────────────────────


class TestBudgetGate:
    @pytest.mark.asyncio
    async def test_budget_deny_blocks_and_does_not_fetch(self):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.DENY, denial_reason="over session limit")
        result = json.loads(await _renew(l402_client=client, budget_service=budget))
        assert result["success"] is False
        assert "denied by budget policy" in result["error"]
        assert "over session limit" in result["error"]
        client.fetch.assert_not_called()
        budget.record_spend.assert_not_called()

    @pytest.mark.asyncio
    async def test_gate_runs_on_the_default_50000_sat_ceiling(self):
        budget = _budget_with(ApprovalLevel.AUTO_APPROVE)
        await _renew(budget_service=budget)
        budget.check_approval_level.assert_awaited_once_with(50000)

    @pytest.mark.asyncio
    @pytest.mark.parametrize("channel", DELIVERING_CHANNELS)
    async def test_confirmation_required_never_leaks_the_code(self, channel):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.FORM_CONFIRM)
        setup_delivered(budget, channel, nonce="SECRET1", tool_name=TOOL)

        result_str = await _renew(l402_client=client, budget_service=budget)
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["requiresConfirmation"] is True
        assert result["confirmationChannel"] == channel.value
        assert "howToConfirm" in result
        assert "expiresInSeconds" in result
        assert "SECRET1" not in result_str
        assert "nonce" not in result
        client.fetch.assert_not_called()

        # The dispatched request is bound to this tool and the renew endpoint.
        request = budget.request_confirmation.call_args[0][0]
        assert request.tool_name == TOOL
        assert request.amount_sats == 50000
        assert request.destination.endswith("/api/merchant/subscription/renew")

    @pytest.mark.asyncio
    async def test_refuse_channel_refuses_without_paying(self):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.FORM_CONFIRM)
        setup_refused(budget)

        result = json.loads(await _renew(l402_client=client, budget_service=budget))

        assert result["success"] is False
        assert result["requiresConfirmation"] is False
        assert result["confirmationChannel"] == "refuse"
        assert "confirmation.channel" in result["error"]
        client.fetch.assert_not_called()

    @pytest.mark.asyncio
    async def test_human_relayed_nonce_is_bound_to_tool_and_renew_url(self):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.FORM_CONFIRM)

        result = json.loads(await _renew(
            l402_client=client, budget_service=budget, max_sats=30000, confirmation_nonce=" abc123 ",
        ))

        args = budget.validate_and_consume_confirmation.call_args[0]
        assert args[0] == "ABC123"
        assert args[1] == 30000
        assert args[2] == TOOL
        assert args[3].endswith("/api/merchant/subscription/renew")
        assert result["success"] is True
        client.fetch.assert_awaited_once()
        # PASSIVE: the client records spend + cooldown once inside the payment leg.
        budget.record_spend.assert_not_called()
        budget.record_payment_time.assert_not_called()

    @pytest.mark.asyncio
    async def test_invalid_nonce_refuses_without_paying(self):
        client = _paid_client()
        budget = _budget_with(ApprovalLevel.FORM_CONFIRM)
        budget.validate_and_consume_confirmation = MagicMock(return_value=None)

        result = json.loads(await _renew(
            l402_client=client, budget_service=budget, confirmation_nonce="WRONG1",
        ))

        assert result["success"] is False
        assert "Confirmation code is invalid" in result["error"]
        client.fetch.assert_not_called()


# ── The request ─────────────────────────────────────────────────────────────


class TestRenewRequest:
    @pytest.mark.asyncio
    async def test_posts_empty_json_with_api_key_header(self):
        client = _paid_client()
        await _renew(l402_client=client)

        client.fetch.assert_awaited_once()
        kwargs = client.fetch.call_args.kwargs
        assert kwargs["url"].endswith("/api/merchant/subscription/renew")
        assert kwargs["method"] == "POST"
        assert kwargs["body"] == "{}"
        assert kwargs["headers"]["X-Api-Key"] == "fixture-string-key"
        assert kwargs["headers"]["Content-Type"] == "application/json"
        assert kwargs["max_sats"] == 50000
        # A3: POST is only reachable through the internal first-party allowance.
        assert kwargs["first_party_write"] is True

    @pytest.mark.asyncio
    async def test_base_url_honors_lightning_enable_api_url(self, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "https://sandbox.example.com/")
        client = _paid_client()
        await _renew(l402_client=client)
        assert client.fetch.call_args.kwargs["url"] == "https://sandbox.example.com/api/merchant/subscription/renew"

    @pytest.mark.asyncio
    async def test_unexpanded_placeholder_falls_back_to_default_base(self, monkeypatch):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "${LIGHTNING_ENABLE_API_URL}")
        client = _paid_client()
        await _renew(l402_client=client)
        assert client.fetch.call_args.kwargs["url"] == "https://api.lightningenable.com/api/merchant/subscription/renew"


# ── Success ─────────────────────────────────────────────────────────────────


class TestRenewSuccess:
    @pytest.mark.asyncio
    async def test_success_returns_period_and_payment_details(self):
        result = json.loads(await _renew())
        assert result["success"] is True
        assert result["currentPeriodEnd"] == "2026-11-10T00:00:00Z"
        assert result["paidSats"] == 25000
        assert result["paymentHash"] == SERVER_PAYMENT_HASH
        assert result["alreadyCredited"] is False
        assert result["planTier"] == "individual"
        assert result["activation"] == {"paid": True, "amountSats": 25000}
        assert "receipt_written" in result
        assert "2026-11-10T00:00:00Z" in result["message"]

    @pytest.mark.asyncio
    async def test_already_credited_says_so(self):
        body = json.dumps({**json.loads(_RENEWED), "alreadyCredited": True})
        result = json.loads(await _renew(l402_client=_paid_client(body=body)))
        assert result["success"] is True
        assert result["alreadyCredited"] is True
        assert "already credited" in result["message"]

    @pytest.mark.asyncio
    async def test_success_never_echoes_the_api_key(self, caplog):
        with caplog.at_level(logging.DEBUG):
            result = await _renew()
        assert FIXTURE_KEY not in result
        assert FIXTURE_KEY not in caplog.text

    @pytest.mark.asyncio
    async def test_success_writes_durable_receipt_via_wallet_seam(self, tmp_path):
        from lightning_enable_mcp.receipt_seam import ReceiptRecordingWallet
        from lightning_enable_mcp.receipt_service import ReceiptService

        receipts = ReceiptService(wallet_label="unknown", receipts_path=tmp_path / "receipts.jsonl")

        class NWCWallet:  # noqa: N801 - class name drives the wallet label
            async def pay_invoice(self, bolt11, *a, **k):
                return FIXTURE_PREIMAGE

        seam = ReceiptRecordingWallet(NWCWallet(), receipts, None)

        async def fetch(url, method, headers, body, max_sats, *, first_party_write=False):
            await seam.pay_invoice("lnbc-placeholder")
            return (_RENEWED, 25000, None)

        result = json.loads(await _renew(
            l402_client=SimpleNamespace(fetch=fetch),
            budget_service=_budget_with(ApprovalLevel.AUTO_APPROVE),
        ))

        assert result["success"] is True
        assert result["receipt_written"] is True
        recs = receipts.read_recent(10)
        assert len(recs) == 1
        assert recs[0]["kind"] == "l402"
        assert recs[0]["context"] == "l402_subscription_renewal"

    @pytest.mark.asyncio
    async def test_non_json_response_keeps_paid_signal(self):
        result = json.loads(await _renew(l402_client=_paid_client(body="<html>gateway error</html>")))
        assert result["success"] is False
        assert "not valid JSON" in result["error"]
        assert result["activation"]["paid"] is True
        assert "Do NOT re-run" in result["warning"]

    @pytest.mark.asyncio
    async def test_missing_period_end_keeps_paid_signal(self):
        body = json.dumps({"success": True, "planTier": "individual"})
        result = json.loads(await _renew(l402_client=_paid_client(body=body)))
        assert result["success"] is False
        assert "currentPeriodEnd" in result["error"]
        assert result["activation"]["paid"] is True
        assert "Do NOT re-run" in result["warning"]


# ── Paid-but-failed (money already left the wallet) ─────────────────────────


class TestPaidButFailed:
    @pytest.mark.asyncio
    async def test_paid_but_refused_409_surfaces_paid_signal_error_code_and_do_not_retry(self):
        err = _paid_error(
            'Request failed after payment: 409 {"error":"prepaid_cap_reached","message":"already prepaid"}',
            token=f"{FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}",
        )
        budget = _budget_with(ApprovalLevel.AUTO_APPROVE)

        result_str = await _renew(l402_client=_raising_client(err), budget_service=budget)
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["errorCode"] == "prepaid_cap_reached"
        assert result["statusCode"] == 409
        assert result["activation"] == {"paid": True, "amountSats": 25000}
        assert "receipt_written" in result
        assert "Do NOT re-run" in result["warning"]
        assert "support@lightningenable.com" in result["warning"]
        # Support needs the payment hash; it is derived, the preimage stays out.
        assert result["paymentHash"] == _expected_hash()
        assert FIXTURE_PREIMAGE not in result_str
        assert FIXTURE_MACAROON not in result_str
        assert FIXTURE_KEY not in result_str
        # PASSIVE: the client recorded the spend once before raising.
        budget.record_spend.assert_not_called()

    @pytest.mark.asyncio
    async def test_paid_but_pending_does_not_blame_the_wallet(self):
        err = PaymentPendingError(
            "Payment has not settled yet (tracking ID: strike-123) — it may still succeed or fail. "
            "Do not retry it; check its status with the provider.",
            provider="strike",
            tracking_id="strike-123",
        )
        err.amount_paid = 25000
        result_str = await _renew(l402_client=_raising_client(err))
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["activation"] == {"paid": True, "amountSats": 25000}
        assert "Do NOT re-run" in result["warning"]
        assert "do not re-pay" in result["hint"]
        assert "Check wallet balance" not in result_str

    @pytest.mark.asyncio
    async def test_unpaid_challenge_failure_does_not_claim_paid(self):
        from lightning_enable_mcp.l402_client import L402BudgetExceededError

        err = L402BudgetExceededError("Invoice amount 25000 sats exceeds maximum 1000 sats")
        result = json.loads(await _renew(l402_client=_raising_client(err), max_sats=1000))

        assert result["success"] is False
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert "warning" not in result
        assert "no payment was made" in result["hint"]

    @pytest.mark.asyncio
    async def test_unpaid_409_surfaces_server_error_code_verbatim(self):
        err = L402Error(
            'Request failed: 409 {"error":"stripe_subscription_active","message":"This account is billed by card."}'
        )
        result = json.loads(await _renew(l402_client=_raising_client(err)))

        assert result["success"] is False
        assert result["errorCode"] == "stripe_subscription_active"
        assert result["statusCode"] == 409
        assert "billed by card" in result["error"]
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert "warning" not in result

    @pytest.mark.asyncio
    async def test_error_code_survives_a_truncated_server_body(self):
        # L402Client caps the body at 200 chars, so the JSON can arrive cut off.
        body = '{"error":"business_plan_contact_support","message":"' + ("x" * 300)
        err = L402Error(f"Request failed: 409 {body[:200]}")
        result = json.loads(await _renew(l402_client=_raising_client(err)))
        assert result["errorCode"] == "business_plan_contact_support"

    @pytest.mark.asyncio
    async def test_non_identifier_error_is_not_surfaced_as_a_code(self):
        err = L402Error('Request failed: 500 {"error":"Something Broke Badly!"}')
        result = json.loads(await _renew(l402_client=_raising_client(err)))
        assert result["errorCode"] is None

    @pytest.mark.asyncio
    async def test_rejected_api_key_hint_names_the_key_setting(self):
        err = L402Error('Request failed: 401 {"error":"invalid_api_key","message":"bad key"}')
        result = json.loads(await _renew(l402_client=_raising_client(err)))
        assert result["statusCode"] == 401
        assert "LIGHTNING_ENABLE_API_KEY" in result["hint"]
        assert result["activation"]["paid"] is False

    @pytest.mark.asyncio
    async def test_throw_after_receipt_recorded_but_no_amount_still_flags_paid(self):
        async def fetch(url, method, headers, body, max_sats, *, first_party_write=False):
            # The wallet seam recorded a receipt write under this call, then the client blew up
            # without attaching amount_paid.
            PaymentReceiptScope.current().record_write(True)
            raise ConnectionError(f"connection reset after paying with {FIXTURE_KEY}")

        result_str = await _renew(l402_client=SimpleNamespace(fetch=fetch))
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["receipt_written"] is True
        assert result["activation"]["paid"] is True
        assert "may have been taken" in result["warning"]
        assert "Do NOT re-run" in result["warning"]
        assert "support@lightningenable.com" in result["warning"]
        assert FIXTURE_KEY not in result_str

    @pytest.mark.asyncio
    async def test_paid_redirect_replaces_the_retry_with_token_advice(self):
        from lightning_enable_mcp.l402_client import L402RedirectError

        err = L402RedirectError("https://api.example.com/elsewhere", 302)
        err.amount_paid = 25000
        err.l402_token = f"{FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}"
        result_str = await _renew(l402_client=_raising_client(err))
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["activation"] == {"paid": True, "amountSats": 25000}
        assert result["statusCode"] == 302
        assert "redirect" in result["error"]
        assert "Do NOT pay again" in result["error"]
        assert "Call this tool again" not in result_str
        # Not the in-flight / no-preimage hint the None status used to select.
        assert "redirected" in result["hint"]
        assert "in flight" not in result["hint"]
        assert "Do NOT re-run" in result["warning"]
        assert result["paymentHash"] == _expected_hash()
        assert FIXTURE_PREIMAGE not in result_str

    @pytest.mark.asyncio
    async def test_plain_throw_without_payment_keeps_plain_shape(self):
        result_str = await _renew(
            l402_client=_raising_client(RuntimeError(f"boom with {FIXTURE_KEY} and le_live_otherkey"))
        )
        result = json.loads(result_str)

        assert result["success"] is False
        assert result["receipt_written"] is None
        assert "activation" not in result
        assert "warning" not in result
        assert FIXTURE_KEY not in result_str
        assert "otherkey" not in result_str


# ── Key redaction / scrubbing ───────────────────────────────────────────────


class TestKeyNeverEscapes:
    @pytest.mark.asyncio
    async def test_server_echoing_the_configured_key_is_redacted(self, caplog):
        err = L402Error(
            f'Request failed: 401 {{"error":"invalid_api_key","message":"key {FIXTURE_KEY} is not valid"}}'
        )
        with caplog.at_level(logging.DEBUG):
            result_str = await _renew(l402_client=_raising_client(err))

        assert FIXTURE_KEY not in result_str
        assert FIXTURE_KEY not in caplog.text
        assert json.loads(result_str)["errorCode"] == "invalid_api_key"

    @pytest.mark.asyncio
    async def test_paid_error_echoing_the_key_is_redacted(self, caplog):
        err = _paid_error(f"Request failed after payment: 500 key={FIXTURE_KEY}")
        with caplog.at_level(logging.DEBUG):
            result_str = await _renew(l402_client=_raising_client(err))
        assert FIXTURE_KEY not in result_str
        assert FIXTURE_KEY not in caplog.text
        assert json.loads(result_str)["activation"]["paid"] is True

    @pytest.mark.asyncio
    async def test_server_body_is_scrubbed_and_truncated(self):
        leaky = "Request failed: 500 le_live_leakedkey :: " + ("y" * 400)
        result = json.loads(await _renew(l402_client=_raising_client(L402Error(leaky))))
        assert "leakedkey" not in result["error"]
        assert len(result["error"]) <= 203


# ── Server dispatch ─────────────────────────────────────────────────────────


async def _call_tool(server, name: str, arguments: dict) -> str:
    from mcp.types import CallToolRequest, CallToolRequestParams

    handler = server.server.request_handlers[CallToolRequest]
    req = CallToolRequest(method="tools/call", params=CallToolRequestParams(name=name, arguments=arguments))
    result = await handler(req)
    return result.root.content[0].text


class TestServerDispatch:
    @pytest.mark.asyncio
    async def test_call_tool_routes_with_the_servers_api_client_and_default_ceiling(self):
        from lightning_enable_mcp.server import LightningEnableServer

        server = LightningEnableServer()
        # Pre-set wallet + l402 client so call_tool skips _initialize_services.
        server.wallet = MagicMock()
        server.l402_client = _paid_client()
        server.api_client = _api()

        text = await _call_tool(server, TOOL, {})
        data = json.loads(text)

        assert data["success"] is True
        kwargs = server.l402_client.fetch.call_args.kwargs
        assert kwargs["headers"]["X-Api-Key"] == FIXTURE_KEY
        assert kwargs["max_sats"] == 50000
        assert FIXTURE_KEY not in text

    def test_the_tool_needs_a_wallet(self):
        from lightning_enable_mcp.server import LightningEnableServer

        assert TOOL not in LightningEnableServer._WALLET_FREE_TOOLS
        assert LightningEnableServer()._requires_wallet(TOOL, {}) is True


# ── Schema ──────────────────────────────────────────────────────────────────


class TestSchema:
    def test_schema_has_only_optional_ceiling_and_nonce(self):
        schema = RENEW_LIGHTNING_ENABLE_SUBSCRIPTION_TOOL.inputSchema
        assert RENEW_LIGHTNING_ENABLE_SUBSCRIPTION_TOOL.name == TOOL
        assert set(schema["properties"]) == {"max_sats", "confirmation_nonce"}
        assert schema["properties"]["max_sats"]["default"] == 50000
        assert not schema.get("required")


# ── Retryable 503 after payment (renewal_unavailable / renewal_contended) ────────
#
# The API answers these AFTER verifying a paid token when it cannot read the renewal
# price floor (renewal_unavailable) or the account row is contended (renewal_contended).
# Nothing was credited, and the SAME Authorization header is credited at most once on a
# retry. The tool must keep the paid credential and resend it on the next call, never a
# new invoice. Parity: the .NET RenewSubscriptionToolTests "Retryable 503" section.


@pytest.fixture(autouse=True)
def _isolated_pending_dir(tmp_path, monkeypatch):
    """Every test gets its own pending-credential directory, never the real home."""
    from lightning_enable_mcp.tools import renew_subscription as mod

    pending = tmp_path / "renewal"
    monkeypatch.setattr(mod, "_PENDING_DIR_OVERRIDE", pending)
    # The renew URL (and so the file name) depends on this; tests set it explicitly.
    monkeypatch.delenv("LIGHTNING_ENABLE_API_URL", raising=False)
    return pending


def _unavailable_503(code: str = "renewal_unavailable") -> str:
    return "Request failed after payment: 503 " + json.dumps({
        "error": code,
        "message": "Could not check this renewal right now; nothing was credited. Your payment is "
                   "safe: retry this exact request with the same Authorization header in a moment; "
                   "it is credited at most once.",
    })


def _paid_retryable_client(code: str = "renewal_unavailable"):
    return _raising_client(_paid_error(
        _unavailable_503(code), token=f"{FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}"
    ))


def _api_with_redeem(result=None, side_effect=None, key: str = FIXTURE_KEY):
    redeem = AsyncMock(return_value=result, side_effect=side_effect)
    return SimpleNamespace(is_configured=True, api_key=key, redeem_subscription_renewal=redeem)


def _redeem_ok(body: str = _RENEWED) -> dict:
    return {"success": True, "data": json.loads(body), "httpStatus": 200}


def _redeem_problem(status: int, code: str, retry_after: "int | None" = None) -> dict:
    result = {
        "success": False,
        "error": f"fixture-string-server-message for {code}",
        "httpStatus": status,
        "errorCode": code,
    }
    if retry_after is not None:
        result["retryAfterSeconds"] = retry_after
    return result


def _pending_files(pending_dir) -> list:
    return list(pending_dir.glob("*.json")) if pending_dir.exists() else []


class TestRetryableAfterPayment:
    @pytest.mark.asyncio
    @pytest.mark.parametrize("code", ["renewal_unavailable", "renewal_contended"])
    async def test_paid_then_retryable_503_reports_temporary_and_safe_to_retry(self, code, _isolated_pending_dir):
        text = await _renew(l402_client=_paid_retryable_client(code))
        result = json.loads(text)

        assert result["success"] is False
        assert result["errorCode"] == code
        assert result["statusCode"] == 503
        assert result["retryable"] is True
        assert result["retryAfterSeconds"] == 5
        assert result["credentialSaved"] is True
        assert result["activation"] == {"paid": True, "amountSats": 25000}
        assert result["paymentHash"] == _expected_hash()
        assert "temporary" in result["message"]
        assert f"Call {TOOL} again" in result["message"]
        assert "does not pay a new invoice" in result["message"]
        # Not the paid-but-failed "do not re-run, contact support" shape.
        assert "warning" not in result
        assert "Do NOT re-run" not in text
        assert "Retrying would pay a new invoice" not in text
        for secret in (FIXTURE_PREIMAGE, FIXTURE_MACAROON, FIXTURE_KEY):
            assert secret not in text
        assert len(_pending_files(_isolated_pending_dir)) == 1

    @pytest.mark.asyncio
    async def test_saved_file_holds_the_credential_not_the_api_key(self, _isolated_pending_dir):
        import os
        import stat
        import sys

        await _renew(l402_client=_paid_retryable_client())

        (path,) = _pending_files(_isolated_pending_dir)
        saved = path.read_text()
        assert FIXTURE_MACAROON in saved and FIXTURE_PREIMAGE in saved
        assert FIXTURE_KEY not in saved
        if sys.platform != "win32":
            assert stat.S_IMODE(os.stat(path).st_mode) == 0o600

    @pytest.mark.asyncio
    async def test_next_call_resends_the_same_credential_and_never_pays_again(self, _isolated_pending_dir):
        client = _paid_retryable_client()
        await _renew(l402_client=client)

        api = _api_with_redeem(_redeem_ok())
        budget = _budget_with(ApprovalLevel.AUTO_APPROVE)
        text = await _renew(l402_client=client, api_client=api, budget_service=budget)
        result = json.loads(text)

        assert result["success"] is True
        assert result["resubmitted"] is True
        assert result["currentPeriodEnd"] == "2026-11-10T00:00:00Z"
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert result["previousPayment"]["amountSats"] == 25000
        assert "paid nothing" in result["message"]
        # One paid fetch across both calls; the resend carried that payment's credential.
        assert client.fetch.await_count == 1
        api.redeem_subscription_renewal.assert_awaited_once_with(
            DEFAULT_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE
        )
        # A resend spends nothing, so it is not budget-gated or confirmed.
        budget.check_approval_level.assert_not_called()
        for secret in (FIXTURE_PREIMAGE, FIXTURE_MACAROON, FIXTURE_KEY):
            assert secret not in text
        assert _pending_files(_isolated_pending_dir) == []

    @pytest.mark.asyncio
    @pytest.mark.parametrize("status,code", [
        (503, "renewal_unavailable"), (503, "renewal_contended"), (500, "internal_error"),
    ])
    async def test_resend_still_unavailable_keeps_the_credential_and_stays_retryable(
        self, status, code, _isolated_pending_dir
    ):
        client = _paid_retryable_client()
        await _renew(l402_client=client)

        text = await _renew(l402_client=client, api_client=_api_with_redeem(_redeem_problem(status, code, 7)))
        result = json.loads(text)

        assert result["success"] is False
        assert result["resubmitted"] is True
        assert result["retryable"] is True
        assert result["retryAfterSeconds"] == 7
        assert result["errorCode"] == code
        assert result["activation"]["paid"] is False
        assert result["previousPayment"]["paymentHash"] == _expected_hash()
        assert "Do NOT re-run" not in text
        assert client.fetch.await_count == 1
        assert len(_pending_files(_isolated_pending_dir)) == 1

    @pytest.mark.asyncio
    async def test_resend_transport_failure_keeps_the_credential(self, _isolated_pending_dir):
        client = _paid_retryable_client()
        await _renew(l402_client=client)

        api = _api_with_redeem(side_effect=ConnectionError("connection reset"))
        result = json.loads(await _renew(l402_client=client, api_client=api))

        assert result["success"] is False
        assert result["retryable"] is True
        assert client.fetch.await_count == 1
        assert len(_pending_files(_isolated_pending_dir)) == 1

    @pytest.mark.asyncio
    async def test_resend_refused_401_clears_the_credential_and_says_contact_support(self, _isolated_pending_dir):
        client = _paid_retryable_client()
        await _renew(l402_client=client)

        api = _api_with_redeem(_redeem_problem(401, "invalid_l402_token"))
        result = json.loads(await _renew(l402_client=client, api_client=api))

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["errorCode"] == "invalid_l402_token"
        assert "support@lightningenable.com" in result["warning"]
        assert _expected_hash() in result["warning"]
        assert "new invoice" in result["warning"]
        assert client.fetch.await_count == 1
        assert _pending_files(_isolated_pending_dir) == []

    @pytest.mark.asyncio
    async def test_pending_credential_of_another_api_key_is_not_resent(self):
        await _renew(l402_client=_paid_retryable_client())

        api = _api_with_redeem(_redeem_ok(), key="fixture-string-other-merchant-key")
        client = _paid_client()
        result = json.loads(await _renew(l402_client=client, api_client=api))

        assert result["success"] is True
        api.redeem_subscription_renewal.assert_not_called()
        client.fetch.assert_awaited_once()

    @pytest.mark.asyncio
    async def test_credential_cannot_be_saved_falls_back_to_do_not_rerun(self, _isolated_pending_dir):
        # A FILE where the directory should be: the save fails, so a re-run could not
        # resend the credential and would pay again. The tool must then say do not re-run.
        _isolated_pending_dir.parent.mkdir(parents=True, exist_ok=True)
        _isolated_pending_dir.write_text("fixture-string-not-a-directory")

        text = await _renew(l402_client=_paid_retryable_client())
        result = json.loads(text)

        assert result["success"] is False
        assert result["credentialSaved"] is False
        assert result["retryable"] is False
        assert result["activation"]["paid"] is True
        assert "Do NOT re-run" in result["warning"]
        assert "support@lightningenable.com" in result["warning"]
        assert FIXTURE_PREIMAGE not in text and FIXTURE_MACAROON not in text

    @pytest.mark.asyncio
    @pytest.mark.parametrize("code", ["renewal_unavailable", "challenge_persist_failed", "upstream_unavailable"])
    async def test_unpaid_503_transient_reports_retryable_nothing_charged(self, code, _isolated_pending_dir):
        err = L402Error("Request failed: 503 " + json.dumps({"error": code, "message": "fixture-string-try-again"}))
        result = json.loads(await _renew(l402_client=_raising_client(err)))

        assert result["success"] is False
        assert result["errorCode"] == code
        assert result["retryable"] is True
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert "temporary" in result["hint"]
        assert "Nothing was charged" in result["hint"]
        assert "same answer" not in result["hint"]
        assert _pending_files(_isolated_pending_dir) == []


class TestRedeemWire:
    """LightningEnableApiClient.redeem_subscription_renewal: the wallet-less resend.
    Parity: the .NET RedeemSubscriptionRenewalTests."""

    @staticmethod
    def _client(
        status: int,
        body: dict,
        retry_after: "int | None" = None,
        extra_headers: "dict | None" = None,
        base: str = "https://api.example.test",
    ):
        import os
        from unittest.mock import patch

        import httpx

        from lightning_enable_mcp.lightning_enable_api import LightningEnableApiClient

        seen: list = []

        def handler(request: httpx.Request) -> httpx.Response:
            seen.append(request)
            headers = {"Retry-After": str(retry_after)} if retry_after is not None else {}
            headers.update(extra_headers or {})
            return httpx.Response(status, json=body, headers=headers)

        env = {"LIGHTNING_ENABLE_API_KEY": FIXTURE_KEY, "LIGHTNING_ENABLE_API_URL": base}
        with patch.dict(os.environ, env, clear=True):
            client = LightningEnableApiClient()
        client._client = httpx.AsyncClient(
            transport=httpx.MockTransport(handler), headers=dict(client._client.headers)
        )
        return client, seen

    @pytest.mark.asyncio
    async def test_posts_the_l402_credential_and_the_api_key_to_the_renew_route(self):
        client, seen = self._client(200, {"success": True, "currentPeriodEnd": "2026-11-10T00:00:00Z"})

        result = await client.redeem_subscription_renewal(WIRE_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

        assert result["success"] is True
        assert result["data"]["currentPeriodEnd"] == "2026-11-10T00:00:00Z"
        (request,) = seen
        assert request.method == "POST"
        assert str(request.url) == "https://api.example.test/api/merchant/subscription/renew"
        assert request.headers["Authorization"] == f"L402 {FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}"
        assert request.headers["X-Api-Key"] == FIXTURE_KEY
        assert json.loads(request.content) == {}

    @pytest.mark.asyncio
    async def test_503_renewal_unavailable_returns_the_code_and_retry_after(self):
        client, seen = self._client(
            503, {"error": "renewal_unavailable", "message": "nothing was credited"}, retry_after=5
        )

        result = await client.redeem_subscription_renewal(WIRE_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

        assert result["success"] is False
        assert result["httpStatus"] == 503
        assert result["errorCode"] == "renewal_unavailable"
        assert result["retryAfterSeconds"] == 5
        assert FIXTURE_PREIMAGE not in json.dumps(result)
        assert len(seen) == 1  # one request per call: no retry loop

    @pytest.mark.asyncio
    async def test_402_is_a_failure_never_a_payment(self):
        client, seen = self._client(402, {"invoice": "lnbc1fixture", "macaroon": "fixture-string-other"})

        result = await client.redeem_subscription_renewal(WIRE_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

        assert result["success"] is False
        assert result["httpStatus"] == 402
        assert len(seen) == 1

    @pytest.mark.asyncio
    async def test_posts_to_the_given_renew_url_not_the_clients_own_base(self):
        # The client's base is a literal unexpanded placeholder; the resend must still go to
        # the URL the credential was saved for (review S1).
        client, seen = self._client(
            200, {"success": True, "currentPeriodEnd": "2026-11-10T00:00:00Z"},
            base="${LIGHTNING_ENABLE_API_URL}",
        )

        result = await client.redeem_subscription_renewal(DEFAULT_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

        assert result["success"] is True
        (request,) = seen
        assert str(request.url) == DEFAULT_RENEW_URL

    @pytest.mark.asyncio
    async def test_a_redirect_is_not_followed_and_comes_back_as_a_failure(self):
        client, seen = self._client(
            307, {}, extra_headers={"Location": "https://elsewhere.example.test/api/merchant/subscription/renew"}
        )

        result = await client.redeem_subscription_renewal(WIRE_RENEW_URL, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

        assert result["success"] is False
        assert result["httpStatus"] == 307
        assert len(seen) == 1  # the credential never went to the redirect target


# ── Resend outcome mapping (review B1) ──────────────────────────────────────────
#
# On the resend, the status alone does not decide whether the paid credential can still
# be credited: the API sends transient 4xx on this path (429 from three limiters, 408
# from the front end). Only a recognised terminal error CODE removes the file; anything
# unrecognised keeps it. Parity: the .NET RenewSubscriptionToolTests "Resend mapping".


async def _saved_then_resend(result=None, side_effect=None):
    """First call: paid + 503 renewal_unavailable (credential saved). Second call: the
    resend answers ``result``. Returns (second_result_text, l402_client, api)."""
    client = _paid_retryable_client()
    await _renew(l402_client=client)
    api = _api_with_redeem(result, side_effect=side_effect)
    text = await _renew(l402_client=client, api_client=api)
    return text, client, api


class TestResendMapping:
    @pytest.mark.asyncio
    @pytest.mark.parametrize("status,code,retry_after,expected_wait", [
        (429, "Too many requests", 9, 9),
        (429, "Too many failed authentication attempts", 120, 60),
        (429, "fixture_renewal_bucket", None, 5),
        (408, None, None, 5),
        (425, None, 3, 3),
        (502, None, None, 5),
        (307, None, None, 5),
    ])
    async def test_transient_answers_keep_the_file_and_stay_retryable(
        self, status, code, retry_after, expected_wait, _isolated_pending_dir
    ):
        problem = {"success": False, "error": "fixture-string-server-message", "httpStatus": status}
        if code is not None:
            problem["errorCode"] = code
        if retry_after is not None:
            problem["retryAfterSeconds"] = retry_after

        text, client, api = await _saved_then_resend(problem)
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is True
        assert result["retryAfterSeconds"] == expected_wait
        assert result["credentialSaved"] is True
        assert result["statusCode"] == status
        assert result["activation"] == {"paid": False, "amountSats": 0}
        (path,) = _pending_files(_isolated_pending_dir)
        assert result["credentialFile"] == str(path)
        assert str(path) in result["message"]
        assert _expected_hash() in result["message"]
        # How long the saved credential stays usable, and the way out.
        assert isinstance(result["credentialExpiresInHours"], int)
        assert "hours" in result["message"] and "move" in result["message"]
        assert client.fetch.await_count == 1
        api.redeem_subscription_renewal.assert_awaited_once()

    @pytest.mark.asyncio
    @pytest.mark.parametrize("status,code,needle", [
        (409, "stripe_subscription_active", "card subscription"),
        (403, "account_disabled", "support@lightningenable.com"),
        (401, "Invalid API key", "LIGHTNING_ENABLE_API_KEY"),
        (401, "API key required", "LIGHTNING_ENABLE_API_KEY"),
    ])
    async def test_actionable_refusals_keep_the_file_but_are_not_auto_retryable(
        self, status, code, needle, _isolated_pending_dir
    ):
        text, client, _ = await _saved_then_resend(_redeem_problem(status, code))
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["credentialSaved"] is True
        assert result["statusCode"] == status
        (path,) = _pending_files(_isolated_pending_dir)
        assert result["credentialFile"] == str(path)
        assert str(path) in result["message"]
        assert _expected_hash() in result["message"]
        assert "saved" in result["message"]
        assert needle in result["message"]
        assert "new invoice" not in result.get("warning", "")
        assert client.fetch.await_count == 1
        for secret in (FIXTURE_PREIMAGE, FIXTURE_MACAROON, FIXTURE_KEY):
            assert secret not in text

    @pytest.mark.asyncio
    @pytest.mark.parametrize("status,code", [
        (400, "invalid_authorization"),
        (401, "invalid_l402_token"),
        (409, "business_plan_contact_support"),
        (409, "not_eligible"),
    ])
    async def test_terminal_codes_remove_the_file_and_say_contact_support(
        self, status, code, _isolated_pending_dir
    ):
        before = _pending_files(_isolated_pending_dir)
        text, client, _ = await _saved_then_resend(_redeem_problem(status, code))
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["credentialRemoved"] is True
        assert "support@lightningenable.com" in result["warning"]
        assert _expected_hash() in result["warning"]
        assert result["credentialFile"] in result["warning"]
        assert result["credentialFile"].endswith(".json")
        assert client.fetch.await_count == 1
        assert before == []  # sanity: nothing seeded before the first call
        assert _pending_files(_isolated_pending_dir) == []

    @pytest.mark.asyncio
    @pytest.mark.parametrize("status,code", [
        (409, "fixture_unknown_code"),
        (404, None),
        (403, "invalid_l402_token"),  # a terminal code under a status the API never pairs it with
        (409, "prepaid_cap_reached"),  # not sent on the redeem path (mint-time rule)
    ])
    async def test_unrecognised_4xx_keeps_the_file_fail_safe_and_says_so(
        self, status, code, _isolated_pending_dir
    ):
        problem = {"success": False, "error": "fixture-string-server-message", "httpStatus": status}
        if code is not None:
            problem["errorCode"] = code
        text, client, _ = await _saved_then_resend(problem)
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["credentialSaved"] is True
        assert "unrecognized" in result["message"]
        (path,) = _pending_files(_isolated_pending_dir)
        assert str(path) in result["message"]
        assert client.fetch.await_count == 1

    @pytest.mark.asyncio
    async def test_402_on_the_resend_pays_nothing_keeps_the_file_and_is_unexpected(self, _isolated_pending_dir):
        text, client, api = await _saved_then_resend(
            {"success": False, "error": "API returned 402", "httpStatus": 402}
        )
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["credentialSaved"] is True
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert "unexpected" in result["message"]
        assert len(_pending_files(_isolated_pending_dir)) == 1
        # The 402 was not paid: one paid fetch (the first call), one resend.
        assert client.fetch.await_count == 1
        api.redeem_subscription_renewal.assert_awaited_once()


# ── The resend goes to the URL the credential was paid at (review S1) ───────────


class TestResendUrl:
    @pytest.mark.asyncio
    @pytest.mark.parametrize("raw,expected", [
        ("${LIGHTNING_ENABLE_API_URL}", DEFAULT_RENEW_URL),
        ("  https://api.example.test/  ", WIRE_RENEW_URL),
    ])
    async def test_resend_uses_the_normalized_renew_url_the_credential_was_saved_for(
        self, raw, expected, monkeypatch
    ):
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", raw)
        client = _paid_retryable_client()
        await _renew(l402_client=client)
        assert client.fetch.call_args.kwargs["url"] == expected

        api = _api_with_redeem(_redeem_ok())
        result = json.loads(await _renew(l402_client=client, api_client=api))

        assert result["success"] is True
        api.redeem_subscription_renewal.assert_awaited_once_with(expected, FIXTURE_MACAROON, FIXTURE_PREIMAGE)

    def test_padded_url_normalizes_like_dotnet(self, monkeypatch):
        from lightning_enable_mcp.tools import renew_subscription as mod

        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "\t https://api.example.test// \n")
        assert mod._renew_url() == WIRE_RENEW_URL
        monkeypatch.setenv("LIGHTNING_ENABLE_API_URL", "  ${LIGHTNING_ENABLE_API_URL}  ")
        assert mod._renew_url() == DEFAULT_RENEW_URL

    def test_cross_port_file_name_vector(self):
        # Shared fixed vector: the .NET PendingRenewalStoreTests asserts the same names, so
        # a credential saved by one port is found by the other.
        from lightning_enable_mcp.tools import renew_subscription as mod

        assert mod._pending_path("fixture-string-vector-key", DEFAULT_RENEW_URL).name == "renew-9d3a43c6ac2666d0.json"
        assert mod._pending_path("fixture-string-vector-key", WIRE_RENEW_URL).name == "renew-71130dd722fc4aa2.json"


# ── A file that exists but cannot be used is never treated as absent (review S2) ─


def _pending_path_for(key: str = FIXTURE_KEY, url: str = DEFAULT_RENEW_URL):
    from lightning_enable_mcp.tools import renew_subscription as mod

    return mod._pending_path(key, url)


def _seed_pending(
    saved_at: "str | None" = None,
    preimage: str = FIXTURE_PREIMAGE,
    path=None,
    url: str = DEFAULT_RENEW_URL,
):
    from datetime import datetime, timezone

    path = path or _pending_path_for(url=url)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps({
        "version": 1,
        "renewUrl": url,
        "macaroon": FIXTURE_MACAROON,
        "preimage": preimage,
        "paymentHash": hashlib.sha256(bytes.fromhex(preimage)).hexdigest(),
        "paidSats": 25000,
        "savedAt": saved_at or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }))
    return path


class TestUnusablePendingFile:
    @pytest.mark.asyncio
    @pytest.mark.parametrize("kind", ["unreadable", "corrupt", "malformed"])
    async def test_present_but_unusable_file_refuses_to_pay_and_names_the_path(self, kind):
        path = _pending_path_for()
        path.parent.mkdir(parents=True, exist_ok=True)
        if kind == "unreadable":
            path.mkdir()  # exists, cannot be read as a file on any platform
        elif kind == "corrupt":
            path.write_text("{fixture-string-not-json")
        else:
            path.write_text(json.dumps({"renewUrl": DEFAULT_RENEW_URL, "macaroon": FIXTURE_MACAROON,
                                        "preimage": "fixture-string-not-a-preimage"}))

        client = _paid_client()
        budget = _budget_with(ApprovalLevel.AUTO_APPROVE)
        api = _api_with_redeem(_redeem_ok())
        result = json.loads(await _renew(l402_client=client, api_client=api, budget_service=budget))

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert result["credentialFile"] == str(path)
        assert str(path) in result["error"]
        assert "move" in result["error"]
        # The wallet / pay path was never touched, and nothing was resent.
        client.fetch.assert_not_called()
        budget.check_approval_level.assert_not_called()
        api.redeem_subscription_renewal.assert_not_called()
        assert path.exists()


class TestNeverOverwriteADifferentCredential:
    @pytest.mark.asyncio
    async def test_save_keeps_an_existing_different_credential_and_says_so(self, _isolated_pending_dir):
        other_preimage = "a" * 64
        primary = _pending_path_for()

        async def fetch(url, method, headers, body, max_sats, *, first_party_write=False):
            # Another server process saved its own paid credential in the meantime.
            _seed_pending(preimage=other_preimage)
            raise _paid_error(_unavailable_503(), token=f"{FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}")

        text = await _renew(l402_client=SimpleNamespace(fetch=fetch))
        result = json.loads(text)

        assert result["retryable"] is True
        assert result["credentialSaved"] is True
        assert json.loads(primary.read_text())["preimage"] == other_preimage
        assert result["credentialFile"] != str(primary)
        assert _expected_hash()[:16] in result["credentialFile"]
        assert json.loads(open(result["credentialFile"]).read())["preimage"] == FIXTURE_PREIMAGE
        assert result["otherCredentialFile"] == str(primary)
        assert str(primary) in result["message"]
        assert len(_pending_files(_isolated_pending_dir)) == 2

    @pytest.mark.asyncio
    async def test_a_credential_saved_beside_another_is_resent_once_the_first_is_gone(self, _isolated_pending_dir):
        other = "a" * 64
        side = _isolated_pending_dir / f"{_pending_path_for().stem}-{hashlib.sha256(bytes.fromhex(other)).hexdigest()[:16]}.json"
        _seed_pending(preimage=other, path=side)

        api = _api_with_redeem(_redeem_ok())
        client = _paid_client()
        result = json.loads(await _renew(l402_client=client, api_client=api))

        assert result["success"] is True
        assert result["resubmitted"] is True
        api.redeem_subscription_renewal.assert_awaited_once_with(DEFAULT_RENEW_URL, FIXTURE_MACAROON, other)
        client.fetch.assert_not_called()
        assert _pending_files(_isolated_pending_dir) == []

    @pytest.mark.asyncio
    async def test_temp_file_name_is_unique_per_write(self, _isolated_pending_dir):
        # Another process's in-flight temp file must not be deleted or clobbered.
        primary = _pending_path_for()
        primary.parent.mkdir(parents=True, exist_ok=True)
        foreign_tmp = primary.with_name(primary.name + ".tmp")
        foreign_tmp.write_text("fixture-string-other-writer")

        await _renew(l402_client=_paid_retryable_client())

        assert foreign_tmp.read_text() == "fixture-string-other-writer"
        assert primary.exists()
        leftovers = [p for p in _isolated_pending_dir.iterdir() if p.name.endswith(".tmp") and p != foreign_tmp]
        assert leftovers == []

    @pytest.mark.asyncio
    async def test_save_tightens_an_existing_directory_on_posix(self, _isolated_pending_dir):
        import os
        import stat
        import sys

        if sys.platform == "win32":
            pytest.skip("POSIX permissions")
        _isolated_pending_dir.mkdir(parents=True, mode=0o755)
        os.chmod(_isolated_pending_dir, 0o755)

        await _renew(l402_client=_paid_retryable_client())

        assert stat.S_IMODE(os.stat(_isolated_pending_dir).st_mode) == 0o700

    @pytest.mark.asyncio
    async def test_receipt_seam_payment_without_amount_still_saves_the_credential(self, _isolated_pending_dir):
        # Parity with .NET: save whenever the tool knows a payment was made and holds the credential.
        async def fetch(url, method, headers, body, max_sats, *, first_party_write=False):
            PaymentReceiptScope.current().record_write(True)
            err = L402Error(_unavailable_503())
            err.l402_token = f"{FIXTURE_MACAROON}:{FIXTURE_PREIMAGE}"
            raise err

        result = json.loads(await _renew(l402_client=SimpleNamespace(fetch=fetch)))

        assert result["retryable"] is True
        assert result["credentialSaved"] is True
        assert result["activation"] == {"paid": True}
        assert "The renewal payment went through" in result["message"]
        assert len(_pending_files(_isolated_pending_dir)) == 1


# ── Expiry and the way out (review S3) ──────────────────────────────────────────


def _iso_ago(**delta) -> str:
    from datetime import datetime, timedelta, timezone

    return (datetime.now(timezone.utc) - timedelta(**delta)).strftime("%Y-%m-%dT%H:%M:%SZ")


class TestExpiredCredential:
    @pytest.mark.asyncio
    async def test_expired_credential_is_moved_aside_not_resent_and_nothing_is_paid(self, _isolated_pending_dir):
        path = _seed_pending(saved_at=_iso_ago(days=8))
        client = _paid_client()
        api = _api_with_redeem(_redeem_ok())

        text = await _renew(l402_client=client, api_client=api)
        result = json.loads(text)

        assert result["success"] is False
        assert result["retryable"] is False
        assert result["credentialExpired"] is True
        assert result["paymentHash"] == _expected_hash()
        assert result["activation"] == {"paid": False, "amountSats": 0}
        assert "support@lightningenable.com" in result["warning"]
        assert _expected_hash() in result["warning"]
        assert result["credentialFile"].endswith(".expired")
        assert result["credentialFile"] in result["warning"]
        assert not path.exists()
        assert (path.parent / (path.name + ".expired")).exists()
        client.fetch.assert_not_called()
        api.redeem_subscription_renewal.assert_not_called()
        for secret in (FIXTURE_PREIMAGE, FIXTURE_MACAROON, FIXTURE_KEY):
            assert secret not in text

        # The NEXT call renews normally.
        result = json.loads(await _renew(l402_client=client, api_client=api))
        assert result["success"] is True
        client.fetch.assert_awaited_once()
        api.redeem_subscription_renewal.assert_not_called()

    @pytest.mark.asyncio
    async def test_a_credential_inside_its_life_is_still_resent_with_time_left(self, _isolated_pending_dir):
        _seed_pending(saved_at=_iso_ago(days=6))
        api = _api_with_redeem(_redeem_problem(503, "renewal_unavailable", 5))

        result = json.loads(await _renew(l402_client=_paid_client(), api_client=api))

        api.redeem_subscription_renewal.assert_awaited_once()
        assert result["retryable"] is True
        assert result["credentialExpiresInHours"] == 23
        assert "about 23 hours" in result["message"]
        assert "own risk" in result["message"]
