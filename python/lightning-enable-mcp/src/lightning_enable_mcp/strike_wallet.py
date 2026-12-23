"""
Strike Wallet Client

Implements Lightning wallet operations via Strike's REST API.
Allows users to pay Lightning invoices from their Strike balance.

Strike returns preimage via lightning.preImage on execute-payment-quote response.
This enables full L402 authentication support.
Source currency should be set to BTC to pay from BTC balance.

Configuration: Set STRIKE_API_KEY environment variable.
Get your API key from: https://dashboard.strike.me/
"""

import logging
import asyncio
from dataclasses import dataclass, field
from typing import Any
from decimal import Decimal

from .wallet_errors import (
    PaymentProofUnavailableError,
    PreimageUnavailableError,
    is_valid_preimage,
)

try:
    import httpx
except ImportError:
    httpx = None  # type: ignore

logger = logging.getLogger("lightning-enable-mcp.strike")

BASE_URL = "https://api.strike.me/v1"


class StrikeError(Exception):
    """Exception for Strike-related errors.

    ``status_code`` is the HTTP status when Strike answered; ``None`` for a transport
    failure (timeout, connection reset) where the request may or may not have landed.
    """

    def __init__(self, message: str = "", status_code: int | None = None) -> None:
        super().__init__(message)
        self.status_code = status_code


class StrikePaymentError(StrikeError):
    """Exception for payment failures."""
    pass


@dataclass
class StrikeConfig:
    """Strike configuration."""
    api_key: str = field(repr=False)


@dataclass
class CurrencyBalance:
    """Balance for a single currency."""
    currency: str
    available: Decimal
    total: Decimal
    pending: Decimal = Decimal("0")


@dataclass
class MultiCurrencyBalance:
    """Multi-currency balance result."""
    success: bool
    balances: list[CurrencyBalance] = field(default_factory=list)
    error_code: str | None = None
    error_message: str | None = None

    @classmethod
    def succeeded(cls, balances: list[CurrencyBalance]) -> "MultiCurrencyBalance":
        return cls(success=True, balances=balances)

    @classmethod
    def failed(cls, code: str, message: str) -> "MultiCurrencyBalance":
        return cls(success=False, error_code=code, error_message=message)


@dataclass
class TickerResult:
    """BTC price ticker result."""
    success: bool
    btc_usd_price: Decimal | None = None
    error_code: str | None = None
    error_message: str | None = None

    @classmethod
    def succeeded(cls, price: Decimal) -> "TickerResult":
        return cls(success=True, btc_usd_price=price)

    @classmethod
    def failed(cls, code: str, message: str) -> "TickerResult":
        return cls(success=False, error_code=code, error_message=message)


@dataclass
class ExchangeResult:
    """Currency exchange result."""
    success: bool
    exchange_id: str | None = None
    source_currency: str | None = None
    target_currency: str | None = None
    source_amount: Decimal | None = None
    target_amount: Decimal | None = None
    rate: Decimal | None = None
    fee: Decimal | None = None
    state: str | None = None
    error_code: str | None = None
    error_message: str | None = None

    @classmethod
    def succeeded(
        cls,
        exchange_id: str,
        source_currency: str,
        target_currency: str,
        source_amount: Decimal,
        target_amount: Decimal,
        rate: Decimal | None = None,
        fee: Decimal | None = None,
        state: str = "COMPLETED",
    ) -> "ExchangeResult":
        return cls(
            success=True,
            exchange_id=exchange_id,
            source_currency=source_currency,
            target_currency=target_currency,
            source_amount=source_amount,
            target_amount=target_amount,
            rate=rate,
            fee=fee,
            state=state,
        )

    @classmethod
    def failed(cls, code: str, message: str) -> "ExchangeResult":
        return cls(success=False, error_code=code, error_message=message)


