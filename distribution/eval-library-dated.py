"""Rolling library benchmark: whole-shelf pages against what dated readers started next.

Same readers and split as eval-temporal.py, closer to a real library and with more rows a reader:

  - One row per reader and 1 January cutoff, graded on the starts of the year after it.
  - The shelf also holds what the list had but the reader had not opened by then (`unread`), and
    reads without a date (`undated`). Entries whose state on the cutoff day is unknown, and titles
    finished in the window without a start date, are left out of the page and of the shelf.
  - Titles released from the cutoff on are neither candidates nor targets.

The crowd files know some of the reading graded at the yearly cutoffs: the lists behind co-read, EASE,
taste and feel were fetched by 2026-09-21, the votes by 2026-09-24. `--cutoffs 2026-09-25 --min-starts 1`
is the one cutoff they do not: starts between those fetches and the dated lists' own (2026-12-17), which
is what an install meets. Any change to a crowd file has to hold there.

  prepare  write <out>/<cutoff>/{requests.jsonl,cohort.json}. `--shape` cuts the shelves:
           full     everything
           reads    dated reads only, the shelf of eval-temporal.py
           small    the 20 newest dated reads and at most 60 unread, newest added first
           nodates  everything, every read date hidden, as after an import that brings none
  grade    two arms' pages, paired by reader (each reader's rows are averaged first)
"""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from datetime import date, timedelta
import importlib.util
import json
import math
from pathlib import Path
import sqlite3
import sys

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import user_partition as up  # noqa: E402


def _load(name: str, filename: str):
    if name in sys.modules:
        return sys.modules[name]
    spec = importlib.util.spec_from_file_location(name, HERE / filename)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


et = _load("eval_temporal", "eval-temporal.py")

CUTOFFS = ("2022-01-01", "2023-01-01", "2024-01-01", "2025-01-01", "2026-01-01")
SHAPES = ("full", "reads", "small", "nodates")
MIN_READS, MIN_DAYS, MIN_STARTS, WINDOW = 5, 3, 3, 365
SMALL_READS, SMALL_UNREAD = 20, 60
READ = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED"}
EPOCH = date(1970, 1, 1).toordinal()


def day_of(stamp: int | None) -> int:
    """Ordinal day of a unix time, 0 when the list has none."""
    return EPOCH + int(stamp) // 86400 if stamp and stamp > 0 else 0


def shelf_at(entries: list[dict], cutoff: int, end: int, released: dict[int, int], min_starts: int = MIN_STARTS) -> dict | None:
    """One reader's list as it stood on the cutoff day, and what they started in the year after.

    `entries` hold series_id, status, score, started, completed, created, updated as ordinal days (0 is
    unknown). An entry keeps only its latest state, so one whose state on that day cannot be told is
    left out of the page and is no seed.
    """
    rows: dict[int, list[dict]] = defaultdict(list)
    for e in entries:
        rows[e["series_id"]].append(e)

    reads: dict[int, int] = {}
    undated, unread, low, exclude, starts, kept, listed = {}, {}, {}, set(), [], [], set()
    ratings: dict[int, int] = {}
    for sid, all_rows in rows.items():
        listed.add(sid)
        out = released.get(sid, 0)
        days = [d for e in all_rows for d in (e["started"], e["completed"]) if d]
        before = [d for d in days if d < cutoff]
        positive = any(e["status"] in READ for e in all_rows)
        # Taken to be still open that day: dropped now, changed after the cutoff, last read in the year before it.
        read_then = positive or (max(before, default=0) >= cutoff - 365 and any(
            e["status"] == "DROPPED" and e["updated"] >= cutoff for e in all_rows))
        known = [e for e in all_rows if 0 < e["updated"] < cutoff]
        if before:
            exclude.add(sid)
            if read_then and out < cutoff:
                reads[sid] = max(before)
            scores = [e["score"] for e in known if e["score"] >= 10]
            if scores:
                ratings[sid] = max(scores)
            if not read_then and scores and max(scores) <= 40:
                low[sid] = max(scores)
            continue
        added = min((e["created"] for e in all_rows if e["created"]), default=0)
        if not days and any(e["status"] != "PLANNING" for e in all_rows):
            # Read or dropped at an unknown time: a seed only when the entry was finished with before the cutoff.
            exclude.add(sid)
            if positive and known and out < cutoff:
                undated[sid] = added or min(e["updated"] for e in known)
            continue
        if added and added < cutoff:
            exclude.add(sid)
            if out < cutoff:
                unread[sid] = added
            continue
        first = min((e["started"] for e in all_rows if e["started"]), default=0)
        if not first and min(days, default=end) < end:
            exclude.add(sid)
            continue
        if cutoff <= first < end and out < cutoff and any(e["status"] != "PLANNING" for e in all_rows):
            starts.append(sid)
            if positive:
                kept.append(sid)

    if len(reads) < MIN_READS or len(set(reads.values())) < MIN_DAYS or len(starts) < min_starts:
        return None
    top_day = Counter(reads.values()).most_common(1)[0][1]
    if top_day / len(reads) >= 0.5:
        return None
    return {
        "reads": reads, "undated": undated, "unread": unread, "low": low, "ratings": ratings,
        "exclude": exclude, "starts": sorted(starts), "kept": sorted(kept), "listed": listed,
    }


