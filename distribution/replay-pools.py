"""Fast linear channel-weight and page-share replay on cached `--dump-pool` binary pools."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path

import numpy as np

from dist_common import connect_ro

DEFAULT_WEIGHTS = {
    "semantic": 3.0, "genre": 1.0, "tag": 2.0, "author": 0.75, "quality": 0.5,
    "graph": 0.6, "coread": 0.15, "taste": 2.5, "distinct": 0.0, "avoid": 12.0,
    "ease": 1.0, "common": 4.0,
}
COLS = [
    "request", "id", "label", "route", "poprank", "score",
    "semantic", "genre", "tag", "author", "quality", "graph",
    "coread", "taste", "distinct", "avoid", "ease", "avoidtag", "pct",
]
COL = {name: i for i, name in enumerate(COLS)}
SCORE_KEYS = [(k, -1.0 if k == "avoid" else 1.0) for k in COLS[6:17]]


def load_pool(path: Path) -> np.ndarray:
    if (col_path := Path(f"{path}.columns")).exists():
        actual = [c.strip() for c in col_path.read_text(encoding="utf-8").strip().split(",")]
        if actual != COLS:
            raise ValueError(f"column layout mismatch in {col_path}: {actual} != {COLS}")
    raw = np.fromfile(path, dtype=np.float32)
    if raw.size % len(COLS) != 0:
        raise ValueError(f"pool file size {raw.size} floats is not a multiple of {len(COLS)}")
    return raw.reshape(-1, len(COLS))


def load_page_share(path: Path | None) -> dict[int, float]:
    if path is None or not path.exists():
        return {}
    if path.read_bytes()[:16].startswith(b"SQLite format 3"):
        with connect_ro(path) as con:
            return {int(sid): float(sh) for sid, sh in con.execute("SELECT series_id, share FROM share")}
    with path.open(encoding="utf-8") as fh:
        return {int(p[0]): float(p[1]) for line in fh if len(p := line.strip().split("\t")) >= 2}


def load_novelty(listed_tsv: Path | None) -> tuple[dict[int, float], int]:
    if listed_tsv is None or not listed_tsv.exists():
        return {}, 0
    awareness, max_readers = {}, 2
    with listed_tsv.open(encoding="utf-8") as fh:
        fh.readline()
        for line in fh:
            if len(p := line.strip().split("\t")) < 3:
                continue
            sid, sh, cnt = int(p[0]), float(p[1]), int(p[2])
            awareness[sid] = sh
            if sh > 0:
                max_readers = max(max_readers, int(round(cnt / sh)))
    return awareness, max_readers


def score_pool(arr: np.ndarray, weights: dict[str, float], page_share: np.ndarray | None = None) -> np.ndarray:
    w_vec = np.array([sign * weights[k] for k, sign in SCORE_KEYS], dtype=np.float64)
    s = arr[:, 6:17].astype(np.float64) @ w_vec
    return s - weights["common"] * page_share if (page_share is not None and weights.get("common", 0.0) != 0.0) else s


def check_parity(arr: np.ndarray, weights: dict[str, float], page_share: np.ndarray | None = None) -> dict:
    diff = np.abs(score_pool(arr, weights, page_share) - arr[:, COL["score"]].astype(np.float64))
    return {
        "rows": int(len(arr)), "max_abs_diff": float(diff.max()) if len(diff) else 0.0,
        "p99_abs_diff": float(np.percentile(diff, 99)) if len(diff) else 0.0,
        "mean_abs_diff": float(diff.mean()) if len(diff) else 0.0,
    }


def load_held_out_from_picks(picks_path: Path | None) -> dict[int, list[int]] | None:
    if picks_path is None:
        return None
    with picks_path.open(encoding="utf-8") as fh:
        return {int(c[0]): [int(x) for x in c[2].split(",") if x] for line in fh if len(c := line.rstrip("\n").split(";")) >= 3}


def evaluate_replay(
    arr: np.ndarray, weights: dict[str, float], page_share: np.ndarray | None = None,
    awareness: dict[int, float] | None = None, ref_readers: int = 30000, cutoff: int = 40,
    held_out_by_req: dict[int, list[int]] | None = None,
) -> dict:
    scores = score_pool(arr, weights, page_share)
    reqs, ids, labels = arr[:, COL["request"]].astype(np.int64), arr[:, COL["id"]].astype(np.int64), arr[:, COL["label"]] > 0.5
    uniq_reqs, starts, counts = np.unique(reqs, return_index=True, return_counts=True)
    order_req = np.argsort(starts)
    uniq_reqs, starts, counts = uniq_reqs[order_req], starts[order_req], counts[order_req]
    span_by_req = {int(r): (int(st), int(cnt)) for r, st, cnt in zip(uniq_reqs, starts, counts)}
    all_req_ids = sorted(held_out_by_req) if held_out_by_req is not None else [int(r) for r in uniq_reqs]

    denom_r = max(2, ref_readers)
    log_r = math.log(denom_r)
    inv_log = 1.0 / np.log2(np.arange(2, cutoff + 2, dtype=np.float64))
    novelty = lambda sid: math.log(1.0 / max(awareness.get(sid, 0.0) if awareness else 0.0, 1.0 / denom_r)) / log_r

    ndcgs, readns, zero_pos = [], [], 0
    for req_id in all_req_ids:
        full_pos = held_out_by_req[req_id] if held_out_by_req is not None else None
        if full_pos is not None and not full_pos:
            continue
        span = span_by_req.get(req_id)
        if span is None or not labels[span[0]:span[0] + span[1]].any():
            zero_pos += 1
            ndcgs.append(0.0)
            if awareness is not None:
                readns.append(0.0)
            continue

        st, cnt = span
        sl_scores, sl_labels, sl_ids = scores[st:st + cnt], labels[st:st + cnt], ids[st:st + cnt]
        k = min(cutoff, cnt)
        top_idx = np.argpartition(-sl_scores, k - 1)[:k]
        top_idx = top_idx[np.argsort(-sl_scores[top_idx], kind="mergesort")]

        dcg = float((sl_labels[top_idx].astype(np.float64) * inv_log[:k]).sum())
        idcg = float(inv_log[: min(cutoff, len(full_pos) if full_pos is not None else int(sl_labels.sum()))].sum())
        ndcgs.append(dcg / idcg if idcg > 0 else 0.0)
        if awareness is not None:
            pos_ids = full_pos if full_pos is not None else [int(i) for i in sl_ids[sl_labels]]
            gains_pos = np.sort(np.array([novelty(int(i)) for i in pos_ids], dtype=np.float64))
            idcg_n = float((gains_pos[::-1][:cutoff] * inv_log[: min(cutoff, len(gains_pos))]).sum())
            top_gains = np.array([novelty(int(sl_ids[idx])) if sl_labels[idx] else 0.0 for idx in top_idx], dtype=np.float64)
            readns.append(float((top_gains * inv_log[:k]).sum()) / idcg_n if idcg_n > 0 else 0.0)

    return {
        "mode": "raw_pool_screening_full_idcg" if held_out_by_req is not None else "raw_pool_screening_retrieved_idcg_upper_bound",
        "note": "raw linear pool score only (omits fame cap, lanes, owned-edition filter, franchise spread); never substitutes for --app-parity + eval-decision.py",
        "requests": len(ndcgs), "zero_retrieved_positive_requests": zero_pos,
        "raw_pool_ndcg": float(np.mean(ndcgs)) if ndcgs else 0.0,
        "raw_pool_readn": float(np.mean(readns)) if readns else math.nan,
    }


def _parse_overrides(raw: list[str]) -> dict[str, float]:
    w = dict(DEFAULT_WEIGHTS)
    for item in raw:
        k, sep, v = item.partition("=")
        if not sep or (key := k.strip().lower()) not in w:
            raise ValueError(f"unknown weight override {item!r} (valid keys: {sorted(w)})")
        w[key] = float(v)
    return w


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Fast raw-pool coefficient screening on --dump-pool binary caches.")
    for arg, kw in (
        ("pool", {"type": Path, "help": "path to --dump-pool binary file"}),
        ("--common", {"type": Path, "default": None, "help": "page-share .db or .tsv used during pool dump"}),
        ("--listed", {"type": Path, "default": None, "help": "next-listed.tsv for rarity-weighted raw_pool_readn"}),
        ("--picks", {"type": Path, "default": None, "help": "picks-<variant>-library.tsv for exact full held-out IDCG"}),
        ("--cutoff", {"type": int, "default": 40}),
        ("--check-parity", {"action": "store_true", "help": "verify replayed score matches C# recorded score"}),
        ("--weight", {"action": "append", "default": [], "help": "override key=value (repeatable)"}),
    ):
        p.add_argument(arg, **kw)
    a = p.parse_args(argv)
    arr, weights, ps_map = load_pool(a.pool), _parse_overrides(a.weight), load_page_share(a.common)
    ps_arr = np.array([ps_map.get(int(i), 0.0) for i in arr[:, COL["id"]].astype(np.int64)], dtype=np.float64) if ps_map else None
    if a.check_parity:
        par = check_parity(arr, weights, ps_arr)
        print("parity:", json.dumps(par))
        if par["max_abs_diff"] > 1e-3:
            print("WARNING: max_abs_diff > 1e-3 (check whether --common, quality, or demote differed during dump)")
    awareness, ref_r = load_novelty(a.listed)
    res = evaluate_replay(arr, weights, ps_arr, awareness or None, ref_r, cutoff=a.cutoff, held_out_by_req=load_held_out_from_picks(a.picks))
    print("replay:", json.dumps(res))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