@dataclass
class OnChainResult:
    """On-chain payment result.

    ``submitted`` is True once the execute call was ISSUED to the provider. From that
    point funds may have moved, so a failure is not proof that nothing was sent:

    - ``submitted=False`` -> proven pre-submission failure; no funds moved.
    - ``submitted=True, success=True, state=COMPLETED|PENDING`` -> accepted.
    - ``submitted=True, success=False, state=UNKNOWN`` -> ambiguous (timeout, transport
      error, 5xx after execute). Treat as money-moving until verified.
    - ``submitted=True, success=False, state=FAILED`` -> the provider definitively
      rejected / failed the payment; no funds moved.

    ``payment_id`` / ``quote_id`` are populated whenever known.
    """
    success: bool
    payment_id: str | None = None
    txid: str | None = None
    state: str | None = None
    amount_sats: int | None = None
    fee_sats: int | None = None
    error_code: str | None = None
    error_message: str | None = None
    submitted: bool = False
    quote_id: str | None = None

    @classmethod
    def succeeded(
        cls,
        payment_id: str,
        state: str,
        amount_sats: int,
        fee_sats: int = 0,
        txid: str | None = None,
        quote_id: str | None = None,
    ) -> "OnChainResult":
        return cls(
            success=True,
            payment_id=payment_id,
            txid=txid,
            state=state,
            amount_sats=amount_sats,
            fee_sats=fee_sats,
            submitted=True,
            quote_id=quote_id,
        )

    @classmethod
    def failed(cls, code: str, message: str) -> "OnChainResult":
        """Proven pre-submission failure (``submitted=False``)."""
        return cls(success=False, error_code=code, error_message=message)

    @classmethod
    def unknown(
        cls,
        message: str,
        *,
        payment_id: str | None,
        quote_id: str | None,
        amount_sats: int,
        fee_sats: int | None = None,
    ) -> "OnChainResult":
        """Execute was issued but the outcome is unknown — funds may have moved."""
        return cls(
            success=False,
            submitted=True,
            state="UNKNOWN",
            payment_id=payment_id,
            quote_id=quote_id,
            amount_sats=amount_sats,
            fee_sats=fee_sats,
            error_code="OUTCOME_UNKNOWN",
            error_message=message,
        )

    @classmethod
    def provider_failed(
        cls,
        message: str,
        *,
        payment_id: str | None,
        quote_id: str | None,
        amount_sats: int,
    ) -> "OnChainResult":
        """Execute was issued and the provider definitively failed/rejected it."""
        return cls(
            success=False,
            submitted=True,
            state="FAILED",
            payment_id=payment_id,
            quote_id=quote_id,
            amount_sats=amount_sats,
            error_code="PAYMENT_FAILED",
            error_message=message,
        )


