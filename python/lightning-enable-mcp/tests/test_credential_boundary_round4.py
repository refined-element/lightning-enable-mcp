"""Credential boundary, review fixes: lock files, the claim lock, key files, and redaction.

A. Money and key safety: lock waits that always end (A2), stale takeover by rename (A3), the
   cross-process claim lock and ``claim_busy`` (A1), a received key is never discarded
   (A1b), ``api_key_not_returned`` (A4), last-stored key fields (A5), numeric merchant ids
   (A6), key files never replaced (A7), owner-only directories, SID grants and a probe that
   reads back (A8), config BOM (A10), ``may_replace`` denies by default (A11).
B. Nothing secret reaches output: real-shape merchant keys (base64 of 32 bytes, built at
   runtime) in every server-derived string (B1), no "by hand" token instructions (B2), log
   records rewritten only when they carry a secret (B7), wallet secrets scrubbed before
   truncation (B8), honest wording for a paid claim's transient failure (B9).
C. Parity: ``active`` with no fingerprint (C2), the final answer for an expired paid token (C5).

Temporary storage, scripted endpoints, real subprocesses for the cross-process races, and
synthetic values only.
"""

from __future__ import annotations

import base64
import hashlib
import json
import logging
import os
import re
import subprocess
import sys
import threading
import time
from pathlib import Path

import pytest

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import _api_key_storage as keys
from lightning_enable_mcp.tools import producer_sell_url as sell
from tests.key_file_blocker import block_key_files
from tests.test_create_account_boundary import paid_client, payload, signup
from tests.test_producer_sell_url import (  # noqa: F401 — `env` is a fixture
    ADDRESS,
    CLAIM_URL,
    INVOICE,
    MACAROON,
    PREIMAGE,
    TARGET_URL,
    TERMS,
    assert_no_secrets,
    body_for_defaults,
    call,
    claimed_json,
    env,
    only_state,
    problem,
    queue_quote_and_challenge,
    quote_json,
    save_state,
)
from tests.test_sell_url_boundary import CONTRACT, STORAGE_FIELDS

import lightning_enable_mcp  # noqa: E402

#: The src directory of the package under test, for the child processes.
SRC = Path(lightning_enable_mcp.__file__).resolve().parents[1]
HASH = "2859e1e143bc0000"


def real_shape_key(seed: int) -> str:
    """A canary shaped like a real merchant key: base64 of 32 bytes, 44 characters ending in
    '=', containing '+' and '/'. Built at runtime, never a literal in source."""
    raw = bytes((i * seed + 251) % 256 for i in range(32))
    key = base64.b64encode(raw).decode("ascii")
    assert len(key) == 44 and key.endswith("=") and "+" in key and "/" in key, key
    return key


CANARY = real_shape_key(1)
CANARY_2 = real_shape_key(2)
CANARY_3 = real_shape_key(3)


