"""
Configuration Service

Loads user budget configuration from ~/.lightning-enable/config.json.
Configuration is READ-ONLY at runtime - AI agents CANNOT modify it.
"""

import json
import logging
import os
import stat
import sys
from dataclasses import dataclass, field, replace
from decimal import Decimal
from enum import Enum
from pathlib import Path
from typing import Optional

logger = logging.getLogger("lightning-enable-mcp.config")


def _restrict_file_permissions(path: Path) -> None:
    """
    Restrict file permissions so only the current user can read/write.
    POSIX: 0600. Windows: best-effort via icacls (the actual ACL change
    happens out-of-process; we don't want to take a hard dep on pywin32 just
    for first-run config). Failures here are logged but non-fatal — the
    config still gets written, the user just gets a warning.
    """
    try:
        if os.name == "posix":
            os.chmod(path, stat.S_IRUSR | stat.S_IWUSR)  # 0600
            return

        # Windows: clear inherited ACEs and grant the current user full
        # control. Use icacls because it ships with every Windows install.
        import getpass
        import subprocess

        user = os.environ.get("USERNAME") or getpass.getuser()
        # /inheritance:r removes inherited permissions; /grant gives the
        # current user full control. Errors here are surfaced as a warning,
        # not raised — the file is already on disk and we don't want
        # config-file-permission failure to hard-block first-run setup.
        result = subprocess.run(
            ["icacls", str(path), "/inheritance:r", "/grant", f"{user}:F"],
            check=False,
            capture_output=True,
            text=True,
            timeout=5,
        )
        if result.returncode != 0:
            logger.warning(
                "Could not restrict permissions on %s via icacls (rc=%d): %s",
                path,
                result.returncode,
                (result.stderr or "").strip(),
            )
    except Exception as ex:  # noqa: BLE001 — best-effort hardening
        logger.warning(
            "Could not restrict permissions on %s: %s",
            path,
            ex,
        )


#: Env vars that set the sats-denominated limits, overriding the config file.
MAX_PER_PAYMENT_SATS_ENV_VAR = "LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS"
MAX_PER_SESSION_SATS_ENV_VAR = "LIGHTNING_ENABLE_MAX_PER_SESSION_SATS"
AUTO_APPROVE_SATS_ENV_VAR = "LIGHTNING_ENABLE_AUTO_APPROVE_SATS"


def _positive_int_or_none(value: object) -> "int | None":
    """A spending cap, or None when the value cannot be used as one.

    Anything unusable (non-numeric, zero, negative) returns None so the caller keeps
    whatever it already had. A cap must never be silently WIDENED by a typo — the
    operator gets a warning instead.
    """
    if value is None:
        return None
    try:
        parsed = int(str(value).strip())
    except (TypeError, ValueError):
        logger.warning("Ignoring non-numeric satoshi limit %r.", value)
        return None
    if parsed <= 0:
        logger.warning("Ignoring non-positive satoshi limit %r.", value)
        return None
    return parsed


class ApprovalLevel(Enum):
    """Approval level required for a payment."""

    AUTO_APPROVE = "auto_approve"
    """Payment is auto-approved, no user interaction needed."""

    LOG_AND_APPROVE = "log_and_approve"
    """Payment is approved but logged for user awareness."""

    FORM_CONFIRM = "form_confirm"
    """
    Payment requires user confirmation via MCP form elicitation.
    User sees prompt in AI interface.
    """

    URL_CONFIRM = "url_confirm"
    """
    Payment requires out-of-band confirmation via URL.
    User must open link in browser (AI cannot intercept).
    """

    DENY = "deny"
    """Payment is denied (exceeds limits)."""


