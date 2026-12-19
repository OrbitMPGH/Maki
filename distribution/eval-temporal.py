"""Wave 0b retrospective time-ordered evaluation harness (prepare and grade)."""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from datetime import date, timedelta
import hashlib
import json
import math
from pathlib import Path
import re
import sys
from typing import Any

from dist_common import bootstrap_ci, connect_ro, load_crossref, parse_fold_spec, read_meta, sha256_file
import user_partition as up

POSITIVE_SHELF_STATUSES = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED"}
START_ELIGIBLE_STATUSES = POSITIVE_SHELF_STATUSES | {"DROPPED"}
CENSOR_UNDATED_STATUSES = START_ELIGIBLE_STATUSES
COMPLETION_STATUSES = {"COMPLETED", "REPEATING"}
STATUS_RANK = {"COMPLETED": 6, "REPEATING": 5, "CURRENT": 4, "PAUSED": 3, "DROPPED": 2, "PLANNING": 1}
UNKNOWN_INT = -1
_ISO_DATE_RE = re.compile(r"^(?:(\d{4})-(\d{2})-(\d{2})|(\d{4})-(\d{2})$|(\d{4})$)", re.ASCII)

_MEAN_KEYS = (
    ("startN@40", "startn40"), ("startN_ret@40", "startn_ret40"), ("startN@20", "startn20"),
    ("startN_new@40", "startn_new40"), ("startN@40_pre", "startn40_pre"), ("startN@40_post", "startn40_post"),
    ("aff_hit_A", "aff_hit_a"), ("completeN@40", "completen40"), ("completeN_new@40", "completen_new40"),
    ("completeN@40_pre", "completen40_pre"), ("completeN@40_post", "completen40_post"),
    ("passed", "passed"), ("passed_exp", "passed_exp"), ("house", "house"), ("dropped", "dropped"), ("shortage", "shortage"),
)
_PROV_FIELDS = (
    "reserveSpec", "foldUsers", "legacyUnreservedArtifacts", "commonUnchecked", "appParity",
    "split", "limit", "pageSize", "requestDigest", "picksTsvSha256", "requestsJsonlSha256",
    "indexIdDigest", "indexMetaDigest", "dumpSeriesDigest", "artifactReserves", "artifactFolds",
)
_CI_METRICS = ("startn40", "startn_ret40", "startn_new40", "completen40", "completen_new40", "passed", "passed_exp")
_READER_COPY_KEYS = (
    "t_cut", "t_end", "list_size", "pre_seed_count", "distinct_days", "single_day_share",
    "undated_censored", "pre_cutoff_other_censored", "known_continuations",
    "contradictory_pub_seeds", "contradictory_pub_targets", "seeds", "all_pre_seeds", "exclude",
    "outcome_a", "outcome_a_retained", "outcome_b", "all_listed", "all_dropped",
)


def _err(msg: str) -> int:
    print(f"error: {msg}", file=sys.stderr)
    return 2


def _sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def parse_ymd(y: int | None, m: int | None, d: int | None, max_date: date | None = None) -> date | None:
    if None in (y, m, d) or not (1900 <= y <= 2100 and 1 <= m <= 12 and 1 <= d <= 31):
        return None
    try:
        parsed = date(int(y), int(m), int(d))
    except ValueError:
        return None
    return None if max_date is not None and parsed > max_date else parsed


def parse_iso_date(raw: str | None) -> date | None:
    if not raw or not (m := _ISO_DATE_RE.match(raw.strip())):
        return None
    y, mo, d = (m[1], m[2], m[3]) if m[1] else ((m[4], m[5], "1") if m[4] else (m[6], "1", "1"))
    return parse_ymd(int(y), int(mo), int(d))


def effective_publish_date(pub_start: str | None, year: int | None) -> date | None:
    if (d := parse_iso_date(pub_start)) is not None:
        return d
    return date(year, 1, 1) if isinstance(year, int) and 1900 <= year <= 2100 else None


def is_post_cutoff_release(pub_start: str | None, year: int | None, cutoff: date) -> bool | None:
    """Classify a title as post_cutoff_releases (True), pre_cutoff_catalog (False), or ambiguous (None)."""
    raw = pub_start.strip() if isinstance(pub_start, str) else ""
    d = parse_iso_date(raw) if raw else None
    if d is not None and len(raw) >= 10:
        return d >= cutoff
    if d is not None and len(raw) == 7:
        return (d.year, d.month) > (cutoff.year, cutoff.month) if (d.year, d.month) != (cutoff.year, cutoff.month) else (True if cutoff.day == 1 else None)
    y = d.year if d is not None else (year if isinstance(year, int) and 1900 <= year <= 2100 else None)
    if y is None:
        return None
    return y > cutoff.year if y != cutoff.year else (True if (cutoff.month, cutoff.day) == (1, 1) else None)


def compute_index_id_digest(in_index: set[int]) -> str:
    return _sha256_text("".join(f"{sid}\n" for sid in sorted(in_index)))


def compute_index_meta_digest(index_meta: dict[int, dict[str, Any]]) -> str:
    return _sha256_text("".join(
        f"{sid}\t{m['franchise']}\t{m['type_id']}\t{','.join(map(str, m['authors']))}\t{','.join(map(str, m['artists']))}\t{m['popularity']}\n"
        for sid, m in sorted(index_meta.items())
    ))


def compute_dump_series_digest(series_info: dict[int, dict[str, Any]]) -> str:
    return _sha256_text("".join(
        f"{sid}\t{eff.isoformat()}\n"
        for sid, si in sorted(series_info.items())
        if (eff := effective_publish_date(si.get("published_start_date"), si.get("year"))) is not None
    ))


def load_index_meta(path: Path) -> dict[int, dict[str, Any]]:
    meta: dict[int, dict[str, Any]] = {}
    with path.open("r", encoding="utf-8") as fh:
        header = fh.readline()
        if not header.startswith("id\t"):
            raise ValueError(f"unexpected index meta header in {path}: {header!r}")
        for line in fh:
            if not (line := line.rstrip("\r\n")):
                continue
            p = line.split("\t")
            meta[int(p[0])] = {
                "franchise": int(p[1]), "type_id": int(p[2]),
                "authors": [int(x) for x in p[3].split(",") if x] if len(p) > 3 and p[3] else [],
                "artists": [int(x) for x in p[4].split(",") if x] if len(p) > 4 and p[4] else [],
                "popularity": int(p[5]) if len(p) > 5 and p[5] else UNKNOWN_INT,
            }
    return meta


