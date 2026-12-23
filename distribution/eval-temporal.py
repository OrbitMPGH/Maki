"""Wave 0b retrospective time-ordered evaluation harness.

Subcommands:
  prepare  Build a temporal cohort, attrition report, and requests.jsonl from
           .artifacts/coread-temporal-eval.db for eval-reco-labels.cs.
  grade    Grade picks-<variant>-library.tsv produced by eval-reco-labels.cs on
           Outcome A (dated starts), Outcome B (dated completions), discovery-only
           metrics, format-exposure-matched passed_exp, catalog era stratification,
           and bulk-day sensitivity.

Explicitly labelled as a retrospective ordering test (see
distribution/history/v11-wave0b-temporal-design.md), not a causal next-read simulator.
"""

from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from datetime import date, datetime, timedelta, timezone
import hashlib
import json
import math
import random
import sqlite3
import sys
from pathlib import Path
from typing import Any

import numpy as np

import user_partition as up

POSITIVE_SHELF_STATUSES = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED"}
START_ELIGIBLE_STATUSES = POSITIVE_SHELF_STATUSES | {"DROPPED"}
CENSOR_UNDATED_STATUSES = {"COMPLETED", "CURRENT", "REPEATING", "PAUSED", "DROPPED"}
COMPLETION_STATUSES = {"COMPLETED", "REPEATING"}
UNKNOWN_INT = -1


def parse_ymd(y: int | None, m: int | None, d: int | None, max_date: date | None = None) -> date | None:
    if y is None or m is None or d is None:
        return None
    if not (1900 <= y <= 2100 and 1 <= m <= 12 and 1 <= d <= 31):
        return None
    try:
        parsed = date(int(y), int(m), int(d))
    except ValueError:
        return None
    if max_date is not None and parsed > max_date:
        return None
    return parsed


def _ascii_digits(s: str) -> bool:
    return bool(s) and s.isascii() and s.isdigit()


def parse_iso_date(raw: str | None) -> date | None:
    if not raw:
        return None
    s = raw.strip()
    if len(s) >= 10 and s[4] == "-" and s[7] == "-":
        ys, ms, ds = s[0:4], s[5:7], s[8:10]
        if not (_ascii_digits(ys) and _ascii_digits(ms) and _ascii_digits(ds)):
            return None
        try:
            parsed = date(int(ys), int(ms), int(ds))
            return parsed if 1900 <= parsed.year <= 2100 else None
        except ValueError:
            return None
    if len(s) == 7 and s[4] == "-":
        ys, ms = s[0:4], s[5:7]
        if not (_ascii_digits(ys) and _ascii_digits(ms)):
            return None
        try:
            y, m = int(ys), int(ms)
            return date(y, m, 1) if 1900 <= y <= 2100 else None
        except ValueError:
            return None
    if len(s) == 4 and _ascii_digits(s):
        y = int(s)
        if 1900 <= y <= 2100:
            return date(y, 1, 1)
    return None


def effective_publish_date(pub_start: str | None, year: int | None) -> date | None:
    d = parse_iso_date(pub_start)
    if d is not None:
        return d
    if isinstance(year, int) and 1900 <= year <= 2100:
        return date(year, 1, 1)
    return None


def is_post_cutoff_release(pub_start: str | None, year: int | None, cutoff: date) -> bool | None:
    """Classify a title as post_cutoff_releases (True), pre_cutoff_catalog (False), or unknown/ambiguous (None)."""
    raw = pub_start.strip() if isinstance(pub_start, str) else ""
    d = parse_iso_date(raw) if raw else None
    if d is not None and len(raw) >= 10:
        return d >= cutoff
    if d is not None and len(raw) == 7:
        if (d.year, d.month) > (cutoff.year, cutoff.month):
            return True
        if (d.year, d.month) < (cutoff.year, cutoff.month):
            return False
        return True if cutoff.day == 1 else None
    # Year-only precision (bare YYYY in published_start_date or fallback year column)
    y: int | None = d.year if d is not None else (year if isinstance(year, int) and 1900 <= year <= 2100 else None)
    if y is None:
        return None
    if y > cutoff.year:
        return True
    if y < cutoff.year:
        return False
    # Same calendar year: unambiguous only when cutoff is Jan 1 of that year
    if cutoff.month == 1 and cutoff.day == 1:
        return True
    return None


def compute_index_id_digest(in_index: set[int]) -> str:
    payload = "".join(f"{sid}\n" for sid in sorted(in_index)).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()


def compute_index_meta_digest(index_meta: dict[int, dict[str, Any]]) -> str:
    lines: list[str] = []
    for sid in sorted(index_meta.keys()):
        m = index_meta[sid]
        authors = ",".join(str(a) for a in m["authors"])
        artists = ",".join(str(a) for a in m["artists"])
        lines.append(f"{sid}\t{m['franchise']}\t{m['type_id']}\t{authors}\t{artists}\t{m['popularity']}\n")
    return hashlib.sha256("".join(lines).encode("utf-8")).hexdigest()


def compute_dump_series_digest(series_info: dict[int, dict[str, Any]]) -> str:
    lines: list[str] = []
    for sid in sorted(series_info.keys()):
        si = series_info[sid]
        eff = effective_publish_date(si.get("published_start_date"), si.get("year"))
        if eff is not None:
            lines.append(f"{sid}\t{eff.isoformat()}\n")
    return hashlib.sha256("".join(lines).encode("utf-8")).hexdigest()


def sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load_index_meta(path: Path) -> dict[int, dict[str, Any]]:
    meta: dict[int, dict[str, Any]] = {}
    with path.open("r", encoding="utf-8") as fh:
        header = fh.readline()
        if not header.startswith("id\t"):
            raise ValueError(f"unexpected index meta header in {path}: {header!r}")
        for line in fh:
            line = line.rstrip("\r\n")
            if not line:
                continue
            parts = line.split("\t")
            sid = int(parts[0])
            franchise = int(parts[1])
            type_id = int(parts[2])
            authors = [int(x) for x in parts[3].split(",") if x] if len(parts) > 3 and parts[3] else []
            artists = [int(x) for x in parts[4].split(",") if x] if len(parts) > 4 and parts[4] else []
            pop = int(parts[5]) if len(parts) > 5 and parts[5] else UNKNOWN_INT
            meta[sid] = {
                "franchise": franchise,
                "type_id": type_id,
                "authors": authors,
                "artists": artists,
                "popularity": pop,
            }
    return meta


def load_dump_crossref_and_series(
    dump_path: Path, in_index: set[int]
) -> tuple[dict[int, int], dict[int, dict[str, Any]]]:
    """Load AniList->MangaBaka cross-ref (matching Seeds.CrossReference) and series metadata."""
    uri = f"file:{dump_path.resolve().as_posix()}?mode=ro"
    con = sqlite3.connect(uri, uri=True)
    crossref: dict[int, int] = {}
    series_info: dict[int, dict[str, Any]] = {}
    try:
        for al_id, mb_id in con.execute(
            """
            SELECT source_anilist_id, id
            FROM series
            WHERE state = 'active' AND type != 'novel' AND source_anilist_id IS NOT NULL
            ORDER BY COALESCE(popularity_global_current, 2147483647)
            """
        ):
            al = int(al_id)
            if al not in crossref:
                crossref[al] = int(mb_id)

        for sid, stype, year, pub_start in con.execute(
            "SELECT id, type, year, published_start_date FROM series WHERE state = 'active' AND type != 'novel'"
        ):
            sid_i = int(sid)
            if sid_i not in in_index:
                continue
            series_info[sid_i] = {
                "type": (stype or "other").strip().lower(),
                "year": int(year) if year is not None else None,
                "published_start_date": pub_start,
            }
    finally:
        con.close()
    return crossref, series_info


def dominant_format(series_ids: list[int], series_info: dict[int, dict[str, Any]]) -> str:
    counts: Counter[str] = Counter()
    for sid in series_ids:
        t = series_info.get(sid, {}).get("type", "other")
        if t in ("manga", "manhwa", "manhua"):
            counts[t] += 1
        else:
            counts["other"] += 1
    if not counts:
        return "other"
    top_fmt, top_cnt = counts.most_common(1)[0]
    total = sum(counts.values())
    if top_cnt / total < 0.5:
        return "mixed"
    return top_fmt


def list_size_bucket(n: int) -> str:
    if n < 50:
        return "<50"
    if n < 150:
        return "50-149"
    if n < 400:
        return "150-399"
    return "400+"


def completeness_bucket(ratio: float) -> str:
    if ratio < 0.50:
        return "<50%"
    if ratio < 0.80:
        return "50-79%"
    return ">=80%"


def top_share_days(
    dates: dict[int, list[date]], min_share: float, half_life: float = 180.0, min_seeds: int = 15,
) -> list[date]:
    """Days after which one title holds at least `min_share` of a reader's read weight, by the app's shelf
    rule: a title halves for every `half_life` days between its last read and the reader's newest one."""
    events: dict[date, list[int]] = defaultdict(list)
    for row, days in enumerate(dates.values()):
        for d in days:
            events[d].append(row)
    last = np.full(len(dates), -np.inf)
    found = []
    for d in sorted(events):
        last[events[d]] = d.toordinal()
        weights = np.exp2((last - d.toordinal()) / half_life)
        if np.isfinite(last).sum() >= min_seeds and weights.max() >= min_share * weights.sum():
            found.append(d)
    return found


