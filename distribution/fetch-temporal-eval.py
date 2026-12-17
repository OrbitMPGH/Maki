"""Scoped, resumable AniList dated-list fetcher for Wave 0b temporal evaluation.

Reads public reader IDs from a local working copy of coread-graph.db (opened read-only),
strictly excludes the outer test reserve (default maki-reserve-v2:1500), restricts to a
single dev evaluation fold (default 0/4), and writes dated list snapshots to a separate
local SQLite database (.artifacts/coread-temporal-eval.db).

Privacy and isolation:
  - Never mutates coread-graph.db (opened ?mode=ro and path-equality rejected).
  - Uses user_state / user_entry tables so graph-artifact.cs refuses to pack or publish it.
  - Never prints raw user IDs or individual reading lists.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import inspect
import json
import os
import random
import sqlite3
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

import user_partition as up

ANILIST_URL = "https://graphql.anilist.co"
USER_AGENT = "Maki-temporal-eval/1.0"
ENTRY_FIELDS = (
    "mediaId status score(format: POINT_100) progress repeat "
    "startedAt { year month day } completedAt { year month day } createdAt updatedAt"
)
STATUS_PRIORITY = {
    "COMPLETED": 6,
    "REPEATING": 5,
    "CURRENT": 4,
    "PAUSED": 3,
    "DROPPED": 2,
    "PLANNING": 1,
}


def parse_fold_spec(raw: str) -> tuple[int, int]:
    parts = raw.strip().split("/")
    if len(parts) != 2 or not parts[0].isdigit() or not parts[1].isdigit():
        raise ValueError(f"invalid --fold '{raw}' (expected '<k>/<n>', e.g. '0/4')")
    fold_idx, fold_count = int(parts[0]), int(parts[1])
    if fold_count < 2 or not 0 <= fold_idx < fold_count:
        raise ValueError(f"invalid --fold '{raw}' (need 0 <= k < n and n >= 2)")
    return fold_idx, fold_count


def select_eval_readers(
    source_db: Path,
    reserve_spec: str,
    fold_idx: int,
    fold_count: int,
    min_entries: int,
    max_users: int,
    seed: int,
) -> list[int]:
    parsed_reserve = up.parse_reserve_spec(reserve_spec)
    if parsed_reserve is None:
        raise ValueError("refusing temporal fetch without an active --exclude-reserve spec")

    uri = f"file:{source_db.resolve().as_posix()}?mode=ro"
    con = sqlite3.connect(uri, uri=True)
    try:
        rows = con.execute(
            "SELECT user_id FROM user_state WHERE status = 'ok' AND entries >= ? ORDER BY user_id",
            (min_entries,),
        ).fetchall()
    finally:
        con.close()

    eligible = [
        int(uid)
        for (uid,) in rows
        if not up.is_reserved(int(uid), parsed_reserve)
        and up.user_fold(int(uid), fold_count) == fold_idx
    ]
    rng = random.Random(seed)
    rng.shuffle(eligible)
    if max_users > 0 and len(eligible) > max_users:
        eligible = eligible[:max_users]
    return eligible


def build_batch_query(user_ids: list[int]) -> tuple[str, list[int]]:
    """Build a multi-alias GraphQL query and record 1-based starting column of each alias."""
    columns: list[int] = []
    parts = ["{"]
    length = 1
    for i, uid in enumerate(user_ids):
        # Match fetch-coread-graph.cs: 1-based column of the 'u' opening alias u{i}
        columns.append(length + 2)
        frag = (
            f" u{i}: MediaListCollection(userId: {int(uid)}, type: MANGA) "
            f"{{ lists {{ isCustomList entries {{ {ENTRY_FIELDS} }} }} }}"
        )
        parts.append(frag)
        length += len(frag)
    parts.append(" }")
    return "".join(parts), columns


def blame_aliases(payload: dict[str, Any] | None, columns: list[int]) -> set[int]:
    """Identify aliases explicitly rejected with HTTP/GraphQL status 404 via error column."""
    blamed: set[int] = set()
    if not isinstance(payload, dict):
        return blamed
    errors = payload.get("errors")
    if not isinstance(errors, list) or not errors:
        return blamed

    for err in errors:
        if not isinstance(err, dict) or err.get("status") != 404:
            return set()
        locs = err.get("locations")
        if not isinstance(locs, list) or not locs:
            return set()
        for loc in locs:
            if not isinstance(loc, dict) or not isinstance(loc.get("column"), int):
                return set()
            col = loc["column"]
            idx = -1
            for i, start_col in enumerate(columns):
                if start_col <= col:
                    idx = i
            if idx < 0:
                return set()
            blamed.add(idx)
    return blamed


def _valid_date_part(val: Any, lo: int, hi: int) -> int | None:
    if isinstance(val, int) and lo <= val <= hi:
        return val
    return None


def _date_completeness(row: dict[str, Any]) -> int:
    return (
        (1 if row["started_y"] else 0)
        + (1 if row["started_m"] else 0)
        + (1 if row["started_d"] else 0)
        + (1 if row["completed_y"] else 0)
        + (1 if row["completed_m"] else 0)
        + (1 if row["completed_d"] else 0)
    )


def parse_user_collection(collection: Any) -> tuple[str, list[dict[str, Any]]]:
    """Parse one MediaListCollection into (fetch_status, deduplicated_entries)."""
    if not isinstance(collection, dict):
        return "error", []
    lists = collection.get("lists")
    if not isinstance(lists, list):
        return "error", []

    by_media: dict[int, tuple[tuple[int, int, int, int], dict[str, Any]]] = {}
    for lst in lists:
        if not isinstance(lst, dict):
            continue
        is_custom = 1 if lst.get("isCustomList") else 0
        entries = lst.get("entries")
        if not isinstance(entries, list):
            continue
        for raw in entries:
            if not isinstance(raw, dict):
                continue
            media_id = raw.get("mediaId")
            if not isinstance(media_id, int) or media_id <= 0:
                continue
            status = str(raw.get("status") or "").strip().upper()
            raw_score = raw.get("score")
            score = int(round(raw_score)) if isinstance(raw_score, (int, float)) and not isinstance(raw_score, bool) else 0
            progress = int(raw["progress"]) if isinstance(raw.get("progress"), int) else 0
            repeat = int(raw["repeat"]) if isinstance(raw.get("repeat"), int) else 0
            sa = raw.get("startedAt") if isinstance(raw.get("startedAt"), dict) else {}
            ca = raw.get("completedAt") if isinstance(raw.get("completedAt"), dict) else {}
            created_at = int(raw["createdAt"]) if isinstance(raw.get("createdAt"), int) and raw["createdAt"] > 0 else None
            updated_at = int(raw["updatedAt"]) if isinstance(raw.get("updatedAt"), int) and raw["updatedAt"] > 0 else None

            row = {
                "media_id": media_id,
                "status": status,
                "score": score,
                "progress": progress,
                "repeat": repeat,
                "started_y": _valid_date_part(sa.get("year"), 1900, 2100),
                "started_m": _valid_date_part(sa.get("month"), 1, 12),
                "started_d": _valid_date_part(sa.get("day"), 1, 31),
                "completed_y": _valid_date_part(ca.get("year"), 1900, 2100),
                "completed_m": _valid_date_part(ca.get("month"), 1, 12),
                "completed_d": _valid_date_part(ca.get("day"), 1, 31),
                "created_at": created_at,
                "updated_at": updated_at,
            }
            rank = (
                1 - is_custom,
                STATUS_PRIORITY.get(status, 0),
                _date_completeness(row),
                progress,
            )
            prev = by_media.get(media_id)
            if prev is None or rank > prev[0]:
                by_media[media_id] = (rank, row)

    rows = [item[1] for item in by_media.values()]
    return "ok", rows


def try_read_all_aliases(payload: dict[str, Any] | None, count: int) -> list[tuple[str, list[dict[str, Any]]]] | None:
    if not isinstance(payload, dict):
        return None
    errors = payload.get("errors")
    if isinstance(errors, list) and errors:
        return None
    data = payload.get("data")
    if not isinstance(data, dict):
        return None
    out: list[tuple[str, list[dict[str, Any]]]] = []
    for i in range(count):
        alias = data.get(f"u{i}")
        if alias is None:
            return None
        parsed = parse_user_collection(alias)
        if parsed[0] != "ok":
            return None
        out.append(parsed)
    return out


class BudgetExhausted(Exception):
    """Raised before issuing an HTTP attempt that would exceed --max-requests."""


class RequestBudget:
    """Enforces an exact HTTP attempt ceiling across retries and recursive splits."""

    def __init__(self, limit: int = 0) -> None:
        self.limit = max(0, int(limit))
        self.used = 0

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
        self._last = 0.0
        self._last_cost = 0
        self._remaining: int | None = None
        self._limit: int = 30

    def wait(self, cost: int = 1) -> None:
        now = time.monotonic()
        if self._last > 0.0:
            # Space requests proportionally to the alias cost of the previous call
            gap = 60.0 * max(1, self._last_cost) / float(self.upm)
            if self._remaining is not None and self._remaining < cost:
                # Avoid triggering a 429 penalty when remaining budget is below next batch size
                needed = cost - self._remaining
                gap = max(gap, 60.0 * needed / float(max(1, self._limit)) + 2.0)
            elapsed = now - self._last
            if elapsed < gap:
                time.sleep(gap - elapsed)
        self._last = time.monotonic()
        self._last_cost = max(1, cost)

    def observe_headers(self, headers: Any) -> None:
        if headers is None:
            return
        lim = headers.get("X-RateLimit-Limit")
        rem = headers.get("X-RateLimit-Remaining")
        if lim is not None:
            try:
                self._limit = max(1, int(lim))
            except ValueError:
                pass
        if rem is not None:
            try:
                self._remaining = max(0, int(rem))
            except ValueError:
                pass

    def throttle(self) -> None:
        self.upm = max(self.min_upm, self.upm - 2)
        self._remaining = None
        self._last = time.monotonic()
        self._last_cost = 0


def post_graphql(
    query: str,
    pacer: Pacer,
    cost: int = 1,
    timeout: float = 60.0,
    budget: RequestBudget | None = None,
) -> dict[str, Any] | None:
    body = json.dumps({"query": query}).encode("utf-8")
    for attempt in range(5):
        if budget is not None:
            budget.consume()
        pacer.wait(cost)
        req = urllib.request.Request(
            ANILIST_URL,
            data=body,
            headers={
                "Content-Type": "application/json",
                "Accept": "application/json",
                "User-Agent": USER_AGENT,
            },
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                pacer.observe_headers(resp.headers)
                raw = resp.read().decode("utf-8", errors="replace")
                return json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            raw = e.read().decode("utf-8", errors="replace") if e.fp else ""
            if e.code in (429, 503):
                retry_after = e.headers.get("Retry-After") if e.headers else None
                wait_s = 60.0
                if retry_after:
                    try:
                        wait_s = max(5.0, float(retry_after))
                    except ValueError:
                        pass
                print(
                    f"\nrate limited (HTTP {e.code}): sleeping {wait_s:.0f}s, target now {max(pacer.min_upm, pacer.upm - 2)} aliases/min",
                    flush=True,
                )
                time.sleep(wait_s + 1.0)
                pacer.throttle()
                continue
            if e.code == 404:
                pacer.observe_headers(e.headers)
                try:
                    return json.loads(raw) if raw else None
                except json.JSONDecodeError:
                    return None
            wait_s = float(2 ** attempt)
            print(f"\nwarn: HTTP {e.code}, retrying in {wait_s:.0f}s", flush=True)
            time.sleep(wait_s)
        except (urllib.error.URLError, TimeoutError, json.JSONDecodeError, OSError) as exc:
            wait_s = float(2 ** attempt)
            print(f"\nwarn: transport error ({type(exc).__name__}), retrying in {wait_s:.0f}s", flush=True)
            time.sleep(wait_s)
    return None


def _call_poster(poster, query: str, cost: int) -> dict[str, Any] | None:
    sig = inspect.signature(poster)
    params = list(sig.parameters.values())
    accepts_cost = any(p.kind == inspect.Parameter.VAR_POSITIONAL for p in params) or len(params) >= 2
    if accepts_cost:
        return poster(query, cost)
    return poster(query)


def fetch_batch(
    user_ids: list[int],
    poster,
) -> tuple[list[tuple[str, list[dict[str, Any]], str | None]], int]:
    """Fetch a batch of user IDs with 404 alias blaming and recursive halving fallback."""
    query, columns = build_batch_query(user_ids)
    payload = _call_poster(poster, query, len(user_ids))
    requests = 1

    resolved = try_read_all_aliases(payload, len(user_ids))
    if resolved is not None:
        return [(st, rows, None) for st, rows in resolved], requests

    if len(user_ids) == 1:
        blamed_one = blame_aliases(payload, columns)
        if 0 in blamed_one:
            return [("404_private", [], "private_or_deleted")], requests
        if isinstance(payload, dict):
            errs = payload.get("errors")
            if isinstance(errs, list) and errs and all(isinstance(e, dict) and e.get("status") == 404 for e in errs):
                return [("404_private", [], "private_or_deleted")], requests
        return [("error", [], "request_failed_or_non_404")], requests

    blamed = blame_aliases(payload, columns)
    if not blamed:
        mid = len(user_ids) // 2
        left_res, left_req = fetch_batch(user_ids[:mid], poster)
        right_res, right_req = fetch_batch(user_ids[mid:], poster)
        return left_res + right_res, requests + left_req + right_req

    results: list[tuple[str, list[dict[str, Any]], str | None] | None] = [None] * len(user_ids)
    survivors: list[int] = []
    survivor_slots: list[int] = []
    for i, uid in enumerate(user_ids):
        if i in blamed:
            results[i] = ("404_private", [], "private_or_deleted")
        else:
            survivors.append(uid)
            survivor_slots.append(i)

    if survivors:
        retry_res, retry_req = fetch_batch(survivors, poster)
        requests += retry_req
        for slot, outcome in zip(survivor_slots, retry_res):
            results[slot] = outcome

    return [r if r is not None else ("error", [], "unresolved") for r in results], requests


def _selection_digest(selected: list[int]) -> str:
    payload = ",".join(str(u) for u in selected).encode("utf-8")
    return hashlib.sha256(payload).hexdigest()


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

    # Validate any existing non-empty destination read-only before mutating WAL or schema
    if out_path.exists() and out_path.stat().st_size > 0:
        ro_uri = f"file:{out_path.resolve().as_posix()}?mode=ro"
        ro_con = sqlite3.connect(ro_uri, uri=True)
        try:
            tables = {
                r[0]
                for r in ro_con.execute("SELECT name FROM sqlite_master WHERE type = 'table'")
            }
            if "meta" not in tables:
                raise ValueError(f"existing destination {out_path} has no meta table; refusing to overwrite")
            existing_meta = dict(ro_con.execute("SELECT key, value FROM meta").fetchall())
            if existing_meta.get("purpose") != "wave0b-temporal-eval":
                raise ValueError(
                    f"existing destination {out_path} purpose is '{existing_meta.get('purpose')}', "
                    "expected 'wave0b-temporal-eval'"
                )
            if "reserveSpec" in existing_meta and existing_meta["reserveSpec"] != norm_reserve:
                raise ValueError(
                    f"output DB reserveSpec '{existing_meta['reserveSpec']}' does not match '{norm_reserve}'"
                )
            if "evalFold" in existing_meta and existing_meta["evalFold"] != fold_spec:
                raise ValueError(
                    f"output DB evalFold '{existing_meta['evalFold']}' does not match '{fold_spec}'"
                )
            if "sampleSeed" in existing_meta and existing_meta["sampleSeed"] != str(seed):
                raise ValueError(
                    f"output DB sampleSeed '{existing_meta['sampleSeed']}' does not match '{seed}'"
                )
            if "minEntries" in existing_meta and existing_meta["minEntries"] != str(min_entries):
                raise ValueError(
                    f"output DB minEntries '{existing_meta['minEntries']}' does not match '{min_entries}'"
                )
            if selected is not None:
                if "sampleUsers" in existing_meta:
                    old_n = int(existing_meta["sampleUsers"])
                    if old_n > len(selected):
                        raise ValueError(
                            f"output DB sampleUsers '{old_n}' exceeds requested {len(selected)}"
                        )
                    if "selectionDigest" in existing_meta:
                        expected_prefix_digest = _selection_digest(selected[:old_n])
                        if existing_meta["selectionDigest"] != expected_prefix_digest:
                            raise ValueError(
                                f"output DB selectionDigest '{existing_meta['selectionDigest'][:12]}' "
                                f"does not match requested sample prefix '{expected_prefix_digest[:12]}'"
                            )
                if "user_state" in tables:
                    selected_set = set(selected)
                    existing_uids = {int(r[0]) for r in ro_con.execute("SELECT user_id FROM user_state")}
                    orphans = existing_uids - selected_set
                    if orphans:
                        raise ValueError(
                            f"output DB contains {len(orphans)} stored users outside the requested sample definition"
                        )
        finally:
            ro_con.close()

    con = sqlite3.connect(str(out_path))
    con.execute("PRAGMA journal_mode=WAL;")
    con.execute("PRAGMA synchronous=NORMAL;")
    con.executescript(
        """
        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS user_state (
            user_id      INTEGER PRIMARY KEY,
            fetch_status TEXT    NOT NULL,
            entries      INTEGER NOT NULL DEFAULT 0,
            fetched_at   TEXT    NOT NULL,
            error        TEXT
        );
        CREATE TABLE IF NOT EXISTS user_entry (
            user_id     INTEGER NOT NULL,
            media_id    INTEGER NOT NULL,
            status      TEXT    NOT NULL,
            score       INTEGER NOT NULL,
            progress    INTEGER NOT NULL,
            repeat      INTEGER NOT NULL,
            started_y   INTEGER,
            started_m   INTEGER,
            started_d   INTEGER,
            completed_y INTEGER,
            completed_m INTEGER,
            completed_d INTEGER,
            created_at  INTEGER,
            updated_at  INTEGER,
            PRIMARY KEY (user_id, media_id)
        ) WITHOUT ROWID;
        """
    )

    existing_meta = dict(con.execute("SELECT key, value FROM meta").fetchall())
    now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    defaults = {
        "formatVersion": "1",
        "purpose": "wave0b-temporal-eval",
        "trainingFold": "eval-only",
        "reserveSpec": norm_reserve,
        "evalFold": fold_spec,
        "sampleSeed": str(seed),
        "minEntries": str(min_entries),
        "createdAt": existing_meta.get("createdAt", now_iso),
        "updatedAt": now_iso,
    }
    if selected is not None:
        defaults["sampleUsers"] = str(len(selected))
        defaults["selectionDigest"] = _selection_digest(selected)
    con.executemany(
        "INSERT OR REPLACE INTO meta(key, value) VALUES (?, ?)",
        list(defaults.items()),
    )
    con.commit()
    return con


def save_batch_results(
    con: sqlite3.Connection,
    user_ids: list[int],
    outcomes: list[tuple[str, list[dict[str, Any]], str | None]],
) -> tuple[int, int, int, int]:
    now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    ok = priv = err = entries_total = 0
    with con:
        for uid, (status, rows, err_msg) in zip(user_ids, outcomes):
            con.execute(
                "INSERT OR REPLACE INTO user_state(user_id, fetch_status, entries, fetched_at, error) "
                "VALUES (?, ?, ?, ?, ?)",
                (uid, status, len(rows), now_iso, err_msg),
            )
            con.execute("DELETE FROM user_entry WHERE user_id = ?", (uid,))
            if status == "ok":
                ok += 1
                entries_total += len(rows)
                con.executemany(
                    "INSERT INTO user_entry("
                    "user_id, media_id, status, score, progress, repeat, "
                    "started_y, started_m, started_d, completed_y, completed_m, completed_d, "
                    "created_at, updated_at"
                    ") VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                    [
                        (
                            uid,
                            r["media_id"],
                            r["status"],
                            r["score"],
                            r["progress"],
                            r["repeat"],
                            r["started_y"],
                            r["started_m"],
                            r["started_d"],
                            r["completed_y"],
                            r["completed_m"],
                            r["completed_d"],
                            r["created_at"],
                            r["updated_at"],
                        )
                        for r in rows
                    ],
                )
            elif status == "404_private":
                priv += 1
            else:
                err += 1
        con.execute(
            "INSERT OR REPLACE INTO meta(key, value) VALUES ('updatedAt', ?)",
            (now_iso,),
        )
    return ok, priv, err, entries_total


def print_stats(db_path: Path) -> int:
    uri = f"file:{db_path.resolve().as_posix()}?mode=ro"
    con = sqlite3.connect(uri, uri=True)
    try:
        meta = dict(con.execute("SELECT key, value FROM meta").fetchall())
        print("meta:", json.dumps(meta, sort_keys=True))
        states = con.execute(
            "SELECT fetch_status, COUNT(*), COALESCE(SUM(entries), 0) "
            "FROM user_state GROUP BY fetch_status ORDER BY fetch_status"
        ).fetchall()
        print("user_state:")
        for st, cnt, ents in states:
            print(f"  {st:12s} users={cnt:6d} entries={ents:9d}")

        spec = up.parse_reserve_spec(meta.get("reserveSpec"))
        if spec is not None:
            uids = [r[0] for r in con.execute("SELECT user_id FROM user_state")]
            leaked = sum(1 for u in uids if up.is_reserved(u, spec))
            print(f"reserve check ({meta.get('reserveSpec')}): {leaked}/{len(uids)} reserved users")

        rows = con.execute(
            """
            SELECT status,
                   COUNT(*) AS n,
                   SUM(CASE WHEN started_y IS NOT NULL THEN 1 ELSE 0 END) AS s_y,
                   SUM(CASE WHEN started_y IS NOT NULL AND started_m IS NOT NULL AND started_d IS NOT NULL THEN 1 ELSE 0 END) AS s_ymd,
                   SUM(CASE WHEN completed_y IS NOT NULL THEN 1 ELSE 0 END) AS c_y,
                   SUM(CASE WHEN completed_y IS NOT NULL AND completed_m IS NOT NULL AND completed_d IS NOT NULL THEN 1 ELSE 0 END) AS c_ymd,
                   SUM(CASE WHEN created_at IS NOT NULL THEN 1 ELSE 0 END) AS cr,
                   SUM(CASE WHEN progress > 0 THEN 1 ELSE 0 END) AS prog
            FROM user_entry
            GROUP BY status
            ORDER BY n DESC
            """
        ).fetchall()
        print(f"{'status':12s}{'entries':>10s}{'start_y':>9s}{'start_d':>9s}{'comp_y':>9s}{'comp_d':>9s}{'created':>9s}{'prog>0':>9s}")
        for st, n, sy, sd, cy, cd, cr, prog in rows:
            if n <= 0:
                continue
            print(
                f"{st:12s}{n:10d}"
                f"{sy/n:9.1%}{sd/n:9.1%}{cy/n:9.1%}{cd/n:9.1%}{cr/n:9.1%}{prog/n:9.1%}"
            )
    finally:
        con.close()
    return 0


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Fetch scoped non-reserved dated AniList lists for Wave 0b.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_fetch = sub.add_parser("fetch", help="Fetch dated lists for non-reserved dev evaluation readers.")
    p_fetch.add_argument("--source", required=True, help="Read-only path to .artifacts/coread-graph.db")
    p_fetch.add_argument("--out", required=True, help="Output SQLite DB (.artifacts/coread-temporal-eval.db)")
    p_fetch.add_argument("--exclude-reserve", default=up.DEFAULT_RESERVE_SPEC, help="Reserve spec to exclude")
    p_fetch.add_argument("--fold", default="0/4", help="Evaluation fold k/n (default 0/4)")
    p_fetch.add_argument("--users", type=int, default=6000, help="Target number of non-reserved readers to sample")
    p_fetch.add_argument("--min-entries", type=int, default=20, help="Minimum entries in coread-graph.db")
    p_fetch.add_argument("--seed", type=int, default=20261217, help="Deterministic sampling seed")
    p_fetch.add_argument("--batch", type=int, default=10, help="GraphQL aliases per request (default 10)")
    p_fetch.add_argument("--upm", type=int, default=28, help="Target alias units per minute (default 28; AniList limit is 30/min)")
    p_fetch.add_argument("--max-requests", type=int, default=0, help="Optional cap on HTTP requests per run")
    p_fetch.add_argument("--no-retry-errors", action="store_true", help="Do not retry prior fetch_status='error' rows")

    p_stats = sub.add_parser("stats", help="Print aggregate stats and fill rates for a temporal eval DB.")
    p_stats.add_argument("--db", required=True, help="Path to coread-temporal-eval.db")

    args = ap.parse_args(argv)
    if args.cmd == "stats":
        return print_stats(Path(args.db))

    source_path = Path(args.source).resolve()
    out_path = Path(args.out).resolve()
    if not source_path.exists():
        print(f"error: source DB not found: {source_path}", file=sys.stderr)
        return 2
    if source_path == out_path or (out_path.exists() and os.path.samefile(source_path, out_path)):
        print("error: --out must be a separate file from --source", file=sys.stderr)
        return 2
    if args.batch < 1 or args.batch > 25:
        print("error: --batch must be between 1 and 25", file=sys.stderr)
        return 2
    if args.upm < 1:
        print("error: --upm must be >= 1", file=sys.stderr)
        return 2
    if args.max_requests < 0:
        print("error: --max-requests must be >= 0", file=sys.stderr)
        return 2

    fold_idx, fold_count = parse_fold_spec(args.fold)
    norm_reserve = up.normalize_reserve_spec(args.exclude_reserve)
    if norm_reserve == "none":
        print("error: --exclude-reserve cannot be 'none' for temporal eval fetching", file=sys.stderr)
        return 2

    selected = select_eval_readers(
        source_db=source_path,
        reserve_spec=norm_reserve,
        fold_idx=fold_idx,
        fold_count=fold_count,
        min_entries=args.min_entries,
        max_users=args.users,
        seed=args.seed,
    )
    con = open_out_db(
        out_path,
        norm_reserve,
        f"{fold_idx}/{fold_count}",
        args.seed,
        min_entries=args.min_entries,
        selected=selected,
    )
    try:
        done_statuses = ("ok", "404_private") if not args.no_retry_errors else ("ok", "404_private", "error")
        done = {
            int(r[0])
            for r in con.execute(
                f"SELECT user_id FROM user_state WHERE fetch_status IN ({','.join('?' for _ in done_statuses)})",
                done_statuses,
            )
        }
        pending = [u for u in selected if u not in done]
        print(
            f"temporal fetch: selected={len(selected)} (fold {fold_idx}/{fold_count}, "
            f"excluding {norm_reserve}), already_done={len(selected) - len(pending)}, pending={len(pending)}",
            flush=True,
        )
        if not pending:
            return 0

        pacer = Pacer(upm=args.upm)
        budget = RequestBudget(args.max_requests)
        poster = lambda q, cost=1: post_graphql(q, pacer, cost=cost, budget=budget)

        total_ok = total_priv = total_err = total_entries = total_reqs = 0
        error_streak = 0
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
            total_ok += ok
            total_priv += priv
            total_err += err
            total_entries += ents

            if ok == 0 and priv == 0 and err > 0:
                error_streak += 1
                if error_streak >= 8:
                    print("\naborting: 8 consecutive failed batches", file=sys.stderr, flush=True)
                    return 1
            else:
                error_streak = 0

            done_now = min(offset + len(batch), len(pending))
            elapsed = max(1.0, time.monotonic() - started)
            rate = done_now / elapsed * 60.0
            eta_min = (len(pending) - done_now) / max(1e-6, rate)
            print(
                f"\rprogress: {done_now}/{len(pending)} users | ok={total_ok} priv={total_priv} "
                f"err={total_err} reqs={total_reqs} upm={pacer.upm} | {rate:.1f} u/min, ETA {eta_min:.1f}m   ",
                end="",
                flush=True,
            )

        print(
            f"\nfinished: ok={total_ok} priv={total_priv} err={total_err} "
            f"entries={total_entries} reqs={total_reqs}",
            flush=True,
        )
    finally:
        con.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
