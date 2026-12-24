"""Timestamps parse the same on every supported Python (3.10 included).

``redaction.scope.timestampsAreNotSecrets``: YYYY-MM-DDTHH:MM:SS, optional fractional seconds
of any length, then Z or +hh:mm/-hh:mm. ``datetime.fromisoformat`` before 3.11 takes only 3 or
6 fractional digits and no ``Z``; .NET writes 7 ("O"), and System.Text.Json trims trailing
zeros (so 1 to 7). Nothing on these paths may depend on fromisoformat's leniency.
"""

from __future__ import annotations

from datetime import datetime, timedelta, timezone
from pathlib import Path

import pytest

from lightning_enable_mcp.credential_store import parse_timestamp
from lightning_enable_mcp.tools import _signup_state as ss

BASE = datetime(2026, 12, 29, 4, 4, 48, tzinfo=timezone.utc)
FRACTIONS = {"": 0, ".5": 500000, ".123": 123000, ".123456": 123456, ".1234567": 123456,
             ".123456789": 123456}
OFFSETS = {"Z": timedelta(0), "+00:00": timedelta(0), "-05:30": timedelta(hours=-5, minutes=-30)}
FORMS = [
    (f"2026-12-29T04:04:48{frac}{off}", BASE.replace(microsecond=us) - delta)
    for frac, us in FRACTIONS.items()
    for off, delta in OFFSETS.items()
]


@pytest.mark.parametrize("text,expected", FORMS)
def test_every_contract_form_parses(text, expected):
    parsed = parse_timestamp(text)
    assert parsed == expected and parsed.tzinfo is not None


@pytest.mark.parametrize("text", [
    "2026-12-29T04:04:48",            # no offset (strict)
    "2026-12-29 04:04:48Z",           # space separator
    "2026-12-29T04:04:48Z\n",         # trailing newline
    " 2026-12-29T04:04:48Z",          # surrounding whitespace
    "2026-12-29T04:04:48.Z",          # empty fraction
    "2026-13-29T04:04:48Z",           # month 13
    "2026-12-29T24:00:00Z",           # hour 24
    "2026-12-29T04:04:48+24:00",      # offset out of range
    "2026-12-29T04:04:48+05:60",
    "2026-12-29T04:04:4٨Z",      # non-ASCII digit
    "2026-12-29",
    "",
])
def test_anything_else_is_refused(text):
    assert parse_timestamp(text) is None


def test_non_strings_are_refused():
    assert parse_timestamp(None) is None and parse_timestamp(12) is None


def test_naive_utc_accepts_no_offset_only_when_asked():
    assert parse_timestamp("2026-12-29T04:04:48.5", naive_utc=True) == BASE.replace(microsecond=500000)
    assert parse_timestamp("2026-12-29T04:04:48.5") is None


@pytest.mark.parametrize("text,expected", FORMS)
def test_signup_state_reads_every_form(text, expected):
    assert ss.parse_utc(text) == expected
    assert ss.normalize_timestamp(text) == expected.astimezone(timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%SZ"
    )


@pytest.mark.parametrize("frac", list(FRACTIONS))
@pytest.mark.parametrize("off", ["Z", "+00:00"])
def test_deadline_and_expiry_comparisons(frac, off):
    past = (datetime.now(timezone.utc) - timedelta(hours=1)).strftime("%Y-%m-%dT%H:%M:%S")
    future = (datetime.now(timezone.utc) + timedelta(hours=1)).strftime("%Y-%m-%dT%H:%M:%S")
    assert ss.deadline_passed(past + frac + off) is True
    assert ss.deadline_passed(future + frac + off) is False

    state = ss.SignupState(directory=Path("fixture-dir"), api_url="https://api.example.test",
                           email="agent@example.test", payment_hash="aa" * 32)
    now = datetime.now(timezone.utc)
    state.expires_at = future + frac + off
    assert state.is_expired(now) is False
    state.expires_at = past + frac + off
    assert state.is_expired(now) is True

    from lightning_enable_mcp.tools.producer_sell_url import ClaimState

    claim = ClaimState(directory=Path("fixture-dir"), body="fixture-string-body")
    claim.expires_at = future + frac + off
    assert claim.invoice_expired(now) is False
    claim.expires_at = past + frac + off
    assert claim.invoice_expired(now) is True

    from lightning_enable_mcp.l402_client import MppChallenge

    assert MppChallenge(invoice="fixture-string-inv", expires=future + frac + off).is_expired(now) is False
    assert MppChallenge(invoice="fixture-string-inv", expires=past + frac + off).is_expired(now) is True

    from lightning_enable_mcp.tools.renew_subscription import _parse_saved_at

    assert _parse_saved_at(past + frac + off) is not None


def test_a_net_written_signup_state_keeps_its_deadline(tmp_path):
    """A .NET-written state file (7 digits, and System.Text.Json's trimmed fractions) is read
    with its token deadline, on every Python."""
    from tests.test_signup_result_parity import API, EMAIL, write_state

    for token in ("2026-12-29T04:04:48.5Z", "2026-12-29T04:04:48.1234567Z",
                  "2026-12-29T04:04:48.12+00:00"):
        path = write_state(tmp_path, "paid", tokenExpiresAt=token)
        state = ss.SignupState.load(path.parent, API, EMAIL)
        assert state is not None and state.phase == ss.PAID
        assert state.token_expires_at == "2026-12-29T04:04:48Z", token
