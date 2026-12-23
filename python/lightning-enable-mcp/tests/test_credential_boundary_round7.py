"""Credential boundary, round 5 of the review fixes.

A. A claim state with no fingerprints (2.6.1) authorizes replacing nothing.
B. The key pattern is the same in both ports: the raw contract pattern, and the escaped
   forms, after any character but a base64 one.
C. The verification block gets literal redaction only.
D. Literal redaction accepts ``\\uXXXX`` in either hex case for any character.
E. The issued key without its '=' is removed too.
Plus: limits survive a config file that becomes unparseable after startup; the signup state
(``signupState``) in ``test_signup_state.py``.

Temporary storage, scripted endpoints and synthetic values only.
"""

from __future__ import annotations

import json
from datetime import datetime, timezone

import pytest

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.tools import sanitize_error
from tests.test_credential_boundary_round4 import real_shape_key
from tests.test_credential_boundary_round5 import rotated_claim
from tests.test_credential_boundary_round6 import ownership_tokens
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    PREIMAGE,
    call,
    claimed_json,
    env,
    only_state,
    queue_quote_and_challenge,
    save_state,
)
from tests.test_sell_url_boundary import CONTRACT

ISSUED = real_shape_key(42)
NEVER_ISSUED = real_shape_key(43)
STORED = real_shape_key(45)
ROTATED = real_shape_key(46)
OTHER = real_shape_key(48)
PROXY_ID = "claimed-weather-api"


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


# ══ A. A state with no fingerprints replaces nothing ══════════════════════════════════


