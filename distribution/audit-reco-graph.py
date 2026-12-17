#!/usr/bin/env python3
"""
Local-only read-only coverage and edge-reconciliation audit for the vote graph
(.artifacts/reco-graph.db and .artifacts/reco-edges.db) against a MangaBaka dump
and optional embeddings.db.

Makes zero network requests and opens every SQLite database strictly read-only.
"""

from __future__ import annotations

import argparse
import json
import sqlite3
import sys
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any


def open_ro(path: Path) -> sqlite3.Connection:
    uri = f"file:{path.resolve().as_posix()}?mode=ro"
    conn = sqlite3.connect(uri, uri=True)
    conn.row_factory = sqlite3.Row
    return conn


def reco_graph_p90(sorted_vals: list[int]) -> int:
    """Matches RecoGraphCache.Percentile90: values[min(len - 1, int(len * 0.9))]."""
    if not sorted_vals:
        return 0
    return sorted_vals[min(len(sorted_vals) - 1, int(len(sorted_vals) * 0.9))]


def percentile(sorted_vals: list[int], q: float) -> float:
    if not sorted_vals:
        return 0.0
    idx = (len(sorted_vals) - 1) * q
    lo = int(idx)
    hi = min(len(sorted_vals) - 1, lo + 1)
    frac = idx - lo
    return sorted_vals[lo] * (1.0 - frac) + sorted_vals[hi] * frac


def pop_band(rank: int | None) -> str:
    if rank is None or rank <= 0:
        return "unranked"
    if rank <= 2_000:
        return "1-2k"
    if rank <= 5_000:
        return "2k-5k"
    if rank <= 10_000:
        return "5k-10k"
    if rank <= 20_000:
        return "10k-20k"
    if rank <= 50_000:
        return "20k-50k"
    if rank <= 100_000:
        return "50k-100k"
    return "100k+"


BAND_ORDER = ["1-2k", "2k-5k", "5k-10k", "10k-20k", "20k-50k", "50k-100k", "100k+", "unranked"]