def split_reader_temporal(
    entries: list[dict[str, Any]],
    mode: str,
    global_cutoff: date | None,
    global_end: date | None,
    max_seeds: int = 300,
    series_info: dict[int, dict[str, Any]] | None = None,
    snapshot_date: date | None = None,
    min_top_share: float = 0.20,
    min_seeds: int = 15,
    window_days: int = 365,
    min_targets: int = 3,
    pick: str = "",
) -> dict[str, Any]:
    """Partition one reader's resolved in-index entries into pre-cutoff seeds, censored excludes,
    Outcome A (all eligible dated starts), Outcome A retained (non-dropped dated starts), and
    Outcome B (post-cutoff dated completions of titles not started before T_cut).

    Guarantees:
      - Reading events strictly after snapshot_date are rejected before splitting.
      - Same-day entries form an atomic date block (never split across pre/post).
      - Every entry with pre-cutoff read evidence (startedAt < T_cut or completedAt < T_cut),
        regardless of current status (including DROPPED and dated PLANNING), is excluded.
      - Undated COMPLETED/CURRENT/REPEATING/PAUSED/DROPPED entries are censored from targets
        and placed in exclude so pre-existing reads cannot score as false discoveries.
      - Contradictory catalog entries whose effective publication date > T_end are excluded
        from seeds and targets before cohort qualification and IDCG scoring.
      - Titles started before T_cut and completed after T_cut stay in pre-cutoff seeds/exclude
        and are counted in known_continuations rather than scored as false discoveries.

    Mode `returning` cuts on a day when one title holds at least `min_top_share` of the read weight,
    which is mostly the first read after a long pause. Of the days with `min_targets` new starts in the
    `window_days` after, one is drawn by `pick`, whatever those starts are.
    """
    # Deduplicate by series_id (two AniList entries mapping to one MangaBaka series),
    # preserving all reading-date evidence across aliases so an earlier DROPPED/read alias
    # can never be erased by a later COMPLETED alias.
    by_sid: dict[int, dict[str, Any]] = {}
    all_dates_by_sid: dict[int, list[date]] = defaultdict(list)
    pos_dates_by_sid: dict[int, list[date]] = defaultdict(list)
    status_rank = {"COMPLETED": 6, "REPEATING": 5, "CURRENT": 4, "PAUSED": 3, "DROPPED": 2, "PLANNING": 1}
    future_events_rejected = 0
    for raw_e in entries:
        sa = raw_e["started"]
        ca = raw_e["completed"]
        if snapshot_date is not None:
            if sa is not None and sa > snapshot_date:
                sa = None
                future_events_rejected += 1
            if ca is not None and ca > snapshot_date:
                ca = None
                future_events_rejected += 1
        e = {
            "series_id": raw_e["series_id"],
            "status": raw_e["status"],
            "score": raw_e["score"],
            "started": sa,
            "completed": ca,
        }
        sid = e["series_id"]
        for d in (sa, ca):
            if d is not None:
                all_dates_by_sid[sid].append(d)
                if e["status"] in POSITIVE_SHELF_STATUSES:
                    pos_dates_by_sid[sid].append(d)
        prev = by_sid.get(sid)
        e_dates = (1 if e["started"] else 0) + (1 if e["completed"] else 0)
        if prev is None:
            by_sid[sid] = e
        else:
            p_dates = (1 if prev["started"] else 0) + (1 if prev["completed"] else 0)
            if (status_rank.get(e["status"], 0), e_dates, e["score"]) > (
                status_rank.get(prev["status"], 0),
                p_dates,
                prev["score"],
            ):
                by_sid[sid] = e

    dedup = list(by_sid.values())
    all_listed = sorted(by_sid.keys())
    all_dropped = sorted(e["series_id"] for e in dedup if e["status"] == "DROPPED")

    read_entries = [e for e in dedup if e["status"] in ("COMPLETED", "CURRENT", "REPEATING")]
    dated_read = sum(1 for e in read_entries if e["started"] is not None or e["completed"] is not None)
    date_completeness = (dated_read / len(read_entries)) if read_entries else 0.0

    no_split = {
        "valid_split": False,
        "list_size": len(dedup),
        "all_listed": all_listed,
        "date_completeness": date_completeness,
        "pre_seed_count": 0,
        "distinct_days": 0,
        "single_day_share": 1.0,
        "future_events_rejected": future_events_rejected,
        "contradictory_pub_seeds": 0,
        "contradictory_pub_targets": 0,
        "pre_cutoff_other_censored": 0,
        "outcome_a": [],
        "outcome_a_retained": [],
        "outcome_b": [],
    }

    # Determine reader's (cutoff, end_date)
    if mode == "global":
        assert global_cutoff is not None and global_end is not None
        t_cut = global_cutoff
        t_end = global_end
    elif mode == "reader80":
        # Group dated positive-shelf entries by earliest valid date into atomic day blocks
        day_blocks: dict[date, list[dict[str, Any]]] = defaultdict(list)
        all_eligible_dates: list[date] = []
        for e in dedup:
            sid = e["series_id"]
            if e["status"] in START_ELIGIBLE_STATUSES:
                all_eligible_dates.extend(all_dates_by_sid.get(sid, []))
            if e["status"] not in POSITIVE_SHELF_STATUSES:
                continue
            ds = pos_dates_by_sid.get(sid, [])
            if ds:
                day_blocks[min(ds)].append(e)
        ordered_days = sorted(day_blocks.keys())
        if len(ordered_days) < 2:
            return no_split
        total_dated = sum(len(day_blocks[d]) for d in ordered_days)
        target_pre = int(round(total_dated * 0.80))
        cum = 0
        split_idx = 0
        for idx, d in enumerate(ordered_days[:-1]):
            cum += len(day_blocks[d])
            split_idx = idx
            if cum >= target_pre:
                break
        last_pre_day = ordered_days[split_idx]
        t_cut = last_pre_day + timedelta(days=1)
        # Observation end is the reader's latest valid read/start/completion event (<= snapshot_date),
        # so later DROPPED starts or completions are not truncated by positive-start day blocks.
        t_end = max(all_eligible_dates) if all_eligible_dates else ordered_days[-1]
    elif mode == "returning":
        starts = [
            min(all_dates_by_sid[e["series_id"]]) for e in dedup
            if e["status"] in START_ELIGIBLE_STATUSES and e["started"] is not None
        ]
        window = timedelta(days=window_days)
        days = [
            d for d in top_share_days(pos_dates_by_sid, min_top_share, min_seeds=min_seeds)
            if sum(d < x <= d + window for x in starts) >= min_targets
        ]
        if not days:
            return no_split
        last_pre_day = random.Random(f"returning:{pick}").choice(days)
        t_cut = last_pre_day + timedelta(days=1)
        t_end = min(last_pre_day + window, max(d for ds in all_dates_by_sid.values() for d in ds))
    else:
        raise ValueError(f"unsupported temporal split mode: {mode}")

    def is_published_by_end(sid: int) -> bool:
        if series_info is None:
            return True
        si = series_info.get(sid)
        if si is None:
            return True
        eff = effective_publish_date(si.get("published_start_date"), si.get("year"))
        return eff is None or eff <= t_end

    pre_seeds: list[tuple[date, int]] = []  # (event_date, series_id)
    pre_seed_ids: set[int] = set()
    last_read: dict[int, date] = {}
    pre_seed_days: Counter[date] = Counter()
    exclude_ids: set[int] = set()
    undated_censored = 0
    pre_cutoff_other_censored = 0
    known_continuations = 0
    contradictory_pub_seeds = 0
    contradictory_pub_targets = 0

    for e in dedup:
        sid = e["series_id"]
        st = e["status"]
        sa: date | None = e["started"]
        ca: date | None = e["completed"]

        any_pre_dates = [d for d in all_dates_by_sid.get(sid, []) if d < t_cut]
        pos_pre_dates = [d for d in pos_dates_by_sid.get(sid, []) if d < t_cut]
        if any_pre_dates:
            if st in POSITIVE_SHELF_STATUSES and pos_pre_dates:
                if not is_published_by_end(sid):
                    contradictory_pub_seeds += 1
                    exclude_ids.add(sid)
                else:
                    ev = min(pos_pre_dates)
                    pre_seeds.append((ev, sid))
                    pre_seed_ids.add(sid)
                    last_read[sid] = max(pos_pre_dates)
                    pre_seed_days[ev] += 1
                    if st in COMPLETION_STATUSES and ca is not None and t_cut <= ca <= t_end:
                        known_continuations += 1
            else:
                # Exclude any title with pre-cutoff reading evidence regardless of current status
                # (including DROPPED, pre-cutoff dated PLANNING, or duplicate pre-cutoff aliases).
                exclude_ids.add(sid)
                pre_cutoff_other_censored += 1
        else:
            # No pre-cutoff date: censor undated existing non-planning reads from candidates & targets
            if st in CENSOR_UNDATED_STATUSES and sa is None and ca is None:
                exclude_ids.add(sid)
                undated_censored += 1

    exclude_ids.update(pre_seed_ids)

    # Post-cutoff DROPPED titles remain uncensored so Outcome A (all starts) is unbiased by
    # survivorship and `dropped` / Outcome A retained track post-start retention separately.
    last_seed_date = max((d for d, _ in pre_seeds), default=None)

    outcome_a: list[int] = []
    outcome_a_retained: list[int] = []
    outcome_b: list[int] = []
    for e in dedup:
        sid = e["series_id"]
        st = e["status"]
        if sid in exclude_ids:
            continue
        sa = e["started"]
        ca = e["completed"]

        pub_ok = is_published_by_end(sid)
        is_a = (
            st in START_ELIGIBLE_STATUSES
            and sa is not None
            and t_cut <= sa <= t_end
            and (last_seed_date is None or sa > last_seed_date)
        )
        is_b = (
            st in COMPLETION_STATUSES
            and ca is not None
            and t_cut <= ca <= t_end
            and (last_seed_date is None or ca > last_seed_date)
            and (sa is None or sa >= t_cut)
        )
        if (is_a or is_b) and not pub_ok:
            contradictory_pub_targets += 1
            continue

        if is_a:
            outcome_a.append(sid)
            if st in POSITIVE_SHELF_STATUSES:
                outcome_a_retained.append(sid)
        if is_b:
            outcome_b.append(sid)

    # Keep up to max_seeds most recent pre-cutoff seeds (stable tie-break by series_id).
    # Retain full pre_seed_ids separately for discovery-only affinity classification.
    pre_seeds.sort(key=lambda x: (x[0], x[1]), reverse=True)
    kept_seeds = pre_seeds[:max_seeds]
    seed_ids = [sid for _, sid in kept_seeds]

    distinct_days = len(pre_seed_days)
    single_day_share = (max(pre_seed_days.values()) / len(pre_seeds)) if pre_seeds else 1.0

    return {
        "valid_split": True,
        "t_cut": t_cut.isoformat(),
        "t_end": t_end.isoformat(),
        "list_size": len(dedup),
        "date_completeness": date_completeness,
        "pre_seed_count": len(pre_seeds),
        "kept_seed_count": len(seed_ids),
        "distinct_days": distinct_days,
        "single_day_share": single_day_share,
        "undated_censored": undated_censored,
        "pre_cutoff_other_censored": pre_cutoff_other_censored,
        "known_continuations": known_continuations,
        "future_events_rejected": future_events_rejected,
        "contradictory_pub_seeds": contradictory_pub_seeds,
        "contradictory_pub_targets": contradictory_pub_targets,
        "seeds": seed_ids,
        "seed_dates": {str(sid): last_read[sid].isoformat() for sid in seed_ids},
        "all_pre_seeds": sorted(pre_seed_ids),
        "exclude": sorted(exclude_ids),
        "outcome_a": sorted(set(outcome_a)),
        "outcome_a_retained": sorted(set(outcome_a_retained)),
        "outcome_b": sorted(set(outcome_b)),
        "all_listed": all_listed,
        "all_dropped": all_dropped,
    }


