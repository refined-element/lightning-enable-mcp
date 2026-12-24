"""The paid-answer rule for create_lightning_enable_account and sell_url.

``retryable: true`` if and only if calling again with the same arguments can make progress,
and the recovery block's shape always matches it: the RETRY block (``paymentSpent``,
``stateFile``, ``retryDeadlineNote`` ...) with ``retryable: true``; the FINAL block
``{method, paymentHash, instructions}`` (plus ``dashboardUrl`` for the dashboard method
only) with ``retryable: false``. A paid failure always carries one of the two.
"""

from __future__ import annotations

import json
from typing import Any, Optional

RETRY_KEYS = frozenset({"paymentSpent", "stateFile", "retryDeadlineNote"})
FINAL_KEYS = frozenset({"method", "paymentHash", "instructions"})


def problems(answer: Any) -> list[str]:
    """Why ``answer`` (a result dict or its JSON) breaks the rule; [] when it holds."""
    if isinstance(answer, str):
        try:
            answer = json.loads(answer)
        except ValueError:
            return []
    if not isinstance(answer, dict) or answer.get("success") is True:
        return []
    paid = answer.get("paid")
    # sell_url's api_key_not_saved names its retry block keyRecovery (``keyNotSaved``); its
    # successful-claim ``recovery`` member is the recovery binding, a string.
    recovery = answer.get("keyRecovery")
    if not isinstance(recovery, dict):
        recovery = answer.get("recovery")
    code = answer.get("error")
    out: list[str] = []
    if paid is True and not isinstance(recovery, dict):
        out.append(f"{code}: a paid failure carries no recovery block")
    if not isinstance(recovery, dict):
        return out
    keys = set(recovery)
    retryable = answer.get("retryable")
    if retryable is True:
        if not RETRY_KEYS <= keys:
            out.append(f"{code}: retryable but the recovery is not the retry block: {sorted(keys)}")
    else:
        want = FINAL_KEYS | ({"dashboardUrl"} if recovery.get("method") == "dashboard" else set())
        if keys != want:
            out.append(f"{code}: final (retryable {retryable!r}) but recovery is {sorted(keys)}")
        if recovery.get("method") not in ("support", "dashboard"):
            out.append(f"{code}: final recovery method {recovery.get('method')!r}")
    return out


def check(answer: Any, where: Optional[str] = None) -> None:
    found = problems(answer)
    assert not found, (where or "answer", found)
