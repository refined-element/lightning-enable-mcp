"""The signup's progress hooks reach a fetch whose signature cannot be read.

On Python 3.10 ``inspect.signature`` of an ``AsyncMock`` raises TypeError ("'Mock' object is
not subscriptable"); 3.12 reads it as ``(*args, **kwargs)``. An unreadable signature used to
mean "no hooks", which sent the call down the answer path for clients without hooks (free
text in ``error``, no ``paid``). Unreadable must mean "pass the hooks", on every Python: a
fetch that really lacks them fails at the call, before any request, and answers unpaid.
"""

from __future__ import annotations

import json

import pytest

from lightning_enable_mcp.tools.create_account import (
    _progress_kwargs,
    create_lightning_enable_account,
)

TEST_EMAIL = "agent@example.test"


def _unreadable(fn):
    fn.__signature__ = "fixture-string-not-a-signature"  # inspect.signature -> TypeError
    return fn


def test_an_unreadable_signature_gets_the_hooks():
    import inspect

    @_unreadable
    async def fetch(*args, **kwargs):
        return None

    with pytest.raises((TypeError, ValueError)):
        inspect.signature(fetch)
    hooks = _progress_kwargs(fetch, progress="p", reuse=None)
    assert hooks == {"progress": "p", "saved_challenge": None}


def test_a_readable_signature_without_hooks_still_gets_none():
    async def fetch(url, method, headers, body, max_sats, *, first_party_write=False):
        return None

    assert _progress_kwargs(fetch, progress="p", reuse=None) == {}


class _Client:
    def __init__(self, exc):
        @_unreadable
        async def fetch(*args, **kwargs):
            raise exc

        self.fetch = fetch


@pytest.mark.asyncio
async def test_a_failure_before_any_challenge_is_the_structured_unpaid_answer(tmp_path):
    result = json.loads(await create_lightning_enable_account(
        email=TEST_EMAIL, l402_client=_Client(Exception("fixture-string wallet down")),
        config_path=str(tmp_path / "config.json"),
    ))
    assert result["success"] is False
    assert result["error"] == "signup_rejected" and result["paid"] is False, result
    assert result["statusCode"] == 0


@pytest.mark.asyncio
async def test_a_fetch_that_rejects_the_hooks_answers_unpaid(tmp_path):
    class Hookless:
        @_unreadable
        async def fetch(self, url, method, headers, body, max_sats, *, first_party_write=False):
            raise AssertionError("never reached")

    result = json.loads(await create_lightning_enable_account(
        email=TEST_EMAIL, l402_client=Hookless(), config_path=str(tmp_path / "config.json"),
    ))
    assert result["success"] is False and result["paid"] is False, result
    assert "fixture" not in json.dumps(result)