def _bump_attrition(bucket: dict[str, int], stage: str) -> None:
    bucket[stage] = bucket.get(stage, 0) + 1


def cmd_prepare(args: argparse.Namespace) -> int:
    temporal_db = Path(args.temporal_db).resolve()
    dump_path = Path(args.dump).resolve()
    index_meta_path = Path(args.index_meta).resolve()
    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    norm_reserve = up.normalize_reserve_spec(args.exclude_reserve)
    parsed_reserve = up.parse_reserve_spec(norm_reserve)
    if parsed_reserve is None:
        print("error: --exclude-reserve must specify an active reserve spec", file=sys.stderr)
        return 2

    global_cutoff = parse_iso_date(args.cutoff) if args.mode == "global" else None
    global_end = parse_iso_date(args.end) if args.mode == "global" else None
    if args.mode == "global" and (global_cutoff is None or global_end is None or global_end < global_cutoff):
        print("error: invalid --cutoff / --end dates for global mode", file=sys.stderr)
        return 2

    index_meta = load_index_meta(index_meta_path)
    in_index = set(index_meta.keys())
    crossref, series_info = load_dump_crossref_and_series(dump_path, in_index)
    index_id_digest = compute_index_id_digest(in_index)
    index_meta_digest = compute_index_meta_digest(index_meta)
    dump_series_digest = compute_dump_series_digest(series_info)

    uri = f"file:{temporal_db.as_posix()}?mode=ro"
    con = sqlite3.connect(uri, uri=True)
    try:
        db_meta = dict(con.execute("SELECT key, value FROM meta").fetchall())
        if db_meta.get("purpose") != "wave0b-temporal-eval" or db_meta.get("trainingFold") != "eval-only":
            print(
                f"error: temporal DB {temporal_db} has unexpected meta purpose='{db_meta.get('purpose')}' "
                f"trainingFold='{db_meta.get('trainingFold')}'",
                file=sys.stderr,
            )
            return 2
        if db_meta.get("reserveSpec") != norm_reserve:
            print(
                f"error: temporal DB reserveSpec '{db_meta.get('reserveSpec')}' does not match '{norm_reserve}'",
                file=sys.stderr,
            )
            return 2
        eval_fold = db_meta.get("evalFold", "")
        fold_parts = eval_fold.split("/")
        if len(fold_parts) != 2 or not fold_parts[0].isdigit() or not fold_parts[1].isdigit():
            print(f"error: temporal DB has missing or invalid evalFold '{eval_fold}'", file=sys.stderr)
            return 2
        eval_fold_idx, eval_fold_cnt = int(fold_parts[0]), int(fold_parts[1])
        if eval_fold_cnt < 2 or not 0 <= eval_fold_idx < eval_fold_cnt:
            print(f"error: temporal DB has out-of-range evalFold '{eval_fold}'", file=sys.stderr)
            return 2

        default_snap = parse_iso_date(db_meta.get("updatedAt"))
        ok_rows = con.execute(
            "SELECT user_id, fetched_at FROM user_state WHERE fetch_status = 'ok' ORDER BY user_id"
        ).fetchall()
        ok_users = [int(r[0]) for r in ok_rows]
        snap_by_user: dict[int, date | None] = {}
        for uid_raw, fetched_at in ok_rows:
            sd = parse_iso_date(str(fetched_at) if fetched_at else None) or default_snap
            snap_by_user[int(uid_raw)] = sd

        # Fail closed on any reserved reader or wrong-fold reader
        reserved_found = sum(1 for u in ok_users if up.is_reserved(u, parsed_reserve))
        if reserved_found > 0:
            print(
                f"error: temporal DB contains {reserved_found} reserved users under '{norm_reserve}'",
                file=sys.stderr,
            )
            return 2
        wrong_fold = sum(1 for u in ok_users if up.user_fold(u, eval_fold_cnt) != eval_fold_idx)
        if wrong_fold > 0:
            print(
                f"error: temporal DB contains {wrong_fold} users outside evalFold '{eval_fold}'",
                file=sys.stderr,
            )
            return 2

        entries_by_user: dict[int, list[dict[str, Any]]] = defaultdict(list)
        for row in con.execute(
            """
            SELECT user_id, media_id, status, score,
                   started_y, started_m, started_d,
                   completed_y, completed_m, completed_d
            FROM user_entry
            ORDER BY user_id
            """
        ):
            uid, media_id, status, score, sy, sm, sd, cy, cm, cd = row
            sid = crossref.get(int(media_id))
            if sid is None or sid not in in_index:
                continue
            entries_by_user[int(uid)].append(
                {
                    "series_id": sid,
                    "status": str(status),
                    "score": int(score or 0),
                    "started": parse_ymd(sy, sm, sd),
                    "completed": parse_ymd(cy, cm, cd),
                }
            )
    finally:
        con.close()

    excluded_external: set[int] = set()
    for p_str in args.exclude_readers_from or []:
        p = Path(p_str).resolve()
        doc = json.loads(p.read_text(encoding="utf-8"))
        for rid in doc.get("readerIds") or []:
            if isinstance(rid, int):
                excluded_external.add(rid)

    attrition_overall: dict[str, int] = {}
    attrition_by_size: dict[str, dict[str, int]] = defaultdict(dict)
    attrition_by_format: dict[str, dict[str, int]] = defaultdict(dict)
    attrition_by_comp: dict[str, dict[str, int]] = defaultdict(dict)

    cohort_readers: list[dict[str, Any]] = []
    jsonl_lines: list[str] = []
    excluded_overlap_count = 0
    total_future_events_rejected = 0
    total_contradictory_seeds = 0
    total_contradictory_targets = 0
    total_pre_cutoff_other_censored = 0
    total_known_continuations = 0

    for uid in ok_users:
        if uid in excluded_external:
            excluded_overlap_count += 1
            continue
        entries = entries_by_user.get(uid, [])
        snap_date = snap_by_user.get(uid)
        split = split_reader_temporal(
            entries,
            mode=args.mode,
            global_cutoff=global_cutoff,
            global_end=global_end,
            max_seeds=args.max_seeds,
            series_info=series_info,
            snapshot_date=snap_date,
            min_top_share=args.min_top_share,
            min_seeds=args.min_pre_seeds,
            window_days=args.window_days,
            min_targets=args.min_targets,
            pick=f"{args.draw}:{uid}",
        )
        total_future_events_rejected += split.get("future_events_rejected", 0)
        total_contradictory_seeds += split.get("contradictory_pub_seeds", 0)
        total_contradictory_targets += split.get("contradictory_pub_targets", 0)
        total_pre_cutoff_other_censored += split.get("pre_cutoff_other_censored", 0)
        total_known_continuations += split.get("known_continuations", 0)

        sz_b = list_size_bucket(split["list_size"])
        fmt_b = dominant_format(split.get("all_listed") or [], series_info)
        comp_b = completeness_bucket(split["date_completeness"])

        def bump(stage: str) -> None:
            _bump_attrition(attrition_overall, stage)
            _bump_attrition(attrition_by_size[sz_b], stage)
            _bump_attrition(attrition_by_format[fmt_b], stage)
            _bump_attrition(attrition_by_comp[comp_b], stage)

        bump("fetched_ok")
        if not split["valid_split"]:
            continue
        if snap_date is not None and parse_iso_date(split["t_end"]) is not None and parse_iso_date(split["t_end"]) > snap_date:
            bump("t_end_after_snapshot")
            continue
        if split["pre_seed_count"] >= args.min_pre_seeds:
            bump("pre_seeds_ok")
        else:
            continue
        if split["distinct_days"] >= args.min_distinct_days:
            bump("distinct_days_ok")
        else:
            continue

        has_a = len(split["outcome_a"]) >= args.min_targets
        has_b = len(split["outcome_b"]) >= args.min_targets
        if split["single_day_share"] < 0.50:
            bump("bulk_lt_50")
        if split["single_day_share"] < 0.30:
            bump("bulk_lt_30")
        if has_a:
            bump("outcome_a_unfiltered")
            if split["single_day_share"] < 0.50:
                bump("outcome_a_clean50")
            if split["single_day_share"] < 0.30:
                bump("outcome_a_clean30")
        if has_b:
            bump("outcome_b_unfiltered")
            if split["single_day_share"] < 0.50:
                bump("outcome_b_clean50")
            if split["single_day_share"] < 0.30:
                bump("outcome_b_clean30")

        if not (has_a or has_b):
            continue

        # In global mode, cap max_publish_date to t_end; in reader80 mode, cap to reader's t_end
        max_pub = split["t_end"]
        pos_union = sorted(set(split["outcome_a"]) | set(split["outcome_b"]))
        jsonl_lines.append(
            json.dumps(
                {
                    "user": uid,
                    "seeds": split["seeds"],
                    "seed_dates": split["seed_dates"],
                    "cutoff": split["t_cut"],
                    "exclude": split["exclude"],
                    "positives": pos_union,
                    "max_publish_date": max_pub,
                },
                separators=(",", ":"),
            )
        )
        cohort_readers.append(
            {
                "row_idx": len(cohort_readers),
                "user_id": uid,
                "cluster": f"u{uid}",
                "t_cut": split["t_cut"],
                "t_end": split["t_end"],
                "list_size": split["list_size"],
                "dominant_format": dominant_format(split["all_pre_seeds"], series_info),
                "date_completeness": round(split["date_completeness"], 4),
                "pre_seed_count": split["pre_seed_count"],
                "distinct_days": split["distinct_days"],
                "single_day_share": split["single_day_share"],
                "undated_censored": split["undated_censored"],
                "pre_cutoff_other_censored": split["pre_cutoff_other_censored"],
                "known_continuations": split["known_continuations"],
                "contradictory_pub_seeds": split["contradictory_pub_seeds"],
                "contradictory_pub_targets": split["contradictory_pub_targets"],
                "seeds": split["seeds"],
                "all_pre_seeds": split["all_pre_seeds"],
                "exclude": split["exclude"],
                "outcome_a": split["outcome_a"],
                "outcome_a_retained": split["outcome_a_retained"],
                "outcome_b": split["outcome_b"],
                "all_listed": split["all_listed"],
                "all_dropped": split["all_dropped"],
            }
        )

    requests_path = out_dir / "requests.jsonl"
    requests_path.write_text("\n".join(jsonl_lines) + ("\n" if jsonl_lines else ""), encoding="utf-8")
    requests_sha256 = sha256_file(requests_path)

    cohort_doc = {
        "protocol": "wave0b-retrospective-ordering-test",
        "mode": args.mode,
        "cutoff": args.cutoff if args.mode == "global" else None,
        "end": args.end if args.mode == "global" else None,
        "reserveSpec": norm_reserve,
        "evalFold": eval_fold,
        "excludedExternalReaders": excluded_overlap_count,
        "requestsJsonlSha256": requests_sha256,
        "datedSplitSpec": up.DATED_DEV_SPEC,
        "indexCount": len(in_index),
        "indexIdDigest": index_id_digest,
        "indexMetaDigest": index_meta_digest,
        "dumpSeriesDigest": dump_series_digest,
        "distinctCutoffs": len({r["t_cut"] for r in cohort_readers}),
        "distinctEnds": len({r["t_end"] for r in cohort_readers}),
        "hygieneSummary": {
            "futureEventsRejected": total_future_events_rejected,
            "contradictoryPubSeeds": total_contradictory_seeds,
            "contradictoryPubTargets": total_contradictory_targets,
            "preCutoffOtherCensored": total_pre_cutoff_other_censored,
            "knownContinuations": total_known_continuations,
        },
        "sourceMeta": db_meta,
        "filters": {
            "min_pre_seeds": args.min_pre_seeds,
            "min_distinct_days": args.min_distinct_days,
            "min_targets": args.min_targets,
            "max_seeds": args.max_seeds,
            **({"min_top_share": args.min_top_share, "window_days": args.window_days, "draw": args.draw} if args.mode == "returning" else {}),
        },
        "attrition": {
            "overall": attrition_overall,
            "by_list_size": dict(attrition_by_size),
            "by_format": dict(attrition_by_format),
            "by_date_completeness": dict(attrition_by_comp),
        },
        "readers": cohort_readers,
    }
    cohort_path = out_dir / "cohort.json"
    cohort_path.write_text(json.dumps(cohort_doc, separators=(",", ":")), encoding="utf-8")

    print(
        f"prepared : {len(cohort_readers)} temporal evaluation readers ({args.mode}, "
        f"excluded_external_overlap={excluded_overlap_count})"
    )
    print(
        f"  overall attrition: ok={attrition_overall.get('fetched_ok', 0)} "
        f"-> pre>=15: {attrition_overall.get('pre_seeds_ok', 0)} "
        f"-> days>=8: {attrition_overall.get('distinct_days_ok', 0)} "
        f"-> bulk<50%: {attrition_overall.get('bulk_lt_50', 0)} "
        f"-> clean50 A={attrition_overall.get('outcome_a_clean50', 0)} "
        f"B={attrition_overall.get('outcome_b_clean50', 0)} "
        f"(unfiltered A={attrition_overall.get('outcome_a_unfiltered', 0)}, "
        f"B={attrition_overall.get('outcome_b_unfiltered', 0)})"
    )
    print(f"  wrote    : {requests_path}")
    print(f"  wrote    : {cohort_path}")
    return 0


