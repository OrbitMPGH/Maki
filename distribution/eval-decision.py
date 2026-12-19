"""Wave 0 two-path acceptance decision rule for whole-shelf recommendation changes.

Path A (better page): 95% LB of pooled primary delta > 0 and point >= --min-gain (+0.0015).
Path B (declared other goal): 95% LB of pooled primary delta >= --ni-margin (-0.0010).
Guards on both paths: passed UB <= +0.25pp, recomputed page overlap UB <= +0.05pp,
shelf thirds LB >= -0.0020, lost_next breadth UB <= +0.50pp. Reader-cluster bootstrapped.
"""
from __future__ import annotations

import argparse
import json
import math
import sys
from dataclasses import dataclass
from pathlib import Path

import numpy as np

if str(Path(__file__).resolve().parent) not in sys.path:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from dist_common import chunked, connect_ro, parse_json_list, read_csv_map, read_picks_file

DEFAULT_MARGINS = (
    ("min_gain", 0.0015), ("ni_margin", -0.0010), ("passed_margin", 0.0025),
    ("overlap_margin", 0.0005), ("third_margin", -0.0020), ("breadth_margin", 0.0050),
)
META_COLS = (
    "manhwa_share", "manhua_share", "romance_share", "action_share",
    "rom_manhwa_seeds", "act_manhwa_seeds", "ease_seed_cov", "taste_seed_cov", "shelf_len",
)
THIRDS = ("niche", "middle", "mainstream")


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


def _require(cond: bool, msg: str, exc: type[Exception] = ValueError) -> None:
    if not cond:
        raise exc(msg)


