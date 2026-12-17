#!/usr/bin/env python3
"""Unit tests for distribution/audit-reco-graph.py using synthetic in-memory/temp SQLite DBs."""

from __future__ import annotations

from contextlib import closing
import importlib.util
import sqlite3
import tempfile
from pathlib import Path


def load_module():
    path = Path(__file__).with_name("audit-reco-graph.py")
    spec = importlib.util.spec_from_file_location("audit_reco_graph", path)
    assert spec is not None and spec.loader is not None
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def test_audit_counts_unfetched_live_and_reconciliation():
    mod = load_module()
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        graph = root / "reco-graph.db"
        edges = root / "reco-edges.db"
        dump = root / "mangabaka.db"
        emb = root / "embeddings.db"

        with closing(sqlite3.connect(graph)) as conn:
            conn.executescript(
                """
                CREATE TABLE fetch_state (
                    provider TEXT NOT NULL,
                    remote_id INTEGER NOT NULL,
                    mangabaka_id INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    edges INTEGER NOT NULL DEFAULT 0,
                    unmapped INTEGER NOT NULL DEFAULT 0,
                    fetched_at TEXT NOT NULL,
                    note TEXT,
                    PRIMARY KEY (provider, remote_id)
                );
                INSERT INTO fetch_state VALUES
                    ('anilist', 1001, 1, 'ok', 2, 0, '2026-09-20T00:00:00Z', NULL),
                    ('anilist', 1002, 999, 'ok', 1, 0, '2026-09-24T00:00:00Z', NULL),
                    ('mal', 2001, 1, 'ok', 1, 0, '2026-09-02T00:00:00Z', NULL);
                """
            )
            conn.commit()

        with closing(sqlite3.connect(edges)) as conn:
            conn.executescript(
                """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL,
                    b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL DEFAULT 0,
                    mal_votes INTEGER NOT NULL DEFAULT 0,
                    directions INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (a_id, b_id)
                );
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('generatedAt', '2026-10-26T00:00:00Z');
                INSERT INTO pair VALUES
                    (1, 2, 5, 2, 2),
                    (1, 3, 1, 0, 1),
                    (1, 99, 4, 0, 1);
                """
            )
            conn.commit()

        with closing(sqlite3.connect(dump)) as conn:
            conn.executescript(
                """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY,
                    state TEXT,
                    type TEXT,
                    year INTEGER,
                    popularity_global_current INTEGER,
                    rating REAL,
                    source_anilist_id INTEGER,
                    source_my_anime_list_id INTEGER,
                    merged_with INTEGER
                );
                INSERT INTO series VALUES
                    (1, 'active', 'manga', 2024, 500, 82.0, 1001, 2001, NULL),
                    (2, 'active', 'manhwa', 2025, 3000, 78.0, 1002, NULL, NULL),
                    (3, 'active', 'manga', 2026, 8000, 75.0, 1003, 2003, NULL),
                    (4, 'active', 'novel', 2026, 100, 90.0, 1004, 2004, NULL),
                    (99, 'merged', 'manga', 2020, 4000, 70.0, NULL, NULL, 1);
                """
            )
            conn.commit()

        with closing(sqlite3.connect(emb)) as conn:
            conn.executescript(
                """
                CREATE TABLE series_vectors (id INTEGER PRIMARY KEY);
                INSERT INTO series_vectors VALUES (1), (2), (3);
                """
            )
            conn.commit()

        res = mod.run_audit(graph, edges, dump, emb)
        pa = res["pairAnatomy"]
        assert pa["totalPairs"] == 3
        assert pa["bothProviders"] == 1
        assert pa["anilistOnly"] == 2
        assert pa["reciprocal"] == 1
        assert pa["belowMinVotes2"] == 1
        assert pa["livePairsGe2"] == 2

        cc = res["catalogueCoverage"]
        assert cc["activeNonNovel"] == 3
        assert cc["indexedSeries"] == 3
        assert cc["unfetchedAniList"] == {"activeNonNovel": 1, "rated": 1, "indexed": 1}
        assert cc["unfetchedMal"] == {"activeNonNovel": 1, "rated": 1, "indexed": 1}

        rr = res["reconciliationRisks"]
        assert rr["stalePairsWithInactiveEndpoint"] == 1
        assert rr["stalePairsWithMergedEndpoint"] == 1
        assert rr["edgeNodesMerged"] == 1
        assert rr["fetchStateRemappedAniList"] == 1
        assert rr["fetchStateRemappedMal"] == 0