@dataclass(frozen=True)
class WalletSettings:
    """
    Wallet connection settings.
    Values here are used if environment variables are not set.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    nwc_connection_string: Optional[str] = field(default=None, repr=False)
    """
    NWC (Nostr Wallet Connect) connection string.
    Format: nostr+walletconnect://pubkey?relay=...&secret=...
    Recommended for L402 - always returns preimage.
    """

    strike_api_key: Optional[str] = field(default=None, repr=False)
    """
    Strike API key from https://dashboard.strike.me/
    Strike returns preimage via lightning.preImage - L402 supported.
    """

    opennode_api_key: Optional[str] = field(default=None, repr=False)
    """
    OpenNode API key.
    WARNING: OpenNode does NOT return preimage - L402 will not work.
    """

    opennode_environment: Optional[str] = None
    """
    OpenNode environment: "production" (mainnet) or "dev" (testnet).
    Default: production
    """

    lnd_rest_host: Optional[str] = None
    """
    LND REST API host (e.g., "localhost:8080" or "mynode.local:8080").
    Recommended for L402 - always returns preimage.
    """

    lnd_macaroon_hex: Optional[str] = field(default=None, repr=False)
    """
    LND macaroon in hex format (admin.macaroon).
    Required for LND wallet to make payments.
    Get with: xxd -ps -c 1000 ~/.lnd/data/chain/bitcoin/mainnet/admin.macaroon
    """

    priority: Optional[str] = None
    """
    Preferred wallet priority: "lnd", "nwc", "strike", or "opennode".
    Default priority: LND > NWC > Strike > OpenNode
    For L402: Use "lnd" or "nwc" - these return preimage.
    """

    @classmethod
    def from_dict(cls, data: dict) -> "WalletSettings":
        """Create WalletSettings from a dictionary."""
        return cls(
            nwc_connection_string=data.get("nwcConnectionString"),
            strike_api_key=data.get("strikeApiKey"),
            opennode_api_key=data.get("openNodeApiKey"),
            opennode_environment=data.get("openNodeEnvironment"),
            lnd_rest_host=data.get("lndRestHost"),
            lnd_macaroon_hex=data.get("lndMacaroonHex"),
            priority=data.get("priority"),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization."""
        result = {}
        if self.nwc_connection_string:
            result["nwcConnectionString"] = self.nwc_connection_string
        if self.strike_api_key:
            result["strikeApiKey"] = self.strike_api_key
        if self.opennode_api_key:
            result["openNodeApiKey"] = self.opennode_api_key
        if self.opennode_environment:
            result["openNodeEnvironment"] = self.opennode_environment
        if self.lnd_rest_host:
            result["lndRestHost"] = self.lnd_rest_host
        if self.lnd_macaroon_hex:
            result["lndMacaroonHex"] = self.lnd_macaroon_hex
        if self.priority:
            result["priority"] = self.priority
        return result


@dataclass(frozen=True)
class TierThresholds:
    """
    Tier thresholds that determine what level of approval is required.
    All values are in USD.

    NOTE: FormConfirm and UrlConfirm ideally use MCP elicitation for confirmation.
    Most clients (including Claude Code as of Jan 2025) don't support elicitation yet.
    When elicitation is unavailable, payments requiring confirmation will ask for
    explicit re-invocation with confirmed=true parameter.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    auto_approve: Decimal = Decimal("0.10")
    """
    Payments at or below this amount are auto-approved without any prompt.
    Default: $0.10 (same as the first-run file; see shared/first-run-budget-defaults.json)
    """

    log_and_approve: Decimal = Decimal("1.00")
    """
    Payments above auto_approve but at or below this amount are logged but approved.
    Default: $1.00
    """

    form_confirm: Decimal = Decimal("10.00")
    """
    Payments above log_and_approve but at or below this amount require confirmation.
    With elicitation: User sees a prompt in the AI interface.
    Without elicitation: User must re-invoke tool with confirmed=true.
    Default: $10.00
    """

    url_confirm: Decimal = Decimal("100.00")
    """
    Payments above form_confirm but at or below this amount require strong confirmation.
    With elicitation: User must type the exact amount to confirm.
    Without elicitation: User must re-invoke tool with confirmed=true.
    Default: $100.00
    """

    @classmethod
    def from_dict(cls, data: dict) -> "TierThresholds":
        """Create TierThresholds from a dictionary."""
        return cls(
            auto_approve=Decimal(str(data.get("autoApprove", cls.auto_approve))),
            log_and_approve=Decimal(str(data.get("logAndApprove", cls.log_and_approve))),
            form_confirm=Decimal(str(data.get("formConfirm", cls.form_confirm))),
            url_confirm=Decimal(str(data.get("urlConfirm", cls.url_confirm))),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization."""
        return {
            "autoApprove": float(self.auto_approve),
            "logAndApprove": float(self.log_and_approve),
            "formConfirm": float(self.form_confirm),
            "urlConfirm": float(self.url_confirm),
        }