def released_by(cutoff: date) -> date:
    """The last release date the app could show at the cutoff. The day itself is left out, like in
    `is_post_cutoff_release`: a title known only by its year is dated 1 January, the global cutoff."""
    return cutoff - timedelta(days=1)


def cmd_released(args: argparse.Namespace) -> int:
    """A prepared cohort as the app would see it: titles released from the cutoff on are neither
    candidates nor targets. Seeds and readers stay, except readers left with too few targets.

    In the reader80 cohort a title known only by the year of a mid-year cutoff counts as released."""
    src, out_dir = Path(args.cohort_dir).resolve(), Path(args.out_dir).resolve()
    cohort = json.loads((src / "cohort.json").read_text(encoding="utf-8"))
    requests_sha = sha256_file(src / "requests.jsonl")
    if out_dir == src or cohort.get("releasedFrom") or requests_sha != cohort["requestsJsonlSha256"]:
        print("error: --cohort-dir must be an unchanged `prepare` folder, other than --out-dir", file=sys.stderr)
        return 2
    requests = [json.loads(line) for line in (src / "requests.jsonl").read_text(encoding="utf-8").splitlines()]
    _, series_info = load_dump_crossref_and_series(Path(args.dump), set(load_index_meta(Path(args.index_meta))))
    if compute_dump_series_digest(series_info) != cohort["dumpSeriesDigest"]:
        print("error: --dump does not match the cohort", file=sys.stderr)
        return 2

    def released(ids: list[int], last: date) -> list[int]:
        dates = {i: series_info.get(i) or {} for i in ids}
        dates = {i: effective_publish_date(s.get("published_start_date"), s.get("year")) for i, s in dates.items()}
        return [i for i in ids if dates[i] is None or dates[i] <= last]

    starts = kept = 0
    readers, lines = [], []
    for reader, request in zip(cohort["readers"], requests, strict=True):
        cutoff = parse_iso_date(reader["t_cut"])
        assert cutoff is not None and request["user"] == reader["user_id"]
        last = released_by(cutoff)
        outcomes = {k: released(reader[k], last) for k in ("outcome_a", "outcome_a_retained", "outcome_b")}
        if max(len(outcomes["outcome_a"]), len(outcomes["outcome_b"])) < cohort["filters"]["min_targets"]:
            continue
        starts += len(reader["outcome_a"])
        kept += len(outcomes["outcome_a"])
        readers.append(reader | outcomes | {"row_idx": len(readers), "max_publish_date": last.isoformat()})
        lines.append(json.dumps(request | {
            "positives": sorted({*outcomes["outcome_a"], *outcomes["outcome_b"]}),
            "max_publish_date": last.isoformat(),
        }, separators=(",", ":")))

    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "requests.jsonl").write_text("".join(f"{line}\n" for line in lines), encoding="utf-8")
    cohort |= {
        "readers": readers,
        "releasedFrom": requests_sha,
        "requestsJsonlSha256": sha256_file(out_dir / "requests.jsonl"),
    }
    (out_dir / "cohort.json").write_text(json.dumps(cohort, separators=(",", ":")), encoding="utf-8")
    print(f"released : {len(readers)} of {len(requests)} readers, {kept} of their {starts} starts, in {out_dir}")
    return 0


def known_states(entries: list[dict[str, Any]], cutoff: date, early_chapters: int = 5) -> dict[str, list[int]]:
    """What a reader's list says about drops and rereads on the cutoff day.

    An entry holds its latest state only, so it counts when nothing changed on it from the cutoff on. A title
    on two entries counts by the ones known, and is no drop when another of those says it was read. Scores
    under 10 of 100 are no score, as in the app."""
    rows: dict[int, list[dict[str, Any]]] = defaultdict(list)
    for e in entries:
        rows[e["series_id"]].append(e)
    midnight = datetime(cutoff.year, cutoff.month, cutoff.day, tzinfo=timezone.utc).timestamp()
    out: dict[str, list[int]] = {"low_scored": [], "early_drops": [], "drops": [], "rereads": []}
    scores: dict[int, int] = {}
    for sid, all_rows in rows.items():
        known = [e for e in all_rows if 0 < e["updated"] < midnight]
        if any(e["repeat"] > 0 or e["status"] == "REPEATING" for e in known):
            out["rereads"].append(sid)
        if not known or any(e["status"] in POSITIVE_SHELF_STATUSES for e in known):
            continue
        dropped = [e for e in known if e["status"] == "DROPPED"]
        if not dropped:
            continue
        score = max(e["score"] for e in dropped)
        if 10 <= score <= 40:
            out["low_scored"].append(sid)
            scores[sid] = score
        elif score < 10:
            out["drops"].append(sid)
            if max(e["progress"] for e in dropped) <= early_chapters:
                out["early_drops"].append(sid)
    return {k: sorted(v) for k, v in out.items()} | {"low_scores": {str(k): scores[k] for k in sorted(scores)}}