def load_dump_crossref_and_series(dump_path: Path, in_index: set[int]) -> tuple[dict[int, int], dict[int, dict[str, Any]]]:
    """Load AniList->MangaBaka cross-ref and in-index series metadata."""
    crossref = load_crossref(dump_path)
    con = connect_ro(dump_path)
    try:
        series_info = {
            int(sid): {"type": (stype or "other").strip().lower(), "year": int(year) if year is not None else None, "published_start_date": pub}
            for sid, stype, year, pub in con.execute("SELECT id, type, year, published_start_date FROM series WHERE state = 'active' AND type != 'novel'")
            if int(sid) in in_index
        }
    finally:
        con.close()
    return crossref, series_info


def dominant_format(series_ids: list[int], series_info: dict[int, dict[str, Any]]) -> str:
    counts = Counter(t if (t := series_info.get(sid, {}).get("type", "other")) in ("manga", "manhwa", "manhua") else "other" for sid in series_ids)
    if not counts:
        return "other"
    top_fmt, top_cnt = counts.most_common(1)[0]
    return "mixed" if top_cnt / sum(counts.values()) < 0.5 else top_fmt


def list_size_bucket(n: int) -> str:
    return "<50" if n < 50 else "50-149" if n < 150 else "150-399" if n < 400 else "400+"


def completeness_bucket(ratio: float) -> str:
    return "<50%" if ratio < 0.50 else "50-79%" if ratio < 0.80 else ">=80%"


def split_reader_temporal(
    entries: list[dict[str, Any]],
    mode: str,
    global_cutoff: date | None,
    global_end: date | None,
    max_seeds: int = 300,
    series_info: dict[int, dict[str, Any]] | None = None,
    snapshot_date: date | None = None,
) -> dict[str, Any]:
    """Partition one reader's in-index entries into pre-cutoff seeds, excludes, and Outcomes A/B."""
    by_sid: dict[int, dict[str, Any]] = {}
    all_dates_by_sid: dict[int, list[date]] = defaultdict(list)
    pos_dates_by_sid: dict[int, list[date]] = defaultdict(list)
    future_events_rejected = 0
    entry_rank = lambda x: (STATUS_RANK.get(x["status"], 0), int(x["started"] is not None) + int(x["completed"] is not None), x["score"])

    for raw_e in entries:
        sa, ca = raw_e["started"], raw_e["completed"]
        if snapshot_date is not None:
            if sa is not None and sa > snapshot_date:
                sa, future_events_rejected = None, future_events_rejected + 1
            if ca is not None and ca > snapshot_date:
                ca, future_events_rejected = None, future_events_rejected + 1
        sid, status = raw_e["series_id"], raw_e["status"]
        e = {"series_id": sid, "status": status, "score": raw_e["score"], "started": sa, "completed": ca}
        for d in (sa, ca):
            if d is not None:
                all_dates_by_sid[sid].append(d)
                if status in POSITIVE_SHELF_STATUSES:
                    pos_dates_by_sid[sid].append(d)
        if sid not in by_sid or entry_rank(e) > entry_rank(by_sid[sid]):
            by_sid[sid] = e

    dedup = list(by_sid.values())
    all_listed = sorted(by_sid)
    all_dropped = sorted(e["series_id"] for e in dedup if e["status"] == "DROPPED")
    read_entries = [e for e in dedup if e["status"] in ("COMPLETED", "CURRENT", "REPEATING")]
    date_completeness = (
        sum(1 for e in read_entries if e["started"] is not None or e["completed"] is not None) / len(read_entries)
        if read_entries else 0.0
    )

    if mode == "global":
        assert global_cutoff is not None and global_end is not None
        t_cut, t_end = global_cutoff, global_end
    elif mode == "reader80":
        day_blocks: dict[date, list[dict[str, Any]]] = defaultdict(list)
        all_eligible_dates: list[date] = []
        for e in dedup:
            sid = e["series_id"]
            if e["status"] in START_ELIGIBLE_STATUSES:
                all_eligible_dates.extend(all_dates_by_sid.get(sid, []))
            if e["status"] in POSITIVE_SHELF_STATUSES and (ds := pos_dates_by_sid.get(sid)):
                day_blocks[min(ds)].append(e)
        ordered_days = sorted(day_blocks)
        if len(ordered_days) < 2:
            return {
                "valid_split": False, "list_size": len(dedup), "all_listed": all_listed, "date_completeness": date_completeness,
                "pre_seed_count": 0, "distinct_days": 0, "single_day_share": 1.0, "future_events_rejected": future_events_rejected,
                "contradictory_pub_seeds": 0, "contradictory_pub_targets": 0, "pre_cutoff_other_censored": 0,
                "outcome_a": [], "outcome_a_retained": [], "outcome_b": [],
            }
        target_pre = int(round(sum(len(day_blocks[d]) for d in ordered_days) * 0.80))
        cum = split_idx = 0
        for idx, d in enumerate(ordered_days[:-1]):
            cum, split_idx = cum + len(day_blocks[d]), idx
            if cum >= target_pre:
                break
        t_cut = ordered_days[split_idx] + timedelta(days=1)
        t_end = max(all_eligible_dates) if all_eligible_dates else ordered_days[-1]
    else:
        raise ValueError(f"unsupported temporal split mode: {mode}")

    def is_published_by_end(sid: int) -> bool:
        si = series_info.get(sid) if series_info is not None else None
        eff = effective_publish_date(si.get("published_start_date"), si.get("year")) if si else None
        return eff is None or eff <= t_end

    pre_seeds: list[tuple[date, int]] = []
    exclude_ids: set[int] = set()
    undated_censored = pre_cutoff_other_censored = known_continuations = contradictory_pub_seeds = contradictory_pub_targets = 0

    for e in dedup:
        sid, st, sa, ca = e["series_id"], e["status"], e["started"], e["completed"]
        any_pre = [d for d in all_dates_by_sid.get(sid, []) if d < t_cut]
        pos_pre = [d for d in pos_dates_by_sid.get(sid, []) if d < t_cut]
        if any_pre:
            if st in POSITIVE_SHELF_STATUSES and pos_pre:
                if not is_published_by_end(sid):
                    contradictory_pub_seeds += 1
                    exclude_ids.add(sid)
                else:
                    pre_seeds.append((min(pos_pre), sid))
                    if st in COMPLETION_STATUSES and ca is not None and t_cut <= ca <= t_end:
                        known_continuations += 1
            else:
                exclude_ids.add(sid)
                pre_cutoff_other_censored += 1
        elif st in CENSOR_UNDATED_STATUSES and sa is None and ca is None:
            exclude_ids.add(sid)
            undated_censored += 1

    pre_seed_ids = {sid for _, sid in pre_seeds}
    pre_seed_days = Counter(d for d, _ in pre_seeds)
    exclude_ids.update(pre_seed_ids)
    last_seed_date = max(pre_seed_days, default=None)

    outcome_a: list[int] = []
    outcome_a_retained: list[int] = []
    outcome_b: list[int] = []
    for e in dedup:
        sid, st, sa, ca = e["series_id"], e["status"], e["started"], e["completed"]
        if sid in exclude_ids:
            continue
        is_a = st in START_ELIGIBLE_STATUSES and sa is not None and t_cut <= sa <= t_end and (last_seed_date is None or sa > last_seed_date)
        is_b = st in COMPLETION_STATUSES and ca is not None and t_cut <= ca <= t_end and (last_seed_date is None or ca > last_seed_date) and (sa is None or sa >= t_cut)
        if (is_a or is_b) and not is_published_by_end(sid):
            contradictory_pub_targets += 1
            continue
        if is_a:
            outcome_a.append(sid)
            if st in POSITIVE_SHELF_STATUSES:
                outcome_a_retained.append(sid)
        if is_b:
            outcome_b.append(sid)

    pre_seeds.sort(reverse=True)
    seed_ids = [sid for _, sid in pre_seeds[:max_seeds]]
    return {
        "valid_split": True, "t_cut": t_cut.isoformat(), "t_end": t_end.isoformat(),
        "list_size": len(dedup), "date_completeness": date_completeness,
        "pre_seed_count": len(pre_seeds), "kept_seed_count": len(seed_ids),
        "distinct_days": len(pre_seed_days),
        "single_day_share": (max(pre_seed_days.values()) / len(pre_seeds)) if pre_seeds else 1.0,
        "undated_censored": undated_censored, "pre_cutoff_other_censored": pre_cutoff_other_censored,
        "known_continuations": known_continuations, "future_events_rejected": future_events_rejected,
        "contradictory_pub_seeds": contradictory_pub_seeds, "contradictory_pub_targets": contradictory_pub_targets,
        "seeds": seed_ids, "all_pre_seeds": sorted(pre_seed_ids), "exclude": sorted(exclude_ids),
        "outcome_a": sorted(set(outcome_a)), "outcome_a_retained": sorted(set(outcome_a_retained)),
        "outcome_b": sorted(set(outcome_b)), "all_listed": all_listed, "all_dropped": all_dropped,
    }


