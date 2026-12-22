"""Fast coefficient-only replay on cached candidate pools (`--dump-pool`).

Replays ONLY linear channel-weight changes and page-share weight changes over immutable
candidate pools captured by `eval-reco-labels.cs --dump-pool <path>`.
Anything that alters pool membership (seed queries, exclusions, feel fallback, seed weights,
turning a channel off, or changing graph injection thresholds) MUST be re-run in C#.

Includes a built-in parity check comparing replayed HybridScore against the C# `score`
column recorded in the pool dump.
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import sqlite3
import sys
from pathlib import Path

import numpy as np

# Default shipped HybridScore weights (EmbeddingMath.Weights + Tuning defaults)
DEFAULT_WEIGHTS = {
    "semantic": 3.0,
    "genre": 1.0,
    "tag": 2.0,
    "author": 0.75,
    "quality": 0.5,   # EmbeddingMath.Weights.Quality default
    "graph": 0.6,     # RecoGraphTuning.Weight
    "coread": 0.15,   # CoReadTuning.Weight
    "taste": 2.5,     # TasteVectorTuning.Weight
    "distinct": 0.0,
    "avoid": 12.0,
    "ease": 1.0,      # EaseTuning.Weight
    "common": 4.0,    # RecommenderTuning.CommonWeight
}

COLS = [
    "request", "id", "label", "route", "poprank", "score",
    "semantic", "genre", "tag", "author", "quality", "graph",
    "coread", "taste", "distinct", "avoid", "ease", "avoidtag", "pct",
]
COL = {name: i for i, name in enumerate(COLS)}


def load_pool(path: Path) -> np.ndarray:
    """Load binary float32 pool dump written by PoolDump (19 core columns, optional trailing Wave 3 columns)."""
    col_path = Path(str(path) + ".columns")
    width = len(COLS)
    if col_path.exists():
        actual = [c.strip() for c in col_path.read_text(encoding="utf-8").strip().split(",")]
        if actual[: len(COLS)] != COLS:
            raise ValueError(f"column layout mismatch in {col_path}: {actual[:len(COLS)]} != {COLS}")
        width = len(actual)
    raw = np.fromfile(path, dtype=np.float32)
    if raw.size % width != 0:
        raise ValueError(f"pool file size {raw.size} floats is not a multiple of {width}")
    return raw.reshape(-1, width)


def load_page_share(path: Path | None) -> dict[int, float]:
    if path is None or not path.exists():
        return {}
    head = path.read_bytes()[:16]
    if head.startswith(b"SQLite format 3"):
        con = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
        out = {int(sid): float(sh) for sid, sh in con.execute("SELECT series_id, share FROM share")}
        con.close()
        return out
    out = {}
    with path.open(encoding="utf-8") as fh:
        for line in fh:
            parts = line.strip().split("\t")
            if len(parts) >= 2:
                out[int(parts[0])] = float(parts[1])
    return out


def load_novelty(listed_tsv: Path | None) -> tuple[dict[int, float], int]:
    if listed_tsv is None or not listed_tsv.exists():
        return {}, 0
    awareness: dict[int, float] = {}
    max_readers = 2
    with listed_tsv.open(encoding="utf-8") as fh:
        header = fh.readline()
        _ = header
        for line in fh:
            parts = line.strip().split("\t")
            if len(parts) < 3:
                continue
            sid = int(parts[0])
            sh = float(parts[1])
            cnt = int(parts[2])
            awareness[sid] = sh
            if sh > 0:
                est = int(round(cnt / sh))
                if est > max_readers:
                    max_readers = est
    return awareness, max_readers


def score_pool(arr: np.ndarray, weights: dict[str, float], page_share: np.ndarray | None = None) -> np.ndarray:
    s = (
        weights["semantic"] * arr[:, COL["semantic"]].astype(np.float64)
        + weights["genre"] * arr[:, COL["genre"]].astype(np.float64)
        + weights["tag"] * arr[:, COL["tag"]].astype(np.float64)
        + weights["author"] * arr[:, COL["author"]].astype(np.float64)
        + weights["quality"] * arr[:, COL["quality"]].astype(np.float64)
        + weights["graph"] * arr[:, COL["graph"]].astype(np.float64)
        + weights["coread"] * arr[:, COL["coread"]].astype(np.float64)
        + weights["taste"] * arr[:, COL["taste"]].astype(np.float64)
        + weights["distinct"] * arr[:, COL["distinct"]].astype(np.float64)
        - weights["avoid"] * arr[:, COL["avoid"]].astype(np.float64)
        + weights["ease"] * arr[:, COL["ease"]].astype(np.float64)
    )
    if page_share is not None and weights.get("common", 0.0) != 0.0:
        s = s - weights["common"] * page_share
    return s


def check_parity(arr: np.ndarray, weights: dict[str, float], page_share: np.ndarray | None = None) -> dict:
    """Compare replayed linear scores against the C# HybridScore recorded in the pool dump."""
    replayed = score_pool(arr, weights, page_share)
    recorded = arr[:, COL["score"]].astype(np.float64)
    diff = np.abs(replayed - recorded)
    return {
        "rows": int(len(arr)),
        "max_abs_diff": float(diff.max()) if len(diff) else 0.0,
        "p99_abs_diff": float(np.percentile(diff, 99)) if len(diff) else 0.0,
        "mean_abs_diff": float(diff.mean()) if len(diff) else 0.0,
    }