class StrikeWallet:
    """
    Strike wallet client for Lightning payments.

    Provides the same core interface as NWCWallet and OpenNodeWallet but uses
    Strike's API. Also supports Strike-specific features like multi-currency
    balances, exchange, and on-chain payments.

    Strike returns preimage via lightning.preImage on execute-payment-quote.
    L402 authentication is fully supported with Strike.
    Source currency should be BTC to pay from BTC balance.
    """

    def __init__(self, api_key: str) -> None:
        """
        Initialize Strike wallet.

        Args:
            api_key: Strike API key from dashboard.strike.me
        """
        if httpx is None:
            raise ImportError(
                "httpx is required for StrikeWallet. Install with: pip install httpx"
            )

        self.config = StrikeConfig(api_key=api_key)
        self._client: httpx.AsyncClient | None = None
        self._connected = False
        # How long send_onchain polls a PENDING on-chain payment before returning it as
        # PENDING (normal: confirmations take ~10+ minutes). Tunable for tests.
        self.onchain_poll_timeout_secs: float = 120
        self.onchain_poll_interval_secs: float = 2.0

    async def connect(self) -> None:
        """Initialize the HTTP client."""
        if self._connected:
            return

        self._client = httpx.AsyncClient(
            base_url=BASE_URL,
            headers={
                "Authorization": f"Bearer {self.config.api_key}",
                "Content-Type": "application/json",
                "Accept": "application/json",
            },
            timeout=30.0,
        )
        self._connected = True
        logger.info("Strike wallet connected")

    async def disconnect(self) -> None:
        """Close the HTTP client."""
        if self._client:
            await self._client.aclose()
        self._connected = False

    async def _request(
        self,
        method: str,
        path: str,
        json_data: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        """
        Make an API request to Strike.

        Args:
            method: HTTP method (GET, POST, PATCH, etc.)
            path: API path (without base URL)
            json_data: Request body data

        Returns:
            Response data dict
        """
        if not self._connected or not self._client:
            await self.connect()

        try:
            response = await self._client.request(
                method=method,
                url=path,
                json=json_data,
            )

            if response.status_code >= 400:
                error_text = response.text
                raise StrikeError(
                    f"API error ({response.status_code}): {error_text}",
                    status_code=response.status_code,
                )

            if response.status_code == 204:  # No content
                return {}

            return response.json()

        except httpx.RequestError as e:
            raise StrikeError(f"Request failed: {e!s}") from e

    async def pay_invoice(self, bolt11: str, amount_sats: int | None = None) -> str:
        """
        Pay a Lightning invoice via Strike.

        Strike returns preimage via lightning.preImage on execute-payment-quote.
        Source currency is BTC to pay from BTC balance.

        Args:
            bolt11: BOLT11 invoice string
            amount_sats: Unused - Strike uses the invoice amount

        Returns:
            The payment preimage (hex) for L402 verification. If this method
            returns, the value IS a real preimage — never a substitute identifier
            such as the Strike payment ID.

        Raises:
            PreimageUnavailableError: Payment completed, but Strike returned no
                usable preimage. Funds ARE gone; carries the payment ID as
                tracking_id. This is NOT a payment failure.
            StrikePaymentError: If payment fails
        """
        logger.info(f"Paying invoice via Strike: {bolt11[:30]}...")

        try:
            # Step 1: Create payment quote
            quote_request = {
                "lnInvoice": bolt11,
                "sourceCurrency": "BTC",
            }

            quote = await self._request("POST", "/payment-quotes/lightning", quote_request)
            quote_id = quote.get("paymentQuoteId")

            if not quote_id:
                raise StrikePaymentError("No payment quote ID returned")

            logger.info(f"Quote created: {quote_id}")

            # Step 2: Execute the payment
            payment = await self._request("PATCH", f"/payment-quotes/{quote_id}/execute")
            payment_id = payment.get("paymentId", quote_id)
            state = payment.get("state", "UNKNOWN")

            logger.info(f"Payment executed: {payment_id}, state: {state}")

            # Step 3: Poll for completion if pending
            if state == "PENDING":
                payment = await self._wait_for_payment(payment_id, timeout_secs=60)
                state = payment.get("state", "UNKNOWN")

            if state == "COMPLETED":
                logger.info(f"Payment completed: {payment_id}")

                # Extract preimage from lightning.preImage (Strike API)
                lightning_details = payment.get("lightning", {})
                preimage = lightning_details.get("preImage") if lightning_details else None
                if is_valid_preimage(preimage):
                    logger.info("Preimage received from Strike, L402 fully supported")
                    return preimage.strip()  # type: ignore[union-attr]

                # Preimage absent or unusable. The payment COMPLETED — the funds
                # are gone — but a Strike payment ID is not proof of payment and
                # must never stand in for a preimage (see wallet_errors).
                logger.warning(
                    f"Strike completed payment {payment_id} but returned no usable preimage — "
                    "L402 verification is impossible for this payment"
                )
                raise PreimageUnavailableError(
                    "Strike completed the payment but returned no usable preimage. "
                    "L402 requires a preimage as proof of payment. The funds have left your wallet.",
                    provider="strike",
                    tracking_id=payment_id,
                    status=state,
                )

            raise StrikePaymentError(f"Payment failed with state: {state}")

        except PaymentProofUnavailableError:
            # "No preimage" — deliberate, must not be rewrapped as a generic failure.
            raise
        except StrikeError:
            raise
        except Exception as e:
            raise StrikePaymentError(f"Payment failed: {e!s}") from e

    async def _wait_for_payment(
        self, payment_id: str, timeout_secs: float = 60, poll_interval: float = 2.0
    ) -> dict[str, Any]:
        """Poll for payment completion."""
        end_time = asyncio.get_event_loop().time() + timeout_secs

        while asyncio.get_event_loop().time() < end_time:
            try:
                payment = await self._request("GET", f"/payments/{payment_id}")
                if payment.get("state") != "PENDING":
                    return payment
            except StrikeError:
                pass

            await asyncio.sleep(poll_interval)

        return {"paymentId": payment_id, "state": "TIMEOUT"}

    async def get_balance(self) -> int:
        """
        Get wallet BTC balance in satoshis.

        Returns:
            Balance in satoshis
        """
        try:
            balances = await self._request("GET", "/balances")

            for balance in balances:
                if balance.get("currency", "").upper() == "BTC":
                    current = balance.get("current") or balance.get("available")
                    if current:
                        btc = Decimal(str(current))
                        sats = int(btc * 100_000_000)
                        logger.info(f"Strike balance: {sats} sats")
                        return sats

            return 0

        except StrikeError as e:
            logger.warning(f"Could not get balance: {e}")
            return -1

    async def get_info(self) -> dict[str, Any]:
        """
        Get wallet info.

        Returns:
            Wallet info dict
        """
        return {
            "type": "strike",
            "status": "connected" if self._connected else "disconnected",
            "preimage_support": True,
            "l402_compatible": True,
            "note": "Strike returns preimage via lightning.preImage. L402 supported.",
        }

    # ===== Strike-Specific Features =====

    async def get_all_balances(self) -> MultiCurrencyBalance:
        """
        Get all currency balances (USD, BTC, etc.).

        Returns:
            MultiCurrencyBalance with all currency balances
        """
        try:
            balances_data = await self._request("GET", "/balances")

            balances = []
            for b in balances_data:
                currency = b.get("currency", "").upper()
                if not currency:
                    continue

                available = Decimal(str(b.get("available") or b.get("current") or "0"))
                total = Decimal(str(b.get("total") or available))
                pending = Decimal(str(b.get("pending") or "0"))

                balances.append(
                    CurrencyBalance(
                        currency=currency,
                        available=available,
                        total=total,
                        pending=pending,
                    )
                )

            logger.info(f"Retrieved {len(balances)} currency balances")
            return MultiCurrencyBalance.succeeded(balances)

        except StrikeError as e:
            return MultiCurrencyBalance.failed("API_ERROR", str(e))

    async def get_btc_price(self) -> TickerResult:
        """
        Get current BTC/USD price from Strike.

        Returns:
            TickerResult with BTC/USD price
        """
        try:
            tickers = await self._request("GET", "/rates/ticker")

            for ticker in tickers:
                source = ticker.get("sourceCurrency", "").upper()
                target = ticker.get("targetCurrency", "").upper()
                if source == "BTC" and target == "USD":
                    amount = ticker.get("amount")
                    if amount:
                        price = Decimal(str(amount))
                        logger.info(f"BTC/USD: ${price:,.2f}")
                        return TickerResult.succeeded(price)

            return TickerResult.failed("NO_RATE", "BTC/USD rate not found")

        except StrikeError as e:
            return TickerResult.failed("API_ERROR", str(e))

    async def exchange_currency(
        self,
        source_currency: str,
        target_currency: str,
        amount: Decimal,
    ) -> ExchangeResult:
        """
        Exchange currency (USD to BTC or BTC to USD).

        Args:
            source_currency: Currency to sell (USD or BTC)
            target_currency: Currency to buy (BTC or USD)
            amount: Amount in source currency

        Returns:
            ExchangeResult with exchange details
        """
        source_currency = source_currency.upper()
        target_currency = target_currency.upper()

        if source_currency not in ("USD", "BTC") or target_currency not in ("USD", "BTC"):
            return ExchangeResult.failed(
                "INVALID_CURRENCY", "Strike only supports USD and BTC exchange"
            )

        if source_currency == target_currency:
            return ExchangeResult.failed(
                "SAME_CURRENCY", "Source and target currency must be different"
            )

        if amount <= 0:
            return ExchangeResult.failed("INVALID_AMOUNT", "Amount must be positive")

        try:
            # Create exchange quote
            quote_request = {
                "sell": source_currency,
                "buy": target_currency,
                "amount": {"currency": source_currency, "amount": str(amount)},
            }

            logger.info(f"Creating exchange: {amount} {source_currency} -> {target_currency}")

            quote = await self._request("POST", "/currency-exchange-quotes", quote_request)
            quote_id = quote.get("id")

            if not quote_id:
                return ExchangeResult.failed("INVALID_QUOTE", "No quote ID returned")

            # Execute exchange
            result = await self._request(
                "PATCH", f"/currency-exchange-quotes/{quote_id}/execute"
            )

            source_amt = Decimal("0")
            target_amt = Decimal("0")
            fee = None

            if result.get("sourceAmount", {}).get("amount"):
                source_amt = Decimal(str(result["sourceAmount"]["amount"]))
            if result.get("targetAmount", {}).get("amount"):
                target_amt = Decimal(str(result["targetAmount"]["amount"]))
            if result.get("fee", {}).get("amount"):
                fee = Decimal(str(result["fee"]["amount"]))

            rate = target_amt / source_amt if source_amt > 0 else None

            logger.info(f"Exchange completed: {source_amt} {source_currency} -> {target_amt} {target_currency}")

            return ExchangeResult.succeeded(
                exchange_id=result.get("id", quote_id),
                source_currency=source_currency,
                target_currency=target_currency,
                source_amount=source_amt,
                target_amount=target_amt,
                rate=rate,
                fee=fee,
                state=result.get("state", "COMPLETED"),
            )

        except StrikeError as e:
            return ExchangeResult.failed("API_ERROR", str(e))

    async def send_onchain(self, address: str, amount_sats: int) -> OnChainResult:
        """
        Send an on-chain Bitcoin payment.

        Distinguishes pre-submission failure (``submitted=False``: nothing was sent) from
        post-submission ambiguity (``submitted=True``). Once the execute call has been
        issued, a timeout / transport error / 5xx returns ``state="UNKNOWN"`` with the ids,
        and a poll that times out returns ``state="PENDING"`` (success) — never a plain
        failure, because funds may have moved. A cancellation re-raises with
        ``onchain_submitted`` / ``onchain_payment_id`` / ``onchain_quote_id`` /
        ``onchain_fee_sats`` attributes set on the ``CancelledError`` so the caller can
        account for it.

        Args:
            address: Bitcoin address (e.g., bc1q...)
            amount_sats: Amount in satoshis

        Returns:
            OnChainResult with payment details
        """
        if not address:
            return OnChainResult.failed("INVALID_ADDRESS", "Bitcoin address is required")

        if amount_sats <= 0:
            return OnChainResult.failed("INVALID_AMOUNT", "Amount must be positive")

        quote_id: str | None = None
        payment_id: str | None = None
        fee_sats: int | None = None
        submitted = False
        try:
            # Convert sats to BTC
            amount_btc = Decimal(amount_sats) / Decimal("100000000")

            quote_request = {
                "btcAddress": address,
                "sourceCurrency": "USD",
                "sourceAmount": {"currency": "BTC", "amount": str(amount_btc)},
            }

            logger.info(f"Creating on-chain quote: {amount_sats} sats to {address}")

            quote = await self._request("POST", "/payment-quotes/onchain", quote_request)
            quote_id = quote.get("paymentQuoteId")

            if not quote_id:
                return OnChainResult.failed("INVALID_QUOTE", "No quote ID returned")

            fee_sats = _onchain_fee_sats(quote)

            # From here on the send may execute provider-side: every outcome that is not a
            # definitive rejection is reported as submitted.
            submitted = True
            try:
                payment = await self._request("PATCH", f"/payment-quotes/{quote_id}/execute")
            except StrikeError as e:
                code = e.status_code
                if code is not None and 400 <= code < 500 and code not in (408, 409, 429):
                    # Strike answered with a definitive rejection (e.g. insufficient
                    # balance, expired quote): the payment was not executed.
                    return OnChainResult.provider_failed(
                        f"Strike rejected the on-chain payment: {e}",
                        payment_id=None, quote_id=quote_id, amount_sats=amount_sats,
                    )
                raise

            # NEVER fall back to the quote id: a quote id is not a payment id, and a
            # status lookup on it would 404. Missing payment id => None (ambiguous).
            payment_id = payment.get("paymentId") or None
            state = str(payment.get("state") or "UNKNOWN").upper()

            # Poll for completion if pending. On-chain confirmation normally takes
            # ~10+ minutes, so a poll that runs out is PENDING, not a failure.
            if state == "PENDING":
                polled = await self._wait_for_payment(
                    payment_id,
                    timeout_secs=self.onchain_poll_timeout_secs,
                    poll_interval=self.onchain_poll_interval_secs,
                )
                polled_state = str(polled.get("state") or "").upper()
                if polled_state and polled_state not in ("TIMEOUT", "PENDING"):
                    payment = polled
                    state = polled_state

            txid = _onchain_txid(payment)
            logger.info(f"On-chain payment: {payment_id}, state: {state}")

            if state == "FAILED":
                return OnChainResult.provider_failed(
                    "Strike reported the on-chain payment as FAILED",
                    payment_id=payment_id, quote_id=quote_id, amount_sats=amount_sats,
                )
            if state not in ("COMPLETED", "PENDING"):
                return OnChainResult.unknown(
                    f"Strike returned an unrecognized payment state: {state}",
                    payment_id=payment_id, quote_id=quote_id,
                    amount_sats=amount_sats, fee_sats=fee_sats,
                )

            return OnChainResult.succeeded(
                payment_id=payment_id,
                state=state,
                amount_sats=amount_sats,
                fee_sats=fee_sats or 0,
                txid=txid,
                quote_id=quote_id,
            )

        except asyncio.CancelledError as e:
            # Tell the caller whether execute had been issued; never swallow a cancel.
            e.onchain_submitted = submitted  # type: ignore[attr-defined]
            e.onchain_payment_id = payment_id  # type: ignore[attr-defined]
            e.onchain_quote_id = quote_id  # type: ignore[attr-defined]
            e.onchain_fee_sats = fee_sats  # type: ignore[attr-defined]
            raise
        except Exception as e:
            if not submitted:
                return OnChainResult.failed("API_ERROR", str(e))
            logger.warning(
                "On-chain send outcome unknown after execute was issued (quote %s)", quote_id
            )
            return OnChainResult.unknown(
                f"On-chain send outcome unknown after submission: {e}",
                payment_id=payment_id,
                quote_id=quote_id,
                amount_sats=amount_sats,
                fee_sats=fee_sats,
            )

    async def get_onchain_payment_status(self, payment_id: str) -> OnChainResult:
        """Look up an on-chain payment's current state (Strike ``GET /v1/payments/{id}``).

        ``success`` here means the LOOKUP succeeded; ``state`` / ``txid`` carry the
        provider's answer. A failed lookup returns ``success=False`` with the id.
        """
        if not payment_id:
            return OnChainResult.failed("INVALID_PAYMENT_ID", "Payment id is required")
        try:
            payment = await self._request("GET", f"/payments/{payment_id}")
        except Exception as e:
            result = OnChainResult.failed("LOOKUP_FAILED", f"Status lookup failed: {e}")
            result.submitted = True
            result.payment_id = payment_id
            return result
        return OnChainResult(
            success=True,
            submitted=True,
            payment_id=payment.get("paymentId") or payment_id,
            state=str(payment.get("state") or "UNKNOWN").upper(),
            txid=_onchain_txid(payment),
        )


def _onchain_fee_sats(quote: dict[str, Any]) -> int | None:
    """Network fee from a Strike on-chain quote, in sats, or None if not stated in BTC."""
    fee = quote.get("onchainFee") or {}
    try:
        if fee.get("amount") and str(fee.get("currency", "BTC")).upper() == "BTC":
            return int(Decimal(str(fee["amount"])) * 100_000_000)
    except Exception:
        return None
    return None


def _onchain_txid(payment: dict[str, Any]) -> str | None:
    """Best-effort on-chain transaction id from a Strike payment object."""
    onchain = payment.get("onchain") or {}
    if isinstance(onchain, dict):
        for key in ("txnId", "txId", "txid"):
            if onchain.get(key):
                return str(onchain[key])
    for key in ("txnId", "txId", "txid"):
        if payment.get(key):
            return str(payment[key])
    return None


def create_wallet_from_env() -> StrikeWallet | None:
    """
    Create a Strike wallet from environment variables.

    Environment variables:
        STRIKE_API_KEY: Required - Strike API key from dashboard.strike.me

    Returns:
        StrikeWallet instance or None if not configured
    """
    import os

    api_key = os.getenv("STRIKE_API_KEY")
    if not api_key:
        return None

    return StrikeWallet(api_key=api_key)