def shape_shelf(shelf: dict, shape: str) -> dict:
    """The part of the shelf the page is built from. What is cut stays excluded from the page."""
    if shape == "full":
        return shelf
    if shape == "reads":
        return shelf | {"undated": {}, "unread": {}}
    if shape == "nodates":
        return shelf | {"reads": {}, "undated": shelf["undated"] | shelf["reads"]}
    newest = lambda d, n: dict(sorted(d.items(), key=lambda x: (-x[1], x[0]))[:n])  # noqa: E731
    return shelf | {"reads": newest(shelf["reads"], SMALL_READS), "undated": {}, "unread": newest(shelf["unread"], SMALL_UNREAD)}


def rows_for(user: int, shelf: dict, cutoff: date, row: int) -> tuple[dict, dict]:
    iso = lambda d: date.fromordinal(d).isoformat()  # noqa: E731
    eve = (cutoff - timedelta(days=1)).isoformat()
    read_ids = sorted(shelf["reads"], key=lambda s: (-shelf["reads"][s], s))
    undated, unread = sorted(shelf["undated"]), sorted(shelf["unread"])
    seeds = [*read_ids, *undated, *unread]
    request = {
        "user": user,
        "seeds": seeds,
        # The harness wants a date for every read seed and hides the ones listed as undated.
        "seed_dates": {str(s): iso(shelf["reads"][s]) for s in read_ids} | {str(s): eve for s in undated},
        "undated": undated,
        "unread": unread,
        "unread_added": {str(s): iso(shelf["unread"][s]) for s in unread},
        "ratings": {str(s): shelf["ratings"][s] for s in seeds if s in shelf["ratings"]},
        "low_scores": {str(k): v for k, v in sorted(shelf["low"].items())},
        "cutoff": cutoff.isoformat(),
        "exclude": sorted(shelf["exclude"]),
        "positives": shelf["starts"],
        "max_publish_date": eve,
    }
    reader = {
        "row_idx": row, "user_id": user, "t_cut": cutoff.isoformat(), "max_publish_date": eve,
        "seeds": seeds, "reads": len(read_ids) + len(undated), "unread": len(unread), "undated": len(undated),
        "outcome_a": shelf["starts"], "outcome_a_retained": shelf["kept"], "outcome_b": [],
        "exclude": sorted(shelf["exclude"]), "all_listed": sorted(shelf["listed"]),
    }
    return request, reader