def load_held_out_from_picks(picks_path: Path | None) -> dict[int, list[int]] | None:
    """Load full held-out positive IDs per request position from picks-<variant>-library.tsv."""
    if picks_path is None:
        return None
    out: dict[int, list[int]] = {}
    with picks_path.open(encoding="utf-8") as fh:
        for line in fh:
            cells = line.rstrip("\n").split(";")
            if len(cells) < 3:
                continue
            req_pos = int(cells[0])
            held = [int(x) for x in cells[2].split(",") if x]
            out[req_pos] = held
    return out


def evaluate_replay(
    arr: np.ndarray,
    weights: dict[str, float],
    page_share: np.ndarray | None = None,
    awareness: dict[int, float] | None = None,
    ref_readers: int = 30000,
    cutoff: int = 40,
    held_out_by_req: dict[int, list[int]] | None = None,
) -> dict:
    """Fast raw-pool screening score over candidate pools (NO fame cap, lanes, edition filter, or spread).

    Preserves zero-hit requests as 0.0 instead of dropping them. When held_out_by_req is provided
    (via --picks), computes exact ideal DCG over ALL held-out positives (including unretrieved ones);
    otherwise computes an upper-bound IDCG over retrieved positives only and flags the mode clearly.
    """
    scores = score_pool(arr, weights, page_share)
    reqs = arr[:, COL["request"]].astype(np.int64)
    ids = arr[:, COL["id"]].astype(np.int64)
    labels = arr[:, COL["label"]] > 0.5

    # Requests are written contiguously by PoolDump
    uniq_reqs, starts, counts = np.unique(reqs, return_index=True, return_counts=True)
    order_req = np.argsort(starts)
    uniq_reqs = uniq_reqs[order_req]
    starts = starts[order_req]
    counts = counts[order_req]
    span_by_req = {int(r): (int(st), int(cnt)) for r, st, cnt in zip(uniq_reqs, starts, counts)}

    all_req_ids = sorted(held_out_by_req.keys()) if held_out_by_req is not None else [int(r) for r in uniq_reqs]

    log_r = math.log(max(2, ref_readers))
    inv_log = 1.0 / np.log2(np.arange(2, cutoff + 2, dtype=np.float64))

    def novelty(series_id: int) -> float:
        aw = awareness.get(series_id, 0.0) if awareness is not None else 0.0
        return math.log(1.0 / max(aw, 1.0 / max(2, ref_readers))) / log_r

    ndcgs = []
    readns = []
    zero_retrieved_pos = 0
    for req_id in all_req_ids:
        span = span_by_req.get(req_id)
        if held_out_by_req is not None:
            full_pos = held_out_by_req[req_id]
            if not full_pos:
                continue
        else:
            full_pos = None

        if span is None:
            zero_retrieved_pos += 1
            ndcgs.append(0.0)
            if awareness is not None:
                readns.append(0.0)
            continue

        st, cnt = span
        en = st + cnt
        sl_scores = scores[st:en]
        sl_labels = labels[st:en]
        sl_ids = ids[st:en]

        if not sl_labels.any():
            zero_retrieved_pos += 1
            ndcgs.append(0.0)
            if awareness is not None:
                readns.append(0.0)
            continue

        k = min(cutoff, cnt)
        top_idx = np.argpartition(-sl_scores, k - 1)[:k]
        top_idx = top_idx[np.argsort(-sl_scores[top_idx], kind="mergesort")]

        # Plain binary nDCG@cutoff
        hits = sl_labels[top_idx].astype(np.float64)
        dcg = float((hits * inv_log[:k]).sum())
        n_pos = len(full_pos) if full_pos is not None else int(sl_labels.sum())
        idcg = float(inv_log[: min(cutoff, n_pos)].sum())
        ndcgs.append(dcg / idcg if idcg > 0 else 0.0)

        if awareness is not None:
            pos_ids_for_idcg = full_pos if full_pos is not None else [int(i) for i in sl_ids[sl_labels]]
            gains_pos = np.array([novelty(int(i)) for i in pos_ids_for_idcg], dtype=np.float64)
            gains_pos.sort()
            idcg_n = float((gains_pos[::-1][:cutoff] * inv_log[: min(cutoff, len(gains_pos))]).sum())
            top_gains = np.array(
                [novelty(int(sl_ids[idx])) if sl_labels[idx] else 0.0 for idx in top_idx],
                dtype=np.float64,
            )
            dcg_n = float((top_gains * inv_log[:k]).sum())
            readns.append(dcg_n / idcg_n if idcg_n > 0 else 0.0)

    return {
        "mode": "raw_pool_screening_full_idcg" if held_out_by_req is not None else "raw_pool_screening_retrieved_idcg_upper_bound",
        "note": "raw linear pool score only (omits fame cap, lanes, owned-edition filter, franchise spread); never substitutes for --app-parity + eval-decision.py",
        "requests": len(ndcgs),
        "zero_retrieved_positive_requests": zero_retrieved_pos,
        "raw_pool_ndcg": float(np.mean(ndcgs)) if ndcgs else 0.0,
        "raw_pool_readn": float(np.mean(readns)) if readns else math.nan,
    }