def _read_json(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8"))


def _read_picks_pages(path: Path, page_depth: int = 20):
    raw = read_picks_file(path)
    return [r[0] for r in raw], [r[1][:page_depth] for r in raw], [(r[3], r[2], r[1]) for r in raw]


def _compute_lost_next(rows: list[tuple[list[int], list[int], list[int]]], dump_path: Path, depth: int = 40) -> np.ndarray:
    all_ids = {i for seeds, held, picks in rows for i in (*seeds, *held, *picks[:depth])}
    if not all_ids:
        return np.full(len(rows), np.nan)
    facets_by_id: dict[int, list[str]] = {}
    with connect_ro(dump_path) as con:
        for chunk in chunked(sorted(all_ids), 900):
            marks = ",".join("?" * len(chunk))
            for sid, typ, genres_json in con.execute(f"SELECT id, type, genres FROM series WHERE id IN ({marks})", chunk):
                f = ([typ] if typ in ("manhwa", "manhua") else []) + parse_json_list(genres_json)
                if typ in ("manhwa", "manhua"):
                    f.extend(f"{typ}:{g}" for g in ("Romance", "Action") if g in f)
                facets_by_id[int(sid)] = f

    def shares(ids: list[int]) -> dict[str, float]:
        counts: dict[str, int] = {}
        for i in ids:
            for fac in facets_by_id.get(i, ()):
                counts[fac] = counts.get(fac, 0) + 1
        return {k: v / len(ids) for k, v in counts.items()} if ids else {}

    out = np.full(len(rows), np.nan, dtype=np.float64)
    for idx, (seeds, held, picks) in enumerate(rows):
        if len(seeds) >= 10 and len(held) >= 5:
            ref = shares(held)
            if second := [fac for fac, sh in ref.items() if 0.15 <= sh <= 0.50]:
                p_sh = shares(picks[:depth])
                out[idx] = sum(p_sh.get(fac, 0.0) < ref[fac] / 3.0 for fac in second) / len(second)
    return out


def load_slice(
    name: str, eval_dir: Path, base: str, cand: str, primary: str,
    picks_dir: Path | None = None, dump_path: Path | None = None,
    page_depth: int = 20, allow_incomplete: bool = False,
) -> SliceData:
    readers_path = eval_dir / "next-readers.tsv"
    _require(readers_path.exists(), f"missing {readers_path}", FileNotFoundError)
    ref_dig = _read_json(eval_dir / "next-readers.requests.json")
    variant_digests: dict[str, dict] = {}
    for v in (base, cand):
        v_dig = _read_json(eval_dir / f"rr-{v}-next.requests.json")
        _require(v_dig.get("digest") == ref_dig.get("digest"), f"slice '{name}': request digest mismatch for '{v}' ({v_dig.get('digest')} != {ref_dig.get('digest')})")
        for key, label in (("limit", "cutoff limit"), ("pageSize", "pageSize")):
            _require(v_dig.get(key) is None or ref_dig.get(key) is None or v_dig.get(key) == ref_dig.get(key),
                     f"slice '{name}': {label} mismatch for '{v}' ({v_dig.get(key)} != {ref_dig.get(key)})")
        variant_digests[v] = v_dig

    _require(allow_incomplete or (ref_dig.get("limit") == 40 and ref_dig.get("pageSize") == 20),
             f"slice '{name}': decision runs require limit=40 and pageSize=20 (got limit={ref_dig.get('limit')}, pageSize={ref_dig.get('pageSize')})")

    lines = readers_path.read_text(encoding="utf-8").splitlines()
    col = {h: idx for idx, h in enumerate(lines[0].split("\t"))}
    _require("reader_cluster" in col or allow_incomplete, f"slice '{name}': next-readers.tsv lacks required 'reader_cluster' column (pass --diagnostic for an unaccepted diagnostic run)")

    keys, clusters, seed_hh, seen_keys = [], [], [], set()
    meta_lists = {m: [] for m in META_COLS if m in col}
    for line in lines[1:]:
        if not line.strip():
            continue
        parts = line.split("\t")
        k = int(parts[col["key"]])
        _require(k not in seen_keys, f"slice '{name}': duplicate reader key {k} in {readers_path}")
        seen_keys.add(k)
        keys.append(k)
        cl = parts[col["reader_cluster"]].strip() if "reader_cluster" in col else ""
        _require(bool(cl) or allow_incomplete, f"slice '{name}': empty reader_cluster for key {k}")
        clusters.append(cl or str(k))
        seed_hh.append(float(parts[col["seed_household"]]))
        for m in meta_lists:
            meta_lists[m].append(float(parts[col[m]]))

    base_m, cand_m, req_metrics = {}, {}, (primary, "passed", "overlap")
    for m in sorted({primary, "wantn", "readn", "passed", "overlap", "house"}):
        bp, cp = eval_dir / f"rr-{base}-next-{m}.csv", eval_dir / f"rr-{cand}-next-{m}.csv"
        if not bp.exists() or not cp.exists():
            _require(m not in req_metrics, f"slice '{name}': missing required metric '{m}' ({bp} / {cp})", FileNotFoundError)
            continue
        bm, cm = read_csv_map(bp, check_dup=True), read_csv_map(cp, check_dup=True)
        if m in req_metrics and not allow_incomplete:
            mb, mc = sum(k not in bm or not math.isfinite(bm[k]) for k in keys), sum(k not in cm or not math.isfinite(cm[k]) for k in keys)
            _require(not (mb or mc), f"slice '{name}': incomplete paired coverage for '{m}' (missing/non-finite base={mb}, cand={mc})")
        base_m[m] = np.array([bm.get(k, math.nan) for k in keys], dtype=np.float64)
        cand_m[m] = np.array([cm.get(k, math.nan) for k in keys], dtype=np.float64)

    base_pages = cand_pages = base_lost = cand_lost = None
    shelf_status, reserve_spec, app_parity = ref_dig.get("shelfStatus"), ref_dig.get("reserveSpec"), ref_dig.get("appParity")
    legacy_unreserved = common_unchecked = False

    if picks_dir is None:
        _require(allow_incomplete, f"slice '{name}': picks directory is required for exact page overlap and lost_next (specify label=eval_dir|picks_dir, or pass --diagnostic)")
    else:
        bp_tsv, cp_tsv = picks_dir / f"picks-{base}-library.tsv", picks_dir / f"picks-{cand}-library.tsv"
        if not bp_tsv.exists() or not cp_tsv.exists():
            _require(allow_incomplete, f"slice '{name}': missing required picks files ({bp_tsv} / {cp_tsv})", FileNotFoundError)
        else:
            sidecars: dict[str, dict] = {}
            for v, tsv in ((base, bp_tsv), (cand, cp_tsv)):
                sc_path = tsv.with_suffix(".json")
                if not sc_path.exists():
                    _require(allow_incomplete, f"slice '{name}': missing picks sidecar {sc_path}", FileNotFoundError)
                    continue
                sc = _read_json(sc_path)
                _require(sc.get("requestDigest") == ref_dig.get("digest"), f"slice '{name}': picks sidecar digest mismatch for '{v}' ({sc.get('requestDigest')} != {ref_dig.get('digest')})")
                v_run, sc_run = variant_digests[v].get("runId"), sc.get("runId")
                _require(not (v_run and sc_run and v_run != sc_run), f"slice '{name}': picks sidecar runId mismatch for '{v}' ({sc_run} != {v_run}; stale picks from a different run)")
                _require(allow_incomplete or bool(v_run and sc_run), f"slice '{name}': missing runId binding between metrics and picks for '{v}' (re-run with current eval-reco-labels.cs, or pass --diagnostic)")
                sidecars[v] = sc

            if len(sidecars) == 2:
                sb, sc = sidecars[base], sidecars[cand]
                for field in ("reserveSpec", "shelfStatus"):
                    _require(sb.get(field) == sc.get(field), f"slice '{name}': base/cand {field} mismatch ({sb.get(field)} != {sc.get(field)})")
                _require(sb.get("limit") == sc.get("limit") and sb.get("pageSize") == sc.get("pageSize"),
                         f"slice '{name}': base/cand cutoff mismatch ({sb.get('limit')}/{sb.get('pageSize')} != {sc.get('limit')}/{sc.get('pageSize')})")
                shelf_status, reserve_spec = sb.get("shelfStatus") or shelf_status, sb.get("reserveSpec") or reserve_spec
                legacy_unreserved = bool(sb.get("legacyUnreservedArtifacts") or sc.get("legacyUnreservedArtifacts"))
                common_unchecked = bool(sb.get("commonUnchecked") or sc.get("commonUnchecked"))
                app_parity = bool(sb.get("appParity")) and bool(sc.get("appParity"))

            base_pos, base_pages, base_rows = _read_picks_pages(bp_tsv, page_depth)
            cand_pos, cand_pages, cand_rows = _read_picks_pages(cp_tsv, page_depth)
            expected_pos = list(range(len(keys)))
            _require(len(base_pages) == len(keys) and len(cand_pages) == len(keys), f"slice '{name}': picks length ({len(base_pages)}, {len(cand_pages)}) != readers ({len(keys)})")
            _require(base_pos == expected_pos and cand_pos == expected_pos, f"slice '{name}': picks row positions do not match ordered reader positions 0..{len(keys) - 1}")
            _require(allow_incomplete or (all(base_pages) and all(cand_pages)), f"slice '{name}': one or more dumped pages are empty")
            if dump_path is None or not dump_path.exists():
                _require(allow_incomplete, f"slice '{name}': readable --dump <mangabaka.db> is required for lost_next breadth guard", FileNotFoundError)
            else:
                base_lost, cand_lost = _compute_lost_next(base_rows, dump_path), _compute_lost_next(cand_rows, dump_path)

    return SliceData(
        name=name, keys=keys, clusters=clusters, seed_household=np.asarray(seed_hh, dtype=np.float64),
        meta={m: np.asarray(vals, dtype=np.float64) for m, vals in meta_lists.items()},
        base_metrics=base_m, cand_metrics=cand_m, base_pages=base_pages, cand_pages=cand_pages,
        base_lost_next=base_lost, cand_lost_next=cand_lost, shelf_status=shelf_status,
        reserve_spec=reserve_spec, legacy_unreserved=legacy_unreserved, common_unchecked=common_unchecked, app_parity=app_parity,
    )


def _build_page_incidence(pages: list[list[int]]):
    vocab, row_offsets, col_ids = {}, [0], []
    lengths = np.zeros(len(pages), dtype=np.float64)
    for i, page in enumerate(pages):
        uniq = list(dict.fromkeys(page))
        lengths[i] = float(len(uniq))
        col_ids.extend(vocab.setdefault(tid, len(vocab)) for tid in uniq)
        row_offsets.append(len(col_ids))
    return np.asarray(row_offsets, dtype=np.int32), np.asarray(col_ids, dtype=np.int32), lengths, len(vocab)


def _overlap_for_weights(weights: np.ndarray, row_offsets: np.ndarray, col_ids: np.ndarray, lengths: np.ndarray, num_titles: int) -> float:
    total_n = float(weights.sum())
    if total_n < 2.0 or num_titles == 0:
        return 0.0
    counts = np.diff(row_offsets)
    freq = np.bincount(col_ids, weights=np.repeat(weights, counts), minlength=num_titles)
    inv_len = np.where(lengths > 0, 1.0 / np.maximum(lengths, 1.0), 0.0)
    return float(((freq[col_ids] - 1.0) * np.repeat(weights * inv_len, counts)).sum() / (total_n * (total_n - 1.0)))


def _overlap_point(pages: list[list[int]]) -> float:
    return _overlap_for_weights(np.ones(len(pages), dtype=np.float64), *_build_page_incidence(pages))


def _third_masks(seed_hh: np.ndarray) -> dict[str, np.ndarray]:
    n, order = len(seed_hh), np.argsort(seed_hh, kind="mergesort")
    t = max(1, n // 3)
    masks = {}
    for label, idx in (("niche", order[:t]), ("middle", order[t:n - t]), ("mainstream", order[n - t:])):
        masks[label] = np.zeros(n, dtype=bool)
        masks[label][idx] = True
    return masks


def _slice_masks(sl: SliceData) -> dict[str, np.ndarray]:
    if not (m := sl.meta):
        return {}
    out: dict[str, np.ndarray] = {}
    if "manhwa_share" in m and "manhua_share" in m:
        manga = 1.0 - m["manhwa_share"] - m["manhua_share"]
        out["pure_manga"], out["manhwa_heavy"] = manga >= 0.90, m["manhwa_share"] >= 0.40
        if {"romance_share", "action_share", "rom_manhwa_seeds"} <= m.keys():
            out["mixed_owner_like"] = (
                (manga >= 0.50) & (m["manhwa_share"] >= 0.10) & (m["manhwa_share"] <= 0.40)
                & (m["romance_share"] >= 0.35) & (m["action_share"] >= 0.15) & (m["rom_manhwa_seeds"] >= 3)
            )
    if "ease_seed_cov" in m and "taste_seed_cov" in m:
        out["low_crowd_cov"] = (m["ease_seed_cov"] < 0.60) | (m["taste_seed_cov"] < 0.80)
    if "shelf_len" in m:
        out["small_shelf"], out["large_shelf"] = m["shelf_len"] <= 40, m["shelf_len"] >= 120
    return out


def _weighted_mean_diff(diffs: np.ndarray, valid: np.ndarray, weights_batch: np.ndarray) -> np.ndarray:
    w = weights_batch * valid[None, :]
    denom = w.sum(axis=1)
    return np.where(denom > 0, (w * np.where(valid, diffs, 0.0)[None, :]).sum(axis=1) / np.maximum(denom, 1.0), np.nan)


def _ci95(arr: np.ndarray, max_nan_share: float = 0.01) -> tuple[float, float]:
    if len(arr) == 0:
        return (math.nan, math.nan)
    finite = arr[np.isfinite(arr)]
    if len(finite) == 0 or (len(arr) - len(finite)) / len(arr) > max_nan_share:
        return (math.nan, math.nan)
    lo, hi = np.percentile(finite, [2.5, 97.5])
    return (float(lo), float(hi))


def _guard(name: str, point: float, ci: tuple[float, float], margin: float, direction: str, n: int, n_key: str = "n") -> dict:
    bound = ci[1] if direction == "ub<=margin" else ci[0]
    ok = bool(math.isfinite(bound) and (bound <= margin if direction == "ub<=margin" else bound >= margin))
    return {"name": name, "kind": "guard", "point": point, "ci95": [ci[0], ci[1]], "margin": margin, "direction": direction, "passed": ok, n_key: n}


def _check_completeness(slices: list[SliceData], primary: str, path: str, margins: dict[str, float], reps: int, goal: str | None) -> list[str]:
    missing = [f"non_default_{k}({margins[k]})" for k, d in DEFAULT_MARGINS if not math.isclose(margins[k], d, abs_tol=1e-12)]
    if primary != "readn":
        missing.append(f"non_default_primary({primary})")
    if reps < 2000:
        missing.append(f"low_bootstrap_reps({reps}<2000)")
    if path == "B" and (not goal or not goal.strip()):
        missing.append("path_b_missing_declared_goal")
    if len(slices) < 2:
        missing.append("requires_both_statuses")
    else:
        statuses = {s.shelf_status.strip().upper() for s in slices if s.shelf_status and s.shelf_status.strip()}
        if not {"COMPLETED", "CURRENT"}.issubset(statuses):
            missing.append(f"missing_shelf_status(have={sorted(statuses)})")
        if len({s.name for s in slices}) < 2:
            missing.append("duplicate_slice_names")

    for sl in slices:
        checks = [
            (not sl.keys or len(set(sl.keys)) != len(sl.keys), "duplicate_or_empty_keys"),
            (len(sl.clusters) != len(sl.keys) or any(not c or not str(c).strip() for c in sl.clusters), "invalid_clusters"),
            (sl.base_pages is None or sl.cand_pages is None, "missing_raw_pages"),
            (sl.base_pages is not None and sl.cand_pages is not None and (
                len(sl.base_pages) != len(sl.keys) or len(sl.cand_pages) != len(sl.keys) or not all(sl.base_pages) or not all(sl.cand_pages)
            ), "empty_or_mismatched_raw_pages"),
            (sl.base_lost_next is None or sl.cand_lost_next is None, "missing_lost_next"),
            (sl.legacy_unreserved, "legacy_unreserved_artifacts"),
            (sl.common_unchecked, "common_unchecked"),
            (sl.app_parity is not True, "not_app_parity"),
            (not sl.reserve_spec or sl.reserve_spec.strip().lower() in ("", "none"), "reserve_not_excluded"),
        ]
        missing.extend(f"{sl.name}:{tok}" for cond, tok in checks if cond)
        for mkey, label in ((primary, "primary"), ("passed", "passed")):
            if mkey not in sl.base_metrics or mkey not in sl.cand_metrics:
                missing.append(f"{sl.name}:missing_{label}_metric")
            elif len(arr := sl.cand_metrics[mkey] - sl.base_metrics[mkey]) != len(sl.keys) or not np.isfinite(arr).all():
                missing.append(f"{sl.name}:incomplete_{label}_coverage")
    return missing


def evaluate(
    slices: list[SliceData], primary: str = "readn", path: str = "A",
    min_gain: float = 0.0015, ni_margin: float = -0.0010,
    passed_margin: float = 0.0025, overlap_margin: float = 0.0005,
    third_margin: float = -0.0020, breadth_margin: float = 0.0050,
    reps: int = 4000, seed: int = 20261217, batch_size: int = 500,
    allow_incomplete: bool = False, goal: str | None = None,
) -> dict:
    _require(bool(slices), "at least one slice is required")
    path = path.upper()
    _require(path in ("A", "B"), f"path must be 'A' or 'B', got {path!r}")

    margins_arg = {
        "min_gain": min_gain, "ni_margin": ni_margin, "passed_margin": passed_margin,
        "overlap_margin": overlap_margin, "third_margin": third_margin, "breadth_margin": breadth_margin,
    }
    missing_guards = _check_completeness(slices, primary, path, margins_arg, reps, goal)
    _require(not missing_guards or allow_incomplete,
             "cannot issue acceptance decision with incomplete guards: " + ", ".join(missing_guards) + " (pass --diagnostic for an unaccepted diagnostic run)")

    cluster_to_idx: dict[str, int] = {}
    slice_cidx = [np.asarray([cluster_to_idx.setdefault(c, len(cluster_to_idx)) for c in sl.clusters], dtype=np.int32) for sl in slices]
    n_clusters = len(cluster_to_idx)

    prep = []
    for sl, cidx in zip(slices, slice_cidx):
        p_diff, pass_diff = sl.cand_metrics[primary] - sl.base_metrics[primary], sl.cand_metrics["passed"] - sl.base_metrics["passed"]
        ov_mode = "pages" if (sl.base_pages is not None and sl.cand_pages is not None) else "column"
        ov_col_diff = sl.cand_metrics["overlap"] - sl.base_metrics["overlap"]
        br_diff = (sl.cand_lost_next - sl.base_lost_next) if (sl.base_lost_next is not None and sl.cand_lost_next is not None) else None
        prep.append({
            "sl": sl, "cidx": cidx, "p_diff": p_diff, "p_valid": np.isfinite(p_diff),
            "pass_diff": pass_diff, "pass_valid": np.isfinite(pass_diff),
            "thirds": _third_masks(sl.seed_household), "diag": _slice_masks(sl), "ov_mode": ov_mode,
            "ov_base_inc": _build_page_incidence(sl.base_pages) if ov_mode == "pages" else None,
            "ov_cand_inc": _build_page_incidence(sl.cand_pages) if ov_mode == "pages" else None,
            "ov_col_diff": ov_col_diff, "ov_col_valid": np.isfinite(ov_col_diff),
            "br_diff": br_diff, "br_valid": np.isfinite(br_diff) if br_diff is not None else None,
            "b_p": np.empty(reps), "b_pass": np.empty(reps), "b_ov": np.empty(reps),
            "b_thirds": {t: np.empty(reps) for t in THIRDS},
            "b_br": np.empty(reps) if br_diff is not None else None,
            "b_diag": None,
        })
        prep[-1]["b_diag"] = {d: np.empty(reps) for d in prep[-1]["diag"]}

    boot_pooled_p, boot_pooled_pass = np.empty(reps), np.empty(reps)
    rng, done = np.random.default_rng(seed), 0
    while done < reps:
        b = min(batch_size, reps - done)
        draws = rng.integers(0, n_clusters, size=(b, n_clusters), dtype=np.int32)
        cluster_w = np.zeros((b, n_clusters), dtype=np.float64)
        np.add.at(cluster_w, (np.repeat(np.arange(b, dtype=np.int32), n_clusters), draws.ravel()), 1.0)
        pooled_p_acc, pooled_pass_acc = np.zeros(b), np.zeros(b)
        for p in prep:
            sw = cluster_w[:, p["cidx"]]
            sp, spass = _weighted_mean_diff(p["p_diff"], p["p_valid"], sw), _weighted_mean_diff(p["pass_diff"], p["pass_valid"], sw)
            p["b_p"][done:done + b], p["b_pass"][done:done + b] = sp, spass
            pooled_p_acc += sp
            pooled_pass_acc += spass
            for tname, tmask in p["thirds"].items():
                p["b_thirds"][tname][done:done + b] = _weighted_mean_diff(p["p_diff"], p["p_valid"] & tmask, sw)
            if p["ov_mode"] == "pages":
                for r_i in range(b):
                    w_row = sw[r_i]
                    p["b_ov"][done + r_i] = _overlap_for_weights(w_row, *p["ov_cand_inc"]) - _overlap_for_weights(w_row, *p["ov_base_inc"])
            else:
                p["b_ov"][done:done + b] = _weighted_mean_diff(p["ov_col_diff"], p["ov_col_valid"], sw)
            if p["br_diff"] is not None:
                p["b_br"][done:done + b] = _weighted_mean_diff(p["br_diff"], p["br_valid"], sw)
            for dname, dmask in p["diag"].items():
                p["b_diag"][dname][done:done + b] = _weighted_mean_diff(p["p_diff"], p["p_valid"] & dmask, sw)
        boot_pooled_p[done:done + b], boot_pooled_pass[done:done + b] = pooled_p_acc / len(slices), pooled_pass_acc / len(slices)
        done += b

    point_mean = lambda arr, valid: float(arr[valid].mean()) if valid.any() else math.nan
    slice_reports, gates, p_points, pass_points = [], [], [], []
    for p in prep:
        sl = p["sl"]
        pt_p, pt_pass = point_mean(p["p_diff"], p["p_valid"]), point_mean(p["pass_diff"], p["pass_valid"])
        p_points.append(pt_p)
        pass_points.append(pt_pass)
        p_ci, pass_ci, ov_ci = _ci95(p["b_p"]), _ci95(p["b_pass"]), _ci95(p["b_ov"])
        pt_ov = (_overlap_point(sl.cand_pages) - _overlap_point(sl.base_pages)) if p["ov_mode"] == "pages" else point_mean(p["ov_col_diff"], p["ov_col_valid"])
        gates.append(_guard(f"{sl.name}:passed", pt_pass, pass_ci, passed_margin, "ub<=margin", int(p["pass_valid"].sum())))
        gates.append(_guard(f"{sl.name}:overlap({p['ov_mode']})", pt_ov, ov_ci, overlap_margin, "ub<=margin", len(sl.keys)))

        third_entries = {}
        for tname in THIRDS:
            tmask = p["p_valid"] & p["thirds"][tname]
            pt_t, t_ci = point_mean(p["p_diff"], tmask), _ci95(p["b_thirds"][tname])
            third_entries[tname] = {"point": pt_t, "ci95": list(t_ci), "n": int(tmask.sum())}
            gates.append(_guard(f"{sl.name}:{primary}:{tname}", pt_t, t_ci, third_margin, "lb>=margin", int(tmask.sum())))

        br_entry = None
        if p["br_diff"] is not None:
            pt_br, br_ci = point_mean(p["br_diff"], p["br_valid"]), _ci95(p["b_br"])
            br_entry = {"point": pt_br, "ci95": list(br_ci), "n": int(p["br_valid"].sum())}
            gates.append(_guard(f"{sl.name}:lost_next", pt_br, br_ci, breadth_margin, "ub<=margin", int(p["br_valid"].sum())))

        diag_entries = {d: {"point": point_mean(p["p_diff"], p["p_valid"] & dm), "ci95": list(_ci95(p["b_diag"][d])), "n": int((p["p_valid"] & dm).sum())} for d, dm in p["diag"].items()}
        slice_reports.append({
            "name": sl.name, "n_readers": len(sl.keys), "n_primary_valid": int(p["p_valid"].sum()),
            "primary_base": float(sl.base_metrics[primary][p["p_valid"]].mean()), "primary_cand": float(sl.cand_metrics[primary][p["p_valid"]].mean()),
            "primary_delta": pt_p, "primary_ci95": list(p_ci), "passed_delta": pt_pass, "passed_ci95": list(pass_ci),
            "overlap_mode": p["ov_mode"], "overlap_delta": pt_ov, "overlap_ci95": list(ov_ci),
            "thirds": third_entries, "lost_next": br_entry, "diagnostic_slices": diag_entries,
        })

    pooled_p_pt, pooled_p_ci = float(np.mean(p_points)), _ci95(boot_pooled_p)
    pooled_pass_pt, pooled_pass_ci = float(np.mean(pass_points)), _ci95(boot_pooled_pass)
    primary_pass = bool(math.isfinite(pooled_p_ci[0]) and ((pooled_p_ci[0] > 0.0 and pooled_p_pt >= min_gain) if path == "A" else pooled_p_ci[0] >= ni_margin))
    primary_gate = {
        "name": f"pooled:{primary}(Path {path})", "kind": "primary", "point": pooled_p_pt, "ci95": list(pooled_p_ci),
        "rule": f"lb>0 and point>={min_gain:+.4f}" if path == "A" else f"lb>={ni_margin:+.4f}", "passed": primary_pass, "n_clusters": n_clusters,
    }
    all_gates = [primary_gate, _guard("pooled:passed", pooled_pass_pt, pooled_pass_ci, passed_margin, "ub<=margin", n_clusters, n_key="n_clusters"), *gates]
    gates_pass, diagnostic_only = all(g["passed"] for g in all_gates), bool(allow_incomplete or missing_guards)
    accept = gates_pass and not diagnostic_only
    return {
        "verdict": ("DIAGNOSTIC-PASS" if gates_pass else "DIAGNOSTIC-FAIL") if diagnostic_only else ("ACCEPT" if accept else "REJECT"),
        "accepted": accept, "diagnostic": diagnostic_only, "missing_guards": missing_guards, "path": path,
        "goal": goal.strip() if goal and goal.strip() else None, "primary": primary, "n_clusters": n_clusters, "reps": reps,
        "margins": {"min_gain": min_gain, "ni_margin": ni_margin, "passed": passed_margin, "overlap": overlap_margin, "third": third_margin, "breadth": breadth_margin},
        "pooled": {"primary_delta": pooled_p_pt, "primary_ci95": list(pooled_p_ci), "passed_delta": pooled_pass_pt, "passed_ci95": list(pooled_pass_ci)},
        "gates": all_gates, "slices": slice_reports,
    }


def _fmt_report(report: dict) -> str:
    lines = [f"VERDICT  : {report['verdict']}  (Path {report['path']}, primary={report['primary']}, clusters={report['n_clusters']}, reps={report['reps']})"]
    if report.get("diagnostic"):
        lines.append(f"NOTE     : diagnostic run only (NEVER an acceptance verdict): {', '.join(report.get('missing_guards') or ['diagnostic flag set'])}")
    lines.extend(["", f"{'gate':<34}{'delta':>10}{'95% CI':>24}{'check':>22}{'status':>9}", "-" * 99])
    for g in report["gates"]:
        lo, hi = g["ci95"]
        scale, unit = (100.0, "pp") if any(k in g["name"] for k in ("passed", "overlap", "lost_next")) else (1.0, "")
        pt_s = f"{g['point'] * scale:+.4f}{unit}" if math.isfinite(g["point"]) else "nan"
        ci_s = f"[{lo * scale:+.4f}, {hi * scale:+.4f}]" if math.isfinite(lo) else "[nan, nan]"
        chk = g["rule"] if g["kind"] == "primary" else f"{'<=' if g['direction'] == 'ub<=margin' else '>='}{g['margin'] * scale:+.4f}{unit}"
        lines.append(f"{g['name']:<34}{pt_s:>10}{ci_s:>24}{chk:>22}{'PASS' if g['passed'] else 'FAIL':>9}")
    if any(s["diagnostic_slices"] for s in report["slices"]):
        lines.extend(["", "DIAGNOSTIC SLICES (visible seeds only, not gated)", f"{'slice':<34}{'n':>7}{'delta':>10}{'95% CI':>24}", "-" * 75])
        for s in report["slices"]:
            for dname, d in s["diagnostic_slices"].items():
                lo, hi, pt = d["ci95"][0], d["ci95"][1], d["point"]
                lines.append(f"{s['name'] + ':' + dname:<34}{d['n']:>7}{f'{pt:+.4f}' if math.isfinite(pt) else '-':>10}{f'[{lo:+.4f}, {hi:+.4f}]' if math.isfinite(lo) else '-':>24}")
    return "\n".join(lines)


def _parse_slice_arg(spec: str) -> tuple[str, Path, Path | None]:
    _require("=" in spec, f"slice spec must be 'label=eval_dir[|picks_dir]', got {spec!r}")
    name, rest = spec.split("=", 1)
    if "|" in rest:
        eval_s, picks_s = rest.split("|", 1)
        return name.strip(), Path(eval_s.strip()), Path(picks_s.strip())
    return name.strip(), Path(rest.strip()), None


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Wave 0 two-path acceptance decision rule.")
    for arg, kw in (
        ("--base", {"required": True}), ("--cand", {"required": True}), ("--slices", {"required": True, "nargs": "+"}),
        ("--primary", {"default": "readn"}), ("--path", {"choices": ("A", "B", "a", "b"), "default": "A"}),
        ("--goal", {"default": None}), ("--dump", {"type": Path, "default": None}),
        ("--page-depth", {"type": int, "default": 20}), ("--reps", {"type": int, "default": 4000}),
        ("--seed", {"type": int, "default": 20261217}), ("--diagnostic", {"action": "store_true"}), ("--json", {"type": Path, "default": None}),
    ):
        p.add_argument(arg, **kw)
    for k, default in DEFAULT_MARGINS:
        p.add_argument(f"--{k.replace('_', '-')}", type=float, default=default)
    a = p.parse_args(argv)

    slices = [load_slice(nm, ed, a.base, a.cand, a.primary, pd, a.dump, a.page_depth, allow_incomplete=a.diagnostic) for nm, ed, pd in (_parse_slice_arg(r) for r in a.slices)]
    report = evaluate(
        slices, primary=a.primary, path=a.path, reps=a.reps, seed=a.seed, allow_incomplete=a.diagnostic, goal=a.goal,
        **{k: getattr(a, k) for k, _ in DEFAULT_MARGINS},
    )
    print(_fmt_report(report))
    if a.json:
        a.json.parent.mkdir(parents=True, exist_ok=True)
        a.json.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return 0 if (report["verdict"] == "DIAGNOSTIC-PASS" if a.diagnostic else report["accepted"]) else 1


if __name__ == "__main__":
    raise SystemExit(main())