def cmd_states(args: argparse.Namespace) -> int:
    """A prepared cohort whose requests also say which titles were dropped or reread before the cutoff."""
    src, out_dir = Path(args.cohort_dir).resolve(), Path(args.out_dir).resolve()
    cohort = json.loads((src / "cohort.json").read_text(encoding="utf-8"))
    if out_dir == src or cohort.get("statesFrom") or sha256_file(src / "requests.jsonl") != cohort["requestsJsonlSha256"]:
        print("error: --cohort-dir must be an unchanged cohort folder without states, other than --out-dir", file=sys.stderr)
        return 2
    in_index = set(load_index_meta(Path(args.index_meta)))
    crossref, series_info = load_dump_crossref_and_series(Path(args.dump), in_index)
    if compute_dump_series_digest(series_info) != cohort["dumpSeriesDigest"]:
        print("error: --dump does not match the cohort", file=sys.stderr)
        return 2
    con = sqlite3.connect(f"file:{Path(args.temporal_db).resolve().as_posix()}?mode=ro", uri=True)
    lines, totals = [], Counter()
    try:
        for line in (src / "requests.jsonl").read_text(encoding="utf-8").splitlines():
            request = json.loads(line)
            entries = [
                {"series_id": crossref[int(m)], "status": st, "score": int(sc or 0), "progress": int(p or 0),
                 "repeat": int(rp or 0), "updated": int(up_at or 0)}
                for m, st, sc, p, rp, up_at in con.execute(
                    "SELECT media_id, status, score, progress, repeat, updated_at FROM user_entry WHERE user_id = ?",
                    (request["user"],))
                if crossref.get(int(m)) in in_index
            ]
            if not entries:
                print("error: --temporal-db has no list for a reader of this cohort", file=sys.stderr)
                return 2
            states = known_states(entries, date.fromisoformat(request["cutoff"]))
            seeds = set(request["seeds"])
            states["rereads"] = [i for i in states["rereads"] if i in seeds]
            for k in ("low_scored", "early_drops", "drops"):
                states[k] = [i for i in states[k] if i not in seeds]
            states["low_scores"] = {k: v for k, v in states["low_scores"].items() if int(k) not in seeds}
            for k, v in states.items():
                totals[k] += len(v) > 0
            lines.append(json.dumps(request | states, separators=(",", ":")))
    finally:
        con.close()
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "requests.jsonl").write_text("".join(f"{line}\n" for line in lines), encoding="utf-8")
    cohort |= {"statesFrom": cohort["requestsJsonlSha256"], "requestsJsonlSha256": sha256_file(out_dir / "requests.jsonl")}
    (out_dir / "cohort.json").write_text(json.dumps(cohort, separators=(",", ":")), encoding="utf-8")
    print(f"states   : {len(lines)} readers, with at least one: {dict(totals)}, in {out_dir}")
    return 0


def load_awareness(path: Path) -> tuple[dict[int, float], int]:
    awareness: dict[int, float] = {}
    ref_est = 0
    with path.open("r", encoding="utf-8") as fh:
        header = fh.readline()
        if not header.startswith("id\t"):
            raise ValueError(f"unexpected next-listed header in {path}: {header!r}")
        for line in fh:
            parts = line.rstrip("\r\n").split("\t")
            if len(parts) < 3:
                continue
            sid = int(parts[0])
            share = float(parts[1])
            cnt = int(parts[2])
            awareness[sid] = share
            if share > 0 and cnt > 0 and ref_est == 0:
                ref_est = max(2, int(round(cnt / share)))
    return awareness, max(2, ref_est)


def novelty_gain(sid: int, awareness: dict[int, float], ref_readers: int) -> float:
    p = max(awareness.get(sid, 0.0), 1.0 / float(ref_readers))
    return math.log(1.0 / p) / math.log(float(ref_readers))


def ndcg_at_k(ranked_ids: list[int], gains: dict[int, float], k: int) -> float:
    if not gains:
        return math.nan
    dcg = 0.0
    for idx, sid in enumerate(ranked_ids[:k]):
        g = gains.get(sid)
        if g is not None and g > 0.0:
            dcg += g / math.log2(idx + 2)
    ideal_vals = sorted(gains.values(), reverse=True)[:k]
    ideal = sum(g / math.log2(idx + 2) for idx, g in enumerate(ideal_vals))
    return (dcg / ideal) if ideal > 0.0 else 0.0


def load_picks_tsv(
    path: Path,
    readers: list[dict[str, Any]],
) -> tuple[list[list[int]], dict[str, Any]]:
    sidecar_path = path.with_suffix(".json")
    if not sidecar_path.exists():
        raise FileNotFoundError(f"missing picks sidecar: {sidecar_path}")
    sidecar = json.loads(sidecar_path.read_text(encoding="utf-8"))
    expected_tsv_sha = sidecar.get("picksTsvSha256")
    if not isinstance(expected_tsv_sha, str) or not expected_tsv_sha.strip():
        raise ValueError(f"picks sidecar {sidecar_path} is missing picksTsvSha256")
    actual_tsv_sha = sha256_file(path)
    if actual_tsv_sha != expected_tsv_sha:
        raise ValueError(
            f"picks TSV {path} SHA-256 '{actual_tsv_sha[:12]}' does not match sidecar '{expected_tsv_sha[:12]}'"
        )

    pages: list[list[int]] = []
    with path.open("r", encoding="utf-8") as fh:
        for expected_idx, raw_line in enumerate(fh):
            line = raw_line.rstrip("\r\n")
            if not line:
                continue
            cells = line.split(";")
            if len(cells) < 4:
                raise ValueError(
                    f"{path} row {expected_idx}: expected at least 4 ';'-separated columns, got {len(cells)}"
                )
            row_idx = int(cells[0])
            if row_idx != expected_idx:
                raise ValueError(
                    f"picks row index mismatch in {path}: expected {expected_idx}, got {row_idx}"
                )
            if expected_idx >= len(readers):
                raise ValueError(f"{path} has more rows than cohort ({len(readers)})")
            picks = [int(x) for x in cells[1].split(",") if x] if cells[1] else []
            # Verify serialized positives and seeds match the cohort row
            r = readers[expected_idx]
            got_pos = sorted(int(x) for x in cells[2].split(",") if x)
            exp_pos = sorted(set(r["outcome_a"]) | set(r["outcome_b"]))
            if got_pos != exp_pos:
                raise ValueError(f"{path} row {expected_idx}: positives mismatch against cohort")
            got_seeds = [int(x) for x in cells[3].split(",") if x]
            if got_seeds != list(r["seeds"]):
                raise ValueError(f"{path} row {expected_idx}: seeds mismatch against cohort")
            pages.append(picks)
    if len(pages) != len(readers):
        raise ValueError(f"{path} has {len(pages)} rows, expected {len(readers)}")
    return pages, sidecar


def mean_finite(vals: list[float]) -> float:
    f = [v for v in vals if math.isfinite(v)]
    return (sum(f) / len(f)) if f else math.nan