def cmd_prepare(args: argparse.Namespace) -> int:
    temporal_db, dump_path = Path(args.temporal_db).resolve(), Path(args.dump).resolve()
    index_meta_path, out_dir = Path(args.index_meta).resolve(), Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    norm_reserve = up.normalize_reserve_spec(args.exclude_reserve)
    if (parsed_reserve := up.parse_reserve_spec(norm_reserve)) is None:
        return _err("--exclude-reserve must specify an active reserve spec")
    global_cutoff = parse_iso_date(args.cutoff) if args.mode == "global" else None
    global_end = parse_iso_date(args.end) if args.mode == "global" else None
    if args.mode == "global" and (global_cutoff is None or global_end is None or global_end < global_cutoff):
        return _err("invalid --cutoff / --end dates for global mode")

    index_meta = load_index_meta(index_meta_path)
    in_index = set(index_meta)
    crossref, series_info = load_dump_crossref_and_series(dump_path, in_index)

    con = connect_ro(temporal_db)
    try:
        db_meta = read_meta(con)
        if db_meta.get("purpose") != "wave0b-temporal-eval" or db_meta.get("trainingFold") != "eval-only":
            return _err(f"temporal DB {temporal_db} has unexpected meta purpose='{db_meta.get('purpose')}' trainingFold='{db_meta.get('trainingFold')}'")
        if db_meta.get("reserveSpec") != norm_reserve:
            return _err(f"temporal DB reserveSpec '{db_meta.get('reserveSpec')}' does not match '{norm_reserve}'")
        eval_fold = db_meta.get("evalFold", "")
        try:
            eval_fold_idx, eval_fold_cnt = parse_fold_spec(eval_fold)
        except ValueError:
            return _err(f"temporal DB has missing or invalid evalFold '{eval_fold}'")

        default_snap = parse_iso_date(db_meta.get("updatedAt"))
        ok_rows = con.execute("SELECT user_id, fetched_at FROM user_state WHERE fetch_status = 'ok' ORDER BY user_id").fetchall()
        ok_users = [int(r[0]) for r in ok_rows]
        snap_by_user = {int(uid): parse_iso_date(str(fa) if fa else None) or default_snap for uid, fa in ok_rows}
        if reserved_found := sum(1 for u in ok_users if up.is_reserved(u, parsed_reserve)):
            return _err(f"temporal DB contains {reserved_found} reserved users under '{norm_reserve}'")
        if wrong_fold := sum(1 for u in ok_users if up.user_fold(u, eval_fold_cnt) != eval_fold_idx):
            return _err(f"temporal DB contains {wrong_fold} users outside evalFold '{eval_fold}'")

        entries_by_user: dict[int, list[dict[str, Any]]] = defaultdict(list)
        for uid, media_id, status, score, sy, sm, sd, cy, cm, cd in con.execute(
            "SELECT user_id, media_id, status, score, started_y, started_m, started_d, completed_y, completed_m, completed_d FROM user_entry ORDER BY user_id"
        ):
            if (sid := crossref.get(int(media_id))) is not None and sid in in_index:
                entries_by_user[int(uid)].append({
                    "series_id": sid, "status": str(status), "score": int(score or 0),
                    "started": parse_ymd(sy, sm, sd), "completed": parse_ymd(cy, cm, cd),
                })
    finally:
        con.close()

    excluded_external = {
        rid for p_str in (args.exclude_readers_from or [])
        for rid in (json.loads(Path(p_str).resolve().read_text(encoding="utf-8")).get("readerIds") or [])
        if isinstance(rid, int)
    }

    att_overall: Counter[str] = Counter()
    att_groups: dict[str, dict[str, Counter[str]]] = {
        "by_list_size": defaultdict(Counter), "by_format": defaultdict(Counter), "by_date_completeness": defaultdict(Counter),
    }
    hygiene: Counter[str] = Counter()
    cohort_readers: list[dict[str, Any]] = []
    jsonl_lines: list[str] = []
    excluded_overlap_count = 0

    for uid in ok_users:
        if uid in excluded_external:
            excluded_overlap_count += 1
            continue
        snap_date = snap_by_user.get(uid)
        split = split_reader_temporal(
            entries_by_user.get(uid, []), mode=args.mode, global_cutoff=global_cutoff, global_end=global_end,
            max_seeds=args.max_seeds, series_info=series_info, snapshot_date=snap_date,
        )
        for k in ("future_events_rejected", "contradictory_pub_seeds", "contradictory_pub_targets", "pre_cutoff_other_censored", "known_continuations"):
            hygiene[k] += split.get(k, 0)

        buckets = (
            att_overall,
            att_groups["by_list_size"][list_size_bucket(split["list_size"])],
            att_groups["by_format"][dominant_format(split.get("all_listed") or [], series_info)],
            att_groups["by_date_completeness"][completeness_bucket(split["date_completeness"])],
        )
        def bump(stage: str) -> None:
            for b in buckets:
                b[stage] += 1

        bump("fetched_ok")
        if not split["valid_split"]:
            continue
        if snap_date is not None and (t_end_d := parse_iso_date(split["t_end"])) is not None and t_end_d > snap_date:
            bump("t_end_after_snapshot")
            continue
        if split["pre_seed_count"] < args.min_pre_seeds:
            continue
        bump("pre_seeds_ok")
        if split["distinct_days"] < args.min_distinct_days:
            continue
        bump("distinct_days_ok")

        has_a, has_b, share = len(split["outcome_a"]) >= args.min_targets, len(split["outcome_b"]) >= args.min_targets, split["single_day_share"]
        if share < 0.50:
            bump("bulk_lt_50")
        if share < 0.30:
            bump("bulk_lt_30")
        for label, has_out in (("a", has_a), ("b", has_b)):
            if has_out:
                bump(f"outcome_{label}_unfiltered")
                if share < 0.50:
                    bump(f"outcome_{label}_clean50")
                if share < 0.30:
                    bump(f"outcome_{label}_clean30")
        if not (has_a or has_b):
            continue

        jsonl_lines.append(json.dumps({
            "user": uid, "seeds": split["seeds"], "exclude": split["exclude"],
            "positives": sorted(set(split["outcome_a"]) | set(split["outcome_b"])), "max_publish_date": split["t_end"],
        }, separators=(",", ":")))
        cohort_readers.append({
            "row_idx": len(cohort_readers), "user_id": uid, "cluster": f"u{uid}",
            "dominant_format": dominant_format(split["all_pre_seeds"], series_info),
            "date_completeness": round(split["date_completeness"], 4),
            **{k: split[k] for k in _READER_COPY_KEYS},
        })

    requests_path, cohort_path = out_dir / "requests.jsonl", out_dir / "cohort.json"
    requests_path.write_text("\n".join(jsonl_lines) + ("\n" if jsonl_lines else ""), encoding="utf-8")
    cohort_doc = {
        "protocol": "wave0b-retrospective-ordering-test", "mode": args.mode,
        "cutoff": args.cutoff if args.mode == "global" else None, "end": args.end if args.mode == "global" else None,
        "reserveSpec": norm_reserve, "evalFold": eval_fold, "excludedExternalReaders": excluded_overlap_count,
        "requestsJsonlSha256": sha256_file(requests_path), "indexCount": len(in_index),
        "indexIdDigest": compute_index_id_digest(in_index),
        "indexMetaDigest": compute_index_meta_digest(index_meta),
        "dumpSeriesDigest": compute_dump_series_digest(series_info),
        "distinctCutoffs": len({r["t_cut"] for r in cohort_readers}), "distinctEnds": len({r["t_end"] for r in cohort_readers}),
        "hygieneSummary": {
            "futureEventsRejected": hygiene["future_events_rejected"], "contradictoryPubSeeds": hygiene["contradictory_pub_seeds"],
            "contradictoryPubTargets": hygiene["contradictory_pub_targets"], "preCutoffOtherCensored": hygiene["pre_cutoff_other_censored"],
            "knownContinuations": hygiene["known_continuations"],
        },
        "sourceMeta": db_meta,
        "filters": {"min_pre_seeds": args.min_pre_seeds, "min_distinct_days": args.min_distinct_days, "min_targets": args.min_targets, "max_seeds": args.max_seeds},
        "attrition": {"overall": dict(att_overall), **{gk: {k: dict(v) for k, v in gv.items()} for gk, gv in att_groups.items()}},
        "readers": cohort_readers,
    }
    cohort_path.write_text(json.dumps(cohort_doc, separators=(",", ":")), encoding="utf-8")
    print(
        f"prepared : {len(cohort_readers)} temporal evaluation readers ({args.mode}, excluded_external_overlap={excluded_overlap_count})\n"
        f"  overall attrition: ok={att_overall['fetched_ok']} -> pre>=15: {att_overall['pre_seeds_ok']} -> days>=8: {att_overall['distinct_days_ok']} "
        f"-> bulk<50%: {att_overall['bulk_lt_50']} -> clean50 A={att_overall['outcome_a_clean50']} B={att_overall['outcome_b_clean50']} "
        f"(unfiltered A={att_overall['outcome_a_unfiltered']}, B={att_overall['outcome_b_unfiltered']})\n"
        f"  wrote    : {requests_path}\n  wrote    : {cohort_path}"
    )
    return 0