def clamp_tier_ladder(tiers: "TierThresholds") -> "TierThresholds":
    """Make the tier ladder ascending by lowering tiers, never raising one.

    Walks from the top of the ladder down: a tier above the tier over it is clamped
    DOWN to that tier's value. So ``{"autoApprove": 2}`` (with the default
    ``logAndApprove`` of $1) becomes $1 / $1, and ``{"formConfirm": 0.5}`` lowers
    ``logAndApprove`` to $0.50 rather than resetting the whole ladder (which could
    LOOSEN a tier the operator set). Same rule as the .NET port's
    ``BudgetConfigurationService.ClampTierLadder``; pinned by
    ``shared/partial-tier-fixtures.json``.
    """
    url = tiers.url_confirm
    form = min(tiers.form_confirm, url)
    log = min(tiers.log_and_approve, form)
    auto = min(tiers.auto_approve, log)
    return replace(
        tiers, auto_approve=auto, log_and_approve=log, form_confirm=form, url_confirm=url
    )


@dataclass(frozen=True)
class PaymentLimits:
    """
    Maximum payment limits, in USD and/or satoshis.

    The two denominations are ALTERNATIVES, and both may be set at once — in which
    case the stricter cap wins on every check. The reason to set the sats ones is
    independence from the BTC price feed: a USD cap cannot be evaluated when every
    price source is down (so the payment is refused, correctly), while a sats cap
    can be enforced with no conversion at all.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    max_per_payment: Optional[Decimal] = Decimal("500.00")
    """
    Maximum amount per single payment, even with URL confirmation.
    Payments above this are always denied.
    Default: $500.00 (set to None for no limit with URL confirmation)
    """

    max_per_session: Optional[Decimal] = Decimal("100.00")
    """
    Maximum total spending per session.
    Default: $100.00
    """

    max_per_payment_sats: "int | None" = None
    """
    Maximum satoshis per single payment. Optional; when set it is enforced directly,
    with no BTC price lookup. Config key ``maxPerPaymentSats``; env var
    ``LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS``.
    """

    max_per_session_sats: "int | None" = None
    """
    Maximum satoshis per session. Optional; enforced directly, with no BTC price
    lookup. Config key ``maxPerSessionSats``; env var
    ``LIGHTNING_ENABLE_MAX_PER_SESSION_SATS``.
    """

    auto_approve_sats: "int | None" = None
    """
    Satoshis a single payment may spend WITHOUT confirmation while the BTC price is
    unavailable. Config key ``autoApproveSats``; env var
    ``LIGHTNING_ENABLE_AUTO_APPROVE_SATS``.

    This is a TIER, not a ceiling, and it applies only when the USD tier ladder cannot
    be evaluated. It lives beside the sats ceilings because it is only ever consulted
    together with them — the ceilings say "never more than this", which is not the same
    statement as "this much is fine unattended", so an outage needs the second one said
    explicitly. Unset means every payment needs confirmation while the price is down.

    It can never widen a ceiling: ``maxPerPaymentSats`` / ``maxPerSessionSats`` and the
    runtime tighten caps are all checked first.
    """

    @property
    def has_sats_limits(self) -> bool:
        """Whether this budget can be enforced without a BTC price at all."""
        return self.max_per_payment_sats is not None or self.max_per_session_sats is not None

    @classmethod
    def from_dict(cls, data: dict) -> "PaymentLimits":
        """Create PaymentLimits from a dictionary."""
        # A MISSING key takes the class default ($500 / $100), like the .NET port's
        # property initializers. Only an explicit ``null`` means "no limit". Using
        # ``data.get`` here made an omitted key unlimited, which the .NET port never did.
        max_per_payment = data.get("maxPerPayment", cls.max_per_payment)
        max_per_session = data.get("maxPerSession", cls.max_per_session)

        return cls(
            max_per_payment=Decimal(str(max_per_payment)) if max_per_payment is not None else None,
            max_per_session=Decimal(str(max_per_session)) if max_per_session is not None else None,
            max_per_payment_sats=_positive_int_or_none(data.get("maxPerPaymentSats")),
            max_per_session_sats=_positive_int_or_none(data.get("maxPerSessionSats")),
            auto_approve_sats=_positive_int_or_none(data.get("autoApproveSats")),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization.

        The sats keys are emitted only when set: they are an opt-in alternative, and a
        first-run config file should not advertise two nulls the operator has to reason
        about.
        """
        result: dict = {
            "maxPerPayment": float(self.max_per_payment) if self.max_per_payment is not None else None,
            "maxPerSession": float(self.max_per_session) if self.max_per_session is not None else None,
        }
        if self.max_per_payment_sats is not None:
            result["maxPerPaymentSats"] = self.max_per_payment_sats
        if self.max_per_session_sats is not None:
            result["maxPerSessionSats"] = self.max_per_session_sats
        if self.auto_approve_sats is not None:
            result["autoApproveSats"] = self.auto_approve_sats
        return result