def run_audit(
    graph_path: Path,
    edges_path: Path,
    dump_path: Path,
    embeddings_path: Path | None,
) -> dict[str, Any]:
    for label, path in (
        ("Graph", graph_path),
        ("Edges", edges_path),
        ("Dump", dump_path),
        ("Embeddings", embeddings_path),
    ):
        if path is not None and not path.exists():
            raise FileNotFoundError(f"{label} database not found: {path}")

    gconn = open_ro(graph_path)
    econn = open_ro(edges_path)
    dconn = open_ro(dump_path)
    emb_ids: set[int] = set()
    try:
        if embeddings_path is not None:
            emb_conn = open_ro(embeddings_path)
            try:
                cols = {r[1] for r in emb_conn.execute("PRAGMA table_info(series_vectors)")}
                id_col = "series_id" if "series_id" in cols else "id"
                emb_ids = {int(r[0]) for r in emb_conn.execute(f"SELECT {id_col} FROM series_vectors")}
            finally:
                emb_conn.close()
        # 1. Fetch state summary from reco-graph.db
        fetch_summary: dict[str, dict[str, Any]] = {}
        fetched_remote: dict[str, dict[int, tuple[str, int, str]]] = {"anilist": {}, "mal": {}}
        for row in gconn.execute(
            "SELECT provider, status, COUNT(*) AS n, MIN(fetched_at) AS min_at, MAX(fetched_at) AS max_at "
            "FROM fetch_state GROUP BY provider, status"
        ):
            prov = row["provider"]
            entry = fetch_summary.setdefault(prov, {"statuses": {}, "minFetchedAt": None, "maxFetchedAt": None})
            entry["statuses"][row["status"]] = int(row["n"])
            if row["min_at"] and (entry["minFetchedAt"] is None or row["min_at"] < entry["minFetchedAt"]):
                entry["minFetchedAt"] = row["min_at"]
            if row["max_at"] and (entry["maxFetchedAt"] is None or row["max_at"] > entry["maxFetchedAt"]):
                entry["maxFetchedAt"] = row["max_at"]

        for row in gconn.execute("SELECT provider, remote_id, status, mangabaka_id, fetched_at FROM fetch_state"):
            prov = row["provider"]
            if prov in fetched_remote:
                fetched_remote[prov][int(row["remote_id"])] = (
                    row["status"],
                    int(row["mangabaka_id"]),
                    row["fetched_at"],
                )

        # 2. Exported edges summary from reco-edges.db
        edges_meta = {r["key"]: r["value"] for r in econn.execute("SELECT key, value FROM meta")}
        pair_total = 0
        al_only = 0
        mal_only = 0
        both_prov = 0
        reciprocal = 0
        one_way = 0
        votes_eq1_al = 0
        votes_eq1_mal = 0
        al_votes_nonzero: list[int] = []
        mal_votes_nonzero: list[int] = []
        all_degree: Counter[int] = Counter()
        live_degree: Counter[int] = Counter()  # edges clearing MinVotes=2 after p90 scaling
        edge_nodes_all: set[int] = set()
        edge_nodes_live: set[int] = set()

        pairs_raw: list[tuple[int, int, int, int, int]] = []
        for a_id, b_id, av, mv, dirs in econn.execute(
            "SELECT a_id, b_id, anilist_votes, mal_votes, directions FROM pair"
        ):
            a_id = int(a_id)
            b_id = int(b_id)
            av = int(av)
            mv = int(mv)
            dirs = int(dirs)
            pairs_raw.append((a_id, b_id, av, mv, dirs))
            pair_total += 1
            edge_nodes_all.add(a_id)
            edge_nodes_all.add(b_id)
            all_degree[a_id] += 1
            all_degree[b_id] += 1
            if av > 0 and mv > 0:
                both_prov += 1
            elif av > 0:
                al_only += 1
            elif mv > 0:
                mal_only += 1
            if dirs >= 2:
                reciprocal += 1
            else:
                one_way += 1
            if av > 0:
                al_votes_nonzero.append(av)
                if av == 1:
                    votes_eq1_al += 1
            if mv > 0:
                mal_votes_nonzero.append(mv)
                if mv == 1:
                    votes_eq1_mal += 1

        al_votes_nonzero.sort()
        mal_votes_nonzero.sort()
        al_p90 = reco_graph_p90(al_votes_nonzero)
        mal_p90 = reco_graph_p90(mal_votes_nonzero)
        mal_scale = (al_p90 / mal_p90) if (al_p90 > 0 and mal_p90 > 0) else 1.0

        below_min_votes = 0
        for a_id, b_id, av, mv, _ in pairs_raw:
            combined = av + (round(mv * mal_scale) if mv > 0 else 0)
            if combined >= 2:
                edge_nodes_live.add(a_id)
                edge_nodes_live.add(b_id)
                live_degree[a_id] += 1
                live_degree[b_id] += 1
            else:
                below_min_votes += 1

        # 3. Catalogue dump scan (active non-novel + merged/inactive reconciliation)
        active_ids: set[int] = set()
        merged_ids: set[int] = set()
        inactive_ids: set[int] = set()
        by_year: dict[int, dict[str, int]] = defaultdict(lambda: defaultdict(int))
        by_band: dict[str, dict[str, int]] = defaultdict(lambda: defaultdict(int))
        by_type: dict[str, dict[str, int]] = defaultdict(lambda: defaultdict(int))

        unfetched_al_all = 0
        unfetched_al_rated = 0
        unfetched_al_indexed = 0
        unfetched_mal_all = 0
        unfetched_mal_rated = 0
        unfetched_mal_indexed = 0
        remapped_al = 0
        remapped_mal = 0

        def blank_fetch_breakdown() -> dict[str, int]:
            return {
                "total": 0,
                "attempted": 0,
                "resolved": 0,
                "missing": 0,
                "retryableError": 0,
                "neverAttempted": 0,
            }

        def record_fetch_status(bucket: dict[str, int], status: str | None) -> None:
            bucket["total"] += 1
            if status is None:
                bucket["neverAttempted"] += 1
                return
            bucket["attempted"] += 1
            if status in ("ok", "empty"):
                bucket["resolved"] += 1
            elif status == "missing":
                bucket["missing"] += 1
            else:
                bucket["retryableError"] += 1

        al_status_breakdown = {
            "activeNonNovel": blank_fetch_breakdown(),
            "rated": blank_fetch_breakdown(),
            "indexed": blank_fetch_breakdown(),
        }
        mal_status_breakdown = {
            "activeNonNovel": blank_fetch_breakdown(),
            "rated": blank_fetch_breakdown(),
            "indexed": blank_fetch_breakdown(),
        }

        # Track popularity-ordered deduplication of remote ids just like fetch-reco-graph.cs
        al_owner: dict[int, tuple[int, int]] = {}
        mal_owner: dict[int, tuple[int, int]] = {}
        active_rows: list[tuple[int, str, int | None, int | None, int | None, int | None, float | None]] = []

        for row in dconn.execute(
            "SELECT id, state, type, year, popularity_global_current, rating, "
            "source_anilist_id, source_my_anime_list_id, merged_with FROM series"
        ):
            sid = int(row["id"])
            state = row["state"] or ""
            stype = row["type"] or "other"
            if state == "merged" or row["merged_with"] is not None:
                merged_ids.add(sid)
            if state != "active" or stype == "novel":
                if state != "active":
                    inactive_ids.add(sid)
                continue

            active_ids.add(sid)
            pop = int(row["popularity_global_current"]) if row["popularity_global_current"] is not None else None
            pop_sort = pop if pop is not None else 10**9
            al_id = int(row["source_anilist_id"]) if row["source_anilist_id"] is not None else None
            mal_id = int(row["source_my_anime_list_id"]) if row["source_my_anime_list_id"] is not None else None
            year = int(row["year"]) if row["year"] is not None else None
            rating = float(row["rating"]) if row["rating"] is not None else None

            active_rows.append((sid, stype, year, pop, al_id, mal_id, rating))
            if al_id is not None:
                prev = al_owner.get(al_id)
                if prev is None or pop_sort < prev[1]:
                    al_owner[al_id] = (sid, pop_sort)
            if mal_id is not None:
                prev = mal_owner.get(mal_id)
                if prev is None or pop_sort < prev[1]:
                    mal_owner[mal_id] = (sid, pop_sort)

        for sid, stype, year, pop, al_id, mal_id, rating in active_rows:
            is_rated = rating is not None
            is_indexed = sid in emb_ids
            has_any_edge = sid in edge_nodes_all
            has_live_edge = sid in edge_nodes_live
            al_entry = fetched_remote["anilist"].get(al_id) if al_id is not None else None
            mal_entry = fetched_remote["mal"].get(mal_id) if mal_id is not None else None
            al_status = al_entry[0] if al_entry is not None else None
            mal_status = mal_entry[0] if mal_entry is not None else None
            al_fetched = al_entry is not None
            mal_fetched = mal_entry is not None
            al_resolved = al_status in ("ok", "empty")

            if al_id is not None and al_owner[al_id][0] == sid:
                record_fetch_status(al_status_breakdown["activeNonNovel"], al_status)
                if is_rated:
                    record_fetch_status(al_status_breakdown["rated"], al_status)
                if is_indexed:
                    record_fetch_status(al_status_breakdown["indexed"], al_status)
                if not al_fetched:
                    unfetched_al_all += 1
                    if is_rated:
                        unfetched_al_rated += 1
                    if is_indexed:
                        unfetched_al_indexed += 1
                else:
                    if al_entry[1] != sid:
                        remapped_al += 1

            if mal_id is not None and mal_owner[mal_id][0] == sid:
                record_fetch_status(mal_status_breakdown["activeNonNovel"], mal_status)
                if is_rated:
                    record_fetch_status(mal_status_breakdown["rated"], mal_status)
                if is_indexed:
                    record_fetch_status(mal_status_breakdown["indexed"], mal_status)
                if not mal_fetched:
                    unfetched_mal_all += 1
                    if is_rated:
                        unfetched_mal_rated += 1
                    if is_indexed:
                        unfetched_mal_indexed += 1
                else:
                    if mal_entry[1] != sid:
                        remapped_mal += 1

            if is_indexed:
                b = pop_band(pop)
                for bucket in (by_band[b], by_type[stype]):
                    bucket["indexed"] += 1
                    if al_id is not None:
                        bucket["has_al"] += 1
                    if al_fetched:
                        bucket["al_fetched"] += 1
                    if al_resolved:
                        bucket["al_resolved"] += 1
                    if al_status == "missing":
                        bucket["al_missing"] += 1
                    elif al_status is not None and not al_resolved:
                        bucket["al_error"] += 1
                    if al_id is not None and not al_fetched:
                        bucket["al_unfetched"] += 1
                    if has_any_edge:
                        bucket["edge_any"] += 1
                    if has_live_edge:
                        bucket["edge_live"] += 1

                if year is not None and 2020 <= year <= 2026:
                    yb = by_year[year]
                    yb["indexed"] += 1
                    if al_id is not None:
                        yb["has_al"] += 1
                    if al_fetched:
                        yb["al_fetched"] += 1
                    if al_resolved:
                        yb["al_resolved"] += 1
                    if al_status == "missing":
                        yb["al_missing"] += 1
                    elif al_status is not None and not al_resolved:
                        yb["al_error"] += 1
                    if al_id is not None and not al_fetched:
                        yb["al_unfetched"] += 1
                    if has_any_edge:
                        yb["edge_any"] += 1
                    if has_live_edge:
                        yb["edge_live"] += 1

        # 4. Stale / merged / inactive endpoints in exported reco-edges.db and working reco-graph.db
        stale_pairs_inactive = 0
        stale_pairs_merged = 0
        for a_id, b_id, _, _, _ in pairs_raw:
            if a_id not in active_ids or b_id not in active_ids:
                stale_pairs_inactive += 1
            if a_id in merged_ids or b_id in merged_ids:
                stale_pairs_merged += 1

        edge_nodes_inactive = len(edge_nodes_all - active_ids)
        edge_nodes_merged = len(edge_nodes_all & merged_ids)
        edge_nodes_in_index = len(edge_nodes_all & emb_ids)
        edge_nodes_live_in_index = len(edge_nodes_live & emb_ids)

        live_degs = sorted(live_degree.values())
        deg_summary = {
            "nodes": len(live_degs),
            "p50": round(percentile(live_degs, 0.50), 1),
            "p90": round(percentile(live_degs, 0.90), 1),
            "p99": round(percentile(live_degs, 0.99), 1),
            "max": live_degs[-1] if live_degs else 0,
        }

        return {
            "inputs": {
                "graph": str(graph_path),
                "edges": str(edges_path),
                "dump": str(dump_path),
                "embeddings": str(embeddings_path) if embeddings_path else None,
            },
            "fetchState": fetch_summary,
            "edgesMeta": edges_meta,
            "pairAnatomy": {
                "totalPairs": pair_total,
                "anilistOnly": al_only,
                "malOnly": mal_only,
                "bothProviders": both_prov,
                "reciprocal": reciprocal,
                "oneWay": one_way,
                "anilistP90": al_p90,
                "malP90": mal_p90,
                "malScale": round(mal_scale, 4),
                "belowMinVotes2": below_min_votes,
                "livePairsGe2": pair_total - below_min_votes,
                "anilistVotesEq1": votes_eq1_al,
                "malVotesEq1": votes_eq1_mal,
                "liveDegree": deg_summary,
            },
            "catalogueCoverage": {
                "activeNonNovel": len(active_ids),
                "indexedSeries": len(emb_ids),
                "edgeNodesAll": len(edge_nodes_all),
                "edgeNodesLive": len(edge_nodes_live),
                "indexedWithAnyEdge": edge_nodes_in_index,
                "indexedWithLiveEdge": edge_nodes_live_in_index,
                "unfetchedAniList": {
                    "activeNonNovel": unfetched_al_all,
                    "rated": unfetched_al_rated,
                    "indexed": unfetched_al_indexed,
                },
                "unfetchedMal": {
                    "activeNonNovel": unfetched_mal_all,
                    "rated": unfetched_mal_rated,
                    "indexed": unfetched_mal_indexed,
                },
                "aniListFetchBreakdown": al_status_breakdown,
                "malFetchBreakdown": mal_status_breakdown,
            },
            "reconciliationRisks": {
                "stalePairsWithInactiveEndpoint": stale_pairs_inactive,
                "stalePairsWithMergedEndpoint": stale_pairs_merged,
                "edgeNodesInactive": edge_nodes_inactive,
                "edgeNodesMerged": edge_nodes_merged,
                "fetchStateRemappedAniList": remapped_al,
                "fetchStateRemappedMal": remapped_mal,
            },
            "indexedByYear": {str(y): dict(by_year[y]) for y in sorted(by_year)},
            "indexedByPopBand": {b: dict(by_band[b]) for b in BAND_ORDER if b in by_band},
            "indexedByType": {t: dict(by_type[t]) for t in sorted(by_type)},
        }
    finally:
        gconn.close()
        econn.close()
        dconn.close()


