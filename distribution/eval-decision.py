"""Wave 0 two-path acceptance decision rule for whole-shelf recommendation changes.

Replaces the 48 zero-margin gates (and self-failing absolute floor gate) with:
  - One declared path:
      Path A (better page): 95% LB of primary delta > 0 AND point estimate >= --min-gain (+0.0015).
      Path B (declared other goal: less fame, more breadth, lower cost): primary is non-inferior
              (95% LB >= --ni-margin, default -0.0010).
  - Non-inferiority guards on BOTH paths (95% bound on the harmful side must sit inside margin):
      1. passed (per status and pooled):      95% UB <= +0.25 pp (0.0025)
      2. overlap (per status, recomputed!):   95% UB <= +0.05 pp (0.0005)
      3. shelf thirds of primary per status:  95% LB >= -0.0020
      4. lost_next breadth (when picks+dump): 95% UB <= +0.50 pp (0.0050)

Statistical fixes over eval-next-gates.py:
  - Readers (reader_cluster) are the resampling unit across COMPLETED and CURRENT shelves.
  - Overlap is recomputed from actual top-20 pages inside every bootstrap draw (valid U-statistic).
  - Batched vectorized bootstrap handles large n (3,000-10,000 readers) in low memory.
  - Reports both per-status and pooled results, effective n, missingness, and visible-seed slices.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import sqlite3
import sys
from dataclasses import dataclass, replace
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))

import user_partition as up  # noqa: E402


@dataclass
class SliceData:
    name: str
    keys: list[int]
    clusters: list[str]
    seed_household: np.ndarray
    meta: dict[str, np.ndarray]
    base_metrics: dict[str, np.ndarray]
    cand_metrics: dict[str, np.ndarray]
    base_pages: list[list[int]] | None = None
    cand_pages: list[list[int]] | None = None
    base_lost_next: np.ndarray | None = None
    cand_lost_next: np.ndarray | None = None
    shelf_status: str | None = None
    reserve_spec: str | None = None
    legacy_unreserved: bool = False
    common_unchecked: bool = False
    app_parity: bool | None = None
    reader_ids: list[int] | None = None


def _read_csv_map(path: Path) -> dict[int, float]:
    out: dict[int, float] = {}
    with path.open(encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line:
                continue
            k_s, v_s = line.split(",", 1)
            k = int(k_s)
            if k in out:
                raise ValueError(f"duplicate reader key {k} in {path}")
            out[k] = float(v_s)
    return out


def _read_digest(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def _read_picks_pages(
    path: Path, page_depth: int = 20
) -> tuple[list[int], list[list[int]], list[tuple[list[int], list[int], list[int]]]]:
    positions: list[int] = []
    pages: list[list[int]] = []
    full_rows: list[tuple[list[int], list[int], list[int]]] = []
    with path.open(encoding="utf-8") as fh:
        for line in fh:
            cells = line.rstrip("\n").split(";")
            if len(cells) < 4:
                continue
            pos = int(cells[0])
            picks = [int(x) for x in cells[1].split(",") if x]
            held = [int(x) for x in cells[2].split(",") if x]
            seeds = [int(x) for x in cells[3].split(",") if x]
            positions.append(pos)
            pages.append(picks[:page_depth])
            full_rows.append((seeds, held, picks))
    return positions, pages, full_rows


def _compute_lost_next(
    rows: list[tuple[list[int], list[int], list[int]]],
    dump_path: Path,
    depth: int = 40,
) -> np.ndarray:
    """Compute per-reader lost_next (share of reader's 15-50% held-out facets lost on page)."""
    all_ids = {i for seeds, held, picks in rows for i in (*seeds, *held, *picks[:depth])}
    if not all_ids:
        return np.full(len(rows), np.nan)

    facets_by_id: dict[int, list[str]] = {}
    con = sqlite3.connect(f"file:{dump_path}?mode=ro", uri=True)
    id_list = sorted(all_ids)
    for start in range(0, len(id_list), 900):
        chunk = id_list[start:start + 900]
        marks = ",".join("?" * len(chunk))
        for sid, typ, genres_json in con.execute(
            f"SELECT id, type, genres FROM series WHERE id IN ({marks})", chunk
        ):
            f: list[str] = []
            if typ in ("manhwa", "manhua"):
                f.append(typ)
            if genres_json:
                try:
                    gs = json.loads(genres_json)
                    for g in gs:
                        f.append(g)
                except json.JSONDecodeError:
                    pass
            # Joint format x key-genre facets so mixed-taste erasure (e.g. romance manhwa) is visible
            if typ in ("manhwa", "manhua"):
                for g in ("Romance", "Action"):
                    if g in f:
                        f.append(f"{typ}:{g}")
            facets_by_id[int(sid)] = f
    con.close()

    def shares(ids: list[int]) -> dict[str, float]:
        if not ids:
            return {}
        counts: dict[str, int] = {}
        for i in ids:
            for fac in facets_by_id.get(i, ()):
                counts[fac] = counts.get(fac, 0) + 1
        n = len(ids)
        return {k: v / n for k, v in counts.items()}

    out = np.full(len(rows), np.nan, dtype=np.float64)
    for idx, (seeds, held, picks) in enumerate(rows):
        if len(seeds) < 10 or len(held) < 5:
            continue
        ref = shares(held)
        second = [fac for fac, sh in ref.items() if 0.15 <= sh <= 0.50]
        if not second:
            continue
        p_sh = shares(picks[:depth])
        lost = sum(1 for fac in second if p_sh.get(fac, 0.0) < ref[fac] / 3.0) / len(second)
        out[idx] = lost
    return out


def load_slice(
    name: str,
    eval_dir: Path,
    base: str,
    cand: str,
    primary: str,
    picks_dir: Path | None = None,
    dump_path: Path | None = None,
    page_depth: int = 20,
    allow_incomplete: bool = False,
) -> SliceData:
    readers_path = eval_dir / "next-readers.tsv"
    if not readers_path.exists():
        raise FileNotFoundError(f"missing {readers_path}")

    # Verify matching request digests and cutoffs
    ref_dig = _read_digest(eval_dir / "next-readers.requests.json")
    variant_digests: dict[str, dict] = {}
    for v in (base, cand):
        v_dig = _read_digest(eval_dir / f"rr-{v}-next.requests.json")
        if v_dig.get("digest") != ref_dig.get("digest"):
            raise ValueError(
                f"slice '{name}': request digest mismatch for '{v}' "
                f"({v_dig.get('digest')} != {ref_dig.get('digest')})"
            )
        if v_dig.get("limit") is not None and ref_dig.get("limit") is not None and v_dig.get("limit") != ref_dig.get("limit"):
            raise ValueError(
                f"slice '{name}': cutoff limit mismatch for '{v}' ({v_dig.get('limit')} != {ref_dig.get('limit')})"
            )
        if v_dig.get("pageSize") is not None and ref_dig.get("pageSize") is not None and v_dig.get("pageSize") != ref_dig.get("pageSize"):
            raise ValueError(
                f"slice '{name}': pageSize mismatch for '{v}' ({v_dig.get('pageSize')} != {ref_dig.get('pageSize')})"
            )
        variant_digests[v] = v_dig

    if not allow_incomplete:
        if ref_dig.get("limit") != 40 or ref_dig.get("pageSize") != 20:
            raise ValueError(
                f"slice '{name}': decision runs require limit=40 and pageSize=20 "
                f"(got limit={ref_dig.get('limit')}, pageSize={ref_dig.get('pageSize')})"
            )

    lines = readers_path.read_text(encoding="utf-8").splitlines()
    header = lines[0].split("\t")
    col = {h: idx for idx, h in enumerate(header)}
    if "reader_cluster" not in col and not allow_incomplete:
        raise ValueError(
            f"slice '{name}': next-readers.tsv lacks required 'reader_cluster' column "
            "(pass --diagnostic for an unaccepted diagnostic run)"
        )

    keys: list[int] = []
    clusters: list[str] = []
    seed_hh: list[float] = []
    meta_cols = (
        "manhwa_share", "manhua_share", "romance_share", "action_share",
        "rom_manhwa_seeds", "act_manhwa_seeds", "ease_seed_cov", "taste_seed_cov", "shelf_len",
    )
    meta_lists: dict[str, list[float]] = {m: [] for m in meta_cols if m in col}

    seen_keys: set[int] = set()
    for line in lines[1:]:
        if not line.strip():
            continue
        parts = line.split("\t")
        k = int(parts[col["key"]])
        if k in seen_keys:
            raise ValueError(f"slice '{name}': duplicate reader key {k} in {readers_path}")
        seen_keys.add(k)
        keys.append(k)
        cl = parts[col["reader_cluster"]].strip() if "reader_cluster" in col else ""
        if not cl:
            if not allow_incomplete:
                raise ValueError(f"slice '{name}': empty reader_cluster for key {k}")
            cl = str(k)
        clusters.append(cl)
        seed_hh.append(float(parts[col["seed_household"]]))
        for m in meta_lists:
            meta_lists[m].append(float(parts[col[m]]))

    metrics_to_load = sorted({primary, "wantn", "readn", "passed", "overlap", "house"})
    base_m: dict[str, np.ndarray] = {}
    cand_m: dict[str, np.ndarray] = {}
    for m in metrics_to_load:
        bp = eval_dir / f"rr-{base}-next-{m}.csv"
        cp = eval_dir / f"rr-{cand}-next-{m}.csv"
        if not bp.exists() or not cp.exists():
            if m in (primary, "passed", "overlap"):
                raise FileNotFoundError(f"slice '{name}': missing required metric '{m}' ({bp} / {cp})")
            continue
        bm = _read_csv_map(bp)
        cm = _read_csv_map(cp)
        if m in (primary, "passed", "overlap") and not allow_incomplete:
            missing_b = [k for k in keys if k not in bm or not math.isfinite(bm[k])]
            missing_c = [k for k in keys if k not in cm or not math.isfinite(cm[k])]
            if missing_b or missing_c:
                raise ValueError(
                    f"slice '{name}': incomplete paired coverage for '{m}' "
                    f"(missing/non-finite base={len(missing_b)}, cand={len(missing_c)})"
                )
        base_m[m] = np.array([bm.get(k, math.nan) for k in keys], dtype=np.float64)
        cand_m[m] = np.array([cm.get(k, math.nan) for k in keys], dtype=np.float64)

    base_pages = cand_pages = None
    base_lost = cand_lost = None
    sidecars: dict[str, dict] = {}
    shelf_status: str | None = ref_dig.get("shelfStatus")
    reserve_spec: str | None = ref_dig.get("reserveSpec")
    legacy_unreserved = False
    common_unchecked = False
    app_parity: bool | None = ref_dig.get("appParity")

    if picks_dir is None:
        if not allow_incomplete:
            raise ValueError(
                f"slice '{name}': picks directory is required for exact page overlap and lost_next "
                "(specify label=eval_dir|picks_dir, or pass --diagnostic)"
            )
    else:
        bp_tsv = picks_dir / f"picks-{base}-library.tsv"
        cp_tsv = picks_dir / f"picks-{cand}-library.tsv"
        if not bp_tsv.exists() or not cp_tsv.exists():
            if not allow_incomplete:
                raise FileNotFoundError(
                    f"slice '{name}': missing required picks files ({bp_tsv} / {cp_tsv})"
                )
        else:
            sidecars = {}
            for v, tsv in ((base, bp_tsv), (cand, cp_tsv)):
                sc_path = tsv.with_suffix(".json")
                if not sc_path.exists():
                    if not allow_incomplete:
                        raise FileNotFoundError(f"slice '{name}': missing picks sidecar {sc_path}")
                    continue
                sc = _read_digest(sc_path)
                if sc.get("requestDigest") != ref_dig.get("digest"):
                    raise ValueError(
                        f"slice '{name}': picks sidecar digest mismatch for '{v}' "
                        f"({sc.get('requestDigest')} != {ref_dig.get('digest')})"
                    )
                v_run = variant_digests[v].get("runId")
                sc_run = sc.get("runId")
                if v_run and sc_run and v_run != sc_run:
                    raise ValueError(
                        f"slice '{name}': picks sidecar runId mismatch for '{v}' "
                        f"({sc_run} != {v_run}; stale picks from a different run)"
                    )
                if not allow_incomplete and (not v_run or not sc_run):
                    raise ValueError(
                        f"slice '{name}': missing runId binding between metrics and picks for '{v}' "
                        "(re-run with current eval-reco-labels.cs, or pass --diagnostic)"
                    )
                sidecars[v] = sc

            if len(sidecars) == 2:
                sb, sc = sidecars[base], sidecars[cand]
                if sb.get("reserveSpec") != sc.get("reserveSpec"):
                    raise ValueError(
                        f"slice '{name}': base/cand reserveSpec mismatch "
                        f"({sb.get('reserveSpec')} != {sc.get('reserveSpec')})"
                    )
                if sb.get("shelfStatus") != sc.get("shelfStatus"):
                    raise ValueError(
                        f"slice '{name}': base/cand shelfStatus mismatch "
                        f"({sb.get('shelfStatus')} != {sc.get('shelfStatus')})"
                    )
                if sb.get("limit") != sc.get("limit") or sb.get("pageSize") != sc.get("pageSize"):
                    raise ValueError(
                        f"slice '{name}': base/cand cutoff mismatch "
                        f"({sb.get('limit')}/{sb.get('pageSize')} != {sc.get('limit')}/{sc.get('pageSize')})"
                    )
                shelf_status = sb.get("shelfStatus") or shelf_status
                reserve_spec = sb.get("reserveSpec") or reserve_spec
                legacy_unreserved = bool(sb.get("legacyUnreservedArtifacts") or sc.get("legacyUnreservedArtifacts"))
                common_unchecked = bool(sb.get("commonUnchecked") or sc.get("commonUnchecked"))
                app_parity = bool(sb.get("appParity")) and bool(sc.get("appParity"))

            base_pos, base_pages, base_rows = _read_picks_pages(bp_tsv, page_depth=page_depth)
            cand_pos, cand_pages, cand_rows = _read_picks_pages(cp_tsv, page_depth=page_depth)
            expected_pos = list(range(len(keys)))
            if len(base_pages) != len(keys) or len(cand_pages) != len(keys):
                raise ValueError(
                    f"slice '{name}': picks length ({len(base_pages)}, {len(cand_pages)}) != readers ({len(keys)})"
                )
            if base_pos != expected_pos or cand_pos != expected_pos:
                raise ValueError(
                    f"slice '{name}': picks row positions do not match ordered reader positions 0..{len(keys) - 1}"
                )
            if not allow_incomplete and (any(len(p) == 0 for p in base_pages) or any(len(p) == 0 for p in cand_pages)):
                raise ValueError(f"slice '{name}': one or more dumped pages are empty")
            if dump_path is None or not dump_path.exists():
                if not allow_incomplete:
                    raise FileNotFoundError(
                        f"slice '{name}': readable --dump <mangabaka.db> is required for lost_next breadth guard"
                    )
            else:
                base_lost = _compute_lost_next(base_rows, dump_path)
                cand_lost = _compute_lost_next(cand_rows, dump_path)

    return SliceData(
        name=name,
        keys=keys,
        clusters=clusters,
        seed_household=np.asarray(seed_hh, dtype=np.float64),
        meta={m: np.asarray(vals, dtype=np.float64) for m, vals in meta_lists.items()},
        base_metrics=base_m,
        cand_metrics=cand_m,
        base_pages=base_pages,
        cand_pages=cand_pages,
        base_lost_next=base_lost,
        cand_lost_next=cand_lost,
        shelf_status=shelf_status,
        reserve_spec=reserve_spec,
        legacy_unreserved=legacy_unreserved,
        common_unchecked=common_unchecked,
        app_parity=app_parity,
        reader_ids=next((sc["readerIds"] for sc in sidecars.values() if sc.get("readerIds")), None),
    )


def load_reader_ids(paths: list[Path]) -> set[int]:
    """The readers of `eval-temporal.py prepare` cohort files a ranker may be trained on.

    The files also hold the confirm two thirds, which train-ranker.py refuses, so those stay graded.
    """
    ids = {int(r["user_id"]) for p in paths for r in json.loads(p.read_text(encoding="utf-8"))["readers"]}
    return {u for u in ids if up.dated_split(u) == "dev"}


def drop_readers(sl: SliceData, readers: set[int]) -> SliceData:
    """The slice without these readers: a ranker trained on some of them cannot be graded on them."""
    if sl.reader_ids is None or len(sl.reader_ids) != len(sl.keys):
        raise ValueError(f"slice '{sl.name}': the picks sidecar names no readers, so none can be dropped")
    keep = np.array([int(u) not in readers for u in sl.reader_ids])

    def cut(values):
        if values is None:
            return None
        return values[keep] if isinstance(values, np.ndarray) else [v for v, k in zip(values, keep) if k]

    return replace(
        sl, keys=cut(sl.keys), clusters=cut(sl.clusters), seed_household=cut(sl.seed_household),
        meta={k: cut(v) for k, v in sl.meta.items()},
        base_metrics={k: cut(v) for k, v in sl.base_metrics.items()},
        cand_metrics={k: cut(v) for k, v in sl.cand_metrics.items()},
        base_pages=cut(sl.base_pages), cand_pages=cut(sl.cand_pages),
        base_lost_next=cut(sl.base_lost_next), cand_lost_next=cut(sl.cand_lost_next),
        reader_ids=cut(sl.reader_ids),
    )


def _build_page_incidence(pages: list[list[int]]):
    """Compact CSR-like structures to compute exact U-statistic overlap for any reader weight vector."""
    n = len(pages)
    vocab: dict[int, int] = {}
    row_offsets = [0]
    col_ids: list[int] = []
    lengths = np.zeros(n, dtype=np.float64)
    for i, page in enumerate(pages):
        uniq = list(dict.fromkeys(page))
        lengths[i] = float(len(uniq))
        for tid in uniq:
            cid = vocab.get(tid)
            if cid is None:
                cid = len(vocab)
                vocab[tid] = cid
            col_ids.append(cid)
        row_offsets.append(len(col_ids))
    return (
        np.asarray(row_offsets, dtype=np.int32),
        np.asarray(col_ids, dtype=np.int32),
        lengths,
        len(vocab),
    )


def _overlap_for_weights(
    weights: np.ndarray,
    row_offsets: np.ndarray,
    col_ids: np.ndarray,
    lengths: np.ndarray,
    num_titles: int,
) -> float:
    """Exact mean pairwise overlap over weighted sample (excluding self-comparisons)."""
    total_n = float(weights.sum())
    if total_n < 2.0 or num_titles == 0:
        return 0.0
    # Expand reader weights along each title appearance
    counts = np.diff(row_offsets)
    expanded_w = np.repeat(weights, counts)
    freq = np.bincount(col_ids, weights=expanded_w, minlength=num_titles)
    # For each reader i, sum_{t in P_i} (freq[t] - 1) / |P_i|
    # Note: freq[t] >= weights[i] >= 1 whenever weights[i] > 0.
    inv_len = np.where(lengths > 0, 1.0 / np.maximum(lengths, 1.0), 0.0)
    per_entry = (freq[col_ids] - 1.0) * np.repeat(weights * inv_len, counts)
    return float(per_entry.sum() / (total_n * (total_n - 1.0)))


def _overlap_point(pages: list[list[int]]) -> float:
    ro, ci, lengths, nt = _build_page_incidence(pages)
    return _overlap_for_weights(np.ones(len(pages), dtype=np.float64), ro, ci, lengths, nt)


def _third_masks(seed_hh: np.ndarray) -> dict[str, np.ndarray]:
    n = len(seed_hh)
    order = np.argsort(seed_hh, kind="mergesort")
    third = max(1, n // 3)
    masks = {}
    for label, idx in (
        ("niche", order[:third]),
        ("middle", order[third:n - third]),
        ("mainstream", order[n - third:]),
    ):
        m = np.zeros(n, dtype=bool)
        m[idx] = True
        masks[label] = m
    return masks


def _slice_masks(sl: SliceData) -> dict[str, np.ndarray]:
    if not sl.meta:
        return {}
    m = sl.meta
    out: dict[str, np.ndarray] = {}
    if "manhwa_share" in m and "manhua_share" in m:
        manga_share = 1.0 - m["manhwa_share"] - m["manhua_share"]
        out["pure_manga"] = manga_share >= 0.90
        out["manhwa_heavy"] = m["manhwa_share"] >= 0.40
        if "romance_share" in m and "action_share" in m and "rom_manhwa_seeds" in m:
            out["mixed_owner_like"] = (
                (manga_share >= 0.50)
                & (m["manhwa_share"] >= 0.10)
                & (m["manhwa_share"] <= 0.40)
                & (m["romance_share"] >= 0.35)
                & (m["action_share"] >= 0.15)
                & (m["rom_manhwa_seeds"] >= 3)
            )
    if "ease_seed_cov" in m and "taste_seed_cov" in m:
        out["low_crowd_cov"] = (m["ease_seed_cov"] < 0.60) | (m["taste_seed_cov"] < 0.80)
    if "shelf_len" in m:
        out["small_shelf"] = m["shelf_len"] <= 40
        out["large_shelf"] = m["shelf_len"] >= 120
    return out


def _weighted_mean_diff(diffs: np.ndarray, valid: np.ndarray, weights_batch: np.ndarray) -> np.ndarray:
    """Compute weighted mean over masked diffs for a batch of weight rows (B, n)."""
    w = weights_batch * valid[None, :]
    denom = w.sum(axis=1)
    num = (w * np.where(valid, diffs, 0.0)[None, :]).sum(axis=1)
    return np.where(denom > 0, num / np.maximum(denom, 1.0), np.nan)


def evaluate(
    slices: list[SliceData],
    primary: str = "readn",
    path: str = "A",
    min_gain: float = 0.0015,
    ni_margin: float = -0.0010,
    passed_margin: float = 0.0025,
    overlap_margin: float = 0.0005,
    third_margin: float = -0.0020,
    breadth_margin: float = 0.0050,
    reps: int = 4000,
    seed: int = 20261217,
    batch_size: int = 500,
    allow_incomplete: bool = False,
    goal: str | None = None,
) -> dict:
    """Run cluster-bootstrapped two-path decision rule over both COMPLETED and CURRENT slices."""
    if not slices:
        raise ValueError("at least one slice is required")
    path = path.upper()
    if path not in ("A", "B"):
        raise ValueError(f"path must be 'A' or 'B', got {path!r}")

    missing_guards: list[str] = []
    if primary != "readn":
        missing_guards.append(f"non_default_primary({primary})")
    if not math.isclose(min_gain, 0.0015, abs_tol=1e-12):
        missing_guards.append(f"non_default_min_gain({min_gain})")
    if not math.isclose(ni_margin, -0.0010, abs_tol=1e-12):
        missing_guards.append(f"non_default_ni_margin({ni_margin})")
    if not math.isclose(passed_margin, 0.0025, abs_tol=1e-12):
        missing_guards.append(f"non_default_passed_margin({passed_margin})")
    if not math.isclose(overlap_margin, 0.0005, abs_tol=1e-12):
        missing_guards.append(f"non_default_overlap_margin({overlap_margin})")
    if not math.isclose(third_margin, -0.0020, abs_tol=1e-12):
        missing_guards.append(f"non_default_third_margin({third_margin})")
    if not math.isclose(breadth_margin, 0.0050, abs_tol=1e-12):
        missing_guards.append(f"non_default_breadth_margin({breadth_margin})")
    if reps < 2000:
        missing_guards.append(f"low_bootstrap_reps({reps}<2000)")
    if path == "B" and (not goal or not goal.strip()):
        missing_guards.append("path_b_missing_declared_goal")

    if len(slices) < 2:
        missing_guards.append("requires_both_statuses")
    else:
        statuses = {s.shelf_status.strip().upper() for s in slices if s.shelf_status and s.shelf_status.strip()}
        if not {"COMPLETED", "CURRENT"}.issubset(statuses):
            missing_guards.append(f"missing_shelf_status(have={sorted(statuses)})")
        if len({s.name for s in slices}) < 2:
            missing_guards.append("duplicate_slice_names")

    for sl in slices:
        if len(sl.keys) == 0 or len(set(sl.keys)) != len(sl.keys):
            missing_guards.append(f"{sl.name}:duplicate_or_empty_keys")
        if len(sl.clusters) != len(sl.keys) or any(not c or not str(c).strip() for c in sl.clusters):
            missing_guards.append(f"{sl.name}:invalid_clusters")
        if primary not in sl.base_metrics or primary not in sl.cand_metrics:
            missing_guards.append(f"{sl.name}:missing_primary_metric")
        else:
            p_arr = sl.cand_metrics[primary] - sl.base_metrics[primary]
            if len(p_arr) != len(sl.keys) or not np.isfinite(p_arr).all():
                missing_guards.append(f"{sl.name}:incomplete_primary_coverage")
        if "passed" not in sl.base_metrics or "passed" not in sl.cand_metrics:
            missing_guards.append(f"{sl.name}:missing_passed_metric")
        else:
            pass_arr = sl.cand_metrics["passed"] - sl.base_metrics["passed"]
            if len(pass_arr) != len(sl.keys) or not np.isfinite(pass_arr).all():
                missing_guards.append(f"{sl.name}:incomplete_passed_coverage")
        if sl.base_pages is None or sl.cand_pages is None:
            missing_guards.append(f"{sl.name}:missing_raw_pages")
        elif (
            len(sl.base_pages) != len(sl.keys)
            or len(sl.cand_pages) != len(sl.keys)
            or any(len(p) == 0 for p in sl.base_pages)
            or any(len(p) == 0 for p in sl.cand_pages)
        ):
            missing_guards.append(f"{sl.name}:empty_or_mismatched_raw_pages")
        if sl.base_lost_next is None or sl.cand_lost_next is None:
            missing_guards.append(f"{sl.name}:missing_lost_next")
        if sl.legacy_unreserved:
            missing_guards.append(f"{sl.name}:legacy_unreserved_artifacts")
        if sl.common_unchecked:
            missing_guards.append(f"{sl.name}:common_unchecked")
        if sl.app_parity is not True:
            missing_guards.append(f"{sl.name}:not_app_parity")
        if not sl.reserve_spec or sl.reserve_spec.strip().lower() in ("", "none"):
            missing_guards.append(f"{sl.name}:reserve_not_excluded")

    if missing_guards and not allow_incomplete:
        raise ValueError(
            "cannot issue acceptance decision with incomplete guards: "
            + ", ".join(missing_guards)
            + " (pass --diagnostic for an unaccepted diagnostic run)"
        )

    # Build global reader-cluster index across all slices
    cluster_to_idx: dict[str, int] = {}
    slice_cluster_idx: list[np.ndarray] = []
    for sl in slices:
        idxs = np.empty(len(sl.clusters), dtype=np.int32)
        for i, c in enumerate(sl.clusters):
            cid = cluster_to_idx.get(c)
            if cid is None:
                cid = len(cluster_to_idx)
                cluster_to_idx[c] = cid
            idxs[i] = cid
        slice_cluster_idx.append(idxs)
    n_clusters = len(cluster_to_idx)

    # Precompute per-slice arrays and page incidence structures
    prep = []
    for sl, cidx in zip(slices, slice_cluster_idx):
        p_diff = sl.cand_metrics[primary] - sl.base_metrics[primary]
        p_valid = np.isfinite(p_diff)
        pass_diff = sl.cand_metrics["passed"] - sl.base_metrics["passed"]
        pass_valid = np.isfinite(pass_diff)
        thirds = _third_masks(sl.seed_household)
        diag = _slice_masks(sl)

        ov_mode = "pages" if (sl.base_pages is not None and sl.cand_pages is not None) else "column"
        ov_base_inc = _build_page_incidence(sl.base_pages) if ov_mode == "pages" else None
        ov_cand_inc = _build_page_incidence(sl.cand_pages) if ov_mode == "pages" else None
        ov_col_diff = sl.cand_metrics["overlap"] - sl.base_metrics["overlap"]
        ov_col_valid = np.isfinite(ov_col_diff)

        has_breadth = sl.base_lost_next is not None and sl.cand_lost_next is not None
        br_diff = (sl.cand_lost_next - sl.base_lost_next) if has_breadth else None
        br_valid = np.isfinite(br_diff) if br_diff is not None else None

        prep.append({
            "sl": sl,
            "cidx": cidx,
            "p_diff": p_diff,
            "p_valid": p_valid,
            "pass_diff": pass_diff,
            "pass_valid": pass_valid,
            "thirds": thirds,
            "diag": diag,
            "ov_mode": ov_mode,
            "ov_base_inc": ov_base_inc,
            "ov_cand_inc": ov_cand_inc,
            "ov_col_diff": ov_col_diff,
            "ov_col_valid": ov_col_valid,
            "br_diff": br_diff,
            "br_valid": br_valid,
        })

    # Allocate bootstrap buffers
    boot_pooled_primary = np.empty(reps, dtype=np.float64)
    boot_pooled_passed = np.empty(reps, dtype=np.float64)
    boot_slice_primary = [np.empty(reps, dtype=np.float64) for _ in slices]
    boot_slice_passed = [np.empty(reps, dtype=np.float64) for _ in slices]
    boot_slice_overlap = [np.empty(reps, dtype=np.float64) for _ in slices]
    boot_slice_thirds = [{t: np.empty(reps, dtype=np.float64) for t in ("niche", "middle", "mainstream")} for _ in slices]
    boot_slice_breadth = [np.empty(reps, dtype=np.float64) if p["br_diff"] is not None else None for p in prep]
    boot_diag = [{d: np.empty(reps, dtype=np.float64) for d in p["diag"]} for p in prep]

    rng = np.random.default_rng(seed)
    done = 0
    while done < reps:
        b = min(batch_size, reps - done)
        # Cluster-level multinomial draw: each draw picks n_clusters clusters with replacement
        draws = rng.integers(0, n_clusters, size=(b, n_clusters), dtype=np.int32)
        cluster_w = np.zeros((b, n_clusters), dtype=np.float64)
        rows_idx = np.repeat(np.arange(b, dtype=np.int32), n_clusters)
        np.add.at(cluster_w, (rows_idx, draws.ravel()), 1.0)

        pooled_p_acc = np.zeros(b, dtype=np.float64)
        pooled_pass_acc = np.zeros(b, dtype=np.float64)
        for s_i, p in enumerate(prep):
            sw = cluster_w[:, p["cidx"]]  # shape (b, n_slice)
            sp = _weighted_mean_diff(p["p_diff"], p["p_valid"], sw)
            spass = _weighted_mean_diff(p["pass_diff"], p["pass_valid"], sw)
            boot_slice_primary[s_i][done:done + b] = sp
            boot_slice_passed[s_i][done:done + b] = spass
            pooled_p_acc += sp
            pooled_pass_acc += spass

            for tname, tmask in p["thirds"].items():
                boot_slice_thirds[s_i][tname][done:done + b] = _weighted_mean_diff(
                    p["p_diff"], p["p_valid"] & tmask, sw
                )

            if p["ov_mode"] == "pages":
                for r_i in range(b):
                    w_row = sw[r_i]
                    ov_c = _overlap_for_weights(w_row, *p["ov_cand_inc"])
                    ov_b = _overlap_for_weights(w_row, *p["ov_base_inc"])
                    boot_slice_overlap[s_i][done + r_i] = ov_c - ov_b
            else:
                boot_slice_overlap[s_i][done:done + b] = _weighted_mean_diff(
                    p["ov_col_diff"], p["ov_col_valid"], sw
                )

            if p["br_diff"] is not None:
                boot_slice_breadth[s_i][done:done + b] = _weighted_mean_diff(
                    p["br_diff"], p["br_valid"], sw
                )

            for dname, dmask in p["diag"].items():
                boot_diag[s_i][dname][done:done + b] = _weighted_mean_diff(
                    p["p_diff"], p["p_valid"] & dmask, sw
                )

        boot_pooled_primary[done:done + b] = pooled_p_acc / len(slices)
        boot_pooled_passed[done:done + b] = pooled_pass_acc / len(slices)
        done += b

    def ci95(arr: np.ndarray, max_nan_share: float = 0.01) -> tuple[float, float]:
        if len(arr) == 0:
            return (math.nan, math.nan)
        finite = arr[np.isfinite(arr)]
        if len(finite) == 0 or (len(arr) - len(finite)) / len(arr) > max_nan_share:
            return (math.nan, math.nan)
        lo, hi = np.percentile(finite, [2.5, 97.5])
        return (float(lo), float(hi))

    def point_mean(arr: np.ndarray, valid: np.ndarray) -> float:
        return float(arr[valid].mean()) if valid.any() else math.nan

    # Compute point estimates and gates
    slice_reports = []
    gates: list[dict] = []

    p_points = []
    pass_points = []
    for s_i, p in enumerate(prep):
        sl = p["sl"]
        pt_p = point_mean(p["p_diff"], p["p_valid"])
        pt_pass = point_mean(p["pass_diff"], p["pass_valid"])
        p_points.append(pt_p)
        pass_points.append(pt_pass)

        p_lo, p_hi = ci95(boot_slice_primary[s_i])
        pass_lo, pass_hi = ci95(boot_slice_passed[s_i])
        gates.append({
            "name": f"{sl.name}:passed",
            "kind": "guard",
            "point": pt_pass,
            "ci95": [pass_lo, pass_hi],
            "margin": passed_margin,
            "direction": "ub<=margin",
            "passed": bool(math.isfinite(pass_hi) and pass_hi <= passed_margin),
            "n": int(p["pass_valid"].sum()),
        })

        if p["ov_mode"] == "pages":
            pt_ov = _overlap_point(sl.cand_pages) - _overlap_point(sl.base_pages)
        else:
            pt_ov = point_mean(p["ov_col_diff"], p["ov_col_valid"])
        ov_lo, ov_hi = ci95(boot_slice_overlap[s_i])
        gates.append({
            "name": f"{sl.name}:overlap({p['ov_mode']})",
            "kind": "guard",
            "point": pt_ov,
            "ci95": [ov_lo, ov_hi],
            "margin": overlap_margin,
            "direction": "ub<=margin",
            "passed": bool(math.isfinite(ov_hi) and ov_hi <= overlap_margin),
            "n": len(sl.keys),
        })

        third_entries = {}
        for tname in ("niche", "middle", "mainstream"):
            tmask = p["p_valid"] & p["thirds"][tname]
            pt_t = point_mean(p["p_diff"], tmask)
            t_lo, t_hi = ci95(boot_slice_thirds[s_i][tname])
            third_entries[tname] = {"point": pt_t, "ci95": [t_lo, t_hi], "n": int(tmask.sum())}
            gates.append({
                "name": f"{sl.name}:{primary}:{tname}",
                "kind": "guard",
                "point": pt_t,
                "ci95": [t_lo, t_hi],
                "margin": third_margin,
                "direction": "lb>=margin",
                "passed": bool(math.isfinite(t_lo) and t_lo >= third_margin),
                "n": int(tmask.sum()),
            })

        br_entry = None
        if p["br_diff"] is not None:
            pt_br = point_mean(p["br_diff"], p["br_valid"])
            br_lo, br_hi = ci95(boot_slice_breadth[s_i])
            br_entry = {"point": pt_br, "ci95": [br_lo, br_hi], "n": int(p["br_valid"].sum())}
            gates.append({
                "name": f"{sl.name}:lost_next",
                "kind": "guard",
                "point": pt_br,
                "ci95": [br_lo, br_hi],
                "margin": breadth_margin,
                "direction": "ub<=margin",
                "passed": bool(math.isfinite(br_hi) and br_hi <= breadth_margin),
                "n": int(p["br_valid"].sum()),
            })

        diag_entries = {}
        for dname, dmask in p["diag"].items():
            eff = p["p_valid"] & dmask
            d_lo, d_hi = ci95(boot_diag[s_i][dname])
            diag_entries[dname] = {
                "point": point_mean(p["p_diff"], eff),
                "ci95": [d_lo, d_hi],
                "n": int(eff.sum()),
            }

        slice_reports.append({
            "name": sl.name,
            "n_readers": len(sl.keys),
            "n_primary_valid": int(p["p_valid"].sum()),
            "primary_base": float(sl.base_metrics[primary][p["p_valid"]].mean()),
            "primary_cand": float(sl.cand_metrics[primary][p["p_valid"]].mean()),
            "primary_delta": pt_p,
            "primary_ci95": [p_lo, p_hi],
            "passed_delta": pt_pass,
            "passed_ci95": [pass_lo, pass_hi],
            "overlap_mode": p["ov_mode"],
            "overlap_delta": pt_ov,
            "overlap_ci95": [ov_lo, ov_hi],
            "thirds": third_entries,
            "lost_next": br_entry,
            "diagnostic_slices": diag_entries,
        })

    pooled_primary_pt = float(np.mean(p_points))
    pooled_primary_lo, pooled_primary_hi = ci95(boot_pooled_primary)
    pooled_passed_pt = float(np.mean(pass_points))
    pooled_passed_lo, pooled_passed_hi = ci95(boot_pooled_passed)

    if path == "A":
        primary_pass = bool(
            math.isfinite(pooled_primary_lo)
            and pooled_primary_lo > 0.0
            and pooled_primary_pt >= min_gain
        )
        primary_rule = f"lb>0 and point>={min_gain:+.4f}"
    else:
        primary_pass = bool(math.isfinite(pooled_primary_lo) and pooled_primary_lo >= ni_margin)
        primary_rule = f"lb>={ni_margin:+.4f}"

    primary_gate = {
        "name": f"pooled:{primary}(Path {path})",
        "kind": "primary",
        "point": pooled_primary_pt,
        "ci95": [pooled_primary_lo, pooled_primary_hi],
        "rule": primary_rule,
        "passed": primary_pass,
        "n_clusters": n_clusters,
    }
    pooled_passed_gate = {
        "name": "pooled:passed",
        "kind": "guard",
        "point": pooled_passed_pt,
        "ci95": [pooled_passed_lo, pooled_passed_hi],
        "margin": passed_margin,
        "direction": "ub<=margin",
        "passed": bool(math.isfinite(pooled_passed_hi) and pooled_passed_hi <= passed_margin),
        "n_clusters": n_clusters,
    }

    all_gates = [primary_gate, pooled_passed_gate] + gates
    gates_pass = all(g["passed"] for g in all_gates)
    diagnostic_only = bool(allow_incomplete or missing_guards)
    accept = gates_pass and not diagnostic_only
    if diagnostic_only:
        verdict = "DIAGNOSTIC-PASS" if gates_pass else "DIAGNOSTIC-FAIL"
    else:
        verdict = "ACCEPT" if accept else "REJECT"

    return {
        "verdict": verdict,
        "accepted": accept,
        "diagnostic": diagnostic_only,
        "missing_guards": missing_guards,
        "path": path,
        "goal": goal.strip() if goal and goal.strip() else None,
        "primary": primary,
        "n_clusters": n_clusters,
        "reps": reps,
        "margins": {
            "min_gain": min_gain,
            "ni_margin": ni_margin,
            "passed": passed_margin,
            "overlap": overlap_margin,
            "third": third_margin,
            "breadth": breadth_margin,
        },
        "pooled": {
            "primary_delta": pooled_primary_pt,
            "primary_ci95": [pooled_primary_lo, pooled_primary_hi],
            "passed_delta": pooled_passed_pt,
            "passed_ci95": [pooled_passed_lo, pooled_passed_hi],
        },
        "gates": all_gates,
        "slices": slice_reports,
    }


def _fmt_report(report: dict) -> str:
    lines = [
        f"VERDICT  : {report['verdict']}  (Path {report['path']}, primary={report['primary']}, "
        f"clusters={report['n_clusters']}, reps={report['reps']})",
    ]
    if report.get("diagnostic"):
        reason = ", ".join(report.get("missing_guards") or ["diagnostic flag set"])
        lines.append(f"NOTE     : diagnostic run only (NEVER an acceptance verdict): {reason}")
    lines.extend([
        "",
        f"{'gate':<34}{'delta':>10}{'95% CI':>24}{'check':>22}{'status':>9}",
        "-" * 99,
    ])
    for g in report["gates"]:
        lo, hi = g["ci95"]
        is_pp = any(k in g["name"] for k in ("passed", "overlap", "lost_next"))
        scale = 100.0 if is_pp else 1.0
        unit = "pp" if is_pp else ""
        pt_s = f"{g['point'] * scale:+.4f}{unit}" if math.isfinite(g["point"]) else "nan"
        ci_s = f"[{lo * scale:+.4f}, {hi * scale:+.4f}]" if math.isfinite(lo) else "[nan, nan]"
        if g["kind"] == "primary":
            chk = g["rule"]
        else:
            op = "<=" if g["direction"] == "ub<=margin" else ">="
            chk = f"{op}{g['margin'] * scale:+.4f}{unit}"
        st = "PASS" if g["passed"] else "FAIL"
        lines.append(f"{g['name']:<34}{pt_s:>10}{ci_s:>24}{chk:>22}{st:>9}")

    has_diag = any(s["diagnostic_slices"] for s in report["slices"])
    if has_diag:
        lines.append("")
        lines.append("DIAGNOSTIC SLICES (visible seeds only, not gated)")
        lines.append(f"{'slice':<34}{'n':>7}{'delta':>10}{'95% CI':>24}")
        lines.append("-" * 75)
        for s in report["slices"]:
            for dname, d in s["diagnostic_slices"].items():
                lo, hi = d["ci95"]
                pt_s = f"{d['point']:+.4f}" if math.isfinite(d["point"]) else "-"
                ci_s = f"[{lo:+.4f}, {hi:+.4f}]" if math.isfinite(lo) else "-"
                lines.append(f"{s['name'] + ':' + dname:<34}{d['n']:>7}{pt_s:>10}{ci_s:>24}")

    return "\n".join(lines)


def _parse_slice_arg(spec: str) -> tuple[str, Path, Path | None]:
    # Format: label=eval_dir[|picks_dir]  (safe with Windows drive letters like X:\...)
    if "=" not in spec:
        raise ValueError(f"slice spec must be 'label=eval_dir[|picks_dir]', got {spec!r}")
    name, rest = spec.split("=", 1)
    if "|" in rest:
        eval_s, picks_s = rest.split("|", 1)
        return name.strip(), Path(eval_s.strip()), Path(picks_s.strip())
    return name.strip(), Path(rest.strip()), None


def _page_origins(picks_dirs: dict[str, Path | None], base: str, cand: str) -> dict[str, dict[str, dict]]:
    """What made each arm's pages, per slice, from the picks sidecars. An arm without one is left out."""
    keys = ("engine", "seedWeighting", "split", "shelfStatus", "limit", "pageSize", "picksTsvSha256")
    out: dict[str, dict[str, dict]] = {}
    for name, d in picks_dirs.items():
        out[name] = {}
        for role, variant in (("base", base), ("cand", cand)):
            sidecar = d / f"picks-{variant}-library.json" if d is not None else None
            if sidecar is not None and sidecar.exists():
                about = _read_digest(sidecar)
                out[name][role] = {k: about.get(k) for k in keys}
    return out


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Wave 0 two-path acceptance decision rule.")
    p.add_argument("--base", required=True, help="baseline variant name")
    p.add_argument("--cand", required=True, help="candidate variant name")
    p.add_argument("--slices", required=True, nargs="+",
                   help="one or more 'label=eval_dir[|picks_dir]' specs")
    p.add_argument("--primary", default="readn", help="primary metric column (default: readn)")
    p.add_argument("--path", choices=("A", "B", "a", "b"), default="A",
                   help="A: superiority (+min-gain); B: non-inferiority (-ni-margin, requires --goal)")
    p.add_argument("--goal", default=None,
                   help="required declared goal for Path B (e.g. 'reduce fame', 'improve breadth', 'cut latency')")
    p.add_argument("--min-gain", type=float, default=0.0015)
    p.add_argument("--ni-margin", type=float, default=-0.0010)
    p.add_argument("--passed-margin", type=float, default=0.0025)
    p.add_argument("--overlap-margin", type=float, default=0.0005)
    p.add_argument("--third-margin", type=float, default=-0.0020)
    p.add_argument("--breadth-margin", type=float, default=0.0050)
    p.add_argument("--dump", type=Path, default=None, help="mangabaka.db for lost_next breadth guard")
    p.add_argument("--page-depth", type=int, default=20)
    p.add_argument("--reps", type=int, default=4000)
    p.add_argument("--seed", type=int, default=20261217)
    p.add_argument("--diagnostic", action="store_true",
                   help="allow incomplete inputs/guards; labels output DIAGNOSTIC and never issues ACCEPT")
    p.add_argument("--json", type=Path, default=None, help="optional path to write JSON report")
    p.add_argument("--drop-readers", type=Path, nargs="+", default=[],
                   help="cohort.json files of the readers the candidate's ranker was trained on; they are not graded")
    a = p.parse_args(argv)

    trained = load_reader_ids(a.drop_readers)
    slices, dropped = [], {}
    for raw in a.slices:
        name, edir, pdir = _parse_slice_arg(raw)
        slices.append(load_slice(
            name, edir, a.base, a.cand, a.primary, pdir, a.dump, a.page_depth,
            allow_incomplete=a.diagnostic,
        ))
        if trained:
            before = len(slices[-1].keys)
            slices[-1] = drop_readers(slices[-1], trained)
            dropped[name] = before - len(slices[-1].keys)

    report = evaluate(
        slices,
        primary=a.primary,
        path=a.path,
        min_gain=a.min_gain,
        ni_margin=a.ni_margin,
        passed_margin=a.passed_margin,
        overlap_margin=a.overlap_margin,
        third_margin=a.third_margin,
        breadth_margin=a.breadth_margin,
        reps=a.reps,
        seed=a.seed,
        allow_incomplete=a.diagnostic,
        goal=a.goal,
    )
    # eval-dated-decision.py reads this report as its readN@40 guard and checks it is about the same
    # two engines, on the right side of the split.
    report["base"], report["cand"] = a.base, a.cand
    report["pages"] = _page_origins(
        {name: pdir for name, _, pdir in map(_parse_slice_arg, a.slices)}, a.base, a.cand
    )
    report["droppedReaders"] = dropped
    report["droppedCohorts"] = sorted(hashlib.sha256(p.read_bytes()).hexdigest() for p in a.drop_readers)
    print(_fmt_report(report))
    if dropped:
        print("  readers left out because the ranker was trained on them: "
              + ", ".join(f"{k} {v}" for k, v in dropped.items()))
    if a.json:
        a.json.parent.mkdir(parents=True, exist_ok=True)
        a.json.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    if a.diagnostic:
        return 0 if report["verdict"] == "DIAGNOSTIC-PASS" else 1
    return 0 if report["accepted"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
