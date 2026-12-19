#!/usr/bin/env python3
"""Unit tests for distribution/audit-reco-graph.py using synthetic temp SQLite DBs."""

from __future__ import annotations

import sqlite3
import subprocess
import sys
import tempfile
from contextlib import closing
from pathlib import Path

from dist_common import load_script


def _mk_dbs(root: Path, fetch_rows: list[tuple], pair_rows: list[tuple], series_rows: list[tuple], emb_ids: list[int]):
    graph, edges, dump, emb = root / "reco-graph.db", root / "reco-edges.db", root / "mangabaka.db", root / "embeddings.db"
    with closing(sqlite3.connect(graph)) as c:
        c.execute(
            "CREATE TABLE fetch_state (provider TEXT NOT NULL, remote_id INTEGER NOT NULL, "
            "mangabaka_id INTEGER NOT NULL, status TEXT NOT NULL, edges INTEGER NOT NULL DEFAULT 0, "
            "unmapped INTEGER NOT NULL DEFAULT 0, fetched_at TEXT NOT NULL, note TEXT, PRIMARY KEY (provider, remote_id))"
        )
        c.executemany("INSERT INTO fetch_state VALUES (?, ?, ?, ?, ?, ?, ?, ?)", fetch_rows)
        c.commit()
    with closing(sqlite3.connect(edges)) as c:
        c.executescript(
            "CREATE TABLE pair (a_id INTEGER NOT NULL, b_id INTEGER NOT NULL, anilist_votes INTEGER NOT NULL DEFAULT 0, "
            "mal_votes INTEGER NOT NULL DEFAULT 0, directions INTEGER NOT NULL DEFAULT 1, PRIMARY KEY (a_id, b_id));"
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
            "INSERT INTO meta VALUES ('generatedAt', '2026-10-26T00:00:00Z');"
        )
        c.executemany("INSERT INTO pair VALUES (?, ?, ?, ?, ?)", pair_rows)
        c.commit()
    with closing(sqlite3.connect(dump)) as c:
        c.execute(
            "CREATE TABLE series (id INTEGER PRIMARY KEY, state TEXT, type TEXT, year INTEGER, "
            "popularity_global_current INTEGER, rating REAL, source_anilist_id INTEGER, "
            "source_my_anime_list_id INTEGER, merged_with INTEGER)"
        )
        c.executemany("INSERT INTO series VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)", series_rows)
        c.commit()
    with closing(sqlite3.connect(emb)) as c:
        c.execute("CREATE TABLE series_vectors (id INTEGER PRIMARY KEY)")
        c.executemany("INSERT INTO series_vectors VALUES (?)", [(i,) for i in emb_ids])
        c.commit()
    return graph, edges, dump, emb


def test_audit_counts_unfetched_live_and_reconciliation():
    mod = load_script("audit-reco-graph.py")
    with tempfile.TemporaryDirectory() as td:
        graph, edges, dump, emb = _mk_dbs(
            Path(td),
            fetch_rows=[
                ("anilist", 1001, 1, "ok", 2, 0, "2026-09-20T00:00:00Z", None),
                ("anilist", 1002, 999, "ok", 1, 0, "2026-09-24T00:00:00Z", None),
                ("mal", 2001, 1, "ok", 1, 0, "2026-09-02T00:00:00Z", None),
            ],
            pair_rows=[(1, 2, 5, 2, 2), (1, 3, 1, 0, 1), (1, 99, 4, 0, 1)],
            series_rows=[
                (1, "active", "manga", 2024, 500, 82.0, 1001, 2001, None),
                (2, "active", "manhwa", 2025, 3000, 78.0, 1002, None, None),
                (3, "active", "manga", 2026, 8000, 75.0, 1003, 2003, None),
                (4, "active", "novel", 2026, 100, 90.0, 1004, 2004, None),
                (99, "merged", "manga", 2020, 4000, 70.0, None, None, 1),
            ],
            emb_ids=[1, 2, 3],
        )
        res = mod.run_audit(graph, edges, dump, emb)
        pa, cc, rr = res["pairAnatomy"], res["catalogueCoverage"], res["reconciliationRisks"]
        assert (pa["totalPairs"], pa["bothProviders"], pa["anilistOnly"], pa["reciprocal"], pa["belowMinVotes2"], pa["livePairsGe2"]) == (3, 1, 2, 1, 1, 2)
        assert (cc["activeNonNovel"], cc["indexedSeries"]) == (3, 3)
        assert cc["unfetchedAniList"] == {"activeNonNovel": 1, "rated": 1, "indexed": 1}
        assert cc["unfetchedMal"] == {"activeNonNovel": 1, "rated": 1, "indexed": 1}
        assert (rr["stalePairsWithInactiveEndpoint"], rr["stalePairsWithMergedEndpoint"], rr["edgeNodesMerged"],
                rr["fetchStateRemappedAniList"], rr["fetchStateRemappedMal"]) == (1, 1, 1, 1, 0)