def load_awareness(path: Path) -> tuple[dict[int, float], int]:
    awareness, ref_est = {}, 0
    with path.open("r", encoding="utf-8") as fh:
        if not (header := fh.readline()).startswith("id\t"):
            raise ValueError(f"unexpected next-listed header in {path}: {header!r}")
        for line in fh:
            if len(parts := line.rstrip("\r\n").split("\t")) < 3:
                continue
            sid, share, cnt = int(parts[0]), float(parts[1]), int(parts[2])
            awareness[sid] = share
            if share > 0 and cnt > 0 and ref_est == 0:
                ref_est = max(2, int(round(cnt / share)))
    return awareness, max(2, ref_est)


def novelty_gain(sid: int, awareness: dict[int, float], ref_readers: int) -> float:
    return math.log(1.0 / max(awareness.get(sid, 0.0), 1.0 / float(ref_readers))) / math.log(float(ref_readers))


def ndcg_at_k(ranked_ids: list[int], gains: dict[int, float], k: int) -> float:
    if not gains:
        return math.nan
    dcg = sum(g / math.log2(i + 2) for i, sid in enumerate(ranked_ids[:k]) if (g := gains.get(sid)) and g > 0.0)
    ideal = sum(g / math.log2(i + 2) for i, g in enumerate(sorted(gains.values(), reverse=True)[:k]))
    return (dcg / ideal) if ideal > 0.0 else 0.0


