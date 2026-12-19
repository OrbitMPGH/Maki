"""Scoped, resumable AniList dated-list fetcher for Wave 0b temporal evaluation."""

from __future__ import annotations

import argparse
import hashlib
import inspect
import json
import os
from pathlib import Path
import random
import sqlite3
import sys
import time
from typing import Any
import urllib.error
import urllib.request

from dist_common import connect_ro, now_utc, parse_fold_spec, read_meta
import user_partition as up

ANILIST_URL = "https://graphql.anilist.co"
USER_AGENT = "Maki-temporal-eval/1.0"
ENTRY_FIELDS = (
    "mediaId status score(format: POINT_100) progress repeat "
    "startedAt { year month day } completedAt { year month day } createdAt updatedAt"
)
STATUS_PRIORITY = {"COMPLETED": 6, "REPEATING": 5, "CURRENT": 4, "PAUSED": 3, "DROPPED": 2, "PLANNING": 1}
_DATE_COLS = ("started_y", "started_m", "started_d", "completed_y", "completed_m", "completed_d")
_ENTRY_COLS = ("media_id", "status", "score", "progress", "repeat", *_DATE_COLS, "created_at", "updated_at")


def _now_iso() -> str:
    return now_utc().replace("+00:00", "Z")


def _err(msg: str) -> int:
    print(f"error: {msg}", file=sys.stderr)
    return 2


def select_eval_readers(source_db: Path, reserve_spec: str, fold_idx: int, fold_count: int, min_entries: int, max_users: int, seed: int) -> list[int]:
    if (parsed_reserve := up.parse_reserve_spec(reserve_spec)) is None:
        raise ValueError("refusing temporal fetch without an active --exclude-reserve spec")
    con = connect_ro(source_db)
    try:
        rows = con.execute("SELECT user_id FROM user_state WHERE status = 'ok' AND entries >= ? ORDER BY user_id", (min_entries,)).fetchall()
    finally:
        con.close()
    eligible = [int(uid) for (uid,) in rows if not up.is_reserved(int(uid), parsed_reserve) and up.user_fold(int(uid), fold_count) == fold_idx]
    random.Random(seed).shuffle(eligible)
    return eligible[:max_users] if max_users > 0 and len(eligible) > max_users else eligible


def build_batch_query(user_ids: list[int]) -> tuple[str, list[int]]:
    """Build a multi-alias GraphQL query and record 1-based starting column of each alias."""
    columns, parts, length = [], ["{"], 1
    for i, uid in enumerate(user_ids):
        columns.append(length + 2)
        frag = f" u{i}: MediaListCollection(userId: {int(uid)}, type: MANGA) {{ lists {{ isCustomList entries {{ {ENTRY_FIELDS} }} }} }}"
        parts.append(frag)
        length += len(frag)
    parts.append(" }")
    return "".join(parts), columns


def blame_aliases(payload: dict[str, Any] | None, columns: list[int]) -> set[int]:
    """Identify aliases explicitly rejected with HTTP/GraphQL status 404 via error column."""
    if not isinstance(payload, dict) or not isinstance(errors := payload.get("errors"), list) or not errors:
        return set()
    blamed: set[int] = set()
    for err in errors:
        if not isinstance(err, dict) or err.get("status") != 404 or not isinstance(locs := err.get("locations"), list) or not locs:
            return set()
        for loc in locs:
            if not isinstance(loc, dict) or not isinstance(col := loc.get("column"), int):
                return set()
            if (idx := max((i for i, start_col in enumerate(columns) if start_col <= col), default=-1)) < 0:
                return set()
            blamed.add(idx)
    return blamed


def _valid_date_part(val: Any, lo: int, hi: int) -> int | None:
    return val if isinstance(val, int) and not isinstance(val, bool) and lo <= val <= hi else None


def _date_parts(raw_obj: Any) -> tuple[int | None, int | None, int | None]:
    obj = raw_obj if isinstance(raw_obj, dict) else {}
    return _valid_date_part(obj.get("year"), 1900, 2100), _valid_date_part(obj.get("month"), 1, 12), _valid_date_part(obj.get("day"), 1, 31)