@dataclass(frozen=True)
class SessionSettings:
    """
    Session-level settings.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    require_approval_for_first_payment: bool = True
    """
    If true, require confirmation for the very first payment of the session.
    Default: true (same as the first-run file)
    """

    cooldown_seconds: int = 2
    """
    Minimum seconds between payments (prevents rapid-fire attacks).
    Default: 2 seconds
    """

    @classmethod
    def from_dict(cls, data: dict) -> "SessionSettings":
        """Create SessionSettings from a dictionary."""
        return cls(
            require_approval_for_first_payment=data.get(
                "requireApprovalForFirstPayment", cls.require_approval_for_first_payment
            ),
            cooldown_seconds=data.get("cooldownSeconds", cls.cooldown_seconds),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization."""
        return {
            "requireApprovalForFirstPayment": self.require_approval_for_first_payment,
            "cooldownSeconds": self.cooldown_seconds,
        }


@dataclass(frozen=True)
class ConfirmationSettings:
    """
    The ``confirmation`` section of ~/.lightning-enable/config.json — where the out-of-band
    confirmation code for an over-threshold payment is delivered.

    Every value can also come from an environment variable (env wins); see
    ``confirmation_channel.create_confirmation_channel``.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    channel: str | None = None
    """
    "stderr" | "refuse" | "webhook" | "file". Unset means decide automatically: stderr,
    or refuse when LIGHTNING_ENABLE_HOSTED=1 and stdin is not a TTY.
    """

    webhook_url: str | None = None
    """Operator URL the "webhook" channel POSTs to. Required for that channel."""

    webhook_secret: str | None = field(default=None, repr=False)
    """
    Shared secret for the X-LightningEnable-Signature HMAC. Required for the "webhook"
    channel — an unsigned approval POST is spoofable.
    """

    file_path: str | None = None
    """
    Path the "file" channel appends to. Defaults to ~/.lightning-enable/confirmations.jsonl.
    Created 0600 on POSIX.
    """

    ttl_seconds: int | None = None
    """
    Seconds a confirmation code stays valid. Default 120 (right for "stderr"); 300-600 is
    recommended for "webhook"/"file", where a human relays asynchronously. Clamped to
    30..900. Env: LIGHTNING_ENABLE_CONFIRMATION_TTL_SECONDS.
    """

    @classmethod
    def from_dict(cls, data: dict) -> "ConfirmationSettings":
        """Create ConfirmationSettings from a dictionary."""
        return cls(
            channel=data.get("channel"),
            webhook_url=data.get("webhookUrl"),
            webhook_secret=data.get("webhookSecret"),
            file_path=data.get("filePath"),
            ttl_seconds=data.get("ttlSeconds"),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization. Omits the secret."""
        return {
            "channel": self.channel,
            "webhookUrl": self.webhook_url,
            "filePath": self.file_path,
            "ttlSeconds": self.ttl_seconds,
        }