def cmd_prepare(a: argparse.Namespace) -> int:
    index_meta = et.load_index_meta(Path(a.index_meta))
    crossref, info = et.load_dump_crossref_and_series(Path(a.dump), set(index_meta))
    digests = {
        "indexIdDigest": et.compute_index_id_digest(set(index_meta)), "indexMetaDigest": et.compute_index_meta_digest(index_meta),
        "dumpSeriesDigest": et.compute_dump_series_digest(info),
    }
    released = {}
    for sid, s in info.items():
        d = et.effective_publish_date(s.get("published_start_date"), s.get("year"))
        released[sid] = d.toordinal() if d else 0

    con = sqlite3.connect(f"file:{Path(a.temporal_db).resolve().as_posix()}?mode=ro", uri=True)
    meta = dict(con.execute("SELECT key, value FROM meta"))
    if meta.get("trainingFold") != "eval-only" or meta.get("reserveSpec") != up.DEFAULT_RESERVE_SPEC:
        raise SystemExit("error: --temporal-db is not the dated evaluation database")
    outside = {r for p in a.exclude_readers_from for r in json.loads(Path(p).read_text(encoding="utf-8"))["readerIds"]}
    snapshot = {u: et.parse_iso_date(f).toordinal() for u, f in con.execute(
        "SELECT user_id, fetched_at FROM user_state WHERE fetch_status = 'ok'")}
    lists: dict[int, list[dict]] = defaultdict(list)
    for uid, media, status, score, sy, sm, sd, cy, cm, cd, created, updated in con.execute(
            "SELECT user_id, media_id, status, score, started_y, started_m, started_d, "
            "completed_y, completed_m, completed_d, created_at, updated_at FROM user_entry"):
        sid = crossref.get(media)
        if sid is None or sid not in index_meta or uid in outside or uid not in snapshot:
            continue
        if a.split != "all" and up.dated_split(uid) != a.split:
            continue
        ok = lambda d: d.toordinal() if d and d.toordinal() <= snapshot[uid] else 0  # noqa: E731, B023
        lists[uid].append({
            "series_id": sid, "status": status, "score": score or 0, "started": ok(et.parse_ymd(sy, sm, sd)),
            "completed": ok(et.parse_ymd(cy, cm, cd)), "created": day_of(created), "updated": day_of(updated),
        })
    con.close()

    out = Path(a.out_dir)
    for text in a.cutoffs.split(","):
        cutoff = date.fromisoformat(text)
        shelves = {}
        for uid in sorted(lists):
            shelf = shelf_at(lists[uid], cutoff.toordinal(), cutoff.toordinal() + WINDOW, released, a.min_starts)
            if shelf is not None:
                shelves[uid] = shelf
        for shape in a.shapes.split(","):
            folder = out / shape / text
            folder.mkdir(parents=True, exist_ok=True)
            made = [rows_for(u, shape_shelf(s, shape), cutoff, i) for i, (u, s) in enumerate(shelves.items())]
            (folder / "requests.jsonl").write_text(
                "".join(json.dumps(r, separators=(",", ":")) + "\n" for r, _ in made), encoding="utf-8")
            (folder / "cohort.json").write_text(json.dumps({
                "protocol": "rolling-library", "shape": shape, "cutoff": text, "split": a.split,
                "datedSplitSpec": up.DATED_DEV_SPEC, "reserveSpec": meta["reserveSpec"], "excludedReaders": len(outside),
                "evalFold": meta["evalFold"], **digests,
                "requestsJsonlSha256": et.sha256_file(folder / "requests.jsonl"), "readers": [r for _, r in made],
            }, separators=(",", ":")), encoding="utf-8")
            mid = lambda k: float(np.median([r[k] for _, r in made])) if made else math.nan  # noqa: E731, B023
            print(f"{shape:<8}{text}  {len(made):>5} readers  median reads {mid('reads'):.0f}, unread {mid('unread'):.0f}, "
                  f"undated {mid('undated'):.0f}, starts {np.median([len(r['outcome_a']) for _, r in made]):.0f}")
    return 0


METRICS = ("startn40", "startn20", "startn10", "hit10", "startn_new40", "startn_old40", "found40", "passed", "startn_kept40")


