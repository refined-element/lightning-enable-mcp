"""Session-wide test isolation (``shared/credential-boundary.json`` ``testIsolation``).

No test may read or write the real configuration directory (``~/.lightning-enable``). Several
constructors and helpers fall back to ``Path.home() / ".lightning-enable"`` when given no path
(the operation ledger, the receipt store, the attestation key, the confirmation channel, the
account tools' default config path, the renewal state directory), so for the whole session:

* ``Path.home()`` and the ``HOME`` / ``USERPROFILE`` variables point at a temporary directory;
* an audit hook REFUSES (``PermissionError``) and records any file operation on a path below
  the real default directory, and the session fails if one was attempted.

The real directory is never opened, listed or stat'ed here: only its path string is computed.
"""

from __future__ import annotations

import os
import sys
from pathlib import Path

import pytest

#: The real default directory, as a normalized string. Computed, never touched.
REAL_DEFAULT_DIR = os.path.normcase(os.path.abspath(str(Path.home() / ".lightning-enable")))

_VIOLATIONS: list[str] = []
_GUARDED_EVENTS = frozenset(
    {
        "open", "os.mkdir", "os.rename", "os.replace", "os.remove", "os.rmdir", "os.chmod",
        "os.listdir", "os.scandir", "os.truncate", "os.link", "os.symlink", "shutil.copyfile",
        "shutil.move", "shutil.rmtree",
    }
)


def _below_real_default(value: object) -> bool:
    if isinstance(value, bytes):
        try:
            value = os.fsdecode(value)
        except (UnicodeDecodeError, ValueError):
            return False
    if not isinstance(value, (str, os.PathLike)):
        return False
    try:
        path = os.path.normcase(os.path.abspath(os.fspath(value)))
    except (TypeError, ValueError):
        return False
    return path == REAL_DEFAULT_DIR or path.startswith(REAL_DEFAULT_DIR + os.sep)


def _audit(event: str, args: tuple) -> None:
    if event not in _GUARDED_EVENTS:
        return
    for value in args[:2]:
        if _below_real_default(value):
            test = os.environ.get("PYTEST_CURRENT_TEST", "outside a test")
            _VIOLATIONS.append(f"{event}: {os.fspath(value)} ({test})")
            raise PermissionError(
                f"test isolation: {event} on the real configuration directory was refused"
            )


sys.addaudithook(_audit)


def real_default_violations() -> list[str]:
    """The refused operations so far (for the guard test)."""
    return list(_VIOLATIONS)


def forget_violation(entry: str) -> None:
    """For the guard test's own deliberate, refused probe only."""
    _VIOLATIONS.remove(entry)


@pytest.fixture(autouse=True, scope="session")
def _redirected_home(tmp_path_factory):
    home = tmp_path_factory.mktemp("isolated-home")
    patcher = pytest.MonkeyPatch()
    patcher.setattr(Path, "home", classmethod(lambda cls: cls(home)))
    for name in ("HOME", "USERPROFILE"):
        patcher.setenv(name, str(home))
    try:
        yield home
    finally:
        patcher.undo()


@pytest.fixture(autouse=True)
def _paid_answers_are_consistent(monkeypatch):
    """Every answer create_lightning_enable_account and sell_url return in ANY test is checked
    against the paid-answer rule (``tests/answer_consistency.py``): the test that produced a
    breaking answer fails."""
    from lightning_enable_mcp.tools import create_account, producer_sell_url
    from tests.answer_consistency import problems

    found: list[str] = []
    for module in (create_account, producer_sell_url):
        original = module.redact_secrets

        def checked(value, _original=original):
            out = _original(value)
            found.extend(problems(out))
            return out

        monkeypatch.setattr(module, "redact_secrets", checked)
    yield
    assert not found, f"paid answers break the retryable/recovery rule: {found}"


def pytest_sessionfinish(session, exitstatus):
    if _VIOLATIONS:
        sys.stderr.write(
            "\ntest isolation: operations on the real configuration directory were refused:\n"
            + "\n".join(f"  {v}" for v in _VIOLATIONS)
            + "\n"
        )
        session.exitstatus = 1