def load_picks_tsv(path: Path, readers: list[dict[str, Any]]) -> tuple[list[list[int]], dict[str, Any]]:
    sidecar_path = path.with_suffix(".json")
    if not sidecar_path.exists():
        raise FileNotFoundError(f"missing picks sidecar: {sidecar_path}")
    sidecar = json.loads(sidecar_path.read_text(encoding="utf-8"))
    expected_sha = sidecar.get("picksTsvSha256")
    if not isinstance(expected_sha, str) or not expected_sha.strip():
        raise ValueError(f"picks sidecar {sidecar_path} is missing picksTsvSha256")
    if (actual_sha := sha256_file(path)) != expected_sha:
        raise ValueError(f"picks TSV {path} SHA-256 '{actual_sha[:12]}' does not match sidecar '{expected_sha[:12]}'")

    pages: list[list[int]] = []
    with path.open("r", encoding="utf-8") as fh:
        for idx, raw_line in enumerate(fh):
            if not (line := raw_line.rstrip("\r\n")):
                continue
            if len(cells := line.split(";")) < 4:
                raise ValueError(f"{path} row {idx}: expected at least 4 ';'-separated columns, got {len(cells)}")
            if int(cells[0]) != idx:
                raise ValueError(f"picks row index mismatch in {path}: expected {idx}, got {cells[0]}")
            if idx >= len(readers):
                raise ValueError(f"{path} has more rows than cohort ({len(readers)})")
            r = readers[idx]
            if sorted(int(x) for x in cells[2].split(",") if x) != sorted(set(r["outcome_a"]) | set(r["outcome_b"])):
                raise ValueError(f"{path} row {idx}: positives mismatch against cohort")
            if [int(x) for x in cells[3].split(",") if x] != list(r["seeds"]):
                raise ValueError(f"{path} row {idx}: seeds mismatch against cohort")
            pages.append([int(x) for x in cells[1].split(",") if x] if cells[1] else [])
    if len(pages) != len(readers):
        raise ValueError(f"{path} has {len(pages)} rows, expected {len(readers)}")
    return pages, sidecar


def mean_finite(vals: list[float]) -> float:
    return (sum(f) / len(f)) if (f := [v for v in vals if math.isfinite(v)]) else math.nan


def paired_bootstrap_ci(cand: list[float], base: list[float], reps: int = 2000, seed: int = 20261217) -> dict[str, Any]:
    diffs = [c - b for c, b in zip(cand, base) if math.isfinite(c) and math.isfinite(b)]
    if len(diffs) < 2:
        return {"n": len(diffs), "point": math.nan, "lb": math.nan, "ub": math.nan}
    point, lb, ub = bootstrap_ci(diffs, reps=reps, seed=seed)
    return {"n": len(diffs), "point": point, "lb": lb, "ub": ub}