def page_scores(reader: dict, page: list[int], meta: dict, awareness: dict[int, float], ref: int, released: dict[int, int]) -> list[float]:
    """One row's measures.

    `startn_new40` grades the starts that share no franchise or creator with the shelf, `startn_old40` those surely
    out by the cutoff: a date with only a year is stored as 1 January, so a title of the last year may not have been.
    `found40` counts started titles on the page and `passed` famous ones never listed.
    """
    starts = reader["outcome_a"]
    gains = {s: et.novelty_gain(s, awareness, ref) for s in starts}
    franchises, creators = set(), set()
    for s in reader["seeds"]:
        if m := meta.get(s):
            franchises.add(m["franchise"])
            creators.update(m["authors"], m["artists"])
    franchises.discard(et.UNKNOWN_INT)

    def related(s: int) -> bool:
        m = meta.get(s)
        return bool(m) and (m["franchise"] in franchises or not creators.isdisjoint([*m["authors"], *m["artists"]]))

    fresh = {s: g for s, g in gains.items() if not related(s)}
    kept = {s: gains[s] for s in reader["outcome_a_retained"]}
    year_ago = date.fromisoformat(reader["t_cut"]).toordinal() - 365
    old = {s: g for s, g in gains.items() if 0 < released.get(s, 0) < year_ago}
    listed = set(reader["all_listed"])
    return [
        et.ndcg_at_k(page, gains, 40), et.ndcg_at_k(page, gains, 20), et.ndcg_at_k(page, gains, 10),
        float(any(s in gains for s in page[:10])), et.ndcg_at_k(page, fresh, 40) if fresh else math.nan,
        et.ndcg_at_k(page, old, 40) if old else math.nan,
        float(sum(s in gains for s in page[:40])),
        sum(awareness.get(s, 0.0) >= 0.10 and s not in listed for s in page[:20]) / 20.0,
        et.ndcg_at_k(page, kept, 40) if kept else math.nan,
    ]


def load_pages(cohort_path: Path, picks_dir: Path, names: list[str], cat, released: dict[int, int]) -> tuple[dict, dict[str, list[list[int]]]]:
    """The cohort and each arm's pages, once every check of eval-temporal.py and the ones of a whole library passed."""
    cohort, _, loaded = et.load_graded_pages(cohort_path, picks_dir, names, cat)
    cutoff = date.fromisoformat(cohort["cutoff"]).toordinal()
    for v, (pages, side) in loaded.items():
        where = f"{v} {cohort['cutoff']}"
        if side.get("appParity") is not True or side.get("legacyUnreservedArtifacts") or side.get("rankerFallbacks") != 0:
            raise et.GradeError(f"{where} did not run as the app does, or the ranker fell back to the blend")
        if not str(side.get("seedWeighting", "equal")).startswith("shelf:"):
            raise et.GradeError(f"{where} was scored without the app's seed weights (dateshelf)")
        for r, page in zip(cohort["readers"], pages, strict=True):
            if owned := set(page) & set(r["exclude"]):
                raise et.GradeError(f"{where} shows shelf titles, such as {min(owned)}")
            if late := [s for s in page if released.get(s, 0) >= cutoff]:
                raise et.GradeError(f"{where} shows unreleased titles, such as {late[0]}")
    return cohort, {v: pages for v, (pages, _) in loaded.items()}


def shared(pages: list[list[int]]) -> np.ndarray:
    """Readers by readers: the share of one's first 20 titles that the other also gets. The diagonal is 0."""
    ids = {s: i for i, s in enumerate(sorted({s for p in pages for s in p[:20]}))}
    m = np.zeros((len(pages), len(ids)), np.float32)
    for r, p in enumerate(pages):
        m[r, [ids[s] for s in p[:20]]] = 1
    both = m @ m.T / np.maximum(1, m.sum(1))[:, None]
    np.fill_diagonal(both, 0)
    return both