def paired_bootstrap_ci(
    cand: list[float],
    base: list[float],
    reps: int = 2000,
    seed: int = 20261217,
) -> dict[str, Any]:
    diffs = [c - b for c, b in zip(cand, base) if math.isfinite(c) and math.isfinite(b)]
    n = len(diffs)
    if n < 2:
        return {"n": n, "point": math.nan, "lb": math.nan, "ub": math.nan}
    point = sum(diffs) / n
    rng = random.Random(seed)
    draws: list[float] = []
    for _ in range(reps):
        s = 0.0
        for _ in range(n):
            s += diffs[rng.randrange(n)]
        draws.append(s / n)
    draws.sort()
    lo_idx = int(0.025 * (reps - 1))
    hi_idx = int(0.975 * (reps - 1))
    return {"n": n, "point": point, "lb": draws[lo_idx], "ub": draws[hi_idx]}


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
    cols: dict[str, list[float]] = {
        "startn40": [],
        "startn_ret40": [],
        "startn20": [],
        "startn10": [],
        "start_hit10": [],
        "startn_new40": [],
        "startn40_pre": [],
        "startn40_post": [],
        "aff_hit_a": [],
        "completen40": [],
        "completen_new40": [],
        "completen40_pre": [],
        "completen40_post": [],
        "passed": [],
        "passed_exp": [],
        "house": [],
        "dropped": [],
        "shortage": [],
    }
    top_pages: list[list[int]] = []
    future_leaks = 0
    owned_leaks = 0
    impossible_targets = 0
    undated_catalog_picks = 0

    for idx in subset_indices:
        r = readers[idx]
        picks = pages[idx]
        t_cut = parse_iso_date(r["t_cut"])
        t_end = parse_iso_date(r["t_end"])
        assert t_cut is not None and t_end is not None
        published_by = parse_iso_date(r.get("max_publish_date")) or t_end
        seeds = r["seeds"]
        affinity_seeds = r.get("all_pre_seeds") or seeds
        exclude_set = set(r.get("exclude") or seeds)

        for sid in picks[:limit]:
            if sid in exclude_set:
                owned_leaks += 1
            si = series_info.get(sid)
            if si is None:
                undated_catalog_picks += 1
            else:
                eff = effective_publish_date(si.get("published_start_date"), si.get("year"))
                if eff is None:
                    undated_catalog_picks += 1
                elif eff > published_by:
                    future_leaks += 1

        seed_franchises: set[int] = set()
        seed_creators: set[int] = set()
        seed_types: Counter[int] = Counter()
        for sid in affinity_seeds:
            m = index_meta.get(sid)
            if not m:
                continue
            if m["franchise"] != UNKNOWN_INT:
                seed_franchises.add(m["franchise"])
            seed_creators.update(m["authors"])
            seed_creators.update(m["artists"])
            seed_types[m["type_id"]] += 1

        def is_affinity(sid: int) -> bool:
            m = index_meta.get(sid)
            if not m:
                return False
            if m["franchise"] != UNKNOWN_INT and m["franchise"] in seed_franchises:
                return True
            if any(a in seed_creators for a in m["authors"]):
                return True
            if any(a in seed_creators for a in m["artists"]):
                return True
            return False

        # Verify no target the page could not hold slipped into the IDCG denominator
        for t_sid in set(r["outcome_a"]) | set(r.get("outcome_a_retained") or []) | set(r["outcome_b"]):
            si = series_info.get(t_sid)
            if si is not None:
                eff = effective_publish_date(si.get("published_start_date"), si.get("year"))
                if eff is not None and eff > published_by:
                    impossible_targets += 1

        # Outcome A (all eligible dated starts, primary discovery signal)
        out_a: list[int] = r["outcome_a"]
        if len(out_a) >= min_targets:
            gains_a = {sid: novelty_gain(sid, awareness, ref_readers) for sid in out_a}
            cols["startn40"].append(ndcg_at_k(picks, gains_a, limit))
            cols["startn20"].append(ndcg_at_k(picks, gains_a, min(20, limit)))
            cols["startn10"].append(ndcg_at_k(picks, gains_a, min(10, limit)))
            cols["start_hit10"].append(1.0 if any(sid in gains_a for sid in picks[:10]) else 0.0)
            new_a = {sid: g for sid, g in gains_a.items() if not is_affinity(sid)}
            cols["startn_new40"].append(ndcg_at_k(picks, new_a, limit) if new_a else math.nan)

            pre_a = {}
            post_a = {}
            for sid, g in gains_a.items():
                si = series_info.get(sid, {})
                post_flag = is_post_cutoff_release(si.get("published_start_date"), si.get("year"), t_cut)
                if post_flag is False:
                    pre_a[sid] = g
                elif post_flag is True:
                    post_a[sid] = g
            cols["startn40_pre"].append(ndcg_at_k(picks, pre_a, limit) if pre_a else math.nan)
            cols["startn40_post"].append(ndcg_at_k(picks, post_a, limit) if post_a else math.nan)

            hits_a = [sid for sid in picks[:limit] if sid in gains_a]
            cols["aff_hit_a"].append(
                (sum(1 for sid in hits_a if is_affinity(sid)) / len(hits_a)) if hits_a else math.nan
            )
        else:
            for k in ("startn40", "startn20", "startn10", "start_hit10", "startn_new40", "startn40_pre", "startn40_post", "aff_hit_a"):
                cols[k].append(math.nan)

        # Outcome A retained (non-dropped dated starts, secondary survivorship-conditioned view)
        out_a_ret: list[int] = r.get("outcome_a_retained") if r.get("outcome_a_retained") is not None else out_a
        if len(out_a_ret) >= min_targets:
            gains_a_ret = {sid: novelty_gain(sid, awareness, ref_readers) for sid in out_a_ret}
            cols["startn_ret40"].append(ndcg_at_k(picks, gains_a_ret, limit))
        else:
            cols["startn_ret40"].append(math.nan)

        # Outcome B
        out_b: list[int] = r["outcome_b"]
        if len(out_b) >= min_targets:
            gains_b = {sid: novelty_gain(sid, awareness, ref_readers) for sid in out_b}
            cols["completen40"].append(ndcg_at_k(picks, gains_b, limit))
            new_b = {sid: g for sid, g in gains_b.items() if not is_affinity(sid)}
            cols["completen_new40"].append(ndcg_at_k(picks, new_b, limit) if new_b else math.nan)

            pre_b = {}
            post_b = {}
            for sid, g in gains_b.items():
                si = series_info.get(sid, {})
                post_flag = is_post_cutoff_release(si.get("published_start_date"), si.get("year"), t_cut)
                if post_flag is False:
                    pre_b[sid] = g
                elif post_flag is True:
                    post_b[sid] = g
            cols["completen40_pre"].append(ndcg_at_k(picks, pre_b, limit) if pre_b else math.nan)
            cols["completen40_post"].append(ndcg_at_k(picks, post_b, limit) if post_b else math.nan)
        else:
            for k in ("completen40", "completen_new40", "completen40_pre", "completen40_post"):
                cols[k].append(math.nan)

        # Top-page metrics
        page = picks[:page_size]
        top_pages.append(page)
        cols["shortage"].append(1.0 if len(picks) < limit else 0.0)
        if not page:
            for k in ("passed", "passed_exp", "house", "dropped"):
                cols[k].append(0.0)
            continue

        all_listed = set(r["all_listed"])
        all_dropped = set(r["all_dropped"])
        min_type_seeds = max(2, int(math.ceil(len(affinity_seeds) * 0.10)))
        exposed_types = {t for t, c in seed_types.items() if c >= min_type_seeds}

        hh = [sid for sid in page if awareness.get(sid, 0.0) >= household_share]
        cols["house"].append(len(hh) / len(page))
        cols["passed"].append(sum(1 for sid in hh if sid not in all_listed) / len(page))
        cols["passed_exp"].append(
            sum(
                1
                for sid in hh
                if sid not in all_listed
                and sid in index_meta
                and index_meta[sid]["type_id"] in exposed_types
            )
            / len(page)
        )
        cols["dropped"].append(sum(1 for sid in page if sid in all_dropped) / len(page))

    # Cross-reader overlap (exact NextScorer.Finish formula)
    freq: Counter[int] = Counter()
    for page in top_pages:
        for sid in page:
            freq[sid] += 1
    others = len(top_pages) - 1
    overlaps: list[float] = []
    for page in top_pages:
        if not page or others <= 0:
            overlaps.append(0.0)
        else:
            overlaps.append(sum((freq[sid] - 1) / others for sid in page) / len(page))

    n_a = sum(1 for v in cols["startn40"] if math.isfinite(v))
    n_a_ret = sum(1 for v in cols["startn_ret40"] if math.isfinite(v))
    n_b = sum(1 for v in cols["completen40"] if math.isfinite(v))
    n_a_pre = sum(1 for v in cols["startn40_pre"] if math.isfinite(v))
    n_a_post = sum(1 for v in cols["startn40_post"] if math.isfinite(v))
    n_b_pre = sum(1 for v in cols["completen40_pre"] if math.isfinite(v))
    n_b_post = sum(1 for v in cols["completen40_post"] if math.isfinite(v))

    return {
        "n_readers": len(subset_indices),
        "n_a": n_a,
        "n_a_ret": n_a_ret,
        "n_b": n_b,
        "n_a_pre": n_a_pre,
        "n_a_post": n_a_post,
        "n_b_pre": n_b_pre,
        "n_b_post": n_b_post,
        "future_leaks": future_leaks,
        "owned_leaks": owned_leaks,
        "impossible_targets": impossible_targets,
        "undated_catalog_picks": undated_catalog_picks,
        "means": {
            "startN@40": mean_finite(cols["startn40"]),
            "startN_ret@40": mean_finite(cols["startn_ret40"]),
            "startN@20": mean_finite(cols["startn20"]),
            "startN@10": mean_finite(cols["startn10"]),
            "start_hit@10": mean_finite(cols["start_hit10"]),
            "startN_new@40": mean_finite(cols["startn_new40"]),
            "startN@40_pre": mean_finite(cols["startn40_pre"]),
            "startN@40_post": mean_finite(cols["startn40_post"]),
            "aff_hit_A": mean_finite(cols["aff_hit_a"]),
            "completeN@40": mean_finite(cols["completen40"]),
            "completeN_new@40": mean_finite(cols["completen_new40"]),
            "completeN@40_pre": mean_finite(cols["completen40_pre"]),
            "completeN@40_post": mean_finite(cols["completen40_post"]),
            "passed": mean_finite(cols["passed"]),
            "passed_exp": mean_finite(cols["passed_exp"]),
            "house": mean_finite(cols["house"]),
            "dropped": mean_finite(cols["dropped"]),
            "overlap": mean_finite(overlaps),
            "shortage": mean_finite(cols["shortage"]),
        },
        "columns": cols,
    }


class GradeError(Exception):
    """Inputs that cannot be graded together. The message says which check failed."""


def append_look(path: Path, row: dict[str, Any]) -> list[dict[str, Any]]:
    """Log one look at the dated confirm readers and return the rows that were there before it."""
    path.parent.mkdir(parents=True, exist_ok=True)
    text = path.read_text(encoding="utf-8") if path.exists() else ""
    with path.open("a", encoding="utf-8") as fh:
        fh.write(json.dumps({"at": datetime.now(timezone.utc).isoformat(timespec="seconds"), **row}) + "\n")
    return [json.loads(line) for line in text.splitlines() if line.strip()]


class Catalogue:
    """The index, dump and awareness list a grade reads, with their digests."""

    def __init__(self, index_meta: str | Path, dump: str | Path, listed: str | Path) -> None:
        self.listed_path = Path(listed).resolve()
        self.index_meta = load_index_meta(Path(index_meta).resolve())
        in_index = set(self.index_meta.keys())
        _, self.series_info = load_dump_crossref_and_series(Path(dump).resolve(), in_index)
        self.awareness, self.ref_readers = load_awareness(self.listed_path)
        self.index_digest = compute_index_id_digest(in_index)
        self.index_meta_digest = compute_index_meta_digest(self.index_meta)
        self.dump_digest = compute_dump_series_digest(self.series_info)
        self.listed_sha256 = sha256_file(self.listed_path)


