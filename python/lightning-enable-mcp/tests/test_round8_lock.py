"""Round 8: the stale-lock takeover guard (contract ``lock.takeoverGuard``).

A delayed taker must never remove a FRESH lock another taker has just created (that let a
third waiter in, so two holders were inside). Only the holder of ``{lock}.takeover`` may take
a stale lock over; under the guard it judges again (still stale by mtime, still the bytes it
read). The guard is released only while it holds the taker's own bytes, and a guard older
than its stale limit is removed by rename-and-compare without taking the lock that attempt.

Deterministic: ``credential_store._takeover_pause(stage)`` is the delay seam. Temporary
directories only.
"""

from __future__ import annotations

import os
import time
from pathlib import Path

import pytest

from lightning_enable_mcp import credential_store as cs

STALE = 30.0


def make_lock(path: Path, data: bytes, age: float) -> None:
    path.write_bytes(data)
    then = time.time() - age
    os.utime(path, (then, then))


def guard_of(lock: Path) -> Path:
    return lock.with_name(lock.name + ".takeover")


def leftovers(directory: Path) -> list:
    return sorted(p.name for p in directory.iterdir() if ".stale." in p.name)


def test_a_delayed_taker_never_removes_a_fresh_lock(tmp_path, monkeypatch):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    renamed: list = []
    real_rename = os.rename

    def rename(src, dst):
        if Path(src) == lock:
            renamed.append(Path(src).read_bytes())
        return real_rename(src, dst)

    def pause(stage):
        if stage == "judged":
            # Another taker finished first and created its own fresh lock.
            lock.unlink()
            lock.write_bytes(b"fixture-string fresh holder\n")

    monkeypatch.setattr(cs.os, "rename", rename)
    monkeypatch.setattr(cs, "_takeover_pause", pause, raising=False)
    cs._take_over_stale(lock, STALE)
    assert lock.read_bytes() == b"fixture-string fresh holder\n"
    assert renamed == [], "the fresh lock is never moved, not even briefly"
    assert not guard_of(lock).exists()


def test_a_lock_replaced_by_stale_looking_other_bytes_is_not_taken(tmp_path, monkeypatch):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)

    def pause(stage):
        if stage == "guarded":
            make_lock(lock, b"fixture-string other old holder\n", 120)

    monkeypatch.setattr(cs, "_takeover_pause", pause, raising=False)
    cs._take_over_stale(lock, STALE)
    assert lock.read_bytes() == b"fixture-string other old holder\n"


def test_a_fresh_guard_blocks_the_takeover(tmp_path):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    guard_of(lock).write_bytes(b"fixture-string other taker\n")
    cs._take_over_stale(lock, STALE)
    assert lock.exists(), "only the guard holder may take over"
    assert guard_of(lock).read_bytes() == b"fixture-string other taker\n"


def test_a_stale_guard_is_removed_and_that_attempt_does_not_take_the_lock(tmp_path):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    make_lock(guard_of(lock), b"fixture-string dead taker\n", 60)
    cs._take_over_stale(lock, STALE)
    assert not guard_of(lock).exists()
    assert lock.exists(), "the attempt that cleared the guard does not take the lock"
    cs._take_over_stale(lock, STALE)
    assert not lock.exists() and not guard_of(lock).exists()
    assert leftovers(tmp_path) == []


def test_a_stale_guard_replaced_meanwhile_is_put_back(tmp_path, monkeypatch):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    guard = guard_of(lock)
    make_lock(guard, b"fixture-string dead taker\n", 60)

    def pause(stage):
        if stage == "guard_judged":
            guard.unlink()
            guard.write_bytes(b"fixture-string live taker\n")

    monkeypatch.setattr(cs, "_takeover_pause", pause, raising=False)
    cs._take_over_stale(lock, STALE)
    assert guard.read_bytes() == b"fixture-string live taker\n"
    assert lock.exists()
    assert leftovers(tmp_path) == []


def test_the_guard_is_released_only_while_it_holds_the_takers_bytes(tmp_path, monkeypatch):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    guard = guard_of(lock)

    def pause(stage):
        if stage == "guarded":
            # This taker's guard was judged stale and replaced by another taker's.
            guard.unlink()
            guard.write_bytes(b"fixture-string next taker\n")

    monkeypatch.setattr(cs, "_takeover_pause", pause, raising=False)
    cs._take_over_stale(lock, STALE)
    assert guard.read_bytes() == b"fixture-string next taker\n"
    assert leftovers(tmp_path) == []


def test_a_stale_lock_is_still_taken_over_and_the_guard_released(tmp_path):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)
    token = cs.acquire_lock_file(lock, 2, STALE)
    try:
        assert lock.read_bytes() == token
        assert not guard_of(lock).exists()
    finally:
        cs.release_lock_file(lock, token)
    assert not lock.exists()
    assert leftovers(tmp_path) == []


def test_the_guard_stale_limit_is_ten_seconds():
    assert cs.TAKEOVER_GUARD_STALE_SECONDS == 10


@pytest.mark.parametrize("stage", ["judged", "guarded"])
def test_a_missing_lock_at_any_stage_takes_nothing(tmp_path, monkeypatch, stage):
    lock = tmp_path / "config.json.lock"
    make_lock(lock, b"fixture-string old holder\n", 120)

    def pause(s):
        if s == stage and lock.exists():
            lock.unlink()

    monkeypatch.setattr(cs, "_takeover_pause", pause, raising=False)
    cs._take_over_stale(lock, STALE)
    assert not lock.exists() and not guard_of(lock).exists()
    assert leftovers(tmp_path) == []
