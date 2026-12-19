#!/usr/bin/env python3
"""Read-only local coverage and edge-reconciliation audit for reco-graph.db and reco-edges.db
against a MangaBaka dump and optional embeddings.db."""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter, defaultdict
from contextlib import closing
from pathlib import Path
from typing import Any

from dist_common import connect_ro, read_meta

BAND_BOUNDS = ((2_000, "1-2k"), (5_000, "2k-5k"), (10_000, "5k-10k"),
               (20_000, "10k-20k"), (50_000, "20k-50k"), (100_000, "50k-100k"))
BAND_ORDER = [b for _, b in BAND_BOUNDS] + ["100k+", "unranked"]


def reco_graph_p90(sorted_vals: list[int]) -> int:
    """Matches RecoGraphCache.Percentile90: values[min(len - 1, int(len * 0.9))]."""
    return sorted_vals[min(len(sorted_vals) - 1, int(len(sorted_vals) * 0.9))] if sorted_vals else 0


def percentile(sorted_vals: list[int], q: float) -> float:
    if not sorted_vals:
        return 0.0
    idx = (len(sorted_vals) - 1) * q
    lo = int(idx)
    hi = min(len(sorted_vals) - 1, lo + 1)
    return sorted_vals[lo] * (1.0 - (idx - lo)) + sorted_vals[hi] * (idx - lo)


def pop_band(rank: int | None) -> str:
    if rank is None or rank <= 0:
        return "unranked"
    return next((name for lim, name in BAND_BOUNDS if rank <= lim), "100k+")


def _record_status(bucket: dict[str, int], status: str | None) -> None:
    bucket["total"] += 1
    if status is None:
        bucket["neverAttempted"] += 1
        return
    bucket["attempted"] += 1
    key = "resolved" if status in ("ok", "empty") else ("missing" if status == "missing" else "retryableError")
    bucket[key] += 1


def _update_owner(owners: dict[int, tuple[int, int]], remote_id: int | None, sid: int, pop_sort: int) -> None:
    if remote_id is not None and (remote_id not in owners or pop_sort < owners[remote_id][1]):
        owners[remote_id] = (sid, pop_sort)


