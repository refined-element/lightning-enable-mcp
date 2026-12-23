"""``testIsolation``: no test reaches the real ``~/.lightning-enable``.

Every default that falls back to the home directory resolves inside the session's temporary
home (``tests/conftest.py``), and any file operation on the real directory is refused by an
audit hook before it reaches the operating system, failing the session.
"""

from __future__ import annotations

import os
from pathlib import Path

import pytest

from tests import conftest


def _inside_test_home(path: os.PathLike | str) -> bool:
    """Not the real directory (a cached service may hold an earlier test's temp path)."""
    resolved = os.path.normcase(os.path.abspath(os.fspath(path)))
    real = conftest.REAL_DEFAULT_DIR
    return resolved != real and not resolved.startswith(real + os.sep)


def test_home_is_not_the_real_home():
    assert os.path.normcase(str(Path.home() / ".lightning-enable")) != conftest.REAL_DEFAULT_DIR
    assert os.path.expanduser("~") == str(Path.home())


def test_every_default_path_resolves_inside_the_test_home():
    from lightning_enable_mcp.attestation_key import AttestationKeyStore
    from lightning_enable_mcp.confirmation_channel import default_confirmation_file_path
    from lightning_enable_mcp.operation_ledger import OperationLedger
    from lightning_enable_mcp.receipt_service import ReceiptService
    from lightning_enable_mcp.tools import create_account, producer_sell_url, renew_subscription

    paths = {
        "signup config": create_account._default_config_path(),
        "sell_url config": producer_sell_url._default_config_path(),
        "renewal state": renew_subscription._pending_dir(),
        "operation ledger": OperationLedger()._path,
        "receipts": ReceiptService()._path,
        "attestation key": AttestationKeyStore()._dir,
        "confirmation channel": default_confirmation_file_path(),
    }
    outside = {name: str(p) for name, p in paths.items() if not _inside_test_home(p)}
    assert not outside, outside


def test_an_operation_on_the_real_directory_is_refused_before_it_happens():
    probe = os.path.join(conftest.REAL_DEFAULT_DIR, "isolation-guard-probe-that-does-not-exist")
    before = conftest.real_default_violations()
    with pytest.raises(PermissionError):
        open(probe, encoding="utf-8")  # noqa: SIM115 — refused by the audit hook
    added = [v for v in conftest.real_default_violations() if v not in before]
    assert len(added) == 1 and probe in added[0]
    conftest.forget_violation(added[0])
