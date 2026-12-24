"""Make every key-file write fail, for tests of ``api_key_not_saved``.

A directory at the key file's name no longer blocks the write: a name already taken by
something that is not this key gets a random suffix (``shared/credential-boundary.json``
``keyFiles``), so the key is never lost. Tests that need the write to fail patch it.
"""

from __future__ import annotations

from typing import Callable

from lightning_enable_mcp.credential_store import CredentialWriteError
from lightning_enable_mcp.tools import _api_key_storage as keys


def block_key_files(monkeypatch) -> Callable[[], None]:
    """Patch key-file writes to fail; returns a function that undoes it."""
    real = keys.write_key_file

    def blocked(key_file, api_key, *args, **kwargs):
        raise CredentialWriteError(f"cannot write {key_file}: blocked by the test")

    monkeypatch.setattr(keys, "write_key_file", blocked)
    return lambda: monkeypatch.setattr(keys, "write_key_file", real)