def load_graded_pages(
    cohort_path: str | Path,
    picks_dir: str | Path,
    variant_names: list[str],
    cat: Catalogue,
    limit: int = 40,
    page_size: int = 20,
) -> tuple[dict[str, Any], dict[str, Any], dict[str, tuple[list[list[int]], dict[str, Any]]]]:
    """The cohort, the awareness sidecar and each variant's pages, once every provenance check passed."""
    cohort_path = Path(cohort_path).resolve()
    cohort = json.loads(cohort_path.read_text(encoding="utf-8"))
    readers = cohort["readers"]
    cohort_index_digest = cohort.get("indexIdDigest")
    cohort_index_meta_digest = cohort.get("indexMetaDigest")
    cohort_dump_digest = cohort.get("dumpSeriesDigest")
    cohort_req_sha = cohort.get("requestsJsonlSha256")
    cohort_eval_fold = cohort.get("evalFold")
    if (
        not cohort_index_digest
        or not cohort_index_meta_digest
        or not cohort_dump_digest
        or not cohort_req_sha
        or not cohort_eval_fold
    ):
        raise GradeError(
            "cohort.json is missing required catalogue/fold/request provenance digests (regenerate via prepare)",
        )
    if cat.index_digest != cohort_index_digest:
        raise GradeError(
            f"--index-meta ID digest {cat.index_digest[:12]} does not match cohort {cohort_index_digest[:12]}",
        )
    if cat.index_meta_digest != cohort_index_meta_digest:
        raise GradeError(
            f"--index-meta content digest {cat.index_meta_digest[:12]} does not match cohort {cohort_index_meta_digest[:12]}",
        )
    if cat.dump_digest != cohort_dump_digest:
        raise GradeError(
            f"--dump series digest {cat.dump_digest[:12]} does not match cohort {cohort_dump_digest[:12]}",
        )

    listed_sidecar_path = Path(str(cat.listed_path) + ".json")
    if not listed_sidecar_path.exists():
        raise GradeError(
            f"missing awareness provenance sidecar {listed_sidecar_path} (regenerate next-listed.tsv)",
        )
    listed_sidecar = json.loads(listed_sidecar_path.read_text(encoding="utf-8"))
    if listed_sidecar.get("listedSha256") != cat.listed_sha256:
        raise GradeError("next-listed.tsv SHA-256 does not match its provenance sidecar")
    if listed_sidecar.get("reserveSpec") != cohort.get("reserveSpec"):
        raise GradeError(
            f"next-listed.tsv reserveSpec '{listed_sidecar.get('reserveSpec')}' does not match cohort '{cohort.get('reserveSpec')}'",
        )
    if listed_sidecar.get("foldUsers") != cohort_eval_fold:
        raise GradeError(
            f"next-listed.tsv foldUsers '{listed_sidecar.get('foldUsers')}' does not match cohort '{cohort_eval_fold}'",
        )
    if listed_sidecar.get("indexIdDigest") != cohort_index_digest:
        raise GradeError("next-listed.tsv indexIdDigest does not match cohort")

    eval_fold_idx = str(int(str(cohort_eval_fold).split("/")[0]))

    expected_user_ids = [r.get("user_id") for r in readers]
    if any(not isinstance(u, int) for u in expected_user_ids):
        raise GradeError("cohort.json readers are missing integer user_id bindings")

    picks_dir = Path(picks_dir).resolve()
    if not variant_names:
        raise GradeError("--variants requires at least one variant name")

    loaded: dict[str, tuple[list[list[int]], dict[str, Any]]] = {}
    digests: set[str] = set()
    parities: set[bool] = set()
    for name in variant_names:
        tsv = picks_dir / f"picks-{name}-library.tsv"
        pages, sidecar = load_picks_tsv(tsv, readers)

        req_digest = sidecar.get("requestDigest")
        if not isinstance(req_digest, str) or not req_digest.strip():
            raise GradeError(f"variant '{name}' sidecar is missing requestDigest")
        digests.add(req_digest)

        sc_req_sha = sidecar.get("requestsJsonlSha256")
        if sc_req_sha != cohort_req_sha:
            raise GradeError(
                f"variant '{name}' requestsJsonlSha256 '{sc_req_sha}' does not match cohort '{cohort_req_sha}'",
            )
        if sidecar.get("indexIdDigest") != cohort_index_digest:
            raise GradeError(
                f"variant '{name}' indexIdDigest does not match cohort",
            )
        if sidecar.get("indexMetaDigest") != cohort_index_meta_digest:
            raise GradeError(
                f"variant '{name}' indexMetaDigest does not match cohort",
            )
        if sidecar.get("dumpSeriesDigest") != cohort_dump_digest:
            raise GradeError(
                f"variant '{name}' dumpSeriesDigest does not match cohort",
            )
        if sidecar.get("readerIds") != expected_user_ids:
            raise GradeError(f"variant '{name}' readerIds do not match cohort order")
        if sidecar.get("reserveSpec") != cohort.get("reserveSpec"):
            raise GradeError(
                f"variant '{name}' reserveSpec '{sidecar.get('reserveSpec')}' does not match cohort '{cohort.get('reserveSpec')}'",
            )
        if sidecar.get("foldUsers") != cohort_eval_fold:
            raise GradeError(
                f"variant '{name}' foldUsers '{sidecar.get('foldUsers')}' does not match cohort evalFold '{cohort_eval_fold}'",
            )
        if sidecar.get("commonUnchecked"):
            raise GradeError(
                f"variant '{name}' was scored with --common-unchecked; refusing leaky page-share table",
            )
        art_folds = sidecar.get("artifactFolds") or {}
        if isinstance(art_folds, dict):
            for ch in ("taste", "feel", "ease", "coread", "ranker"):
                val = str(art_folds.get(ch, "off")).strip()
                if val in ("off", "absent", ""):
                    continue
                if val == "all" or eval_fold_idx in {p.strip() for p in val.split(",")}:
                    raise GradeError(
                        f"variant '{name}' channel '{ch}' trained on folds '{val}', which leaks eval fold {cohort_eval_fold}",
                    )
        if int(sidecar.get("limit") or 0) < limit:
            raise GradeError(
                f"variant '{name}' sidecar limit {sidecar.get('limit')} < grading limit {limit}",
            )
        if int(sidecar.get("pageSize") or 0) != page_size:
            raise GradeError(
                f"variant '{name}' sidecar pageSize {sidecar.get('pageSize')} != grading page-size {page_size}",
            )
        parities.add(bool(sidecar.get("appParity")))
        loaded[name] = (pages, sidecar)

    if len(digests) != 1:
        raise GradeError(f"variants have mismatched requestDigest values: {sorted(digests)}")
    if len(parities) != 1:
        raise GradeError("variants disagree on appParity provenance")

    return cohort, listed_sidecar, loaded