class TestLegacyStateReplacesNothing:
    def test_the_contract_says_so(self):
        assert "authorizes replacing NOTHING" in CONTRACT["claimState"]["_rule"]

    async def test_another_accounts_key_in_the_config_is_never_overwritten(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        save_state(env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert json.loads(env["config"].read_text())["lightningEnableApiKey"] == OTHER
        storage = result["apiKeyStorage"]
        assert storage["location"] == "key_file" and storage["replacedRotatedKey"] is False
        assert (env["dir"] / f"claim-{PROXY_ID}.key").read_text().strip() == ROTATED

    async def test_a_free_slot_still_goes_to_the_key_file_with_a_truthful_note(self, env):
        save_state(env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]))
        env["stub"].posts.append((200, rotated_claim(ROTATED), None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["location"] == "key_file"
        note = result["apiKeyNote"]
        assert "Another API key is already configured" not in note
        assert "earlier key" in note

    def test_the_reviewers_probe(self, tmp_path):
        cfg = tmp_path / "config.json"
        cfg.write_text(json.dumps({"lightningEnableApiKey": OTHER}), encoding="utf-8")
        state = sell.ClaimState(directory=tmp_path / "claim", body='{"x":1}', phase=sell.PAID)
        state.key_location, state.key_path = "config", str(cfg)

        stored, replaced, _, _ = sell._store_claim_key(state, str(cfg), "p1", ROTATED, True)

        assert json.loads(cfg.read_text())["lightningEnableApiKey"] == OTHER
        assert replaced is False and stored["location"] == "key_file"


# ══ B. One key pattern in both ports ══════════════════════════════════════════════════


class TestKeyPatternParity:
    @pytest.mark.parametrize(
        "make",
        [
            lambda k: "C:\\keys\\" + k,
            lambda k: "50%" + k,
            lambda k: '{"a":"\\u0022' + k + '\\u0022"}',
            lambda k: "C:\\keys\\" + k.replace("+", "%2B").replace("=", "%3D"),
        ],
        ids=["after-backslash", "after-percent", "after-json-escape", "encoded-after-backslash"],
    )
    def test_a_padded_key_after_a_backslash_or_percent_is_redacted(self, make):
        text = make(NEVER_ISSUED)
        assert NEVER_ISSUED not in cs.scrub_text(text)
        assert cs._needs_redaction(text)

    def test_the_raw_contract_pattern_is_applied(self):
        assert cs.MERCHANT_KEY_PATTERN.pattern == CONTRACT["redaction"]["merchantKeyPattern"]
        text = "k=" + NEVER_ISSUED + ";"
        assert cs.scrub_text(text) == "k=" + cs.REDACTED + ";"

    def test_ownership_tokens_and_legitimate_values_still_survive(self):
        import base64

        for token in ownership_tokens(2000, seed=21):
            text = f'"{token}" C:\\v\\{token} 50%{token}'
            assert cs.scrub_text(text) == text
        for value in ("ab" * 32, "lnbc1500n1pjq8z9xpp5" + "q" * 200,
                      base64.b64encode(bytes(range(88))).decode(),
                      "C:\\Users\\agent\\" + "Ab3dE" * 8 + "fG9" + "\\x"):
            assert sanitize_error(value, 10_000) == value

    def test_known_limit_a_digest_with_a_keys_shape_is_redacted(self):
        import base64
        import hashlib

        digest = base64.b64encode(hashlib.sha256(b"fixture-string-digest").digest()).decode()
        assert len(digest) == 44 and digest.endswith("=")
        assert "digest" in CONTRACT["redaction"]["scope"]["knownLimit"]
        assert cs.scrub_text(digest) == cs.REDACTED


# ══ C. The verification block gets literal redaction only ═════════════════════════════


class TestVerificationBlockLiteralOnly:
    async def test_the_issued_key_is_removed_from_its_instructions(self, env):
        token = ownership_tokens(1, seed=5)[0]
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=ISSUED)
        claimed["verification"] = {
            "token": token,
            "instructions": {
                "tokenPlaceholder": "<token>",
                "methods": [{"method": "dns-txt", "order": 1, "summary": "key " + ISSUED,
                             "value": "<token>"}],
            },
        }
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert ISSUED not in raw
        assert result["verification"]["token"] == token

    def test_the_pattern_is_never_applied_to_it(self, tmp_path, monkeypatch):
        monkeypatch.setattr(cs, "restrict_permissions", lambda path: None)
        state = sell.ClaimState(directory=tmp_path / "claim", body="{}", phase=sell.PAID)
        claimed = claimed_json(api_key=ISSUED)
        claimed["verification"] = {
            "token": "fixture-string-ownership-0000",
            "instructions": {"tokenPlaceholder": "<token>",
                             "methods": [{"method": "x", "order": 1, "summary": NEVER_ISSUED}]},
        }
        with cs.secret_scope():
            raw = cs.redact_secrets(
                sell._success_result(claimed, state, str(tmp_path / "c.json"),
                                     datetime.now(timezone.utc))
            )
        assert NEVER_ISSUED in json.dumps(json.loads(raw)["verification"])


# ══ D. \\uXXXX in either hex case for any character ═══════════════════════════════════


class TestLiteralEscapes:
    @pytest.mark.parametrize(
        "value",
        ["fixture-string<with>&'chars", "fixture-string-caf\u00e9-\u00e9t\u00e9"],
    )
    def test_aspnet_escapes_in_either_case(self, value):
        def escaped(case: str) -> str:
            out = []
            for ch in value:
                if ch in "<>&'" or ord(ch) > 0x7E:
                    hexed = f"{ord(ch):04X}" if case == "upper" else f"{ord(ch):04x}"
                    out.append("\\u" + hexed)
                else:
                    out.append(ch)
            return "".join(out)

        with cs.secret_scope():
            cs.register_secret(value)
            for case in ("upper", "lower"):
                text = "x " + escaped(case) + " y"
                assert cs.redact_secrets(text) == "x " + cs.REDACTED + " y", case


# ══ E. The issued key without its '=' ═════════════════════════════════════════════════


class TestUnpaddedIssuedKey:
    def test_the_unpadded_issued_key_is_removed(self):
        with cs.secret_scope():
            cs.register_issued_key(ISSUED)
            for text in ("k " + ISSUED.rstrip("=") + " e", "x" + ISSUED.rstrip("="),
                         "/keys/" + ISSUED.rstrip("="), ISSUED):
                out = cs.redact_secrets(text)
                assert ISSUED.rstrip("=") not in out, text

    async def test_sell_url_registers_the_unpadded_form(self, env):
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=ISSUED)
        claimed["warnings"].append("old " + ISSUED.rstrip("="))
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert ISSUED.rstrip("=") not in raw

    async def test_signup_registers_the_unpadded_form(self, tmp_path):
        from tests.test_create_account_boundary import paid_client, payload, signup

        body = json.loads(payload(apiKey=ISSUED, note="also " + ISSUED.rstrip("=")))
        result, raw = await signup(tmp_path, client=paid_client(json.dumps(body)))

        assert result["success"] is True, raw
        assert ISSUED.rstrip("=") not in raw