def parse_user_collection(collection: Any) -> tuple[str, list[dict[str, Any]]]:
    """Parse one MediaListCollection into (fetch_status, deduplicated_entries)."""
    if not isinstance(collection, dict) or not isinstance(lists := collection.get("lists"), list):
        return "error", []
    by_media: dict[int, tuple[tuple[int, int, int, int], dict[str, Any]]] = {}
    for lst in lists:
        if not isinstance(lst, dict) or not isinstance(entries := lst.get("entries"), list):
            continue
        is_custom = 1 if lst.get("isCustomList") else 0
        for raw in entries:
            if not isinstance(raw, dict) or not isinstance(media_id := raw.get("mediaId"), int) or media_id <= 0:
                continue
            status = str(raw.get("status") or "").strip().upper()
            raw_score = raw.get("score")
            sy, sm, sd = _date_parts(raw.get("startedAt"))
            cy, cm, cd = _date_parts(raw.get("completedAt"))
            row = {
                "media_id": media_id, "status": status,
                "score": int(round(raw_score)) if isinstance(raw_score, (int, float)) and not isinstance(raw_score, bool) else 0,
                "progress": int(raw["progress"]) if isinstance(raw.get("progress"), int) else 0,
                "repeat": int(raw["repeat"]) if isinstance(raw.get("repeat"), int) else 0,
                "started_y": sy, "started_m": sm, "started_d": sd,
                "completed_y": cy, "completed_m": cm, "completed_d": cd,
                "created_at": int(raw["createdAt"]) if isinstance(raw.get("createdAt"), int) and raw["createdAt"] > 0 else None,
                "updated_at": int(raw["updatedAt"]) if isinstance(raw.get("updatedAt"), int) and raw["updatedAt"] > 0 else None,
            }
            rank = (1 - is_custom, STATUS_PRIORITY.get(status, 0), sum(row[k] is not None for k in _DATE_COLS), row["progress"])
            if media_id not in by_media or rank > by_media[media_id][0]:
                by_media[media_id] = (rank, row)
    return "ok", [item[1] for item in by_media.values()]


def try_read_all_aliases(payload: dict[str, Any] | None, count: int) -> list[tuple[str, list[dict[str, Any]]]] | None:
    if not isinstance(payload, dict) or (isinstance(payload.get("errors"), list) and payload["errors"]) or not isinstance(data := payload.get("data"), dict):
        return None
    out: list[tuple[str, list[dict[str, Any]]]] = []
    for i in range(count):
        if (alias := data.get(f"u{i}")) is None or (parsed := parse_user_collection(alias))[0] != "ok":
            return None
        out.append(parsed)
    return out


class BudgetExhausted(Exception):
    """Raised before issuing an HTTP attempt that would exceed --max-requests."""


class RequestBudget:
    """Enforces an exact HTTP attempt ceiling across retries and recursive splits."""

    def __init__(self, limit: int = 0) -> None:
        self.limit, self.used = max(0, int(limit)), 0

    def consume(self) -> None:
        if self.limit > 0 and self.used >= self.limit:
            raise BudgetExhausted(f"HTTP attempt budget exhausted ({self.limit})")
        self.used += 1


class Pacer:
    """Rate-limit pacer calibrated to AniList's per-alias GraphQL budget (30 aliases/min)."""

    def __init__(self, upm: int = 28, min_upm: int | None = None) -> None:
        if upm < 1:
            raise ValueError(f"upm must be >= 1, got {upm}")
        self.upm = int(upm)
        self.min_upm = min(16, self.upm) if min_upm is None else max(1, min(int(min_upm), self.upm))
        self._last, self._last_cost, self._remaining, self._limit = 0.0, 0, None, 30

    def wait(self, cost: int = 1) -> None:
        now = time.monotonic()
        if self._last > 0.0:
            gap = 60.0 * max(1, self._last_cost) / float(self.upm)
            if self._remaining is not None and self._remaining < cost:
                gap = max(gap, 60.0 * (cost - self._remaining) / float(max(1, self._limit)) + 2.0)
            if (elapsed := now - self._last) < gap:
                time.sleep(gap - elapsed)
        self._last, self._last_cost = time.monotonic(), max(1, cost)

    def observe_headers(self, headers: Any) -> None:
        if headers is None:
            return
        for hdr, attr, lo in (("X-RateLimit-Limit", "_limit", 1), ("X-RateLimit-Remaining", "_remaining", 0)):
            if (val := headers.get(hdr)) is not None:
                try:
                    setattr(self, attr, max(lo, int(val)))
                except ValueError:
                    pass

    def throttle(self) -> None:
        self.upm, self._remaining, self._last, self._last_cost = max(self.min_upm, self.upm - 2), None, time.monotonic(), 0