@dataclass(frozen=True)
class UserBudgetConfiguration:
    """
    User-configurable budget settings stored in ~/.lightning-enable/config.json.
    These settings are READ-ONLY at runtime - AI cannot modify them.

    Note: This dataclass is frozen (immutable) - AI cannot modify at runtime.
    """

    currency: str = "USD"
    """Currency for threshold values. Currently only "USD" is supported."""

    tiers: TierThresholds = field(default_factory=TierThresholds)
    """Tier thresholds in the configured currency (USD)."""

    limits: PaymentLimits = field(default_factory=PaymentLimits)
    """Maximum payment limits."""

    session: SessionSettings = field(default_factory=SessionSettings)
    """Session-level settings."""

    wallets: WalletSettings = field(default_factory=WalletSettings)
    """
    Wallet connection settings.
    These can be set here instead of environment variables.
    """

    confirmation: ConfirmationSettings = field(default_factory=ConfirmationSettings)
    """
    Where the out-of-band confirmation code for an over-threshold payment is delivered.
    Defaults to the console (stderr) locally; see the "Deploying hosted" README section.
    """

    lightning_enable_api_key: Optional[str] = None
    """
    Lightning Enable API key for L402 producer tools (create_l402_challenge, verify_l402_payment).
    Can also be set via LIGHTNING_ENABLE_API_KEY environment variable.
    Requires an Agentic Commerce subscription at https://lightningenable.com.
    """

    @classmethod
    def from_dict(cls, data: dict) -> "UserBudgetConfiguration":
        """Create UserBudgetConfiguration from a dictionary."""
        return cls(
            currency=data.get("currency", "USD"),
            tiers=TierThresholds.from_dict(data.get("tiers", {})),
            limits=PaymentLimits.from_dict(data.get("limits", {})),
            session=SessionSettings.from_dict(data.get("session", {})),
            wallets=WalletSettings.from_dict(data.get("wallets", {})),
            confirmation=ConfirmationSettings.from_dict(data.get("confirmation", {})),
            lightning_enable_api_key=data.get("lightningEnableApiKey"),
        )

    def to_dict(self) -> dict:
        """Convert to dictionary for JSON serialization."""
        return {
            "currency": self.currency,
            "tiers": self.tiers.to_dict(),
            "limits": self.limits.to_dict(),
            "session": self.session.to_dict(),
            "wallets": self.wallets.to_dict(),
            "confirmation": self.confirmation.to_dict(),
        }


@dataclass
class ApprovalCheckResult:
    """Extended budget check result with approval level."""

    level: ApprovalLevel
    """The approval level required for this payment."""

    amount_sats: int
    """The amount in satoshis."""

    amount_usd: Decimal
    """The amount in USD (for display)."""

    denial_reason: Optional[str] = None
    """Reason if the payment is denied."""

    confirmation_message: Optional[str] = None
    """Message to show user for confirmation prompts."""

    confirmation_url: Optional[str] = None
    """URL for out-of-band confirmation (if level == URL_CONFIRM)."""

    remaining_session_budget_usd: Decimal = Decimal("0")
    """Remaining session budget in USD."""

    confirmation_reason: Optional[str] = None
    """Why a confirmation is required: ``first_payment`` (the session's first payment with
    ``session.requireApprovalForFirstPayment``) or ``above_threshold``; None when none is."""

    @property
    def can_proceed(self) -> bool:
        """Whether this payment can proceed (with or without confirmation)."""
        return self.level != ApprovalLevel.DENY

    @property
    def requires_confirmation(self) -> bool:
        """Whether this payment requires any form of user confirmation."""
        return self.level in (ApprovalLevel.FORM_CONFIRM, ApprovalLevel.URL_CONFIRM)