def sha(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


@pytest.fixture(autouse=True)
def _isolated(monkeypatch, tmp_path):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
        "LIGHTNING_ENABLE_API_URL",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


def child_env() -> dict:
    """The environment for a child process: the machine's credential variables removed."""
    drop = {
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_HOSTED",
        "LIGHTNING_ENABLE_CONTAINER", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
    }
    return {k: v for k, v in os.environ.items() if k not in drop}


def run_in_thread(fn, join_seconds: float):
    box: dict = {}

    def target():
        started = time.monotonic()
        try:
            box["value"] = fn()
        except BaseException as ex:  # noqa: BLE001
            box["error"] = ex
        box["seconds"] = time.monotonic() - started

    thread = threading.Thread(target=target, daemon=True)
    thread.start()
    thread.join(join_seconds)
    return thread.is_alive(), box


# ══ A2. Every wait iteration checks the deadline and sleeps ════════════════════════


class TestLockWaitsEnd:
    def test_a_lock_file_that_cannot_be_created_ends_in_a_truthful_error(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        real_open = os.open

        def denied(path, *args, **kwargs):
            if Path(path) == lock:
                raise PermissionError(13, "Permission denied")
            return real_open(path, *args, **kwargs)

        monkeypatch.setattr(cs.os, "open", denied)

        def attempt():
            with cs.config_lock(config, timeout_seconds=2):
                return "acquired"

        still_running, box = run_in_thread(attempt, join_seconds=6)
        monkeypatch.setattr(cs.os, "open", real_open)

        assert not still_running, "the wait must end (it spun forever before)"
        error = box.get("error")
        assert isinstance(error, cs.CredentialWriteError), box
        assert f"cannot create the lock file in {tmp_path}" in str(error)
        assert not isinstance(error, cs.ConfigLockTimeout), "not a timeout: nobody holds it"

    def test_a_lock_released_between_attempt_and_stat_still_sleeps_and_times_out(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        lock.write_bytes(b"fixture-string-holder 1\n")
        real_stat = os.stat
        sleeps: list[float] = []

        def vanishing_stat(path, *args, **kwargs):
            if Path(path) == lock:
                raise FileNotFoundError(2, "No such file")
            return real_stat(path, *args, **kwargs)

        monkeypatch.setattr(cs.os, "stat", vanishing_stat)
        real_sleep = time.sleep
        monkeypatch.setattr(cs.time, "sleep", lambda s: (sleeps.append(s), real_sleep(s)))

        def attempt():
            with cs.config_lock(config, timeout_seconds=0.3):
                return "acquired"

        still_running, box = run_in_thread(attempt, join_seconds=5)
        monkeypatch.setattr(cs.os, "stat", real_stat)

        assert not still_running, "the deadline is checked on every path"
        assert isinstance(box.get("error"), cs.ConfigLockTimeout), box
        assert sleeps, "every unsuccessful attempt sleeps"

    def test_the_poll_interval_is_short_and_jittered(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        cs.lock_path_for(config).write_bytes(b"fixture-string-holder 2\n")
        sleeps: list[float] = []
        monkeypatch.setattr(cs.time, "sleep", lambda s: sleeps.append(s))
        clock = iter(i * 0.01 for i in range(10_000))
        monkeypatch.setattr(cs.time, "monotonic", lambda: next(clock))

        with pytest.raises(cs.ConfigLockTimeout):
            with cs.config_lock(config, timeout_seconds=1):
                pass

        assert len(sleeps) > 10
        assert max(sleeps) <= 0.05, "short waits: fairness with a faster-polling process"
        assert len(set(sleeps)) > 1, "jittered, not a fixed interval"

    async def test_signup_falls_back_to_the_key_file_when_the_lock_cannot_be_created(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        real_open = os.open

        def denied(path, *args, **kwargs):
            if Path(path) == lock:
                raise PermissionError(13, "Permission denied")
            return real_open(path, *args, **kwargs)

        monkeypatch.setattr(cs.os, "open", denied)

        result, raw = await signup(tmp_path)

        storage = result["apiKeyStorage"]
        assert storage["written"] is True and storage["location"] == "key_file", raw
        assert "cannot create the lock file" in result["config"]["error"]


# ══ A3. Stale takeover: only the rename winner proceeds ════════════════════════════


def _stale_lock(lock: Path) -> None:
    lock.write_bytes(b"fixture-string-dead-holder 0\n")
    old = time.time() - (cs.LOCK_STALE_AFTER_SECONDS + 30)
    os.utime(lock, (old, old))


class TestStaleTakeover:
    def test_two_waiters_on_one_stale_lock_are_never_both_inside(self, tmp_path, monkeypatch):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        # Timing amplifier from the review probe: a slow delete widens the window in which
        # two takers both judged the lock stale.
        real_discard = cs._discard
        calls = []

        def slow_discard(path):
            calls.append(path)
            time.sleep(0.05 if len(calls) > 1 else 0.0)
            real_discard(path)

        monkeypatch.setattr(cs, "_discard", slow_discard)

        for _ in range(5):
            _stale_lock(lock)
            inside = peak = 0
            guard = threading.Lock()
            barrier = threading.Barrier(2)

            def worker():
                nonlocal inside, peak
                barrier.wait()
                with cs.config_lock(config):
                    with guard:
                        inside += 1
                        peak = max(peak, inside)
                    time.sleep(0.2)
                    with guard:
                        inside -= 1

            threads = [threading.Thread(target=worker) for _ in range(2)]
            for t in threads:
                t.start()
            for t in threads:
                t.join(20)
            assert peak == 1, "two holders were inside the lock at once"
            assert not lock.exists()
        assert not list(tmp_path.glob("*.stale.*")), "renamed stale locks are deleted"

    def test_processes_on_one_stale_lock_never_overlap(self, tmp_path):
        config = tmp_path / "config.json"
        lock = cs.lock_path_for(config)
        log = tmp_path / "holds.log"
        script = (
            "import sys, time, os\n"
            "sys.path.insert(0, sys.argv[1])\n"
            "from lightning_enable_mcp import credential_store as cs\n"
            "go, cfg, log = sys.argv[2], sys.argv[3], sys.argv[4]\n"
            "while not os.path.exists(go): time.sleep(0.005)\n"
            "with cs.config_lock(cfg):\n"
            "    start = time.time(); time.sleep(0.3); end = time.time()\n"
            "    with open(log, 'a') as f: f.write(f'{start} {end}\\n')\n"
        )
        for round_no in range(3):
            _stale_lock(lock)
            go = tmp_path / f"go-{round_no}"
            procs = [
                subprocess.Popen(
                    [sys.executable, "-c", script, str(SRC), str(go), str(config), str(log)],
                    env=child_env(), stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                )
                for _ in range(3)
            ]
            time.sleep(1.5)  # let all three import and wait at the start line
            go.write_text("go")
            for p in procs:
                _, err = p.communicate(timeout=60)
                assert p.returncode == 0, err.decode(errors="replace")[-2000:]
        holds = sorted(
            tuple(map(float, line.split())) for line in log.read_text().splitlines()
        )
        assert len(holds) == 9
        for (s1, e1), (s2, _) in zip(holds, holds[1:]):
            assert s2 >= e1, "two processes held the lock at the same time"


# ══ A1. The claim lock: two processes resuming one paid claim ══════════════════════

CHILD_SCRIPT = r'''
import asyncio, json, os, sys, time
sys.path.insert(0, sys.argv[1])
import httpx
from lightning_enable_mcp.tools import producer_sell_url as sell

src, config, go, key, tag, out, delay = sys.argv[1:8]
posts = []

def handler(request):
    posts.append(request.method)
    time.sleep(float(delay))
    body = {
        "merchantId": 3,
        "proxy": {"proxyId": "claimed-weather-api", "url": "https://api.example.test/p/"},
        "recovery": "none", "warnings": [], "replayed": True, "keyRotated": True,
        "apiKey": key,
    }
    return httpx.Response(200, content=json.dumps(body).encode())

client = sell.ProducerClaimClient()
client.claim_url = "https://api.example.test/api/producer/claim"
client._client = httpx.AsyncClient(transport=httpx.MockTransport(handler))

while not os.path.exists(go):
    time.sleep(0.005)

raw = asyncio.run(sell.sell_url(
    target_url=sys.argv[8], lightning_address=sys.argv[9], default_price_sats=21,
    description="Weather for agents", accept_terms=sys.argv[10], claim_client=client,
    wallet=object(), config_path=config,
))
with open(out, "w", encoding="utf-8") as f:
    json.dump({"tag": tag, "posts": len([p for p in posts if p == "POST"]), "raw": raw}, f)
'''


class TestClaimLockAcrossProcesses:
    def test_two_processes_resuming_one_paid_claim_replay_once_and_keep_the_live_key(
        self, env
    ):
        save_state(env, sell.PAID, PREIMAGE)
        script = env["dir"] / "child_claim.py"
        script.write_text(CHILD_SCRIPT, encoding="utf-8")
        go = env["dir"] / "go"
        key_a, key_b = real_shape_key(13), real_shape_key(14)
        outs = [env["dir"] / "out-a.json", env["dir"] / "out-b.json"]
        procs = [
            subprocess.Popen(
                [
                    sys.executable, str(script), str(SRC), str(env["config"]), str(go), key,
                    tag, str(out), "1.0", TARGET_URL, ADDRESS, TERMS,
                ],
                env=child_env(), stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            )
            for key, tag, out in ((key_a, "a", outs[0]), (key_b, "b", outs[1]))
        ]
        time.sleep(2.0)
        go.write_text("go")
        for p in procs:
            _, err = p.communicate(timeout=90)
            assert p.returncode == 0, err.decode(errors="replace")[-3000:]

        results = [json.loads(o.read_text(encoding="utf-8")) for o in outs]
        assert sum(r["posts"] for r in results) == 1, "exactly one replay, so one rotation"
        winner = next(r for r in results if r["posts"] == 1)
        loser = next(r for r in results if r["posts"] == 0)
        live_key = key_a if winner["tag"] == "a" else key_b
        win, lose = json.loads(winner["raw"]), json.loads(loser["raw"])
        assert win["success"] is True and win["apiKeyStorage"]["written"] is True
        assert lose["success"] is True and lose.get("alreadyClaimed") is True, loser["raw"]
        # The state has no fingerprint, so it authorizes replacing nothing (``claimState``):
        # the rotated key goes to the claim's own key file.
        stored = (env["dir"] / "claim-claimed-weather-api.key").read_text(encoding="utf-8").strip()
        assert stored == live_key, "the stored key is the one the server rotated to last"
        for r in results:
            assert key_a not in r["raw"] and key_b not in r["raw"]
        assert not list((env["dir"] / "claim").glob("*.lock")), "the claim lock is released"


class TestClaimBusy:
    async def test_a_claim_held_by_another_process_answers_claim_busy_and_does_nothing(
        self, env, monkeypatch
    ):
        save_state(env, sell.PAID, PREIMAGE)
        lock = sell.claim_lock_path(env["dir"] / "claim", body_for_defaults())
        lock.write_bytes(b"fixture-string-other-process 1\n")
        monkeypatch.setattr(sell, "CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)

        result, raw = await call(env)

        spec = CONTRACT["claimBusy"]
        assert result["error"] == spec["error"] and result["stage"] == spec["stage"]
        assert result["retryable"] is spec["retryable"]
        assert result["success"] is False and result["paidThisCall"] is False
        assert result["paid"] == "unknown"
        assert env["stub"].post_requests == [] and env["stub"].quote_calls == 0
        env["wallet"].pay_invoice.assert_not_awaited()
        assert lock.read_bytes() == b"fixture-string-other-process 1\n", "never taken"
        assert only_state(env)["phase"] == "paid"
        assert_no_secrets(raw)

    async def test_the_claim_lock_file_name_and_timings_follow_the_contract(self, env):
        spec = CONTRACT["claimLock"]
        lock = sell.claim_lock_path(env["dir"] / "claim", body_for_defaults())
        expected = spec["file"].replace("{hash}", sell.state_file_name(body_for_defaults())[5:21])
        assert lock.name == expected
        assert cs.CLAIM_LOCK_ACQUIRE_TIMEOUT_SECONDS == spec["acquireTimeoutSeconds"]
        assert cs.CLAIM_LOCK_STALE_AFTER_SECONDS == spec["staleAfterSeconds"]
        assert cs.LOCK_STALE_AFTER_SECONDS == CONTRACT["lock"]["staleAfterSeconds"]
        assert cs.LOCK_ACQUIRE_TIMEOUT_SECONDS == CONTRACT["lock"]["acquireTimeoutSeconds"]

    async def test_a_normal_claim_leaves_no_lock_behind(self, env):
        queue_quote_and_challenge(env)
        env["stub"].posts.append((200, claimed_json(api_key=CANARY), None))

        result, _ = await call(env)

        assert result["success"] is True
        assert not list((env["dir"] / "claim").glob("*.lock"))


# ══ A1b. A key already received is never discarded ═════════════════════════════════


class TestReceivedKeyIsNeverDiscarded:
    def test_a_state_conflict_after_the_200_still_stores_and_reports_the_key(self, env):
        """The review probe: two loaded copies of one paid claim, A finishes first."""
        from datetime import datetime, timezone

        save_state(env, sell.PAID, PREIMAGE)
        state_dir = env["dir"] / "claim"
        a = sell.ClaimState.load(state_dir, body_for_defaults())
        b = sell.ClaimState.load(state_dir, body_for_defaults())
        dead, live = real_shape_key(16), real_shape_key(18)

        def rotated(key):
            return {
                "proxy": {"proxyId": "p1", "url": "https://api.example.test/p1/"},
                "apiKey": key, "replayed": True, "keyRotated": True, "recovery": "none",
            }

        now = datetime.now(timezone.utc)
        with cs.secret_scope():
            first = json.loads(sell._success_result(rotated(dead), a, str(env["config"]), now))
            raw_b = sell._success_result(rotated(live), b, str(env["config"]), now)
        second = json.loads(raw_b)

        assert first["success"] is True
        storage = second["apiKeyStorage"]
        assert storage["written"] is True, "the live key is stored, never discarded"
        assert Path(storage["path"]).read_text(encoding="utf-8").strip() == live
        assert live not in raw_b and dead not in raw_b
        assert "stateNote" in second


# ══ A4. A 200 with no apiKey ═══════════════════════════════════════════════════════


class TestKeyNotReturned:
    async def test_an_unauthenticated_claim_without_a_key_is_never_a_success(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        claimed = claimed_json()
        claimed.pop("apiKey")
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        spec = CONTRACT["keyNotReturned"]
        assert result["success"] is False
        for field in ("error", "stage", "paid", "accountCreated", "retryable", "phase"):
            assert result[field] == spec[field], field
        assert sorted(result[spec["recoveryField"]]) == sorted(
            f.split(" ")[0] for f in spec["recoveryFields"] if not f.startswith("dashboardUrl")
        ), "no recovery email: support, no dashboard link"
        assert "existing account" not in raw, "this call sent no API key"
        state = only_state(env)
        assert state["phase"] == "paid" and state["macaroon"] == MACAROON
        assert state["preimage"] == PREIMAGE, "the token is kept"
        assert_no_secrets(raw)

    async def test_with_a_recovery_email_the_route_is_the_dashboard(self, env):
        from tests.test_credential_boundary_parity import RECOVERY_EMAIL, _save_paid

        _save_paid(env, RECOVERY_EMAIL)
        claimed = claimed_json(recovery={"email": RECOVERY_EMAIL})
        claimed.pop("apiKey")
        env["stub"].posts.append((200, claimed, None))

        result, _ = await call(env, recovery_email=RECOVERY_EMAIL)

        assert result["error"] == "api_key_not_returned"
        recovery = result["recovery"]
        assert recovery["method"] == "dashboard"
        assert sorted(recovery) == sorted(
            f.split(" ")[0] for f in CONTRACT["keyNotReturned"]["recoveryFields"]
        )

    async def test_an_authenticated_claim_without_a_key_succeeds_with_location_none(self, env):
        env["client"].sends_api_key = True
        save_state(env, sell.PAID, PREIMAGE)
        claimed = claimed_json()
        claimed.pop("apiKey")
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        storage = result["apiKeyStorage"]
        assert sorted(storage) == STORAGE_FIELDS
        assert storage["written"] is False and storage["location"] == "none"
        assert "existing account" in result["apiKeyNote"]
        assert only_state(env)["phase"] == "redeemed"

    async def test_a_replay_without_a_key_after_a_key_was_stored_keeps_that_key(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": CANARY}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(CANARY),
        )
        claimed = claimed_json(replayed=True)
        claimed.pop("apiKey")
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["success"] is True, raw
        assert result["apiKeyStorage"]["written"] is True
        assert result["apiKeyStorage"]["location"] == "config"
        assert only_state(env)["phase"] == "redeemed"
        assert CANARY not in raw


# ══ A5. The last successfully stored key keeps its own fields ══════════════════════


class TestLastStoredKeyFields:
    async def test_a_failed_save_leaves_the_last_stored_location_and_fingerprint(
        self, env, monkeypatch
    ):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": CANARY}), encoding="utf-8")
        save_state(
            env, sell.PAID, PREIMAGE, key_location="config", key_path=str(env["config"]),
            key_sha256=sha(CANARY),
        )
        monkeypatch.setattr(
            "lightning_enable_mcp.tools.create_account._merge_api_key_into_config",
            lambda *a, **k: (False, str(env["config"]), "blocked by the test"),
        )
        block_key_files(monkeypatch)
        env["stub"].posts.append(
            (200, claimed_json(replayed=True, key_rotated=True, api_key=CANARY_2), None)
        )

        result, raw = await call(env)

        assert result["error"] == "api_key_not_saved"
        state = only_state(env)
        assert state["keyLocation"] == "config"
        assert state["keySha256"] == sha(CANARY), "the stored key's fingerprint, not the new one"
        assert CANARY_2 not in raw


# ══ A6. merchantId as a JSON number ════════════════════════════════════════════════


class TestNumericMerchantId:
    async def test_a_numeric_merchant_id_names_the_key_file_and_is_returned_as_a_number(
        self, tmp_path
    ):
        (tmp_path / "config.json").write_text(
            json.dumps({"lightningEnableApiKey": "fixture-string-other"}), encoding="utf-8"
        )
        result, _ = await signup(tmp_path, client=paid_client(payload(merchantId=42)))

        assert result["merchantId"] == 42
        assert Path(result["apiKeyStorage"]["path"]).name == "account-42.key"

    async def test_merchant_id_zero_is_an_id(self, tmp_path):
        (tmp_path / "config.json").write_text(
            json.dumps({"lightningEnableApiKey": "fixture-string-other"}), encoding="utf-8"
        )
        result, _ = await signup(tmp_path, client=paid_client(payload(merchantId=0)))

        assert Path(result["apiKeyStorage"]["path"]).name == "account-0.key"


# ══ A7. Key files are never replaced ═══════════════════════════════════════════════


class TestKeyFilesNeverReplaced:
    def test_a_key_file_holding_a_different_key_gets_a_random_suffix(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))
        existing = tmp_path / "claim-p1.key"
        existing.write_text("fixture-string-earlier-key\n", encoding="utf-8")

        storage = sell.store_api_key(str(config), "p1", CANARY)

        assert storage["written"] is True and storage["location"] == "key_file"
        assert re.fullmatch(r"claim-p1-[0-9a-f]{16}\.key", Path(storage["path"]).name)
        assert Path(storage["path"]).read_text(encoding="utf-8").strip() == CANARY
        assert existing.read_text(encoding="utf-8") == "fixture-string-earlier-key\n"

    def test_a_key_file_holding_the_same_key_is_reused(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))
        (tmp_path / "claim-p1.key").write_text(CANARY + "\n", encoding="utf-8")

        storage = sell.store_api_key(str(config), "p1", CANARY)

        assert Path(storage["path"]).name == "claim-p1.key"

    async def test_a_claim_without_a_proxy_id_uses_claim_unknown_random(self, env):
        env["config"].write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=CANARY)
        claimed["proxy"] = {}
        env["stub"].posts.append((200, claimed, None))

        result, _ = await call(env)

        name = Path(result["apiKeyStorage"]["path"]).name
        assert re.fullmatch(r"claim-unknown-[0-9a-f]{16}\.key", name), name

    def test_the_id_is_cut_to_the_maximum_length(self, tmp_path):
        spec = CONTRACT["keyFiles"]
        path = keys.key_file_path(tmp_path / "config.json", "claim", "A" * 200 + "/..\\x")
        stem = path.name[len("claim-"):-len(".key")]
        assert len(stem) == spec["maxIdLength"]
        assert set(stem) == {"a"}
        assert path.parent == tmp_path


# ══ A8. Owner-only directories, SID grants, a probe that reads back ════════════════


class TestPermissionsAndProbe:
    @pytest.mark.skipif(os.name != "nt", reason="Windows ACLs")
    def test_windows_grants_by_the_current_users_sid(self, tmp_path, monkeypatch):
        calls = []
        import subprocess as sp

        real_run = sp.run

        def recording_run(args, *a, **k):
            calls.append(list(args))
            return real_run(args, *a, **k)

        monkeypatch.setattr(sp, "run", recording_run)
        cs.write_credential_file(tmp_path / "new" / "claim-x.key", "fixture-string-x\n")

        grants = [c[c.index("/grant") + 1] for c in calls if "/grant" in c]
        assert grants, calls
        assert all(g.startswith("*S-1-") for g in grants), grants
        assert any("(OI)(CI)" in g for g in grants), "the created directory is restricted too"

    @pytest.mark.skipif(os.name != "posix", reason="POSIX modes")
    def test_posix_creates_the_directory_owner_only(self, tmp_path):
        target = tmp_path / "fresh" / "config.json"
        cs.write_credential_file(target, "{}")
        assert (target.parent.stat().st_mode & 0o777) == 0o700

    def test_the_probe_reads_back_what_it_wrote(self, tmp_path, monkeypatch):
        real_write = os.write

        def lossy_write(fd, data):
            return len(data)  # claims success, writes nothing

        monkeypatch.setattr(cs.os, "write", lossy_write)
        reason = cs.probe_writable(tmp_path)
        monkeypatch.setattr(cs.os, "write", real_write)

        assert reason is not None and "read back" in reason
        assert list(tmp_path.iterdir()) == [], "the probe removes the file it created"

    def test_the_probe_removes_only_what_it_created(self, tmp_path):
        (tmp_path / "existing.txt").write_text("fixture-string-keep")
        target = tmp_path / "a" / "b"

        assert cs.probe_writable(target) is None

        assert sorted(p.name for p in tmp_path.iterdir()) == ["existing.txt"]


# ══ A10. Config BOM; A11. may_replace denies by default ════════════════════════════


class TestConfigBomAndDefaults:
    def test_a_leading_bom_is_accepted_and_never_written(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_bytes(b"\xef\xbb\xbf" + json.dumps({"currency": "USD"}).encode())

        assert cs.read_config_object(config) == {"currency": "USD"}
        cs.update_config(config, lambda data: data.update(lightningEnableApiKey=CANARY))

        raw = config.read_bytes()
        assert not raw.startswith(b"\xef\xbb\xbf")
        assert json.loads(raw)["currency"] == "USD"

    def test_the_key_reader_accepts_a_bom(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_bytes(b"\xef\xbb\xbf" + json.dumps({"lightningEnableApiKey": CANARY}).encode())
        assert keys.read_config_key(config) == CANARY

    def test_the_configuration_service_loads_a_bom_config(self, tmp_path):
        from lightning_enable_mcp.config import ConfigurationService

        config = tmp_path / "home" / ".lightning-enable" / "config.json"
        config.parent.mkdir(parents=True)
        config.write_bytes(
            b"\xef\xbb\xbf" + json.dumps({"session": {"cooldownSeconds": 7}}).encode()
        )
        service = ConfigurationService()  # rooted in the patched home
        assert service.config_file_exists is True
        assert service.configuration.session.cooldown_seconds == 7

    def test_whitespace_only_config_is_an_empty_object(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(" \n\t ", encoding="utf-8")
        assert cs.read_config_object(config) == {}

    def test_merge_without_may_replace_never_replaces_a_different_key(self, tmp_path):
        from lightning_enable_mcp.tools.create_account import _merge_api_key_into_config

        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": "fixture-string-other"}))

        ok, _, error = _merge_api_key_into_config(CANARY, str(config))

        assert ok is False and error
        assert json.loads(config.read_text())["lightningEnableApiKey"] == "fixture-string-other"


# ══ B1. Real-shape keys never reach a result or a log ══════════════════════════════


def _everywhere(raw: str, caplog, capsys, *values: str) -> None:
    captured = capsys.readouterr()
    for value in values:
        assert value not in raw, "result"
        assert value not in caplog.text, "log"
        assert value not in captured.err and value not in captured.out
        assert value[:30] not in raw, "no truncated fragment either"


class TestRealShapeRedaction:
    async def test_a_success_body_with_keys_in_nested_members_lists_and_other_names(
        self, env, caplog, capsys
    ):
        caplog.set_level(logging.DEBUG)
        queue_quote_and_challenge(env)
        claimed = claimed_json(api_key=CANARY)
        claimed["warnings"].append("your key is " + CANARY)
        claimed["receive"]["merchant"] = {"apiKey": CANARY_2, "note": "k=" + CANARY_2}
        claimed["listing"]["items"] = [{"webhookSecret": CANARY_3}, "also " + CANARY_3]
        env["stub"].posts.append((200, claimed, None))

        result, raw = await call(env)

        assert result["success"] is True
        _everywhere(raw, caplog, capsys, CANARY, CANARY_2, CANARY_3)

    async def test_a_paid_failure_body_with_keys_in_detail_nested_and_lists(
        self, env, caplog, capsys
    ):
        caplog.set_level(logging.DEBUG)
        save_state(env, sell.PAID, PREIMAGE)
        body = problem(
            500, "claim_failed", "x" * 280 + " internal: key=" + CANARY,
            debug={"credential": CANARY_2, "trace": "at " + CANARY_2},
            items=[{"secretValue": CANARY_3}, "and " + CANARY_3],
            note="key " + CANARY,
        )
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((500, body, None))

        result, raw = await call(env)

        assert result["paid"] is True
        _everywhere(raw, caplog, capsys, CANARY, CANARY_2, CANARY_3)
        assert "credential" not in json.dumps(result.get("problem", {})), "member dropped"
        assert "secretValue" not in raw

    async def test_signup_bodies_and_errors(self, tmp_path, caplog, capsys):
        caplog.set_level(logging.DEBUG)
        body = json.loads(payload())
        body["apiKey"] = CANARY
        body["extra"] = {"secretToken": CANARY_2}
        body["planTier"] = "individual " + CANARY_3

        async def fetch(**kwargs):
            # A third-party library logging the body before the tool parses it.
            logging.getLogger("thirdparty.http").debug("response body: %s", json.dumps(body))
            return json.dumps(body), 100, None

        from unittest.mock import AsyncMock

        client = AsyncMock()
        client.fetch = fetch
        result, raw = await signup(tmp_path, client=client)

        assert result["success"] is True
        _everywhere(raw, caplog, capsys, CANARY, CANARY_2, CANARY_3)

    async def test_signup_error_text_with_a_key(self, tmp_path, caplog, capsys):
        from unittest.mock import AsyncMock

        client = AsyncMock()
        client.fetch = AsyncMock(side_effect=RuntimeError("x" * 190 + " " + CANARY))
        result, raw = await signup(tmp_path, client=client)

        assert result["success"] is False
        _everywhere(raw, caplog, capsys, CANARY)

    def test_the_pattern_spares_hashes_invoices_urls_and_proxy_ids(self):
        from lightning_enable_mcp.tools import sanitize_error

        assert CONTRACT["redaction"]["merchantKeyPattern"] == cs.MERCHANT_KEY_PATTERN.pattern
        payment_hash = "ab" * 32
        bolt11 = "lnbc1500n1pjq8z9xpp5" + "q" * 200
        url = "https://api.example.test/l402/proxy/claimed-weather-api/?page=2&size=10"
        proxy_id = "claimed-weather-api-" + "a" * 43
        for value in (payment_hash, bolt11, url, proxy_id, MACAROON):
            assert sanitize_error(value, 10_000) == value, value
        assert sanitize_error(CANARY, 10_000) == cs.REDACTED

    def test_the_sensitive_member_pattern_matches_the_contract(self):
        flags = "(?i)"
        assert CONTRACT["redaction"]["sensitiveMemberNamePattern"] == (
            flags + cs.SENSITIVE_MEMBER_NAME_PATTERN.pattern
        )


# ══ B2. No result tells the reader to take the token from the file ═════════════════


class TestNoByHandInstructions:
    async def test_no_recovery_block_names_the_token_in_the_file(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((503, problem(503, "upstream_unavailable", "down"), None))

        result, raw = await call(env)

        assert "recovery" in result
        assert "Authorization: L402" not in raw
        assert not re.search(r"(macaroon|preimage)[^.]*(from|in) the (saved )?file", raw, re.I)
        assert "By hand" not in raw


# ══ B7. Log records are rewritten only when they carry a secret ═════════════════════


class TestLogRecordsKeptIntact:
    def test_a_record_without_a_secret_keeps_args_and_exc_info(self, caplog):
        caplog.set_level(logging.DEBUG)
        with cs.secret_scope():
            cs.register_secret(CANARY)
            try:
                raise ValueError("fixture-string-boom")
            except ValueError:
                logging.getLogger("other.library").exception("failed %s", "politely")
        record = caplog.records[-1]
        assert record.args == ("politely",)
        assert record.exc_info is not None

    def test_a_record_with_a_secret_is_redacted_traceback_included(self, caplog):
        caplog.set_level(logging.DEBUG)
        with cs.secret_scope():
            cs.register_secret(CANARY)
            try:
                raise ValueError("boom " + CANARY)
            except ValueError:
                logging.getLogger("other.library").exception("failed")
        assert CANARY not in caplog.text
        assert cs.REDACTED in caplog.text


# ══ B8. Wallet secrets are scrubbed before truncation ══════════════════════════════

NWC_PUBKEY = "0123456789abcdef" * 4
NWC_FIXTURE_VALUE = "fedcba9876543210" * 4
NWC_STRING = f"nostr+walletconnect://{NWC_PUBKEY}?relay=wss://relay.example.com&secret={NWC_FIXTURE_VALUE}"


class TestWalletSecretScrub:
    async def test_setup_wallet_scrubs_case_insensitively_and_before_truncating(
        self, tmp_path, monkeypatch
    ):
        from lightning_enable_mcp.config import ConfigurationService
        from lightning_enable_mcp.tools.setup_wallet import setup_wallet

        for name in ("NWC_CONNECTION_STRING", "STRIKE_API_KEY", "OPENNODE_API_KEY",
                     "LND_REST_HOST", "LND_MACAROON_HEX", "WALLET_PRIORITY"):
            monkeypatch.delenv(name, raising=False)
        service = ConfigurationService()  # rooted in the patched home

        async def probe(_):
            return {
                "success": False,
                "error": (
                    "x" * 270 + NWC_STRING + " SECRET=" + NWC_FIXTURE_VALUE.upper()
                    + " secret=" + NWC_FIXTURE_VALUE[:20]
                ),
            }

        raw = await setup_wallet(NWC_STRING, config_service=service, probe=probe)

        assert NWC_FIXTURE_VALUE not in raw.lower()
        assert NWC_FIXTURE_VALUE[:20] not in raw.lower()
        assert NWC_FIXTURE_VALUE[:12] not in raw.lower(), "no fragment left by the cut"

    async def test_configure_receive_scrubs_before_truncating_and_logs_no_traceback(
        self, caplog
    ):
        from tests.test_producer_setup import make_client

        from lightning_enable_mcp.tools.producer_setup import configure_receive

        caplog.set_level(logging.DEBUG)
        client, _ = make_client({})

        async def explode(_connection):
            raise RuntimeError("y" * 150 + " could not store " + NWC_STRING)

        client.save_nwc_connection = explode
        raw = await configure_receive(nwc_connection_string=NWC_STRING, api_client=client)

        assert json.loads(raw)["success"] is False
        for fragment in (NWC_FIXTURE_VALUE, NWC_FIXTURE_VALUE[:12], NWC_STRING[:60]):
            assert fragment not in raw, fragment
            assert fragment not in caplog.text, fragment


# ══ B9. A paid claim's transient failure does not say "nothing was invoiced" ════════


class TestPaidTransientWording:
    async def test_a_paid_upstream_failure_names_the_payment(self, env):
        save_state(env, sell.PAID, PREIMAGE)
        for _ in range(sell.MAX_REDEEM_ATTEMPTS):
            env["stub"].posts.append((503, problem(503, "upstream_unavailable", "down"), None))

        result, _ = await call(env)

        assert result["paid"] is True
        assert "Nothing was" not in result["message"]
        assert "payment was made" in result["message"]

    async def test_an_unpaid_upstream_failure_keeps_its_wording(self, env):
        env["stub"].quotes.append((503, problem(503, "upstream_unavailable", "down"), None))

        result, _ = await call(env)

        assert result["paid"] is False
        assert result["message"] == sell.describe("upstream_unavailable", 503)[0]


# ══ C2. active with no stored fingerprint; C5. the expired-token answer ════════════


class TestParity:
    def test_no_fingerprint_config_is_active_with_the_same_environment_key(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": CANARY}))
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", CANARY)
        assert keys.is_active("config", True, None, config) is True

    def test_no_fingerprint_config_is_inactive_with_a_different_environment_key(
        self, tmp_path, monkeypatch
    ):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": CANARY}))
        monkeypatch.setenv("LIGHTNING_ENABLE_API_KEY", "fixture-string-different")
        assert keys.is_active("config", True, None, config) is False

    def test_no_fingerprint_config_is_active_without_an_environment_key(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"lightningEnableApiKey": CANARY}))
        assert keys.is_active("config", True, None, config) is True

    async def test_the_expired_paid_token_answer_has_no_extras_or_retry_hint(self, env):
        from tests.test_credential_boundary_parity import _save_paid

        _save_paid(env)
        env["stub"].posts.append(
            (
                401,
                problem(401, "invalid_l402_token", "expired", hint="fixture-string-hint"),
                {"Retry-After": "30"},
            )
        )

        result, raw = await call(env)

        assert result["error"] == "invalid_l402_token" and result["paid"] is True
        assert "problem" not in result
        assert "retryAfterSeconds" not in result
        assert "fixture-string-hint" not in raw