def evaluate_variant_on_subset(
    readers: list[dict[str, Any]],
    pages: list[list[int]],
    subset_indices: list[int],
    index_meta: dict[int, dict[str, Any]],
    series_info: dict[int, dict[str, Any]],
    awareness: dict[int, float],
    ref_readers: int,
    household_share: float,
    limit: int,
    page_size: int,
    min_targets: int,
) -> dict[str, Any]:
    cols: dict[str, list[float]] = {col_k: [] for _, col_k in _MEAN_KEYS}
    top_pages: list[list[int]] = []
    future_leaks = owned_leaks = impossible_targets = undated_catalog_picks = 0

    for idx in subset_indices:
        r, picks = readers[idx], pages[idx]
        t_cut, t_end = parse_iso_date(r["t_cut"]), parse_iso_date(r["t_end"])
        assert t_cut is not None and t_end is not None
        seeds = r["seeds"]
        affinity_seeds = r.get("all_pre_seeds") or seeds
        exclude_set = set(r.get("exclude") or seeds)

        for sid in picks[:limit]:
            if sid in exclude_set:
                owned_leaks += 1
            si = series_info.get(sid)
            eff = effective_publish_date(si.get("published_start_date"), si.get("year")) if si else None
            if eff is None:
                undated_catalog_picks += 1
            elif eff > t_end:
                future_leaks += 1

        seed_franchises, seed_creators, seed_types = set(), set(), Counter()
        for sid in affinity_seeds:
            if m := index_meta.get(sid):
                if m["franchise"] != UNKNOWN_INT:
                    seed_franchises.add(m["franchise"])
                seed_creators.update(m["authors"], m["artists"])
                seed_types[m["type_id"]] += 1

        def is_affinity(sid: int) -> bool:
            m = index_meta.get(sid)
            return bool(m) and (
                (m["franchise"] != UNKNOWN_INT and m["franchise"] in seed_franchises)
                or any(a in seed_creators for a in m["authors"])
                or any(a in seed_creators for a in m["artists"])
            )

        for t_sid in set(r["outcome_a"]) | set(r.get("outcome_a_retained") or []) | set(r["outcome_b"]):
            if (si := series_info.get(t_sid)) and (eff := effective_publish_date(si.get("published_start_date"), si.get("year"))) is not None and eff > t_end:
                impossible_targets += 1

        def score_outcome(targets: list[int], prefix: str, include_a_extras: bool) -> None:
            keys = [f"{prefix}40", f"{prefix}_new40", f"{prefix}40_pre", f"{prefix}40_post"] + (["startn20", "aff_hit_a"] if include_a_extras else [])
            if len(targets) < min_targets:
                for k in keys:
                    cols[k].append(math.nan)
                return
            gains = {sid: novelty_gain(sid, awareness, ref_readers) for sid in targets}
            cols[f"{prefix}40"].append(ndcg_at_k(picks, gains, limit))
            new_g = {sid: g for sid, g in gains.items() if not is_affinity(sid)}
            cols[f"{prefix}_new40"].append(ndcg_at_k(picks, new_g, limit) if new_g else math.nan)
            era = {False: {}, True: {}}
            for sid, g in gains.items():
                si = series_info.get(sid, {})
                if (pf := is_post_cutoff_release(si.get("published_start_date"), si.get("year"), t_cut)) is not None:
                    era[pf][sid] = g
            cols[f"{prefix}40_pre"].append(ndcg_at_k(picks, era[False], limit) if era[False] else math.nan)
            cols[f"{prefix}40_post"].append(ndcg_at_k(picks, era[True], limit) if era[True] else math.nan)
            if include_a_extras:
                cols["startn20"].append(ndcg_at_k(picks, gains, min(20, limit)))
                hits = [sid for sid in picks[:limit] if sid in gains]
                cols["aff_hit_a"].append(sum(1 for sid in hits if is_affinity(sid)) / len(hits) if hits else math.nan)

        out_a: list[int] = r["outcome_a"]
        score_outcome(out_a, "startn", True)
        out_a_ret = r["outcome_a_retained"] if r.get("outcome_a_retained") is not None else out_a
        cols["startn_ret40"].append(
            ndcg_at_k(picks, {sid: novelty_gain(sid, awareness, ref_readers) for sid in out_a_ret}, limit)
            if len(out_a_ret) >= min_targets else math.nan
        )
        score_outcome(r["outcome_b"], "completen", False)

        page = picks[:page_size]
        top_pages.append(page)
        cols["shortage"].append(1.0 if len(picks) < limit else 0.0)
        if not page:
            for k in ("passed", "passed_exp", "house", "dropped"):
                cols[k].append(0.0)
            continue
        all_listed, all_dropped = set(r["all_listed"]), set(r["all_dropped"])
        exposed_types = {t for t, c in seed_types.items() if c >= max(2, int(math.ceil(len(affinity_seeds) * 0.10)))}
        hh = [sid for sid in page if awareness.get(sid, 0.0) >= household_share]
        cols["house"].append(len(hh) / len(page))
        cols["passed"].append(sum(1 for sid in hh if sid not in all_listed) / len(page))
        cols["passed_exp"].append(sum(1 for sid in hh if sid not in all_listed and sid in index_meta and index_meta[sid]["type_id"] in exposed_types) / len(page))
        cols["dropped"].append(sum(1 for sid in page if sid in all_dropped) / len(page))

    freq, others = Counter(sid for page in top_pages for sid in page), len(top_pages) - 1
    overlaps = [sum((freq[sid] - 1) / others for sid in page) / len(page) if page and others > 0 else 0.0 for page in top_pages]
    n_fin = lambda key: sum(1 for v in cols[key] if math.isfinite(v))
    means = {out_k: mean_finite(cols[col_k]) for out_k, col_k in _MEAN_KEYS} | {"overlap": mean_finite(overlaps)}
    return {
        "n_readers": len(subset_indices),
        "n_a": n_fin("startn40"), "n_a_ret": n_fin("startn_ret40"), "n_b": n_fin("completen40"),
        "n_a_pre": n_fin("startn40_pre"), "n_a_post": n_fin("startn40_post"),
        "n_b_pre": n_fin("completen40_pre"), "n_b_post": n_fin("completen40_post"),
        "future_leaks": future_leaks, "owned_leaks": owned_leaks,
        "impossible_targets": impossible_targets, "undated_catalog_picks": undated_catalog_picks,
        "means": means, "columns": cols,
    }


