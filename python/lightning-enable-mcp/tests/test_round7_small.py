"""Round 7 L3, L4, L6.

L3: the email is trimmed of ASCII whitespace only before it is validated and hashed; a
trailing NBSP is an invalid email (as in .NET).
L4: a client whose fetch takes no hooks cannot be told to pay the saved invoice, so it never
pays for a paying state: payment_state_unknown, no request, no payment.
L6 (``keyFiles.bom``): a key file is read with a leading BOM and surrounding whitespace removed
before its fingerprint is taken.
"""

from __future__ import annotations

import json

from lightning_enable_mcp.operation_ledger import OperationLedger
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools.create_account import create_lightning_enable_account
from tests.test_signup_result_parity import write_state

KEY = "fixture-string-key-value"


async def test_a_trailing_nbsp_is_an_invalid_email(tmp_path):
    answer = json.loads(await create_lightning_enable_account(
        email="agent@example.test ", l402_client=object(),
        config_path=str(tmp_path / "config.json"),
    ))
    assert answer["success"] is False and "not a valid email" in answer["error"], answer


async def test_ascii_whitespace_is_trimmed(tmp_path):
    class Hookless:
        async def fetch(self, url, method, headers, body, max_sats, *, first_party_write=False):
            raise RuntimeError("fixture-string stop")

    answer = json.loads(await create_lightning_enable_account(
        email=" \tagent@example.test\r\n", l402_client=Hookless(),
        config_path=str(tmp_path / "config.json"),
    ))
    assert "not a valid email" not in json.dumps(answer), answer


async def test_a_hookless_client_never_pays_for_a_paying_state(tmp_path):
    calls: list = []

    from tests.test_signup_result_parity import PRICE

    class Hookless:
        wallet = None

        def _get_invoice_amount_msat(self, invoice):
            return PRICE * 1000

        async def fetch(self, url, method, headers, body, max_sats, *, first_party_write=False):
            calls.append(url)
            raise AssertionError("never reached")

    write_state(tmp_path, "paying")
    from tests.test_signup_result_parity import EMAIL

    answer = json.loads(await create_lightning_enable_account(
        email=EMAIL, l402_client=Hookless(), config_path=str(tmp_path / "config.json"),
        operation_ledger=OperationLedger(tmp_path / "ops.jsonl"),
    ))
    assert answer["error"] == "payment_state_unknown", answer
    assert calls == []


def test_a_key_file_with_a_bom_has_the_keys_fingerprint(tmp_path):
    path = tmp_path / "merchant-1.key"
    path.write_bytes(b"\xef\xbb\xbf" + KEY.encode() + b"\r\n")
    assert keys.holds_fingerprint(path, keys.fingerprint(KEY))
    assert keys._holds_key(path, KEY)


def test_sell_url_reads_a_recorded_key_file_with_a_bom(tmp_path):
    from lightning_enable_mcp.tools import producer_sell_url as sell

    path = tmp_path / "producer-1.key"
    path.write_bytes(b"\xef\xbb\xbf " + KEY.encode() + b"\n")
    state = sell.ClaimState(directory=tmp_path, body="fixture-string-body")
    state.key_location = keys.LOCATION_KEY_FILE
    state.key_path = str(path)
    state.key_sha256 = keys.fingerprint(KEY)
    assert sell._stored_key_on_disk(state)


def test_no_result_or_readme_says_never_pays_again_unqualified():
    """``signupState.wording``: the true statements are that no new invoice is requested, the
    saved invoice is submitted again only under the paying rule, and a settled invoice cannot
    be paid twice. Imperatives to the agent ("Never pay again") are advice, not claims."""
    import re
    from pathlib import Path

    root = Path(__file__).resolve().parents[1]
    claim = re.compile(
        r"(?<!\. )(?<![Dd]o not )(?<!NOT )\b(never pays( it| this \w+)? (again|twice)|"
        r"pays nothing again|calling again never pays)", re.IGNORECASE,
    )
    files = list((root / "src").rglob("*.py")) + [root / "README.md", root.parents[1] / "README.md"]
    found = []
    for path in files:
        text = path.read_text(encoding="utf-8")
        for m in claim.finditer(text):
            found.append(f"{path.name}: {text[max(0, m.start() - 40):m.end()]!r}")
    assert found == []