def _parse_overrides(raw: list[str]) -> dict[str, float]:
    w = dict(DEFAULT_WEIGHTS)
    for item in raw:
        k, sep, v = item.partition("=")
        if not sep or k.strip().lower() not in w:
            raise ValueError(f"unknown weight override {item!r} (valid keys: {sorted(w)})")
        w[k.strip().lower()] = float(v)
    return w


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Fast raw-pool coefficient screening on --dump-pool binary caches.")
    p.add_argument("pool", type=Path, help="path to --dump-pool binary file")
    p.add_argument("--common", type=Path, default=None, help="page-share .db or .tsv used during pool dump")
    p.add_argument("--listed", type=Path, default=None, help="next-listed.tsv for rarity-weighted raw_pool_readn")
    p.add_argument("--picks", type=Path, default=None,
                   help="picks-<variant>-library.tsv for exact full held-out IDCG (recommended)")
    p.add_argument("--cutoff", type=int, default=40)
    p.add_argument("--check-parity", action="store_true", help="verify replayed score matches C# recorded score")
    p.add_argument("--weight", action="append", default=[], help="override key=value (repeatable)")
    a = p.parse_args(argv)

    arr = load_pool(a.pool)
    weights = _parse_overrides(a.weight)
    ps_map = load_page_share(a.common)
    ps_arr = np.array([ps_map.get(int(i), 0.0) for i in arr[:, COL["id"]].astype(np.int64)], dtype=np.float64) if ps_map else None

    if a.check_parity:
        par = check_parity(arr, weights, ps_arr)
        print("parity:", json.dumps(par))
        if par["max_abs_diff"] > 1e-3:
            print("WARNING: max_abs_diff > 1e-3 (check whether --common, quality, or demote differed during dump)")

    awareness, ref_r = load_novelty(a.listed)
    held_out = load_held_out_from_picks(a.picks)
    res = evaluate_replay(arr, weights, ps_arr, awareness if awareness else None, ref_r, cutoff=a.cutoff, held_out_by_req=held_out)
    print("replay:", json.dumps(res))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