def test_p90_matches_recograph_cache_and_status_breakdown_and_missing_embeddings():
    mod = load_module()
    # Boundary case n=10: RecoGraphCache.Percentile90 uses min(n-1, int(n * 0.9)) = index 9 (value 10),
    # whereas int((n-1) * 0.9) = index 8 (value 1).
    assert mod.reco_graph_p90([1, 1, 1, 1, 1, 1, 1, 1, 1, 10]) == 10
    assert mod.reco_graph_p90([]) == 0

    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        graph = root / "reco-graph.db"
        edges = root / "reco-edges.db"
        dump = root / "mangabaka.db"
        emb = root / "embeddings.db"
        missing_emb = root / "does-not-exist.db"

        with closing(sqlite3.connect(graph)) as conn:
            conn.executescript(
                """
                CREATE TABLE fetch_state (
                    provider TEXT NOT NULL,
                    remote_id INTEGER NOT NULL,
                    mangabaka_id INTEGER NOT NULL,
                    status TEXT NOT NULL,
                    edges INTEGER NOT NULL DEFAULT 0,
                    unmapped INTEGER NOT NULL DEFAULT 0,
                    fetched_at TEXT NOT NULL,
                    note TEXT,
                    PRIMARY KEY (provider, remote_id)
                );
                INSERT INTO fetch_state VALUES
                    ('anilist', 1001, 1, 'ok', 1, 0, '2026-09-20T00:00:00Z', NULL),
                    ('anilist', 1002, 2, 'empty', 0, 0, '2026-09-20T00:00:00Z', NULL),
                    ('anilist', 1003, 3, 'missing', 0, 0, '2026-09-20T00:00:00Z', NULL),
                    ('anilist', 1004, 4, 'error', 0, 0, '2026-09-20T00:00:00Z', '429');
                """
            )
            conn.commit()

        with closing(sqlite3.connect(edges)) as conn:
            # 10 AniList pairs: nine with votes=1, one with votes=10 -> al_p90 must be 10 (not 1).
            # 10 MAL pairs: all votes=5 -> mal_p90=5 -> mal_scale=2.0 -> MAL-only pair with mal_votes=1 scales to 2 (live!).
            conn.executescript(
                """
                CREATE TABLE pair (
                    a_id INTEGER NOT NULL,
                    b_id INTEGER NOT NULL,
                    anilist_votes INTEGER NOT NULL DEFAULT 0,
                    mal_votes INTEGER NOT NULL DEFAULT 0,
                    directions INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (a_id, b_id)
                );
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO meta VALUES ('generatedAt', '2026-10-26T00:00:00Z');
                INSERT INTO pair VALUES
                    (1, 2, 10, 5, 2),
                    (1, 3, 1, 5, 1),
                    (1, 4, 1, 5, 1),
                    (1, 5, 1, 5, 1),
                    (2, 3, 1, 5, 1),
                    (2, 4, 1, 5, 1),
                    (2, 5, 1, 5, 1),
                    (3, 4, 1, 5, 1),
                    (3, 5, 1, 5, 1),
                    (4, 5, 1, 1, 1);
                """
            )
            conn.commit()

        with closing(sqlite3.connect(dump)) as conn:
            conn.executescript(
                """
                CREATE TABLE series (
                    id INTEGER PRIMARY KEY,
                    state TEXT,
                    type TEXT,
                    year INTEGER,
                    popularity_global_current INTEGER,
                    rating REAL,
                    source_anilist_id INTEGER,
                    source_my_anime_list_id INTEGER,
                    merged_with INTEGER
                );
                INSERT INTO series VALUES
                    (1, 'active', 'manga', 2024, 500, 80.0, 1001, NULL, NULL),
                    (2, 'active', 'manga', 2024, 600, 80.0, 1002, NULL, NULL),
                    (3, 'active', 'manga', 2024, 700, 80.0, 1003, NULL, NULL),
                    (4, 'active', 'manga', 2024, 800, 80.0, 1004, NULL, NULL),
                    (5, 'active', 'manga', 2024, 900, 80.0, 1005, NULL, NULL);
                """
            )
            conn.commit()

        with closing(sqlite3.connect(emb)) as conn:
            conn.executescript(
                """
                CREATE TABLE series_vectors (id INTEGER PRIMARY KEY);
                INSERT INTO series_vectors VALUES (1), (2), (3), (4), (5);
                """
            )
            conn.commit()

        res = mod.run_audit(graph, edges, dump, emb)
        pa = res["pairAnatomy"]
        assert pa["anilistP90"] == 10
        assert pa["malP90"] == 5
        assert pa["malScale"] == 2.0
        # Pair (4, 5) has av=1, mv=1 -> 1 + round(1 * 2.0) = 3 >= 2 (live). All 10 pairs clear MinVotes=2.
        assert pa["belowMinVotes2"] == 0
        assert pa["livePairsGe2"] == 10

        bd = res["catalogueCoverage"]["aniListFetchBreakdown"]["indexed"]
        assert bd == {
            "total": 5,
            "attempted": 4,
            "resolved": 2,
            "missing": 1,
            "retryableError": 1,
            "neverAttempted": 1,
        }

        try:
            mod.run_audit(graph, edges, dump, missing_emb)
            raise AssertionError("Expected FileNotFoundError for missing explicit embeddings path")
        except FileNotFoundError:
            pass

        # CLI guards: missing required input exits 2 cleanly (no traceback), and --json-out
        # colliding with any input DB is refused without modifying the DB.
        import subprocess
        import sys

        script = Path(__file__).with_name("audit-reco-graph.py")
        missing_graph = root / "missing-graph.db"
        proc_missing = subprocess.run(
            [sys.executable, str(script), "--graph", str(missing_graph), "--edges", str(edges), "--dump", str(dump)],
            capture_output=True,
            text=True,
        )
        assert proc_missing.returncode == 2
        assert "Traceback" not in proc_missing.stderr
        assert "Graph database not found" in proc_missing.stderr

        before_bytes = graph.read_bytes()
        proc_overwrite = subprocess.run(
            [
                sys.executable,
                str(script),
                "--graph",
                str(graph),
                "--edges",
                str(edges),
                "--dump",
                str(dump),
                "--json-out",
                str(graph),
            ],
            capture_output=True,
            text=True,
        )
        assert proc_overwrite.returncode == 2
        assert "must not overwrite input database" in proc_overwrite.stderr
        assert graph.read_bytes() == before_bytes


if __name__ == "__main__":
    test_audit_counts_unfetched_live_and_reconciliation()
    test_p90_matches_recograph_cache_and_status_breakdown_and_missing_embeddings()
    print("test-audit-reco-graph.py: OK")