class ConfigurationService:
    """
    Service for loading and managing user budget configuration.
    Configuration is READ-ONLY at runtime - no tool can modify it.
    """

    def __init__(self) -> None:
        """Initialize the configuration service."""
        # Determine config directory based on platform (cross-platform)
        home_dir = Path.home()
        self._config_directory = home_dir / ".lightning-enable"
        self._config_file_path = self._config_directory / "config.json"
        self._config_file_exists = False
        self._configuration = self._load_configuration()

    @property
    def configuration(self) -> UserBudgetConfiguration:
        """Gets the user's budget configuration (read-only)."""
        return self._configuration

    @property
    def config_file_path(self) -> str:
        """Gets the path to the configuration file."""
        return str(self._config_file_path)

    @property
    def config_file_exists(self) -> bool:
        """Whether the configuration was loaded from an existing file."""
        return self._config_file_exists

    def reload(self) -> None:
        """Reloads configuration from disk.

        A file that has become unreadable, unparseable or missing since the last good load
        keeps the configuration loaded then: a reload never loosens a limit, switches a
        setting back to a default, or drops an approval requirement. One warning names the
        file, never its contents."""
        self._configuration = self._load_configuration(keep=self._configuration)

    def _load_configuration(
        self, keep: "UserBudgetConfiguration | None" = None
    ) -> UserBudgetConfiguration:
        """Load configuration from file or create default (``keep``: see :meth:`reload`)."""
        try:
            if keep is not None and not self._config_file_path.exists():
                print(
                    f"[Lightning Enable] Warning: {self._config_file_path} is missing; keeping "
                    "the configuration loaded earlier.",
                    file=sys.stderr,
                )
                return keep
            if self._config_file_path.exists():
                self._config_file_exists = True
                # A leading UTF-8 byte-order mark is accepted; empty content is {}
                # (shared/credential-boundary.json "config").
                from .credential_store import parse_config_text, read_config_text

                data = parse_config_text(read_config_text(self._config_file_path))

                config = self._apply_sats_limit_env_overrides(
                    UserBudgetConfiguration.from_dict(data)
                )
                config = self._validate_configuration(config)
                self._log_config_loaded(config)
                return config
            else:
                self._config_file_exists = False
                self._create_default_config_file()
        except Exception as e:
            if keep is not None:
                print(
                    f"[Lightning Enable] Warning: Could not reload config from "
                    f"{self._config_file_path} ({type(e).__name__}); keeping the configuration "
                    "loaded earlier.",
                    file=sys.stderr,
                )
                return keep
            print(
                f"[Lightning Enable] Warning: Could not load config from {self._config_file_path}: {e}",
                file=sys.stderr,
            )
            print("[Lightning Enable] Using default configuration.", file=sys.stderr)

        return self._apply_sats_limit_env_overrides(self._create_default_configuration())

    @staticmethod
    def _apply_sats_limit_env_overrides(
        config: UserBudgetConfiguration,
    ) -> UserBudgetConfiguration:
        """Let the sats-limit env vars override the config file.

        Same precedence as the wallet credentials: environment beats file. An unusable
        value is IGNORED (with a warning) rather than clearing the limit — a typo must
        never widen an operator's budget.
        """
        per_payment = _positive_int_or_none(os.getenv(MAX_PER_PAYMENT_SATS_ENV_VAR))
        per_session = _positive_int_or_none(os.getenv(MAX_PER_SESSION_SATS_ENV_VAR))
        auto_approve = _positive_int_or_none(os.getenv(AUTO_APPROVE_SATS_ENV_VAR))
        if per_payment is None and per_session is None and auto_approve is None:
            return config

        return replace(
            config,
            limits=replace(
                config.limits,
                max_per_payment_sats=per_payment
                if per_payment is not None
                else config.limits.max_per_payment_sats,
                max_per_session_sats=per_session
                if per_session is not None
                else config.limits.max_per_session_sats,
                auto_approve_sats=auto_approve
                if auto_approve is not None
                else config.limits.auto_approve_sats,
            ),
        )

    def _create_default_config_file(self) -> None:
        """Create default configuration file with helpful comments."""
        try:
            # Create directory if it doesn't exist
            from .credential_store import ensure_private_directory

            ensure_private_directory(self._config_directory)

            default_config = self._create_default_configuration()
            json_data = json.dumps(default_config.to_dict(), indent=2)

            # F-12 + credential boundary: the config can hold wallet credentials in
            # plaintext, so it is written like every other credential file (owner-only
            # before any content, atomic, read back), under the config lock, and only
            # when no other process created it in the meantime.
            from .credential_store import create_config_if_missing

            if not create_config_if_missing(self._config_file_path, json_data):
                return

            # Print first-run setup message
            print("", file=sys.stderr)
            print("=" * 70, file=sys.stderr)
            print("          Lightning Enable MCP - First Run Setup", file=sys.stderr)
            print("=" * 70, file=sys.stderr)
            print("  A default configuration file has been created at:", file=sys.stderr)
            print(f"  {self._config_file_path}", file=sys.stderr)
            print("", file=sys.stderr)
            print("  Default spending limits (in USD):", file=sys.stderr)
            print("    - Auto-approve:      <= $0.10", file=sys.stderr)
            print("    - Log & approve:     $0.10 - $1.00", file=sys.stderr)
            print("    - Require confirm:   $1.00 - $10.00", file=sys.stderr)
            print("    - Browser confirm:   $10.00 - $100.00", file=sys.stderr)
            print("    - Max per payment:   $500.00", file=sys.stderr)
            print("    - Max per session:   $100.00", file=sys.stderr)
            print("", file=sys.stderr)
            print("  Edit the config file to customize these limits.", file=sys.stderr)
            print("  AI agents CANNOT modify this file.", file=sys.stderr)
            print("=" * 70, file=sys.stderr)
            print("", file=sys.stderr)

        except Exception as e:
            print(
                f"[Lightning Enable] Could not create default config: {e}",
                file=sys.stderr,
            )

    @staticmethod
    def _create_default_configuration() -> UserBudgetConfiguration:
        """Create the first-run default configuration.

        Must equal the .NET port's ``CreateDefaultConfiguration`` and the shared
        fixture ``shared/first-run-budget-defaults.json``
        (pinned by ``tests/test_first_run_budget_defaults.py``).
        """
        return UserBudgetConfiguration(
            currency="USD",
            tiers=TierThresholds(
                auto_approve=Decimal("0.10"),
                log_and_approve=Decimal("1.00"),
                form_confirm=Decimal("10.00"),
                url_confirm=Decimal("100.00"),
            ),
            limits=PaymentLimits(
                max_per_payment=Decimal("500.00"),
                max_per_session=Decimal("100.00"),
            ),
            session=SessionSettings(
                require_approval_for_first_payment=True,
                cooldown_seconds=2,
            ),
            wallets=WalletSettings(),
        )

    @staticmethod
    def _validate_configuration(config: UserBudgetConfiguration) -> UserBudgetConfiguration:
        """
        Repair unusable values and return the corrected (new, frozen) configuration.

        Mirrors the .NET port's ``ValidateConfiguration``: an out-of-order tier ladder
        is clamped DOWN (``clamp_tier_ladder``), a non-positive USD limit and a
        cooldown outside 0-60 reset to the default, each with a warning.
        """
        tiers = clamp_tier_ladder(config.tiers)
        for key, before, after in (
            ("autoApprove", config.tiers.auto_approve, tiers.auto_approve),
            ("logAndApprove", config.tiers.log_and_approve, tiers.log_and_approve),
            ("formConfirm", config.tiers.form_confirm, tiers.form_confirm),
        ):
            if after != before:
                print(
                    f"[Lightning Enable] Warning: {key} ${before} is above the next tier; "
                    f"lowered to ${after} (tiers must ascend).",
                    file=sys.stderr,
                )

        limits = config.limits
        if limits.max_per_payment is not None and limits.max_per_payment <= 0:
            print(
                "[Lightning Enable] Warning: maxPerPayment must be positive. Using default.",
                file=sys.stderr,
            )
            limits = replace(limits, max_per_payment=PaymentLimits.max_per_payment)

        if limits.max_per_session is not None and limits.max_per_session <= 0:
            print(
                "[Lightning Enable] Warning: maxPerSession must be positive. Using default.",
                file=sys.stderr,
            )
            limits = replace(limits, max_per_session=PaymentLimits.max_per_session)

        session = config.session
        if session.cooldown_seconds < 0 or session.cooldown_seconds > 60:
            print(
                "[Lightning Enable] Warning: cooldownSeconds should be 0-60. Using default.",
                file=sys.stderr,
            )
            session = replace(session, cooldown_seconds=SessionSettings.cooldown_seconds)

        return replace(config, tiers=tiers, limits=limits, session=session)

    def _log_config_loaded(self, config: UserBudgetConfiguration) -> None:
        """Log configuration loaded message."""
        print(
            f"[Lightning Enable] Loaded budget config from {self._config_file_path}",
            file=sys.stderr,
        )
        print(
            f"[Lightning Enable] Tiers: auto<=${config.tiers.auto_approve}, "
            f"log<=${config.tiers.log_and_approve}, "
            f"form<=${config.tiers.form_confirm}, "
            f"url<=${config.tiers.url_confirm}",
            file=sys.stderr,
        )

        max_payment = (
            f"${config.limits.max_per_payment}"
            if config.limits.max_per_payment is not None
            else "unlimited"
        )
        max_session = (
            f"${config.limits.max_per_session}"
            if config.limits.max_per_session is not None
            else "unlimited"
        )
        print(
            f"[Lightning Enable] Limits: max/payment={max_payment}, max/session={max_session}",
            file=sys.stderr,
        )


# Singleton instance for easy access
_config_service: Optional[ConfigurationService] = None


def get_config_service() -> ConfigurationService:
    """
    Get the singleton ConfigurationService instance.

    Returns:
        The global ConfigurationService instance.
    """
    global _config_service
    if _config_service is None:
        _config_service = ConfigurationService()
    return _config_service


def get_configuration() -> UserBudgetConfiguration:
    """
    Get the current user budget configuration.

    This is a convenience function that returns the configuration
    from the singleton ConfigurationService.

    Returns:
        The current UserBudgetConfiguration (read-only).
    """
    return get_config_service().configuration