# ══ Limits survive an unparseable config (item 2, Python confirmation) ════════════════


class TestLimitsSurviveAnUnparseableConfig:
    """``ConfigurationService.reload`` (called after a wallet save) must never loosen what
    was loaded: an unparseable or missing file keeps the last good configuration."""

    def _service(self, tmp_path):
        from lightning_enable_mcp.config import ConfigurationService

        path = tmp_path / "home" / ".lightning-enable" / "config.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps({
            "limits": {"maxPerPayment": 0.5, "maxPerSession": 2.0,
                       "maxPerPaymentSats": 777, "maxPerSessionSats": 4444},
        }), encoding="utf-8")
        service = ConfigurationService()
        assert service.configuration.limits.max_per_payment_sats == 777
        return service, path

    @pytest.mark.parametrize("breakage", ["unparseable", "not-an-object", "deleted"])
    def test_a_config_broken_after_startup_keeps_the_loaded_limits(
        self, tmp_path, capsys, breakage
    ):
        service, path = self._service(tmp_path)
        before = service.configuration
        if breakage == "unparseable":
            path.write_text('{"limits": {"maxPerPaymentSats": 99999', encoding="utf-8")
        elif breakage == "not-an-object":
            path.write_text("[1, 2]", encoding="utf-8")
        else:
            path.unlink()

        service.reload()

        after = service.configuration
        assert after.limits == before.limits
        assert after == before
        err = capsys.readouterr().err
        assert "99999" not in err, "never the file's contents"


# ══ The claim token's own deadline (``tokenExpiresAt`` in the 402) ═════════════════════