def _print_grade_report(cohort: dict[str, Any], report: dict[str, Any], variant_names: list[str], subsets: list[tuple[str, list[int]]], baseline: str, reps: int) -> None:
    fn = lambda v: "-" if not math.isfinite(v) else f"{v:.3f}"
    fp = lambda v: "-" if not math.isfinite(v) else f"{v * 100:.1f}%"

    print(f"WAVE 0b RETROSPECTIVE TEMPORAL BENCHMARK ({cohort['mode']}, cutoff={cohort['cutoff']}, end={cohort['end']}, reserve={cohort['reserveSpec']})")
    for name in variant_names:
        pr = report["provenance"][name]
        print(
            f"  provenance[{name}]: fold={pr['foldUsers']} reserve={pr['reserveSpec']} legacy={pr['legacyUnreservedArtifacts']} "
            f"commonUnchecked={pr['commonUnchecked']} parity={pr['appParity']} split={pr['split']} limit={pr['limit']} page={pr['pageSize']}"
        )
    print("Note: retrospective ordering test; models trained on undated lists from other readers carry\n      mild global-future co-occurrence for post-cutoff releases (stratified below).\n")

    att = cohort["attrition"]
    for title, key, order in (
        ("list size", "by_list_size", ("<50", "50-149", "150-399", "400+")),
        ("dominant format", "by_format", ("manga", "manhwa", "manhua", "mixed", "other")),
        ("date completeness", "by_date_completeness", ("<50%", "50-79%", ">=80%")),
    ):
        print(f"Attrition by {title}:\n  {'bucket':<12}{'ok':>6}{'pre>=15':>8}{'days>=8':>8}{'bulk<50':>8}{'clean50A':>9}{'clean50B':>9}{'clean30A':>9}{'unfiltA':>8}")
        for k in order:
            if k in att[key]:
                g = att[key][k]
                print(
                    f"  {k:<12}{g.get('fetched_ok',0):>6}{g.get('pre_seeds_ok',0):>8}{g.get('distinct_days_ok',0):>8}{g.get('bulk_lt_50',0):>8}"
                    f"{g.get('outcome_a_clean50',0):>9}{g.get('outcome_b_clean50',0):>9}{g.get('outcome_a_clean30',0):>9}{g.get('outcome_a_unfiltered',0):>8}"
                )
        print()

    for sub_name, _ in subsets:
        sb = report["subsets"][sub_name]
        fv = sb["variants"][variant_names[0]]
        print(
            f"=== Cohort: {sub_name} (readers={fv['n_readers']}, Outcome A n={fv['n_a']}, retained n={fv['n_a_ret']}, Outcome B n={fv['n_b']}) ===\n"
            f"{'variant':<16}{'startN40':>9}{'startRet':>9}{'startN20':>9}{'startNew':>9}{'compN40':>9}{'compNew':>9}{'passed':>8}{'passExp':>8}{'house':>8}{'overlap':>8}{'affHitA':>8}\n"
            + "-" * 110
        )
        for name in variant_names:
            vb = sb["variants"][name]
            m = vb["means"]
            leak = f"  [LEAK: future={vb['future_leaks']}, owned={vb['owned_leaks']}, impossible_targets={vb['impossible_targets']}]" if (vb["future_leaks"] or vb["owned_leaks"] or vb["impossible_targets"]) else ""
            print(
                f"{name:<16}{fn(m['startN@40']):>9}{fn(m['startN_ret@40']):>9}{fn(m['startN@20']):>9}{fn(m['startN_new@40']):>9}"
                f"{fn(m['completeN@40']):>9}{fn(m['completeN_new@40']):>9}{fp(m['passed']):>8}{fp(m['passed_exp']):>8}{fp(m['house']):>8}{fp(m['overlap']):>8}{fp(m['aff_hit_A']):>8}{leak}"
            )
        print(f"  Catalog era stratification (pre_cutoff_catalog vs post_cutoff_releases, A pre n={fv['n_a_pre']}/post n={fv['n_a_post']}, B pre n={fv['n_b_pre']}/post n={fv['n_b_post']}):")
        for name in variant_names:
            m = sb["variants"][name]["means"]
            print(f"    {name:<14} startN40 pre={fn(m['startN@40_pre'])} post={fn(m['startN@40_post'])} | compN40 pre={fn(m['completeN@40_pre'])} post={fn(m['completeN@40_post'])}")
        if sb["comparisons"]:
            print(f"  Paired bootstrap 95% CIs vs {baseline} ({reps} resamples):")
            for comp_name, metrics in sb["comparisons"].items():
                parts = [f"{mk}={ci['point']:+.4f} [{ci['lb']:+.4f},{ci['ub']:+.4f}]" for mk in ("startn40", "startn_ret40", "startn_new40", "completen40", "passed_exp") if math.isfinite((ci := metrics[mk])["point"])]
                print(f"    {comp_name}: " + "; ".join(parts))
        print()