def post_graphql(query: str, pacer: Pacer, cost: int = 1, timeout: float = 60.0, budget: RequestBudget | None = None) -> dict[str, Any] | None:
    body = json.dumps({"query": query}).encode("utf-8")
    headers = {"Content-Type": "application/json", "Accept": "application/json", "User-Agent": USER_AGENT}
    for attempt in range(5):
        if budget is not None:
            budget.consume()
        pacer.wait(cost)
        req = urllib.request.Request(ANILIST_URL, data=body, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                pacer.observe_headers(resp.headers)
                return json.loads(raw) if (raw := resp.read().decode("utf-8", errors="replace")) else None
        except urllib.error.HTTPError as e:
            raw = e.read().decode("utf-8", errors="replace") if e.fp else ""
            if e.code in (429, 503):
                wait_s = 60.0
                if e.headers and (ra := e.headers.get("Retry-After")):
                    try:
                        wait_s = max(5.0, float(ra))
                    except ValueError:
                        pass
                print(f"\nrate limited (HTTP {e.code}): sleeping {wait_s:.0f}s, target now {max(pacer.min_upm, pacer.upm - 2)} aliases/min", flush=True)
                time.sleep(wait_s + 1.0)
                pacer.throttle()
                continue
            if e.code == 404:
                pacer.observe_headers(e.headers)
                try:
                    return json.loads(raw) if raw else None
                except json.JSONDecodeError:
                    return None
            msg = f"HTTP {e.code}"
        except (urllib.error.URLError, TimeoutError, json.JSONDecodeError, OSError) as exc:
            msg = f"transport error ({type(exc).__name__})"
        wait_s = float(2 ** attempt)
        print(f"\nwarn: {msg}, retrying in {wait_s:.0f}s", flush=True)
        time.sleep(wait_s)
    return None


def _call_poster(poster, query: str, cost: int) -> dict[str, Any] | None:
    params = list(inspect.signature(poster).parameters.values())
    return poster(query, cost) if (any(p.kind == inspect.Parameter.VAR_POSITIONAL for p in params) or len(params) >= 2) else poster(query)


def fetch_batch(user_ids: list[int], poster) -> tuple[list[tuple[str, list[dict[str, Any]], str | None]], int]:
    """Fetch a batch of user IDs with 404 alias blaming and recursive halving fallback."""
    query, columns = build_batch_query(user_ids)
    payload, requests = _call_poster(poster, query, len(user_ids)), 1
    if (resolved := try_read_all_aliases(payload, len(user_ids))) is not None:
        return [(st, rows, None) for st, rows in resolved], requests

    blamed = blame_aliases(payload, columns)
    if len(user_ids) == 1:
        is_404 = 0 in blamed or (
            isinstance(payload, dict) and isinstance(errs := payload.get("errors"), list) and bool(errs)
            and all(isinstance(e, dict) and e.get("status") == 404 for e in errs)
        )
        return ([("404_private", [], "private_or_deleted")] if is_404 else [("error", [], "request_failed_or_non_404")]), requests

    if not blamed:
        mid = len(user_ids) // 2
        left_res, left_req = fetch_batch(user_ids[:mid], poster)
        right_res, right_req = fetch_batch(user_ids[mid:], poster)
        return left_res + right_res, requests + left_req + right_req

    results: list[tuple[str, list[dict[str, Any]], str | None] | None] = [
        ("404_private", [], "private_or_deleted") if i in blamed else None for i in range(len(user_ids))
    ]
    survivors = [(i, uid) for i, uid in enumerate(user_ids) if i not in blamed]
    if survivors:
        retry_res, retry_req = fetch_batch([uid for _, uid in survivors], poster)
        requests += retry_req
        for (slot, _), outcome in zip(survivors, retry_res):
            results[slot] = outcome
    return [r if r is not None else ("error", [], "unresolved") for r in results], requests


def _selection_digest(selected: list[int]) -> str:
    return hashlib.sha256(",".join(map(str, selected)).encode("utf-8")).hexdigest()


def open_out_db(
    out_path: Path,
    reserve_spec: str,
    fold_spec: str,
    seed: int,
    min_entries: int = 20,
    selected: list[int] | None = None,
) -> sqlite3.Connection:
    norm_reserve = up.normalize_reserve_spec(reserve_spec)
    out_path.parent.mkdir(parents=True, exist_ok=True)

    # Validate any existing non-empty destination read-only before opening RW or touching WAL
    if out_path.exists() and out_path.stat().st_size > 0:
        ro_con = connect_ro(out_path)
        try:
            tables = {r[0] for r in ro_con.execute("SELECT name FROM sqlite_master WHERE type = 'table'")}
            if "meta" not in tables:
                raise ValueError(f"existing destination {out_path} has no meta table; refusing to overwrite")
            existing_meta = read_meta(ro_con)
            if existing_meta.get("purpose") != "wave0b-temporal-eval":
                raise ValueError(f"existing destination {out_path} purpose is '{existing_meta.get('purpose')}', expected 'wave0b-temporal-eval'")
            for k, expected in (("reserveSpec", norm_reserve), ("evalFold", fold_spec), ("sampleSeed", str(seed)), ("minEntries", str(min_entries))):
                if k in existing_meta and existing_meta[k] != expected:
                    raise ValueError(f"output DB {k} '{existing_meta[k]}' does not match '{expected}'")
            if selected is not None:
                if "sampleUsers" in existing_meta:
                    old_n = int(existing_meta["sampleUsers"])
                    if old_n > len(selected):
                        raise ValueError(f"output DB sampleUsers '{old_n}' exceeds requested {len(selected)}")
                    if "selectionDigest" in existing_meta and existing_meta["selectionDigest"] != (exp_dig := _selection_digest(selected[:old_n])):
                        raise ValueError(f"output DB selectionDigest '{existing_meta['selectionDigest'][:12]}' does not match requested sample prefix '{exp_dig[:12]}'")
                if "user_state" in tables and (orphans := {int(r[0]) for r in ro_con.execute("SELECT user_id FROM user_state")} - set(selected)):
                    raise ValueError(f"output DB contains {len(orphans)} stored users outside the requested sample definition")
        finally:
            ro_con.close()

    con = sqlite3.connect(str(out_path))
    con.execute("PRAGMA journal_mode=WAL;")
    con.execute("PRAGMA synchronous=NORMAL;")
    con.executescript(
        "CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        "CREATE TABLE IF NOT EXISTS user_state (user_id INTEGER PRIMARY KEY, fetch_status TEXT NOT NULL, entries INTEGER NOT NULL DEFAULT 0, fetched_at TEXT NOT NULL, error TEXT);"
        "CREATE TABLE IF NOT EXISTS user_entry (user_id INTEGER NOT NULL, media_id INTEGER NOT NULL, status TEXT NOT NULL, score INTEGER NOT NULL, progress INTEGER NOT NULL, repeat INTEGER NOT NULL, "
        "started_y INTEGER, started_m INTEGER, started_d INTEGER, completed_y INTEGER, completed_m INTEGER, completed_d INTEGER, created_at INTEGER, updated_at INTEGER, PRIMARY KEY (user_id, media_id)) WITHOUT ROWID;"
    )
    existing_meta, now_iso = read_meta(con), _now_iso()
    defaults = {
        "formatVersion": "1", "purpose": "wave0b-temporal-eval", "trainingFold": "eval-only",
        "reserveSpec": norm_reserve, "evalFold": fold_spec, "sampleSeed": str(seed),
        "minEntries": str(min_entries), "createdAt": existing_meta.get("createdAt", now_iso), "updatedAt": now_iso,
    }
    if selected is not None:
        defaults |= {"sampleUsers": str(len(selected)), "selectionDigest": _selection_digest(selected)}
    con.executemany("INSERT OR REPLACE INTO meta(key, value) VALUES (?, ?)", list(defaults.items()))
    con.commit()
    return con


def save_batch_results(con: sqlite3.Connection, user_ids: list[int], outcomes: list[tuple[str, list[dict[str, Any]], str | None]]) -> tuple[int, int, int, int]:
    now_iso = _now_iso()
    ok = priv = err = entries_total = 0
    insert_sql = f"INSERT INTO user_entry(user_id, {', '.join(_ENTRY_COLS)}) VALUES ({', '.join('?' * (len(_ENTRY_COLS) + 1))})"
    with con:
        for uid, (status, rows, err_msg) in zip(user_ids, outcomes):
            con.execute("INSERT OR REPLACE INTO user_state(user_id, fetch_status, entries, fetched_at, error) VALUES (?, ?, ?, ?, ?)", (uid, status, len(rows), now_iso, err_msg))
            con.execute("DELETE FROM user_entry WHERE user_id = ?", (uid,))
            if status == "ok":
                ok, entries_total = ok + 1, entries_total + len(rows)
                con.executemany(insert_sql, [(uid, *(r[c] for c in _ENTRY_COLS)) for r in rows])
            elif status == "404_private":
                priv += 1
            else:
                err += 1
        con.execute("INSERT OR REPLACE INTO meta(key, value) VALUES ('updatedAt', ?)", (now_iso,))
    return ok, priv, err, entries_total


def print_stats(db_path: Path) -> int:
    con = connect_ro(db_path)
    try:
        meta = read_meta(con)
        print("meta:", json.dumps(meta, sort_keys=True))
        print("user_state:")
        for st, cnt, ents in con.execute("SELECT fetch_status, COUNT(*), COALESCE(SUM(entries), 0) FROM user_state GROUP BY fetch_status ORDER BY fetch_status"):
            print(f"  {st:12s} users={cnt:6d} entries={ents:9d}")
        if (spec := up.parse_reserve_spec(meta.get("reserveSpec"))) is not None:
            uids = [r[0] for r in con.execute("SELECT user_id FROM user_state")]
            print(f"reserve check ({meta.get('reserveSpec')}): {sum(1 for u in uids if up.is_reserved(u, spec))}/{len(uids)} reserved users")
        rows = con.execute(
            "SELECT status, COUNT(*) AS n, SUM(started_y IS NOT NULL), SUM(started_y IS NOT NULL AND started_m IS NOT NULL AND started_d IS NOT NULL), "
            "SUM(completed_y IS NOT NULL), SUM(completed_y IS NOT NULL AND completed_m IS NOT NULL AND completed_d IS NOT NULL), "
            "SUM(created_at IS NOT NULL), SUM(progress > 0) FROM user_entry GROUP BY status ORDER BY n DESC"
        ).fetchall()
        print(f"{'status':12s}{'entries':>10s}{'start_y':>9s}{'start_d':>9s}{'comp_y':>9s}{'comp_d':>9s}{'created':>9s}{'prog>0':>9s}")
        for st, n, sy, sd, cy, cd, cr, prog in rows:
            if n > 0:
                print(f"{st:12s}{n:10d}{sy/n:9.1%}{sd/n:9.1%}{cy/n:9.1%}{cd/n:9.1%}{cr/n:9.1%}{prog/n:9.1%}")
    finally:
        con.close()
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Fetch scoped non-reserved dated AniList lists for Wave 0b.")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p_fetch = sub.add_parser("fetch", help="Fetch dated lists for non-reserved dev evaluation readers.")
    for f in ("--source", "--out"):
        p_fetch.add_argument(f, required=True)
    for f, d in (("--exclude-reserve", up.DEFAULT_RESERVE_SPEC), ("--fold", "0/4")):
        p_fetch.add_argument(f, default=d)
    for f, d in (("--users", 6000), ("--min-entries", 20), ("--seed", 20261217), ("--batch", 10), ("--upm", 28), ("--max-requests", 0)):
        p_fetch.add_argument(f, type=int, default=d)
    p_fetch.add_argument("--no-retry-errors", action="store_true")
    sub.add_parser("stats", help="Print aggregate stats and fill rates for a temporal eval DB.").add_argument("--db", required=True)

    args = ap.parse_args(argv)
    if args.cmd == "stats":
        return print_stats(Path(args.db))

    source_path, out_path = Path(args.source).resolve(), Path(args.out).resolve()
    if not source_path.exists():
        return _err(f"source DB not found: {source_path}")
    if source_path == out_path or (out_path.exists() and os.path.samefile(source_path, out_path)):
        return _err("--out must be a separate file from --source")
    if not 1 <= args.batch <= 25:
        return _err("--batch must be between 1 and 25")
    if args.upm < 1:
        return _err("--upm must be >= 1")
    if args.max_requests < 0:
        return _err("--max-requests must be >= 0")

    fold_idx, fold_count = parse_fold_spec(args.fold)
    if (norm_reserve := up.normalize_reserve_spec(args.exclude_reserve)) == "none":
        return _err("--exclude-reserve cannot be 'none' for temporal eval fetching")

    selected = select_eval_readers(source_path, norm_reserve, fold_idx, fold_count, args.min_entries, args.users, args.seed)
    con = open_out_db(out_path, norm_reserve, f"{fold_idx}/{fold_count}", args.seed, min_entries=args.min_entries, selected=selected)
    try:
        done_statuses = ("ok", "404_private", "error") if args.no_retry_errors else ("ok", "404_private")
        done = {int(r[0]) for r in con.execute(f"SELECT user_id FROM user_state WHERE fetch_status IN ({','.join('?' * len(done_statuses))})", done_statuses)}
        pending = [u for u in selected if u not in done]
        print(f"temporal fetch: selected={len(selected)} (fold {fold_idx}/{fold_count}, excluding {norm_reserve}), already_done={len(selected) - len(pending)}, pending={len(pending)}", flush=True)
        if not pending:
            return 0

        pacer, budget = Pacer(upm=args.upm), RequestBudget(args.max_requests)
        poster = lambda q, cost=1: post_graphql(q, pacer, cost=cost, budget=budget)
        total_ok = total_priv = total_err = total_entries = total_reqs = error_streak = 0
        started = time.monotonic()

        for offset in range(0, len(pending), args.batch):
            if args.max_requests > 0 and budget.used >= args.max_requests:
                print(f"\nstopped at --max-requests {args.max_requests}", flush=True)
                break
            batch = pending[offset : offset + args.batch]
            try:
                outcomes, reqs = fetch_batch(batch, poster)
            except BudgetExhausted:
                print(f"\nstopped at --max-requests {args.max_requests} (http_attempts={budget.used})", flush=True)
                break
            total_reqs += reqs
            ok, priv, err, ents = save_batch_results(con, batch, outcomes)
            total_ok, total_priv, total_err, total_entries = total_ok + ok, total_priv + priv, total_err + err, total_entries + ents

            if ok == 0 and priv == 0 and err > 0:
                error_streak += 1
                if error_streak >= 8:
                    print("\naborting: 8 consecutive failed batches", file=sys.stderr, flush=True)
                    return 1
            else:
                error_streak = 0

            done_now = min(offset + len(batch), len(pending))
            rate = done_now / max(1.0, time.monotonic() - started) * 60.0
            print(
                f"\rprogress: {done_now}/{len(pending)} users | ok={total_ok} priv={total_priv} "
                f"err={total_err} reqs={total_reqs} upm={pacer.upm} | {rate:.1f} u/min, ETA {(len(pending) - done_now) / max(1e-6, rate):.1f}m   ",
                end="", flush=True,
            )
        print(f"\nfinished: ok={total_ok} priv={total_priv} err={total_err} entries={total_entries} reqs={total_reqs}", flush=True)
    finally:
        con.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