def run_audit(graph_path: Path, edges_path: Path, dump_path: Path, embeddings_path: Path | None) -> dict[str, Any]:
    for label, path in (("Graph", graph_path), ("Edges", edges_path), ("Dump", dump_path), ("Embeddings", embeddings_path)):
        if path is not None and not path.exists():
            raise FileNotFoundError(f"{label} database not found: {path}")

    emb_ids: set[int] = set()
    if embeddings_path is not None:
        with closing(connect_ro(embeddings_path)) as ec:
            cols = {r[1] for r in ec.execute("PRAGMA table_info(series_vectors)")}
            id_col = "series_id" if "series_id" in cols else "id"
            emb_ids = {int(r[0]) for r in ec.execute(f"SELECT {id_col} FROM series_vectors")}

    with closing(connect_ro(graph_path)) as gconn, closing(connect_ro(edges_path)) as econn, closing(connect_ro(dump_path)) as dconn:
        # 1. Fetch state summary
        fetch_summary: dict[str, dict[str, Any]] = {}
        fetched_remote: dict[str, dict[int, tuple[str, int, str]]] = {"anilist": {}, "mal": {}}
        for prov, status, n, min_at, max_at in gconn.execute(
            "SELECT provider, status, COUNT(*), MIN(fetched_at), MAX(fetched_at) FROM fetch_state GROUP BY provider, status"
        ):
            e = fetch_summary.setdefault(prov, {"statuses": {}, "minFetchedAt": None, "maxFetchedAt": None})
            e["statuses"][status] = int(n)
            e["minFetchedAt"] = min(filter(None, (e["minFetchedAt"], min_at)), default=None)
            e["maxFetchedAt"] = max(filter(None, (e["maxFetchedAt"], max_at)), default=None)
        for prov, rid, status, mb_id, fetched_at in gconn.execute(
            "SELECT provider, remote_id, status, mangabaka_id, fetched_at FROM fetch_state"
        ):
            if prov in fetched_remote:
                fetched_remote[prov][int(rid)] = (status, int(mb_id), fetched_at)

        # 2. Exported edges summary
        edges_meta = read_meta(econn)
        al_only = mal_only = both_prov = reciprocal = votes_eq1_al = votes_eq1_mal = 0
        al_votes_nz, mal_votes_nz = [], []
        live_degree: Counter[int] = Counter()
        edge_nodes_all, edge_nodes_live = set(), set()

        pairs_raw = [
            (int(a), int(b), int(av), int(mv), int(d))
            for a, b, av, mv, d in econn.execute("SELECT a_id, b_id, anilist_votes, mal_votes, directions FROM pair")
        ]
        for a_id, b_id, av, mv, dirs in pairs_raw:
            edge_nodes_all.update((a_id, b_id))
            if av > 0 and mv > 0:
                both_prov += 1
            elif av > 0:
                al_only += 1
            elif mv > 0:
                mal_only += 1
            reciprocal += int(dirs >= 2)
            if av > 0:
                al_votes_nz.append(av)
                votes_eq1_al += int(av == 1)
            if mv > 0:
                mal_votes_nz.append(mv)
                votes_eq1_mal += int(mv == 1)

        al_votes_nz.sort()
        mal_votes_nz.sort()
        al_p90, mal_p90 = reco_graph_p90(al_votes_nz), reco_graph_p90(mal_votes_nz)
        mal_scale = (al_p90 / mal_p90) if (al_p90 > 0 and mal_p90 > 0) else 1.0

        below_min_votes = 0
        for a_id, b_id, av, mv, _ in pairs_raw:
            if av + (round(mv * mal_scale) if mv > 0 else 0) >= 2:
                edge_nodes_live.update((a_id, b_id))
                live_degree[a_id] += 1
                live_degree[b_id] += 1
            else:
                below_min_votes += 1

        # 3. Catalogue dump scan
        active_ids, merged_ids = set(), set()
        by_year: dict[int, dict[str, int]] = defaultdict(lambda: defaultdict(int))
        by_band: dict[str, dict[str, int]] = defaultdict(lambda: defaultdict(int))
        by_type: dict[str, dict[str, int]] = defaultdict(lambda: defaultdict(int))
        blank_bd = lambda: {"total": 0, "attempted": 0, "resolved": 0, "missing": 0, "retryableError": 0, "neverAttempted": 0}
        status_bd = {p: {k: blank_bd() for k in ("activeNonNovel", "rated", "indexed")} for p in ("anilist", "mal")}
        remapped = {"anilist": 0, "mal": 0}
        owners: dict[str, dict[int, tuple[int, int]]] = {"anilist": {}, "mal": {}}
        active_rows = []

        for sid, state, stype, year, pop, rating, al_id, mal_id, merged_with in dconn.execute(
            "SELECT id, state, type, year, popularity_global_current, rating, "
            "source_anilist_id, source_my_anime_list_id, merged_with FROM series"
        ):
            sid, state, stype = int(sid), state or "", stype or "other"
            if state == "merged" or merged_with is not None:
                merged_ids.add(sid)
            if state != "active" or stype == "novel":
                continue
            active_ids.add(sid)
            pop_i = int(pop) if pop is not None else None
            pop_sort = pop_i if pop_i is not None else 10**9
            al_i = int(al_id) if al_id is not None else None
            mal_i = int(mal_id) if mal_id is not None else None
            active_rows.append((sid, stype, int(year) if year is not None else None, pop_i, al_i, mal_i, rating is not None))
            _update_owner(owners["anilist"], al_i, sid, pop_sort)
            _update_owner(owners["mal"], mal_i, sid, pop_sort)

        for sid, stype, year, pop, al_id, mal_id, is_rated in active_rows:
            is_indexed = sid in emb_ids
            for prov, rid in (("anilist", al_id), ("mal", mal_id)):
                if rid is not None and owners[prov][rid][0] == sid:
                    entry = fetched_remote[prov].get(rid)
                    st = entry[0] if entry is not None else None
                    _record_status(status_bd[prov]["activeNonNovel"], st)
                    if is_rated:
                        _record_status(status_bd[prov]["rated"], st)
                    if is_indexed:
                        _record_status(status_bd[prov]["indexed"], st)
                    if entry is not None and entry[1] != sid:
                        remapped[prov] += 1

            if is_indexed:
                al_entry = fetched_remote["anilist"].get(al_id) if al_id is not None else None
                al_st = al_entry[0] if al_entry is not None else None
                al_res = al_st in ("ok", "empty")
                buckets = [by_band[pop_band(pop)], by_type[stype]]
                if year is not None and 2020 <= year <= 2026:
                    buckets.append(by_year[year])
                hits = [k for k, cond in (
                    ("indexed", True), ("has_al", al_id is not None), ("al_fetched", al_entry is not None),
                    ("al_resolved", al_res), ("al_missing", al_st == "missing"),
                    ("al_error", al_st is not None and not al_res), ("al_unfetched", al_id is not None and al_entry is None),
                    ("edge_any", sid in edge_nodes_all), ("edge_live", sid in edge_nodes_live),
                ) if cond]
                for bkt in buckets:
                    for k in hits:
                        bkt[k] += 1

        # 4. Stale / merged / inactive endpoints
        live_degs = sorted(live_degree.values())
        pair_total = len(pairs_raw)
        return {
            "inputs": {
                "graph": str(graph_path), "edges": str(edges_path), "dump": str(dump_path),
                "embeddings": str(embeddings_path) if embeddings_path else None,
            },
            "fetchState": fetch_summary,
            "edgesMeta": edges_meta,
            "pairAnatomy": {
                "totalPairs": pair_total, "anilistOnly": al_only, "malOnly": mal_only,
                "bothProviders": both_prov, "reciprocal": reciprocal, "oneWay": pair_total - reciprocal,
                "anilistP90": al_p90, "malP90": mal_p90, "malScale": round(mal_scale, 4),
                "belowMinVotes2": below_min_votes, "livePairsGe2": pair_total - below_min_votes,
                "anilistVotesEq1": votes_eq1_al, "malVotesEq1": votes_eq1_mal,
                "liveDegree": {
                    "nodes": len(live_degs), "p50": round(percentile(live_degs, 0.50), 1),
                    "p90": round(percentile(live_degs, 0.90), 1), "p99": round(percentile(live_degs, 0.99), 1),
                    "max": live_degs[-1] if live_degs else 0,
                },
            },
            "catalogueCoverage": {
                "activeNonNovel": len(active_ids), "indexedSeries": len(emb_ids),
                "edgeNodesAll": len(edge_nodes_all), "edgeNodesLive": len(edge_nodes_live),
                "indexedWithAnyEdge": len(edge_nodes_all & emb_ids), "indexedWithLiveEdge": len(edge_nodes_live & emb_ids),
                "unfetchedAniList": {k: v["neverAttempted"] for k, v in status_bd["anilist"].items()},
                "unfetchedMal": {k: v["neverAttempted"] for k, v in status_bd["mal"].items()},
                "aniListFetchBreakdown": status_bd["anilist"], "malFetchBreakdown": status_bd["mal"],
            },
            "reconciliationRisks": {
                "stalePairsWithInactiveEndpoint": sum(1 for a, b, *_ in pairs_raw if a not in active_ids or b not in active_ids),
                "stalePairsWithMergedEndpoint": sum(1 for a, b, *_ in pairs_raw if a in merged_ids or b in merged_ids),
                "edgeNodesInactive": len(edge_nodes_all - active_ids),
                "edgeNodesMerged": len(edge_nodes_all & merged_ids),
                "fetchStateRemappedAniList": remapped["anilist"],
                "fetchStateRemappedMal": remapped["mal"],
            },
            "indexedByYear": {str(y): dict(by_year[y]) for y in sorted(by_year)},
            "indexedByPopBand": {b: dict(by_band[b]) for b in BAND_ORDER if b in by_band},
            "indexedByType": {t: dict(by_type[t]) for t in sorted(by_type)},
        }