def cmd_grade(args: argparse.Namespace) -> int:
    cohort = json.loads(Path(args.cohort).resolve().read_text(encoding="utf-8"))
    readers, min_targets = cohort["readers"], int(cohort["filters"]["min_targets"])
    index_meta = load_index_meta(Path(args.index_meta).resolve())
    in_index = set(index_meta)
    _, series_info = load_dump_crossref_and_series(Path(args.dump).resolve(), in_index)
    listed_path = Path(args.listed).resolve()
    awareness, ref_readers = load_awareness(listed_path)

    grade_digests = {
        "indexIdDigest": compute_index_id_digest(in_index),
        "indexMetaDigest": compute_index_meta_digest(index_meta),
        "dumpSeriesDigest": compute_dump_series_digest(series_info),
    }
    listed_sha256 = sha256_file(listed_path)
    if any(not cohort.get(k) for k in (*grade_digests, "requestsJsonlSha256", "evalFold")):
        return _err("cohort.json is missing required catalogue/fold/request provenance digests (regenerate via prepare)")
    for label, key in (("--index-meta ID", "indexIdDigest"), ("--index-meta content", "indexMetaDigest"), ("--dump series", "dumpSeriesDigest")):
        if grade_digests[key] != cohort[key]:
            return _err(f"{label} digest {grade_digests[key][:12]} does not match cohort {cohort[key][:12]}")

    listed_sc_path = Path(f"{listed_path}.json")
    if not listed_sc_path.exists():
        return _err(f"missing awareness provenance sidecar {listed_sc_path} (regenerate next-listed.tsv)")
    listed_sc = json.loads(listed_sc_path.read_text(encoding="utf-8"))
    for sc_k, expected in (("listedSha256", listed_sha256), ("reserveSpec", cohort.get("reserveSpec")), ("foldUsers", cohort["evalFold"]), ("indexIdDigest", cohort["indexIdDigest"])):
        if listed_sc.get(sc_k) != expected:
            return _err(f"next-listed.tsv {sc_k} does not match cohort")

    cohort_eval_fold = cohort["evalFold"]
    eval_fold_idx = str(int(str(cohort_eval_fold).split("/")[0]))
    expected_user_ids = [r.get("user_id") for r in readers]
    if any(not isinstance(u, int) for u in expected_user_ids):
        return _err("cohort.json readers are missing integer user_id bindings")
    variant_names = [v.strip() for v in args.variants.split(",") if v.strip()]
    if not variant_names:
        return _err("--variants requires at least one variant name")

    picks_dir = Path(args.picks_dir).resolve()
    loaded: dict[str, tuple[list[list[int]], dict[str, Any]]] = {}
    digests, parities = set(), set()
    expected_sc = (
        ("requestsJsonlSha256", cohort["requestsJsonlSha256"]), ("indexIdDigest", cohort["indexIdDigest"]),
        ("indexMetaDigest", cohort["indexMetaDigest"]), ("dumpSeriesDigest", cohort["dumpSeriesDigest"]),
        ("readerIds", expected_user_ids), ("reserveSpec", cohort.get("reserveSpec")), ("foldUsers", cohort_eval_fold),
    )
    for name in variant_names:
        pages, sc = load_picks_tsv(picks_dir / f"picks-{name}-library.tsv", readers)
        if not isinstance(req_digest := sc.get("requestDigest"), str) or not req_digest.strip():
            return _err(f"variant '{name}' sidecar is missing requestDigest")
        digests.add(req_digest)
        for field, expected in expected_sc:
            if sc.get(field) != expected:
                return _err(f"variant '{name}' {field} does not match cohort")
        if sc.get("commonUnchecked"):
            return _err(f"variant '{name}' was scored with --common-unchecked; refusing leaky page-share table")
        if isinstance(art_folds := sc.get("artifactFolds"), dict):
            for ch in ("taste", "feel", "ease", "coread"):
                val = str(art_folds.get(ch, "off")).strip()
                if val not in ("off", "absent", "") and (val == "all" or eval_fold_idx in {p.strip() for p in val.split(",")}):
                    return _err(f"variant '{name}' channel '{ch}' trained on folds '{val}', which leaks eval fold {cohort_eval_fold}")
        if int(sc.get("limit") or 0) < args.limit:
            return _err(f"variant '{name}' sidecar limit {sc.get('limit')} < grading limit {args.limit}")
        if int(sc.get("pageSize") or 0) != args.page_size:
            return _err(f"variant '{name}' sidecar pageSize {sc.get('pageSize')} != grading page-size {args.page_size}")
        parities.add(bool(sc.get("appParity")))
        loaded[name] = (pages, sc)

    if len(digests) != 1:
        return _err(f"variants have mismatched requestDigest values: {sorted(digests)}")
    if len(parities) != 1:
        return _err("variants disagree on appParity provenance")

    subsets = [
        ("primary_lt50", [i for i, r in enumerate(readers) if r["single_day_share"] < 0.50]),
        ("strict_lt30", [i for i, r in enumerate(readers) if r["single_day_share"] < 0.30]),
        ("unfiltered", list(range(len(readers)))),
    ]
    report: dict[str, Any] = {
        **{k: cohort.get(k) for k in ("protocol", "mode", "cutoff", "end", "reserveSpec", "evalFold",
                                       "requestsJsonlSha256", "indexIdDigest", "indexMetaDigest",
                                       "dumpSeriesDigest", "distinctCutoffs", "distinctEnds", "hygieneSummary", "attrition")},
        "listedSha256": listed_sha256, "listedProvenance": listed_sc,
        "ref_readers": ref_readers, "household_share": args.household,
        "provenance": {name: {k: sc.get(k) for k in _PROV_FIELDS} for name, (_, sc) in loaded.items()},
        "subsets": {},
    }

    leak_failure = False
    for sub_name, sub_indices in subsets:
        sub_res, raw_cols = {}, {}
        for name in variant_names:
            ev = evaluate_variant_on_subset(
                readers, loaded[name][0], sub_indices, index_meta, series_info, awareness,
                ref_readers, args.household, args.limit, args.page_size, min_targets,
            )
            leak_failure = leak_failure or bool(ev["future_leaks"] or ev["owned_leaks"] or ev["impossible_targets"])
            raw_cols[name] = ev.pop("columns")
            sub_res[name] = ev
        comparisons = {
            f"{name}_vs_{args.baseline}": {m: paired_bootstrap_ci(raw_cols[name][m], raw_cols[args.baseline][m], reps=args.reps, seed=20261217) for m in _CI_METRICS}
            for name in variant_names if args.baseline in raw_cols and name != args.baseline
        }
        report["subsets"][sub_name] = {"variants": sub_res, "comparisons": comparisons}

    _print_grade_report(cohort, report, variant_names, subsets, args.baseline, args.reps)
    if args.out_json:
        out_p = Path(args.out_json).resolve()
        out_p.parent.mkdir(parents=True, exist_ok=True)
        out_p.write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(f"wrote report JSON: {out_p}")
    return _err("temporal hygiene failure (future_leaks, owned_leaks, or impossible_targets > 0)") if leak_failure else 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Wave 0b retrospective temporal evaluation harness.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_prep = sub.add_parser("prepare", help="Prepare temporal cohort, attrition report, and requests.jsonl.")
    for f in ("--temporal-db", "--dump", "--index-meta", "--out-dir"):
        p_prep.add_argument(f, required=True)
    p_prep.add_argument("--mode", choices=("global", "reader80"), default="global")
    for f, d in (("--cutoff", "2025-01-01"), ("--end", "2025-12-31"), ("--exclude-reserve", up.DEFAULT_RESERVE_SPEC)):
        p_prep.add_argument(f, default=d)
    for f, d in (("--min-pre-seeds", 15), ("--min-distinct-days", 8), ("--min-targets", 3), ("--max-seeds", 300)):
        p_prep.add_argument(f, type=int, default=d)
    p_prep.add_argument("--exclude-readers-from", action="append", default=[])

    p_grade = sub.add_parser("grade", help="Grade temporal picks from eval-reco-labels.cs.")
    for f in ("--cohort", "--picks-dir", "--variants", "--index-meta", "--dump", "--listed"):
        p_grade.add_argument(f, required=True)
    p_grade.add_argument("--baseline", default="shipped")
    p_grade.add_argument("--household", type=float, default=0.10)
    for f, d in (("--limit", 40), ("--page-size", 20), ("--reps", 2000)):
        p_grade.add_argument(f, type=int, default=d)
    p_grade.add_argument("--out-json", default=None)

    args = ap.parse_args(argv)
    return cmd_prepare(args) if args.cmd == "prepare" else cmd_grade(args)


if __name__ == "__main__":
    sys.exit(main())
