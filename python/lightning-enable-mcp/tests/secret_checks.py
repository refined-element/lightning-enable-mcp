"""Texts to search for a secret: the raw text AND every string of its decoded JSON.

A raw-text search alone is a false pass when the serializer escapes characters of the value
(``+`` as ``\\u002B``, ``/`` as ``\\/``, a Windows path's backslashes doubled): the decoded
strings hold the value exactly as a reader of the result would see it.
"""

from __future__ import annotations

import json
from typing import Any, Iterator


def _strings(value: Any) -> Iterator[str]:
    if isinstance(value, str):
        yield value
    elif isinstance(value, dict):
        for key, item in value.items():
            yield str(key)
            yield from _strings(item)
    elif isinstance(value, list):
        for item in value:
            yield from _strings(item)


def searchable_texts(text: str) -> list[str]:
    """``text`` itself, plus every string of it decoded as JSON (when it is JSON)."""
    texts = [text]
    try:
        texts.extend(_strings(json.loads(text)))
    except (ValueError, TypeError):
        pass
    return texts