def print_summary(r: dict[str, Any]) -> None:
    print("=== Vote Graph Local Coverage & Reconciliation Audit ===")
    for prov, info in sorted(r["fetchState"].items()):
        print(f"fetch_state[{prov}]: {info['statuses']}  range={info['minFetchedAt']} .. {info['maxFetchedAt']}")
    pa = r["pairAnatomy"]
    print(
        f"pairs: total={pa['totalPairs']:,}  al_only={pa['anilistOnly']:,}  mal_only={pa['malOnly']:,}  "
        f"both={pa['bothProviders']:,}  reciprocal={pa['reciprocal']:,} ({100.0*pa['reciprocal']/max(1,pa['totalPairs']):.1f}%)"
    )
    print(
        f"minVotes>=2 (al_p90={pa['anilistP90']}, mal_p90={pa['malP90']}, scale={pa['malScale']}): "
        f"live={pa['livePairsGe2']:,}  dropped_lt2={pa['belowMinVotes2']:,} ({100.0*pa['belowMinVotes2']/max(1,pa['totalPairs']):.1f}%)  "
        f"live_deg={pa['liveDegree']}"
    )
    cc = r["catalogueCoverage"]
    idx = max(1, cc["indexedSeries"])
    print(
        f"indexed coverage: any_edge={cc['indexedWithAnyEdge']:,}/{cc['indexedSeries']:,} "
        f"({100.0*cc['indexedWithAnyEdge']/idx:.1f}%)  "
        f"live_edge={cc['indexedWithLiveEdge']:,}/{cc['indexedSeries']:,} "
        f"({100.0*cc['indexedWithLiveEdge']/idx:.1f}%)"
    )
    print(f"unfetched AniList: {cc['unfetchedAniList']}")
    print(f"unfetched MAL:     {cc['unfetchedMal']}")
    print(f"reconciliation:    {r['reconciliationRisks']}")
    print("\nIndexed coverage by release year (2020-2026):")
    for y, d in r["indexedByYear"].items():
        n = max(1, d["indexed"])
        print(
            f"  {y}: indexed={d['indexed']:5d}  al_unfetched={d.get('al_unfetched', 0):4d}  "
            f"any_edge={100.0*d.get('edge_any',0)/n:5.1f}%  live_edge={100.0*d.get('edge_live',0)/n:5.1f}%"
        )
    print("\nIndexed coverage by popularity band:")
    for b, d in r["indexedByPopBand"].items():
        n = max(1, d["indexed"])
        print(
            f"  {b:8s}: indexed={d['indexed']:6d}  al_unfetched={d.get('al_unfetched', 0):4d}  "
            f"any_edge={100.0*d.get('edge_any',0)/n:5.1f}%  live_edge={100.0*d.get('edge_live',0)/n:5.1f}%"
        )
    print("\nIndexed coverage by type:")
    for t, d in r["indexedByType"].items():
        n = max(1, d["indexed"])
        print(
            f"  {t:8s}: indexed={d['indexed']:6d}  al_unfetched={d.get('al_unfetched', 0):4d}  "
            f"any_edge={100.0*d.get('edge_any',0)/n:5.1f}%  live_edge={100.0*d.get('edge_live',0)/n:5.1f}%"
        )


def main() -> int:
    ap = argparse.ArgumentParser(description="Read-only local coverage audit of reco-graph.db and reco-edges.db.")
    ap.add_argument("--graph", type=Path, required=True, help="Path to reco-graph.db")
    ap.add_argument("--edges", type=Path, required=True, help="Path to reco-edges.db")
    ap.add_argument("--dump", type=Path, required=True, help="Path to mangabaka.db")
    ap.add_argument("--embeddings", type=Path, default=None, help="Optional path to embeddings.db")
    ap.add_argument("--json-out", type=Path, default=None, help="Optional JSON output path")
    args = ap.parse_args()

    if args.json_out is not None:
        out_resolved = args.json_out.resolve()
        input_paths = [args.graph, args.edges, args.dump] + ([args.embeddings] if args.embeddings is not None else [])
        for inp in input_paths:
            if out_resolved == inp.resolve():
                print(f"error: --json-out ({args.json_out}) must not overwrite input database {inp}", file=sys.stderr)
                return 2

    try:
        result = run_audit(args.graph, args.edges, args.dump, args.embeddings)
    except FileNotFoundError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    print_summary(result)
    if args.json_out is not None:
        args.json_out.parent.mkdir(parents=True, exist_ok=True)
        args.json_out.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
