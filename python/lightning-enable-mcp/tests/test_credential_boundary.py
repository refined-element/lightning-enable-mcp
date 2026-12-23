"""The credential writer, the config lock, never-overwrite and the storage preflight.

Every writer of ``config.json`` or of a key file goes through ONE helper (temporary file in
the same directory, restricted while empty, fsync, atomic rename, read-back), and every
``config.json`` read-modify-write runs under ``config.json.lock``. Constants are pinned to
``shared/credential-boundary.json``, which the .NET port's tests read too.

All storage is a temporary directory; every value is synthetic.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
from pathlib import Path

import pytest

from lightning_enable_mcp import credential_store as cs
from lightning_enable_mcp.tools import producer_sell_url as sell
from lightning_enable_mcp.tools.create_account import _merge_api_key_into_config
from lightning_enable_mcp.tools.setup_wallet import save_nwc_connection_string

SRC = Path(__file__).resolve().parents[1] / "src"

# Built at runtime and shaped so the pattern scrub does NOT recognise it.
KEY_VALUE = "fixture-string-" + "acct-value-0001"
OLD_VALUE = "fixture-string-" + "acct-value-0000"
NWC_VALUE = "nostr+walletconnect://" + "a" * 64 + "?relay=wss://relay.example&secret=" + "b" * 64


def _find_shared(name: str) -> Path:
    for parent in Path(__file__).resolve().parents:
        candidate = parent / "shared" / name
        if candidate.exists():
            return candidate
    raise FileNotFoundError(name)


CONTRACT = json.loads(_find_shared("credential-boundary.json").read_text(encoding="utf-8"))


@pytest.fixture(autouse=True)
def _isolated(tmp_path, monkeypatch):
    for name in (
        "LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING", "LIGHTNING_ENABLE_CONTAINER",
        "LIGHTNING_ENABLE_HOSTED", "LIGHTNING_ENABLE_PERSISTENT_STORAGE",
    ):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setattr("pathlib.Path.home", lambda: tmp_path / "home")


# The three ways a credential reaches disk, as (name, write(path, value), read(path)).
def _write_merge(path: Path, value: str):
    ok, _, err = _merge_api_key_into_config(value, str(path), may_replace=lambda c: True)
    if not ok:
        raise OSError(err)


def _read_merge(path: Path) -> str:
    return json.loads(path.read_text(encoding="utf-8"))["lightningEnableApiKey"]


def _write_nwc(path: Path, value: str):
    save_nwc_connection_string(path, value)


def _read_nwc(path: Path) -> str:
    return json.loads(path.read_text(encoding="utf-8"))["wallets"]["nwcConnectionString"]


def _write_key_file(path: Path, value: str):
    sell._write_restricted(path, value + "\n")


def _read_key_file(path: Path) -> str:
    return path.read_text(encoding="utf-8").strip()


WRITERS = [
    pytest.param(_write_merge, _read_merge, "config.json", id="config-api-key"),
    pytest.param(_write_nwc, _read_nwc, "config.json", id="config-nwc"),
    pytest.param(_write_key_file, _read_key_file, "claim-x.key", id="key-file"),
]


def _seed(path: Path, writer, value: str) -> str:
    """An existing file holding ``value``, written the plain way."""
    if writer is _write_key_file:
        path.write_text(value + "\n", encoding="utf-8")
    elif writer is _write_nwc:
        path.write_text(json.dumps({"wallets": {"nwcConnectionString": value}}), encoding="utf-8")
    else:
        path.write_text(json.dumps({"lightningEnableApiKey": value}), encoding="utf-8")
    return path.read_text(encoding="utf-8")


def _patch_restrict(monkeypatch, fn):
    monkeypatch.setattr(cs, "restrict_permissions", fn)
    monkeypatch.setattr("lightning_enable_mcp.config._restrict_file_permissions", fn)


# ── 1. One writer ────────────────────────────────────────────────────────────────────


class TestOneWriter:
    @pytest.mark.parametrize("writer,reader,name", WRITERS)
    def test_restricts_an_empty_temporary_file_and_the_target_keeps_its_content_until_the_rename(
        self, tmp_path, monkeypatch, writer, reader, name
    ):
        target = tmp_path / name
        before = _seed(target, writer, OLD_VALUE)
        seen = []

        def record(path):
            path = Path(path)
            seen.append((path, path.stat().st_size, target.read_text(encoding="utf-8")))

        _patch_restrict(monkeypatch, record)

        writer(target, KEY_VALUE)

        assert seen, "permissions are applied"
        for path, size, target_text in seen:
            assert size == 0, "restricted BEFORE any content went in"
            assert path != target and path.parent == target.parent, "a temp file beside it"
            assert target_text == before, "the target is untouched until the atomic rename"
        assert reader(target) == KEY_VALUE
        assert sorted(p.name for p in tmp_path.iterdir()) == [name], "no temp file left"

    @pytest.mark.parametrize("writer,reader,name", WRITERS)
    def test_a_permission_failure_is_a_failed_write_and_leaves_the_target_alone(
        self, tmp_path, monkeypatch, writer, reader, name
    ):
        target = tmp_path / name
        before = _seed(target, writer, OLD_VALUE)

        def deny(path):
            raise PermissionError("fixture: cannot change permissions")

        _patch_restrict(monkeypatch, deny)

        with pytest.raises(Exception):
            writer(target, KEY_VALUE)

        assert target.read_text(encoding="utf-8") == before
        assert sorted(p.name for p in tmp_path.iterdir()) == [name]

    @pytest.mark.parametrize("writer,reader,name", WRITERS)
    def test_a_read_back_that_does_not_match_is_a_failed_write(
        self, tmp_path, monkeypatch, writer, reader, name
    ):
        target = tmp_path / name
        monkeypatch.setattr(cs, "_read_back", lambda path: "fixture-string-something-else")

        with pytest.raises(Exception):
            writer(target, KEY_VALUE)

    @pytest.mark.parametrize("writer,reader,name", WRITERS)
    def test_disk_full_is_a_failed_write_and_leaves_the_target_alone(
        self, tmp_path, monkeypatch, writer, reader, name
    ):
        import errno

        target = tmp_path / name
        before = _seed(target, writer, OLD_VALUE)

        def full(fd, data):
            raise OSError(errno.ENOSPC, "No space left on device")

        monkeypatch.setattr(cs.os, "write", full)
        try:
            with pytest.raises(Exception):
                writer(target, KEY_VALUE)
        finally:
            monkeypatch.undo()
        assert target.read_text(encoding="utf-8") == before
        assert sorted(p.name for p in tmp_path.iterdir()) == [name]

    @pytest.mark.skipif(os.name != "posix", reason="POSIX mode bits")
    def test_posix_mode_is_0600(self, tmp_path):
        target = tmp_path / "claim-x.key"
        cs.write_credential_file(target, KEY_VALUE)
        assert (target.stat().st_mode & 0o777) == 0o600

    def test_merge_reports_failure_truthfully_when_the_write_fails(self, tmp_path, monkeypatch):
        _patch_restrict(monkeypatch, lambda p: (_ for _ in ()).throw(PermissionError("fixture")))

        ok, path, error = _merge_api_key_into_config(KEY_VALUE, str(tmp_path / "config.json"))

        assert ok is False
        assert error
        assert KEY_VALUE not in (error or "")
        assert not (tmp_path / "config.json").exists()


# ── 2. One lock ──────────────────────────────────────────────────────────────────────


class TestConfigLock:
    def test_constants_match_the_shared_contract(self):
        lock = CONTRACT["lock"]
        assert cs.lock_path_for("x/config.json").name == lock["file"]
        assert cs.LOCK_ACQUIRE_TIMEOUT_SECONDS == lock["acquireTimeoutSeconds"]
        assert cs.LOCK_STALE_AFTER_SECONDS == lock["staleAfterSeconds"]
        env = CONTRACT["environment"]
        assert (cs.CONTAINER_ENV, cs.HOSTED_ENV, cs.PERSISTENT_STORAGE_ENV) == (
            env["container"], env["hosted"], env["persistentStorage"]
        )

    @pytest.mark.parametrize(
        "writer", [_write_merge, _write_nwc], ids=["config-api-key", "config-nwc"]
    )
    def test_a_held_lock_blocks_every_config_writer(self, tmp_path, monkeypatch, writer):
        config = tmp_path / "config.json"
        config.write_text(json.dumps({"currency": "USD"}), encoding="utf-8")
        (tmp_path / "config.json.lock").write_text("12345 0\n", encoding="utf-8")
        monkeypatch.setattr(cs, "LOCK_ACQUIRE_TIMEOUT_SECONDS", 0.3)
        monkeypatch.setattr(cs.config_lock, "__defaults__", (0.3, cs.LOCK_STALE_AFTER_SECONDS))

        started = time.monotonic()
        with pytest.raises(Exception):
            writer(config, KEY_VALUE)

        assert time.monotonic() - started >= 0.25, "it waited for the lock"
        assert json.loads(config.read_text(encoding="utf-8")) == {"currency": "USD"}
        assert (tmp_path / "config.json.lock").exists(), "someone else's lock is not removed"

    def test_a_writer_waits_for_the_lock_then_writes(self, tmp_path):
        config = tmp_path / "config.json"
        lock = tmp_path / "config.json.lock"
        lock.write_text("12345 0\n", encoding="utf-8")
        threading.Timer(0.3, lock.unlink).start()

        _write_merge(config, KEY_VALUE)

        assert _read_merge(config) == KEY_VALUE
        assert not lock.exists(), "removed on release"

    def test_a_stale_lock_is_taken_over(self, tmp_path):
        config = tmp_path / "config.json"
        lock = tmp_path / "config.json.lock"
        lock.write_text("99999 0\n", encoding="utf-8")
        old = time.time() - (cs.LOCK_STALE_AFTER_SECONDS + 5)
        os.utime(lock, (old, old))

        _write_nwc(config, NWC_VALUE)

        assert _read_nwc(config) == NWC_VALUE
        assert not lock.exists()

    def test_threads_updating_different_keys_lose_nothing(self, tmp_path):
        config = tmp_path / "config.json"
        errors: list[BaseException] = []

        def worker(i: int):
            try:
                for n in range(10):
                    cs.update_config(config, lambda d, i=i, n=n: d.__setitem__(f"k{i}-{n}", n))
            except BaseException as ex:  # noqa: BLE001
                errors.append(ex)

        threads = [threading.Thread(target=worker, args=(i,)) for i in range(4)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()

        assert errors == []
        data = json.loads(config.read_text(encoding="utf-8"))
        assert len(data) == 40
        assert not (tmp_path / "config.json.lock").exists()

    def test_processes_writing_the_api_key_and_the_nwc_string_lose_neither(self, tmp_path):
        config = tmp_path / "config.json"
        script = (
            "import sys, json\n"
            "sys.path.insert(0, sys.argv[1])\n"
            "from pathlib import Path\n"
            "from lightning_enable_mcp.tools.create_account import _merge_api_key_into_config\n"
            "from lightning_enable_mcp.tools.setup_wallet import save_nwc_connection_string\n"
            "kind, path, value = sys.argv[2], sys.argv[3], sys.argv[4]\n"
            "for n in range(15):\n"
            "    v = value + ('' if n == 14 else str(n))\n"
            "    if kind == 'key':\n"
            "        ok, _, err = _merge_api_key_into_config(v, path, may_replace=lambda c: True)\n"
            "        assert ok, err\n"
            "    else:\n"
            "        save_nwc_connection_string(Path(path), v)\n"
        )
        env = {k: v for k, v in os.environ.items()
               if k not in ("LIGHTNING_ENABLE_API_KEY", "NWC_CONNECTION_STRING")}
        procs = [
            subprocess.Popen(
                [sys.executable, "-c", script, str(SRC), kind, str(config), value],
                env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            )
            for kind, value in (("key", KEY_VALUE), ("nwc", NWC_VALUE),
                                ("key", KEY_VALUE), ("nwc", NWC_VALUE))
        ]
        outputs = [p.communicate(timeout=120) for p in procs]
        for p, (_, err) in zip(procs, outputs):
            assert p.returncode == 0, err.decode(errors="replace")[-500:]

        data = json.loads(config.read_text(encoding="utf-8"))
        assert data["lightningEnableApiKey"].startswith(KEY_VALUE)
        assert data["wallets"]["nwcConnectionString"].startswith(NWC_VALUE)
        assert not (tmp_path / "config.json.lock").exists()


# ── 3. Never overwrite an unparseable or non-object config ──────────────────────────


class TestNeverOverwrite:
    @pytest.mark.parametrize("original", ["[1, 2, 3]", '"a string"', "42", "{ not json"])
    @pytest.mark.parametrize(
        "writer", [_write_merge, _write_nwc], ids=["config-api-key", "config-nwc"]
    )
    def test_every_config_writer_refuses(self, tmp_path, writer, original):
        config = tmp_path / "config.json"
        config.write_text(original, encoding="utf-8")

        with pytest.raises(Exception):
            writer(config, KEY_VALUE)

        assert config.read_text(encoding="utf-8") == original

    def test_first_run_default_config_never_replaces_an_existing_file(self, tmp_path):
        config = tmp_path / "config.json"
        config.write_text("[1]", encoding="utf-8")

        assert cs.create_config_if_missing(config, "{}") is False
        assert config.read_text(encoding="utf-8") == "[1]"


# ── 5. Preflight ─────────────────────────────────────────────────────────────────────


class TestPreflight:
    @pytest.mark.parametrize("flag", ["LIGHTNING_ENABLE_CONTAINER", "LIGHTNING_ENABLE_HOSTED"])
    def test_container_or_hosted_without_persistent_storage_is_not_durable(
        self, tmp_path, monkeypatch, flag
    ):
        monkeypatch.setenv(flag, "1")
        refusal = cs.storage_preflight([tmp_path], tmp_path)
        assert refusal["error"] == CONTRACT["preflight"]["notDurable"]
        assert refusal["stage"] == CONTRACT["preflight"]["stage"]
        assert refusal["paid"] is CONTRACT["preflight"]["paid"]
        assert refusal["retryable"] is CONTRACT["preflight"]["retryable"]
        assert "LIGHTNING_ENABLE_PERSISTENT_STORAGE=1" in refusal["message"]
        assert str(tmp_path) in refusal["message"]

        monkeypatch.setenv("LIGHTNING_ENABLE_PERSISTENT_STORAGE", "1")
        assert cs.storage_preflight([tmp_path], tmp_path) is None

    def test_an_unwritable_directory_is_refused(self, tmp_path):
        blocker = tmp_path / "blocker"
        blocker.write_text("a file, not a directory", encoding="utf-8")
        refusal = cs.storage_preflight([blocker / "sub"], blocker / "sub")
        assert refusal["error"] == CONTRACT["preflight"]["notWritable"]
        assert refusal["paid"] is False and refusal["retryable"] is True

    def test_a_restriction_failure_is_refused(self, tmp_path, monkeypatch):
        _patch_restrict(monkeypatch, lambda p: (_ for _ in ()).throw(PermissionError("fixture")))
        refusal = cs.storage_preflight([tmp_path], tmp_path)
        assert refusal["error"] == "storage_not_writable"

    def test_the_probe_touches_no_existing_file_and_leaves_nothing_behind(self, tmp_path):
        existing = tmp_path / "config.json"
        existing.write_text('{"keep": true}', encoding="utf-8")
        stamp = existing.stat().st_mtime_ns
        before = sorted(p.name for p in tmp_path.rglob("*"))

        assert cs.storage_preflight([tmp_path, tmp_path / "claim" / "deeper"], tmp_path) is None

        assert sorted(p.name for p in tmp_path.rglob("*")) == before
        assert existing.read_text(encoding="utf-8") == '{"keep": true}'
        assert existing.stat().st_mtime_ns == stamp


# ── Redaction ────────────────────────────────────────────────────────────────────────


class TestLiteralRedaction:
    def test_registered_values_are_replaced_in_text_and_log_records(self, caplog):
        import logging

        log = logging.getLogger("lightning-enable-mcp.tests.redaction")
        with cs.secret_scope():
            cs.register_secret(KEY_VALUE)
            text = cs.redact_secrets(json.dumps({"nested": {"x": f"before {KEY_VALUE} after"}}))
            with caplog.at_level(logging.INFO):
                log.info("value %s", KEY_VALUE)
                try:
                    raise RuntimeError(f"boom {KEY_VALUE}")
                except RuntimeError:
                    log.exception("failed")
        assert KEY_VALUE not in text and cs.REDACTED in text
        assert KEY_VALUE not in caplog.text
        # Outside the scope nothing is redacted any more.
        assert cs.redact_secrets(KEY_VALUE) == KEY_VALUE