def overlap_interval(base: list[np.ndarray], arm: list[np.ndarray], users: list[np.ndarray], reps: int = 1000,
                     seed: int = 20261223) -> tuple[float, float, float]:
    """Overlap of two arms, averaged over cutoffs. A redraw also changes whose pages a page is compared with."""
    ids = np.unique(np.concatenate(users))
    at = [np.searchsorted(ids, u) for u in users]
    weights = np.random.default_rng(seed).multinomial(len(ids), np.full(len(ids), 1 / len(ids)), reps).astype(np.float32)
    weights = np.vstack([np.ones((1, len(ids)), np.float32), weights])
    total = np.zeros(reps + 1)
    for b, a, i in zip(base, arm, at, strict=True):
        w = weights[:, i]
        pairs = w.sum(1) ** 2 - (w ** 2).sum(1)
        total += np.einsum("ij,ij->i", w @ (a - b), w) / np.maximum(1, pairs)
    total /= len(base)
    return float(total[0]), float(np.quantile(total[1:], 0.025)), float(np.quantile(total[1:], 0.975))


def by_reader(users: np.ndarray, values: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
    """Mean of each reader's rows, so a reader with five cutoffs counts as much as one with one."""
    ids, at = np.unique(users, return_inverse=True)
    ok = np.isfinite(values)
    total = np.bincount(at, np.where(ok, values, 0.0), len(ids))
    count = np.bincount(at, ok, len(ids))
    with np.errstate(invalid="ignore", divide="ignore"):
        return ids, total / count


def interval(diff: np.ndarray, reps: int = 4000, seed: int = 20261223) -> tuple[float, float, float]:
    d = diff[np.isfinite(diff)]
    if len(d) == 0:
        return math.nan, math.nan, math.nan
    rng = np.random.default_rng(seed)
    means = np.concatenate([d[rng.integers(0, len(d), (min(500, reps - i), len(d)))].mean(1) for i in range(0, reps, 500)])
    return float(d.mean()), float(np.quantile(means, 0.025)), float(np.quantile(means, 0.975))


def cmd_grade(a: argparse.Namespace) -> int:
    cat = et.Catalogue(a.index_meta, a.dump, a.listed)
    index_meta, awareness, ref = cat.index_meta, cat.awareness, cat.ref_readers
    released = {}
    for sid, s in cat.series_info.items():
        d = et.effective_publish_date(s.get("published_start_date"), s.get("year"))
        released[sid] = d.toordinal() if d else 0
    root, picks = Path(a.cohorts), Path(a.picks)
    folders = sorted(p.name for p in root.iterdir() if (p / "cohort.json").exists())
    names = [a.base, *a.cands.split(",")] if a.cands else [a.base]

    users, facts = [], []
    scores: dict[str, list] = {v: [] for v in names}
    over: dict[str, list] = {v: [] for v in names}
    by_folder = []
    for folder in folders:
        cohort, pages = load_pages(root / folder / "cohort.json", picks / folder, names, cat, released)
        rows = [i for i, r in enumerate(cohort["readers"]) if up.dated_split(r["user_id"]) == a.split]
        users += [cohort["readers"][i]["user_id"] for i in rows]
        by_folder.append(np.array([cohort["readers"][i]["user_id"] for i in rows]))
        facts += [(folder, cohort["readers"][i]["reads"], cohort["readers"][i]["unread"]) for i in rows]
        for v in names:
            scores[v] += [page_scores(cohort["readers"][i], pages[v][i], index_meta, awareness, ref, released) for i in rows]
            over[v].append(shared([pages[v][i] for i in rows]))
    if a.split == "confirm":
        et.append_look(Path(a.looks), {
            "tool": "eval-library-dated.py grade", "cohorts": str(root), "picks": str(picks), "cutoffs": folders,
            "base": a.base, "cands": a.cands, "readers": len(set(users)), "note": a.note,
        })
    ids = np.array(users)
    table = {v: np.array(scores[v]) for v in names}
    columns = list(METRICS)
    print(f"{len(ids)} rows of {len(np.unique(ids))} readers, split {a.split}, cutoffs {', '.join(folders)}")
    report = {"split": a.split, "rows": len(ids), "readers": len(np.unique(ids)), "base": a.base, "arms": {}}
    base_means = {m: float(np.nanmean(by_reader(ids, table[a.base][:, k])[1])) for k, m in enumerate(columns)}
    mean_overlap = {v: float(np.mean([m.sum() / max(1, len(m) * (len(m) - 1)) for m in over[v]])) for v in names}
    base_means["overlap"] = mean_overlap[a.base]
    report["base_means"] = base_means
    print(f"{a.base:<16}" + "  ".join(f"{m} {v:.4f}" for m, v in base_means.items()))
    reads, unread = np.array([f[1] for f in facts]), np.array([f[2] for f in facts])
    slices = {
        "reads under 40": reads < 40, "reads 40 to 150": (reads >= 40) & (reads < 150), "reads over 150": reads >= 150,
        "no unread": unread == 0, "more unread than read": unread > reads,
        **{f"cutoff {f}": np.array([x[0] == f for x in facts]) for f in folders},
    }
    for v in names[1:]:
        arm = report["arms"][v] = {"metrics": {}, "slices": {}}
        print(f"\n{v} against {a.base}")
        for k, m in enumerate(columns):
            point, lo, hi = interval(by_reader(ids, table[v][:, k] - table[a.base][:, k])[1])
            arm["metrics"][m] = [point, lo, hi]
            print(f"  {m:<14}{base_means[m]:>8.4f}  {point:+.4f} [{lo:+.4f}, {hi:+.4f}]")
        point, lo, hi = overlap_interval(over[a.base], over[v], by_folder)
        arm["metrics"]["overlap"] = [point, lo, hi]
        print(f"  {'overlap':<14}{base_means['overlap']:>8.4f}  {point:+.4f} [{lo:+.4f}, {hi:+.4f}]")
        for name, mask in slices.items():
            if mask.sum() < 20:
                continue
            point, lo, hi = interval(by_reader(ids[mask], (table[v][:, 0] - table[a.base][:, 0])[mask])[1])
            arm["slices"][name] = [point, lo, hi, int(mask.sum())]
            print(f"    startn40, {name:<24}{point:+.4f} [{lo:+.4f}, {hi:+.4f}]  {int(mask.sum())} rows")
    if a.json:
        Path(a.json).write_text(json.dumps(report, indent=1), encoding="utf-8")
    return 0


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("prepare")
    b.add_argument("--temporal-db", required=True)
    b.add_argument("--out-dir", required=True)
    b.add_argument("--exclude-readers-from", nargs="+", required=True, help="page-share table provenance files whose readers may not be graded")
    b.add_argument("--split", choices=("dev", "confirm", "all"), default="dev")
    b.add_argument("--cutoffs", default=",".join(CUTOFFS))
    b.add_argument("--shapes", default=",".join(SHAPES))
    b.add_argument("--min-starts", type=int, default=MIN_STARTS)
    g = sub.add_parser("grade")
    g.add_argument("--cohorts", required=True, help="one shape's folder from `prepare`")
    g.add_argument("--picks", required=True, help="folder with one --dump-picks folder per cutoff")
    g.add_argument("--base", required=True)
    g.add_argument("--cands", default="")
    g.add_argument("--listed", required=True)
    g.add_argument("--split", choices=("dev", "confirm"), default="dev")
    g.add_argument("--looks", help="log every look at the confirm readers is written to, before its result is shown")
    g.add_argument("--note", default="")
    g.add_argument("--json")
    for q in (b, g):
        q.add_argument("--index-meta", required=True)
        q.add_argument("--dump", required=True)
    a = p.parse_args(argv)
    if a.cmd == "grade" and a.split == "confirm" and not a.looks:
        p.error("--split confirm needs --looks")
    try:
        return cmd_prepare(a) if a.cmd == "prepare" else cmd_grade(a)
    except et.GradeError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