class TestClaimTokenDeadline:
    def _challenge_with(self, env, token_expires_at):
        from tests.test_producer_sell_url import challenge_json, quote_json

        env["stub"].quotes.append((200, quote_json(), None))
        body = challenge_json(env["now"])
        if token_expires_at is not None:
            body["tokenExpiresAt"] = token_expires_at
        env["stub"].posts.append((402, body, None))

    async def test_a_stated_deadline_is_saved_and_named_everywhere(self, env, monkeypatch):
        from tests.test_credential_boundary_parity import block_key_files

        deadline = "2026-12-29T04:04:48Z"
        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        self._challenge_with(env, deadline)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved", raw
        assert only_state(env)["tokenExpiresAt"] == deadline
        recovery = result["keyRecovery"]
        assert recovery["tokenExpiresAt"] == deadline
        assert f"until {deadline}" in recovery["retryDeadlineNote"]
        assert f"until {deadline}" in result["message"]
        assert "about an hour" not in recovery["retryDeadlineNote"]
        assert only_state(env)["expiresAt"] not in recovery["retryDeadlineNote"]

    async def test_without_it_the_hedged_window_and_no_timestamp(self, env, monkeypatch):
        from tests.test_credential_boundary_parity import block_key_files

        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        self._challenge_with(env, None)
        env["stub"].posts.append((200, claimed_json(api_key=ISSUED), None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved", raw
        assert "tokenExpiresAt" not in only_state(env)
        recovery = result["keyRecovery"]
        assert recovery["tokenExpiresAt"] is None
        note = recovery["retryDeadlineNote"]
        assert "about an hour on current servers" in note
        assert only_state(env)["expiresAt"] not in raw

    def test_seven_days_is_never_hardcoded(self):
        import inspect

        source = inspect.getsource(sell)
        assert "7 days" not in source and "seven days" not in source.lower()


# ══ Round 5b, item 1: timestamps are not secrets ═══════════════════════════════════════


class TestTimestampsAreNotSecrets:
    DEADLINE = "2026-12-29T04:04:48Z"

    def test_the_contract_says_so(self):
        assert "timestamp" in CONTRACT["redaction"]["scope"]["timestampsAreNotSecrets"]

    @pytest.mark.parametrize(
        "value",
        ["2026-12-29T04:04:48Z", "2026-12-29T04:04:48.1234567Z", "2026-12-29T04:04:48+00:00",
         "2026-12-29T04:04:48.123+00:00"],
    )
    def test_a_timestamp_under_a_sensitive_name_is_neither_registered_nor_dropped(self, value):
        body = {"tokenExpiresAt": value, "secretNote": "test-input-not-a-timestamp-0001"}
        with cs.secret_scope():
            cs.register_sensitive_members(body)
            assert cs.redact_secrets(f"until {value}") == f"until {value}"
            assert "test-input-not-a-timestamp-0001" not in cs.redact_secrets(
                "x test-input-not-a-timestamp-0001 y"
            ), "any other string under a sensitive name is still registered"
            copied = cs.server_copy(body, drop_sensitive=True)
        assert copied == {"tokenExpiresAt": value}

    async def test_sell_url_a_claim_200_with_token_expires_at_keeps_the_deadline(
        self, env, monkeypatch
    ):
        from tests.test_credential_boundary_parity import block_key_files
        from tests.test_producer_sell_url import challenge_json, quote_json

        env["config"].write_text("fixture-string-not-json {", encoding="utf-8")
        block_key_files(monkeypatch)
        env["stub"].quotes.append((200, quote_json(), None))
        body = challenge_json(env["now"])
        body["tokenExpiresAt"] = self.DEADLINE
        env["stub"].posts.append((402, body, None))
        claimed = claimed_json(api_key=ISSUED)
        claimed["tokenExpiresAt"] = self.DEADLINE
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved", raw
        assert f"until {self.DEADLINE}" in result["keyRecovery"]["retryDeadlineNote"]
        assert result["keyRecovery"]["tokenExpiresAt"] == self.DEADLINE
        assert cs.REDACTED not in json.dumps(result["keyRecovery"])

    async def test_signup_a_402_with_token_expires_at_keeps_the_deadline(self, tmp_path):
        from datetime import timedelta

        from tests.test_signup_state import NOW, SignupServer, make_client, run

        server = SignupServer()
        server.states_token_expiry = True
        server.token_expiry = NOW + timedelta(days=2)
        client, wallet = make_client(server)
        server.script = ["500"]

        result, raw = await run(tmp_path, client)

        deadline = server.token_expiry.strftime("%Y-%m-%dT%H:%M:%SZ")
        assert deadline in raw and cs.REDACTED not in raw
        assert wallet.pay_invoice.await_count == 1


class TestTokenExpiresAtForms:
    """``signupState.timestamps``: every ISO 8601 UTC form is read; tokenExpiresAt is stored
    as yyyy-MM-ddTHH:mm:ssZ."""

    @pytest.mark.parametrize(
        "given",
        ["2026-12-29T04:04:48Z", "2026-12-29T04:04:48.1234567Z", "2026-12-29T04:04:48+00:00",
         "2026-12-29T04:04:48.5+00:00"],
    )
    def test_normalized(self, given):
        from lightning_enable_mcp.tools import _signup_state as ss

        assert ss.normalize_timestamp(given) == "2026-12-29T04:04:48Z"

    def test_unreadable_is_none(self):
        from lightning_enable_mcp.tools import _signup_state as ss

        assert ss.normalize_timestamp("test-input-not-a-date") is None
        assert ss.normalize_timestamp(None) is None

    def test_signup_state_reads_a_fractional_offset_form_normalized(self, tmp_path):
        from lightning_enable_mcp.tools import _signup_state as ss

        directory = tmp_path / "signup"
        directory.mkdir()
        email, api = "agent@example.test", "https://api.lightningenable.com"
        (directory / ss.state_file_name(api, email)).write_text(json.dumps({
            "version": 1, "apiUrl": api, "email": email, "paymentHash": "a" * 64,
            "expiresAt": "2026-12-23T03:39:28.1515553Z", "priceSats": 100, "phase": "challenge",
            "tokenExpiresAt": "2026-12-29T04:04:48.1234567+00:00",
        }), encoding="utf-8")
        state = ss.SignupState.load(directory, api, email)
        assert state.token_expires_at == "2026-12-29T04:04:48Z"


# ══ Round 5c: paidStateStorage in both tools ══════════════════════════════════════════


class TestPaidStateStorage:
    """``signupState.resultParity.paidStateStorage``: a paid state finishes in a non-durable
    deployment, but is not redeemed into a directory that cannot be written."""

    async def test_sell_url_paid_claim_into_an_unwritable_directory_is_not_redeemed(
        self, env, monkeypatch
    ):
        from lightning_enable_mcp import credential_store as store
        from tests.test_producer_sell_url import PREIMAGE, save_state

        save_state(env, sell.PAID, PREIMAGE)
        monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")

        result, raw = await call(env)

        assert result["error"] == "storage_not_writable" and result["stage"] == "preflight", raw
        assert result["paid"] is True and result["paidThisCall"] is False
        assert result["retryable"] is True
        assert result["recovery"]["paymentSpent"] is True
        assert "retryDeadlineNote" in result["recovery"]
        assert env["stub"].post_requests == [], "token not sent"
        assert only_state(env)["phase"] == "paid"

    async def test_sell_url_paid_claim_in_a_container_still_checks_writability(
        self, env, monkeypatch
    ):
        from lightning_enable_mcp import credential_store as store
        from tests.test_producer_sell_url import PREIMAGE, save_state

        save_state(env, sell.PAID, PREIMAGE)
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")

        result, raw = await call(env)

        assert result["error"] == "storage_not_writable", raw
        assert env["stub"].post_requests == []

    async def test_signup_paid_state_in_a_container_still_checks_writability(
        self, tmp_path, monkeypatch
    ):
        from lightning_enable_mcp import credential_store as store
        from tests.test_signup_result_parity import Server, make_client, run, write_state

        write_state(tmp_path, "paid")
        monkeypatch.setenv("LIGHTNING_ENABLE_CONTAINER", "1")
        monkeypatch.setattr(store, "probe_writable", lambda d: "fixture-string blocked")
        server = Server()

        result = await run(tmp_path, make_client(server)[0])

        assert result["error"] == "storage_not_writable" and result["paid"] is True, result
        assert server.requests == []


# ══ Round 5c: serverDetailText ═══════════════════════════════════════════════════════


GLUED = real_shape_key(40)


def glued_text() -> str:
    return "fixture" + GLUED + "tail and more"


def fragments_absent(text: str, key: str) -> bool:
    from tests.secret_checks import searchable_texts

    return all(  # raw AND decoded: an escape is no false pass
        key[:12] not in searched and key.replace("+", "\\u002B")[:12] not in searched
        for searched in searchable_texts(text)
    )


class TestServerDetailText:
    """``redaction.scope.serverDetailText``: free text copied from a server error into
    ``detail`` or ``message`` gets the unanchored key-shape pass, in both tools."""

    def test_other_tools_client_error_text_is_not_given_the_glued_pass(self):
        """Round 6, L4: the pass is for create_lightning_enable_account and sell_url only; a
        third-party body seen by another tool may legitimately hold such a value."""
        shown = cs.describe_response_body(json.dumps({"message": glued_text()}), limit=500)
        assert GLUED in shown, shown

    async def test_signup_unpaid_error_message(self, tmp_path):
        import httpx

        from tests.test_signup_result_parity import make_client, run, Server

        class Refusing(Server):
            def handler(self, request):
                self.requests.append(request)
                return httpx.Response(400, json={"error": "bad", "message": glued_text()})

        result = await run(tmp_path, make_client(Refusing())[0])

        assert result["error"] == "signup_rejected" and result["paid"] is False, result
        assert fragments_absent(json.dumps(result), GLUED), result["message"]

    async def test_sell_url_problem_detail_and_copied_members(self, env):
        from tests.test_producer_sell_url import problem, quote_json

        env["stub"].quotes.append((200, quote_json(), None))
        body = problem(400, "invalid_target_url", glued_text())
        body["hint"] = glued_text()
        env["stub"].posts.append((400, body, None))

        result, raw = await call(env)

        assert result["paid"] is False, raw
        assert fragments_absent(raw, GLUED), raw

    def test_hashes_paths_and_ids_are_untouched(self):
        hash_ = "a" * 64
        text = f"payment hash {hash_} at C:/fixture-dir/claim/sell-2859e1e143bc0000.json id 123"
        assert cs.scrub_server_text(text) == text


# ══ Linux CI (6696e38): a path below a regular file ═══════════════════════════════════
#
# Reading ``<file>/signup/x.json`` raises FileNotFoundError on Windows but
# NotADirectoryError (ENOTDIR) on Linux and macOS. These tests reproduce the POSIX error on
# every platform, so the Linux path runs on Windows too.


@pytest.fixture
def posix_enotdir(monkeypatch):
    """``Path.read_text``/``open`` below a regular file raise ENOTDIR, as on POSIX."""
    import errno
    import pathlib

    real_read_text = pathlib.Path.read_text

    def below_a_file(path: pathlib.Path) -> bool:
        return any(parent.is_file() for parent in path.parents)

    def read_text(self, *args, **kwargs):
        if below_a_file(self):
            raise NotADirectoryError(errno.ENOTDIR, "Not a directory", str(self))
        return real_read_text(self, *args, **kwargs)

    monkeypatch.setattr(pathlib.Path, "read_text", read_text)


class TestPathBelowAFile:
    def test_signup_state_below_a_file_is_no_state(self, tmp_path, posix_enotdir):
        from lightning_enable_mcp.tools import _signup_state as ss

        blocker = tmp_path / "blocker"
        blocker.write_text("fixture-string a file", encoding="utf-8")

        assert ss.SignupState.load(blocker / "signup", "https://api.example.test", "a@b.test") is None

    async def test_signup_into_a_directory_below_a_file_is_the_storage_refusal(
        self, tmp_path, posix_enotdir
    ):
        from tests.test_create_account_boundary import paid_client, signup

        blocker = tmp_path / "blocker"
        blocker.write_text("fixture-string a file", encoding="utf-8")
        client = paid_client()

        result, _ = await signup(tmp_path, client=client, config_path=str(blocker / "config.json"))

        assert result["error"] == "storage_not_writable", result
        assert result["stage"] == "preflight" and result["paid"] is False
        assert result["directory"] == str(blocker) and result["host"] == "mcp_server"
        client.fetch.assert_not_called()

    def test_claim_state_below_a_file_is_no_state(self, tmp_path, posix_enotdir):
        blocker = tmp_path / "blocker"
        blocker.write_text("fixture-string a file", encoding="utf-8")

        assert sell.ClaimState.load(blocker / "claim", "fixture-string-body") is None


class TestServerTextIsScrubbedBeforeTheCut:
    """Round 6, L4 follow-on: the client cuts an error body at 200 characters; the signup
    scrubs the WHOLE body (glued pass included) before its own cut, so a key straddling the
    client's cut leaves no fragment."""

    async def test_a_glued_key_across_the_client_cut(self, tmp_path, caplog):
        import logging

        import httpx

        from tests.test_signup_result_parity import make_client, run, Server

        filler = "x" * 150

        class Refusing(Server):
            def handler(self, request):
                self.requests.append(request)
                return httpx.Response(400, json={"message": filler + glued_text()})

        caplog.set_level(logging.DEBUG)
        result = await run(tmp_path, make_client(Refusing())[0])
        raw = json.dumps(result)

        assert result["error"] == "signup_rejected", raw
        for text in (raw, caplog.text):
            assert GLUED[:12] not in text and GLUED[20:32] not in text, text
