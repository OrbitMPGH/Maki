"""Shared utilities for distribution/*.py evaluation, builder, and test scripts."""

from __future__ import annotations

import datetime
import hashlib
import importlib.util
import json
import os
import random
import sqlite3
import sys
import time
from pathlib import Path
from typing import Iterable, Sequence

DIST_DIR = Path(__file__).resolve().parent


def artifacts_dir() -> Path:
    return Path(os.environ.get("MAKI_ARTIFACTS_DIR", ".artifacts"))


def config_dir() -> Path:
    return Path(os.environ.get("MAKI_CONFIG_DIR", ".simulated"))


def now_utc() -> str:
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds")


def log(*args) -> None:
    print(time.strftime("%H:%M:%S"), *args, flush=True)


def connect_ro(path: Path | str) -> sqlite3.Connection:
    return sqlite3.connect(f"file:{Path(path).resolve().as_posix()}?mode=ro", uri=True)


def read_meta(target: sqlite3.Connection | Path | str) -> dict[str, str]:
    close = not isinstance(target, sqlite3.Connection)
    con = connect_ro(target) if close else target
    try:
        return dict(con.execute("SELECT key, value FROM meta"))
    except sqlite3.Error:
        return {}
    finally:
        if close:
            con.close()


def sha256_file(path: Path, n_chars: int | None = None) -> str:
    h = hashlib.sha256()
    with Path(path).open("rb") as fh:
        while chunk := fh.read(1 << 20):
            h.update(chunk)
    digest = h.hexdigest()
    return digest[:n_chars] if n_chars is not None else digest


def chunked(seq: Sequence, size: int = 500) -> Iterable[Sequence]:
    for start in range(0, len(seq), size):
        yield seq[start:start + size]


def load_script(filename: str, module_name: str | None = None):
    """Load a sibling hyphenated script from distribution/ as a Python module."""
    dist_str = str(DIST_DIR)
    if dist_str not in sys.path:
        sys.path.insert(0, dist_str)
    name = module_name or Path(filename).stem.replace("-", "_")
    if name in sys.modules:
        return sys.modules[name]
    path = DIST_DIR / filename
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


def parse_json_list(raw: str | None) -> list:
    if not raw:
        return []
    try:
        val = json.loads(raw)
        return val if isinstance(val, list) else []
    except json.JSONDecodeError:
        return []


def read_csv_map(path: Path, *, check_dup: bool = False) -> dict[int, float]:
    out: dict[int, float] = {}
    with Path(path).open(encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            k_s, v_s = line.split(",", 1)
            k = int(k_s)
            if check_dup and k in out:
                raise ValueError(f"duplicate reader key {k} in {path}")
            out[k] = float(v_s)
    return out


def read_picks_file(path: Path) -> list[tuple[int, list[int], list[int], list[int]]]:
    rows: list[tuple[int, list[int], list[int], list[int]]] = []
    with Path(path).open(encoding="utf-8") as fh:
        for line in fh:
            cells = line.rstrip("\n").split(";")
            if len(cells) < 4:
                continue
            rows.append((
                int(cells[0]),
                [int(x) for x in cells[1].split(",") if x],
                [int(x) for x in cells[2].split(",") if x],
                [int(x) for x in cells[3].split(",") if x],
            ))
    return rows


def load_crossref(dump_path: Path) -> dict[int, int]:
    """AniList -> MangaBaka id map ordered by global popularity (matches Seeds.CrossReference)."""
    xref: dict[int, int] = {}
    con = connect_ro(dump_path)
    try:
        for aid, mid in con.execute(
            "SELECT source_anilist_id, id FROM series "
            "WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL "
            "ORDER BY COALESCE(popularity_global_current, 2147483647)"
        ):
            xref.setdefault(int(aid), int(mid))
    finally:
        con.close()
    return xref


def parse_fold_spec(raw: str) -> tuple[int, int]:
    parts = raw.strip().split("/")
    if len(parts) != 2 or not parts[0].isdigit() or not parts[1].isdigit():
        raise ValueError(f"invalid --fold '{raw}' (expected '<k>/<n>', e.g. '0/4')")
    fold_idx, fold_count = int(parts[0]), int(parts[1])
    if fold_count < 2 or not 0 <= fold_idx < fold_count:
        raise ValueError(f"invalid --fold '{raw}' (need 0 <= k < n and n >= 2)")
    return fold_idx, fold_count


def bootstrap_ci(diffs: Sequence[float], reps: int = 10000, seed: int = 1) -> tuple[float, float, float]:
    """Paired bootstrap mean and 95% percentile CI using Python's random.Random."""
    n = len(diffs)
    if not n:
        return float("nan"), float("nan"), float("nan")
    rng = random.Random(seed)
    m = sum(diffs) / n
    means = sorted(sum(rng.choice(diffs) for _ in range(n)) / n for _ in range(reps))
    return m, means[int(0.025 * reps)], means[int(0.975 * reps)]