def cmd_grade(args: argparse.Namespace) -> int:
    variant_names = [v.strip() for v in args.variants.split(",") if v.strip()]
    if args.split == "all" and args.looks is None:
        print("error: --split all shows the confirm readers, so it needs --looks <log>", file=sys.stderr)
        return 2
    try:
        cat = Catalogue(args.index_meta, args.dump, args.listed)
        cohort, listed_sidecar, loaded = load_graded_pages(
            args.cohort, args.picks_dir, variant_names, cat, args.limit, args.page_size
        )
    except GradeError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    readers = cohort["readers"]
    graded = [i for i, r in enumerate(readers) if args.split == "all" or up.dated_split(r["user_id"]) == args.split]
    if not graded:
        print(f"error: no reader of this cohort is on the '{args.split}' side", file=sys.stderr)
        return 2
    if args.split == "all":
        append_look(Path(args.looks), {
            "tool": "eval-temporal.py grade", "mode": cohort["mode"], "variants": variant_names,
            "pages": {name: sc.get("picksTsvSha256") for name, (_, sc) in loaded.items()},
        })
    min_targets = int(cohort["filters"]["min_targets"])
    index_meta, series_info = cat.index_meta, cat.series_info
    awareness, ref_readers = cat.awareness, cat.ref_readers

    subsets = [
        ("primary_lt50", [i for i in graded if readers[i]["single_day_share"] < 0.50]),
        ("strict_lt30", [i for i in graded if readers[i]["single_day_share"] < 0.30]),
        ("unfiltered", graded),
    ]

    report: dict[str, Any] = {
        "protocol": cohort["protocol"],
        "mode": cohort["mode"],
        "datedSplit": args.split,
        "cutoff": cohort["cutoff"],
        "end": cohort["end"],
        "reserveSpec": cohort["reserveSpec"],
        "evalFold": cohort["evalFold"],
        "requestsJsonlSha256": cohort["requestsJsonlSha256"],
        "indexIdDigest": cohort["indexIdDigest"],
        "indexMetaDigest": cohort["indexMetaDigest"],
        "dumpSeriesDigest": cohort["dumpSeriesDigest"],
        "listedSha256": cat.listed_sha256,
        "listedProvenance": listed_sidecar,
        "distinctCutoffs": cohort.get("distinctCutoffs"),
        "distinctEnds": cohort.get("distinctEnds"),
        "hygieneSummary": cohort.get("hygieneSummary"),
        "ref_readers": ref_readers,
        "household_share": args.household,
        "provenance": {
            name: {
                "reserveSpec": sc.get("reserveSpec"),
                "foldUsers": sc.get("foldUsers"),
                "legacyUnreservedArtifacts": sc.get("legacyUnreservedArtifacts"),
                "commonUnchecked": sc.get("commonUnchecked"),
                "appParity": sc.get("appParity"),
                "split": sc.get("split"),
                "limit": sc.get("limit"),
                "pageSize": sc.get("pageSize"),
                "requestDigest": sc.get("requestDigest"),
                "picksTsvSha256": sc.get("picksTsvSha256"),
                "requestsJsonlSha256": sc.get("requestsJsonlSha256"),
                "indexIdDigest": sc.get("indexIdDigest"),
                "indexMetaDigest": sc.get("indexMetaDigest"),
                "dumpSeriesDigest": sc.get("dumpSeriesDigest"),
                "artifactReserves": sc.get("artifactReserves"),
                "artifactFolds": sc.get("artifactFolds"),
                "rankerPayloadSha256": sc.get("rankerPayloadSha256"),
                "seedWeighting": sc.get("seedWeighting", "equal"),
            }
            for name, (_, sc) in loaded.items()
        },
        "attrition": cohort["attrition"],
        "subsets": {},
    }

    leak_failure = False
    for sub_name, sub_indices in subsets:
        sub_res: dict[str, Any] = {}
        raw_cols: dict[str, dict[str, list[float]]] = {}
        for name in variant_names:
            pages, _ = loaded[name]
            ev = evaluate_variant_on_subset(
                readers=readers,
                pages=pages,
                subset_indices=sub_indices,
                index_meta=index_meta,
                series_info=series_info,
                awareness=awareness,
                ref_readers=ref_readers,
                household_share=args.household,
                limit=args.limit,
                page_size=args.page_size,
                min_targets=min_targets,
            )
            if ev["future_leaks"] > 0 or ev["owned_leaks"] > 0 or ev["impossible_targets"] > 0:
                leak_failure = True
            raw_cols[name] = ev.pop("columns")
            sub_res[name] = ev

        comparisons: dict[str, Any] = {}
        if args.baseline in raw_cols:
            base = raw_cols[args.baseline]
            for name in variant_names:
                if name == args.baseline:
                    continue
                cand = raw_cols[name]
                comparisons[f"{name}_vs_{args.baseline}"] = {
                    m: paired_bootstrap_ci(cand[m], base[m], reps=args.reps, seed=20261217)
                    for m in (
                        "startn40",
                        "startn_ret40",
                        "startn_new40",
                        "startn10",
                        "start_hit10",
                        "completen40",
                        "completen_new40",
                        "passed",
                        "passed_exp",
                    )
                }

        report["subsets"][sub_name] = {
            "variants": sub_res,
            "comparisons": comparisons,
        }

    def fmt_num(v: float) -> str:
        return "-" if not math.isfinite(v) else f"{v:.3f}"

    def fmt_pct(v: float) -> str:
        return "-" if not math.isfinite(v) else f"{v * 100:.1f}%"

    print(
        f"WAVE 0b RETROSPECTIVE TEMPORAL BENCHMARK ({cohort['mode']}, "
        f"cutoff={cohort['cutoff']}, end={cohort['end']}, reserve={cohort['reserveSpec']}, readers={args.split})"
    )
    for name in variant_names:
        pr = report["provenance"][name]
        print(
            f"  provenance[{name}]: fold={pr['foldUsers']} reserve={pr['reserveSpec']} "
            f"legacy={pr['legacyUnreservedArtifacts']} commonUnchecked={pr['commonUnchecked']} "
            f"parity={pr['appParity']} split={pr['split']} limit={pr['limit']} page={pr['pageSize']}"
        )
    print("Note: retrospective ordering test; models trained on undated lists from other readers carry")
    print("      mild global-future co-occurrence for post-cutoff releases (stratified below).")
    print()

    # Attrition breakdown table
    def print_attrition_group(title: str, group: dict[str, dict[str, int]], order: list[str] | None = None) -> None:
        print(f"Attrition by {title}:")
        print(f"  {'bucket':<12}{'ok':>6}{'pre>=15':>8}{'days>=8':>8}{'bulk<50':>8}{'clean50A':>9}{'clean50B':>9}{'clean30A':>9}{'unfiltA':>8}")
        keys = order if order is not None else sorted(group.keys())
        for k in keys:
            if k not in group:
                continue
            g = group[k]
            print(
                f"  {k:<12}{g.get('fetched_ok',0):>6}{g.get('pre_seeds_ok',0):>8}"
                f"{g.get('distinct_days_ok',0):>8}{g.get('bulk_lt_50',0):>8}"
                f"{g.get('outcome_a_clean50',0):>9}{g.get('outcome_b_clean50',0):>9}"
                f"{g.get('outcome_a_clean30',0):>9}{g.get('outcome_a_unfiltered',0):>8}"
            )
        print()

    att = cohort["attrition"]
    print_attrition_group("list size", att["by_list_size"], ["<50", "50-149", "150-399", "400+"])
    print_attrition_group("dominant format", att["by_format"], ["manga", "manhwa", "manhua", "mixed", "other"])
    print_attrition_group("date completeness", att["by_date_completeness"], ["<50%", "50-79%", ">=80%"])

    for sub_name, _ in subsets:
        sub_block = report["subsets"][sub_name]
        first_v = sub_block["variants"][variant_names[0]]
        print(
            f"=== Cohort: {sub_name} (readers={first_v['n_readers']}, "
            f"Outcome A n={first_v['n_a']}, retained n={first_v['n_a_ret']}, Outcome B n={first_v['n_b']}) ==="
        )
        print(
            f"{'variant':<16}{'startN40':>9}{'startRet':>9}{'startN20':>9}{'startNew':>9}"
            f"{'startN10':>9}{'hit10':>8}"
            f"{'compN40':>9}{'compNew':>9}{'passed':>8}{'passExp':>8}{'house':>8}{'overlap':>8}{'affHitA':>8}"
        )
        print("-" * 127)
        for name in variant_names:
            vb = sub_block["variants"][name]
            m = vb["means"]
            leak_note = ""
            if vb["future_leaks"] > 0 or vb["owned_leaks"] > 0 or vb["impossible_targets"] > 0:
                leak_note = (
                    f"  [LEAK: future={vb['future_leaks']}, owned={vb['owned_leaks']}, "
                    f"impossible_targets={vb['impossible_targets']}]"
                )
            print(
                f"{name:<16}{fmt_num(m['startN@40']):>9}{fmt_num(m['startN_ret@40']):>9}"
                f"{fmt_num(m['startN@20']):>9}{fmt_num(m['startN_new@40']):>9}"
                f"{fmt_num(m['startN@10']):>9}{fmt_pct(m['start_hit@10']):>8}"
                f"{fmt_num(m['completeN@40']):>9}{fmt_num(m['completeN_new@40']):>9}"
                f"{fmt_pct(m['passed']):>8}{fmt_pct(m['passed_exp']):>8}{fmt_pct(m['house']):>8}"
                f"{fmt_pct(m['overlap']):>8}{fmt_pct(m['aff_hit_A']):>8}{leak_note}"
            )
        print(
            f"  Catalog era stratification (pre_cutoff_catalog vs post_cutoff_releases, "
            f"A pre n={first_v['n_a_pre']}/post n={first_v['n_a_post']}, "
            f"B pre n={first_v['n_b_pre']}/post n={first_v['n_b_post']}):"
        )
        for name in variant_names:
            m = sub_block["variants"][name]["means"]
            print(
                f"    {name:<14} startN40 pre={fmt_num(m['startN@40_pre'])} post={fmt_num(m['startN@40_post'])} | "
                f"compN40 pre={fmt_num(m['completeN@40_pre'])} post={fmt_num(m['completeN@40_post'])}"
            )
        if sub_block["comparisons"]:
            print(f"  Paired bootstrap 95% CIs vs {args.baseline} ({args.reps} resamples):")
            for comp_name, metrics in sub_block["comparisons"].items():
                parts = []
                for mk in ("startn40", "startn_ret40", "startn_new40", "start_hit10", "completen40", "passed_exp"):
                    ci = metrics[mk]
                    if math.isfinite(ci["point"]):
                        parts.append(f"{mk}={ci['point']:+.4f} [{ci['lb']:+.4f},{ci['ub']:+.4f}]")
                print(f"    {comp_name}: " + "; ".join(parts))
        print()

    if args.out_json:
        out_p = Path(args.out_json).resolve()
        out_p.parent.mkdir(parents=True, exist_ok=True)
        out_p.write_text(json.dumps(report, indent=2), encoding="utf-8")
        print(f"wrote report JSON: {out_p}")

    if leak_failure:
        print("error: temporal hygiene failure (future_leaks, owned_leaks, or impossible_targets > 0)", file=sys.stderr)
        return 2

    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Wave 0b retrospective temporal evaluation harness.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_prep = sub.add_parser("prepare", help="Prepare temporal cohort, attrition report, and requests.jsonl.")
    p_prep.add_argument("--temporal-db", required=True)
    p_prep.add_argument("--dump", required=True)
    p_prep.add_argument("--index-meta", required=True)
    p_prep.add_argument("--out-dir", required=True)
    p_prep.add_argument("--mode", choices=("global", "reader80", "returning"), default="global")
    p_prep.add_argument("--cutoff", default="2025-01-01")
    p_prep.add_argument("--end", default="2025-12-31")
    p_prep.add_argument("--exclude-reserve", default=up.DEFAULT_RESERVE_SPEC)
    p_prep.add_argument("--min-pre-seeds", type=int, default=15)
    p_prep.add_argument("--min-distinct-days", type=int, default=8)
    p_prep.add_argument("--min-targets", type=int, default=3)
    p_prep.add_argument("--max-seeds", type=int, default=300)
    p_prep.add_argument("--min-top-share", type=float, default=0.20, help="returning mode: read weight one title must hold")
    p_prep.add_argument("--draw", type=int, default=0, help="returning mode: another number draws other days for the same readers")
    p_prep.add_argument("--window-days", type=int, default=365, help="returning mode: how long after the cutoff starts count")
    p_prep.add_argument(
        "--exclude-readers-from",
        action="append",
        default=[],
        help="Optional page-share provenance JSON whose readerIds should be excluded from the cohort.",
    )

    p_rel = sub.add_parser("released", help="Derive the released-only cohort from a prepared one.")
    p_rel.add_argument("--cohort-dir", required=True)
    p_rel.add_argument("--dump", required=True)
    p_rel.add_argument("--index-meta", required=True)
    p_rel.add_argument("--out-dir", required=True)

    p_states = sub.add_parser("states", help="Add the drops and rereads known at the cutoff to a prepared cohort.")
    p_states.add_argument("--cohort-dir", required=True)
    p_states.add_argument("--temporal-db", required=True)
    p_states.add_argument("--dump", required=True)
    p_states.add_argument("--index-meta", required=True)
    p_states.add_argument("--out-dir", required=True)

    p_grade = sub.add_parser("grade", help="Grade temporal picks from eval-reco-labels.cs.")
    p_grade.add_argument("--cohort", required=True)
    p_grade.add_argument("--picks-dir", required=True)
    p_grade.add_argument("--variants", required=True, help="Comma-separated variant names (e.g. shipped,popular,recency)")
    p_grade.add_argument("--baseline", default="shipped", help="Baseline variant for paired bootstrap CIs")
    p_grade.add_argument("--index-meta", required=True)
    p_grade.add_argument("--dump", required=True)
    p_grade.add_argument("--listed", required=True, help="Path to next-listed.tsv")
    p_grade.add_argument("--household", type=float, default=0.10)
    p_grade.add_argument("--limit", type=int, default=40)
    p_grade.add_argument("--page-size", type=int, default=20)
    p_grade.add_argument("--reps", type=int, default=2000)
    p_grade.add_argument("--split", choices=("dev", "all"), default="dev",
                         help="'dev' is the side to choose on; 'all' also shows the confirm readers and logs a look")
    p_grade.add_argument("--looks", default=None, help="log of confirm looks; required for --split all")
    p_grade.add_argument("--out-json", default=None)

    args = ap.parse_args(argv)
    if args.cmd == "prepare":
        return cmd_prepare(args)
    if args.cmd == "released":
        return cmd_released(args)
    if args.cmd == "states":
        return cmd_states(args)
    return cmd_grade(args)


if __name__ == "__main__":
    sys.exit(main())