def print_summary(r: dict[str, Any]) -> None:
    print("=== Vote Graph Local Coverage & Reconciliation Audit ===")
    for prov, info in sorted(r["fetchState"].items()):
        print(f"fetch_state[{prov}]: {info['statuses']}  range={info['minFetchedAt']} .. {info['maxFetchedAt']}")
    pa, cc = r["pairAnatomy"], r["catalogueCoverage"]
    pt, idx = max(1, pa["totalPairs"]), max(1, cc["indexedSeries"])
    print(f"pairs: total={pa['totalPairs']:,}  al_only={pa['anilistOnly']:,}  mal_only={pa['malOnly']:,}  "
          f"both={pa['bothProviders']:,}  reciprocal={pa['reciprocal']:,} ({100.0 * pa['reciprocal'] / pt:.1f}%)")
    print(f"minVotes>=2 (al_p90={pa['anilistP90']}, mal_p90={pa['malP90']}, scale={pa['malScale']}): "
          f"live={pa['livePairsGe2']:,}  dropped_lt2={pa['belowMinVotes2']:,} ({100.0 * pa['belowMinVotes2'] / pt:.1f}%)  "
          f"live_deg={pa['liveDegree']}")
    print(f"indexed coverage: any_edge={cc['indexedWithAnyEdge']:,}/{cc['indexedSeries']:,} ({100.0 * cc['indexedWithAnyEdge'] / idx:.1f}%)  "
          f"live_edge={cc['indexedWithLiveEdge']:,}/{cc['indexedSeries']:,} ({100.0 * cc['indexedWithLiveEdge'] / idx:.1f}%)")
    print(f"unfetched AniList: {cc['unfetchedAniList']}\nunfetched MAL:     {cc['unfetchedMal']}\nreconciliation:    {r['reconciliationRisks']}")
    for title, table, kw, nw in (
        ("release year (2020-2026)", r["indexedByYear"], 4, 5),
        ("popularity band", r["indexedByPopBand"], 8, 6),
        ("type", r["indexedByType"], 8, 6),
    ):
        print(f"\nIndexed coverage by {title}:")
        for k, d in table.items():
            n = max(1, d["indexed"])
            print(f"  {k:{kw}s}: indexed={d['indexed']:{nw}d}  al_unfetched={d.get('al_unfetched', 0):4d}  "
                  f"any_edge={100.0 * d.get('edge_any', 0) / n:5.1f}%  live_edge={100.0 * d.get('edge_live', 0) / n:5.1f}%")


def main() -> int:
    ap = argparse.ArgumentParser(description="Read-only local coverage audit of reco-graph.db and reco-edges.db.")
    ap.add_argument("--graph", type=Path, required=True, help="Path to reco-graph.db")
    ap.add_argument("--edges", type=Path, required=True, help="Path to reco-edges.db")
    ap.add_argument("--dump", type=Path, required=True, help="Path to mangabaka.db")
    ap.add_argument("--embeddings", type=Path, default=None, help="Optional path to embeddings.db")
    ap.add_argument("--json-out", type=Path, default=None, help="Optional JSON output path")
    args = ap.parse_args()

    if args.json_out is not None:
        out_res = args.json_out.resolve()
        for inp in [args.graph, args.edges, args.dump] + ([args.embeddings] if args.embeddings else []):
            if out_res == inp.resolve():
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