def test_p90_matches_recograph_cache_and_status_breakdown_and_missing_embeddings():
    mod = load_script("audit-reco-graph.py")
    # Boundary n=10: RecoGraphCache.Percentile90 uses min(n-1, int(n * 0.9)) = index 9 (value 10).
    assert mod.reco_graph_p90([1, 1, 1, 1, 1, 1, 1, 1, 1, 10]) == 10
    assert mod.reco_graph_p90([]) == 0

    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        # 10 AniList pairs (nine votes=1, one votes=10 -> al_p90=10), 10 MAL pairs (mal_p90=5 -> mal_scale=2.0).
        graph, edges, dump, emb = _mk_dbs(
            root,
            fetch_rows=[
                ("anilist", 1001, 1, "ok", 1, 0, "2026-09-20T00:00:00Z", None),
                ("anilist", 1002, 2, "empty", 0, 0, "2026-09-20T00:00:00Z", None),
                ("anilist", 1003, 3, "missing", 0, 0, "2026-09-20T00:00:00Z", None),
                ("anilist", 1004, 4, "error", 0, 0, "2026-09-20T00:00:00Z", "429"),
            ],
            pair_rows=[
                (1, 2, 10, 5, 2), (1, 3, 1, 5, 1), (1, 4, 1, 5, 1), (1, 5, 1, 5, 1),
                (2, 3, 1, 5, 1), (2, 4, 1, 5, 1), (2, 5, 1, 5, 1),
                (3, 4, 1, 5, 1), (3, 5, 1, 5, 1), (4, 5, 1, 1, 1),
            ],
            series_rows=[(i, "active", "manga", 2024, 400 + i * 100, 80.0, 1000 + i, None, None) for i in range(1, 6)],
            emb_ids=[1, 2, 3, 4, 5],
        )
        res = mod.run_audit(graph, edges, dump, emb)
        pa = res["pairAnatomy"]
        assert (pa["anilistP90"], pa["malP90"], pa["malScale"], pa["belowMinVotes2"], pa["livePairsGe2"]) == (10, 5, 2.0, 0, 10)
        assert res["catalogueCoverage"]["aniListFetchBreakdown"]["indexed"] == {
            "total": 5, "attempted": 4, "resolved": 2, "missing": 1, "retryableError": 1, "neverAttempted": 1,
        }

        try:
            mod.run_audit(graph, edges, dump, root / "does-not-exist.db")
            raise AssertionError("Expected FileNotFoundError for missing explicit embeddings path")
        except FileNotFoundError:
            pass

        script = Path(__file__).with_name("audit-reco-graph.py")
        proc_missing = subprocess.run(
            [sys.executable, str(script), "--graph", str(root / "missing-graph.db"), "--edges", str(edges), "--dump", str(dump)],
            capture_output=True, text=True,
        )
        assert proc_missing.returncode == 2
        assert "Traceback" not in proc_missing.stderr
        assert "Graph database not found" in proc_missing.stderr

        before_bytes = graph.read_bytes()
        proc_overwrite = subprocess.run(
            [sys.executable, str(script), "--graph", str(graph), "--edges", str(edges), "--dump", str(dump), "--json-out", str(graph)],
            capture_output=True, text=True,
        )
        assert proc_overwrite.returncode == 2
        assert "must not overwrite input database" in proc_overwrite.stderr
        assert graph.read_bytes() == before_bytes


if __name__ == "__main__":
    test_audit_counts_unfetched_live_and_reconciliation()
    test_p90_matches_recograph_cache_and_status_breakdown_and_missing_embeddings()
    print("test-audit-reco-graph.py: OK")
