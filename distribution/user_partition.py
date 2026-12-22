"""Deterministic reader fold and outer-reserve partitioning.

MUST stay byte-identical to UserFold and UserReserve in:
  - distribution/eval-reco-labels.cs
  - distribution/build-taste-vectors.cs
  - distribution/fetch-coread-graph.cs
  - distribution/build-reader-cohorts.cs

Verified by distribution/test-user-reserve.py.
"""

from __future__ import annotations

import re

DEFAULT_RESERVE_SPEC = "maki-reserve-v2:1500"
# The dated readers (eval-temporal.py) split once by reader: a third to choose on, the rest to confirm
# on. Changing this string moves readers between the two sides, so it never changes.
DATED_DEV_SPEC = "maki-dated-split-v1:3333"
_SALT_RE = re.compile(r"^[A-Za-z0-9._-]+$")


def user_fold(user_id: int, folds: int) -> int:
    """Byte-identical to UserFold.Of(long userId, int folds) in C#."""
    h = 2166136261
    v = int(user_id) & 0xFFFFFFFFFFFFFFFF
    for i in range(8):
        h = ((h ^ ((v >> (i * 8)) & 0xFF)) * 16777619) & 0xFFFFFFFF
    return h % folds


def parse_reserve_spec(raw: str | None) -> tuple[str, int] | None:
    """Parse '<salt>:<bps>' (1..9999), 'default', or 'none'/empty -> None."""
    if raw is None:
        return None
    s = raw.strip()
    if not s or s.lower() == "none":
        return None
    if s.lower() == "default":
        s = DEFAULT_RESERVE_SPEC
    salt, sep, bps_str = s.partition(":")
    if not sep or not _SALT_RE.match(salt):
        raise ValueError(f"invalid reserve spec '{raw}' (expected '<salt>:<bps>', 'default', or 'none')")
    if not bps_str.isascii() or not bps_str.isdigit():
        raise ValueError(f"invalid basis points in reserve spec '{raw}'")
    bps = int(bps_str)
    if not 1 <= bps <= 9999:
        raise ValueError(f"reserve basis points must be in 1..9999, got {bps}")
    return salt, bps


def normalize_reserve_spec(raw: str | None) -> str:
    parsed = parse_reserve_spec(raw)
    return "none" if parsed is None else f"{parsed[0]}:{parsed[1]}"


def is_reserved(user_id: int, spec: str | tuple[str, int] | None) -> bool:
    """Domain-separated 32-bit FNV-1a over UTF-8 '{salt}:{user_id}', mod 10000 < bps."""
    parsed = parse_reserve_spec(spec) if not isinstance(spec, tuple) else spec
    if parsed is None:
        return False
    salt, bps = parsed
    payload = f"{salt}:{int(user_id)}".encode("utf-8")
    h = 2166136261
    for b in payload:
        h = ((h ^ b) * 16777619) & 0xFFFFFFFF
    return (h % 10000) < bps


def dated_split(user_id: int) -> str:
    """'dev' or 'confirm' for a dated reader, the same in every dated cohort."""
    return "dev" if is_reserved(user_id, DATED_DEV_SPEC) else "confirm"
