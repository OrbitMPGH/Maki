"""Unit tests for Wave 0b temporal fetcher (distribution/fetch-temporal-eval.py)."""

from __future__ import annotations

import importlib.util
import os
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

DIST_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST_DIR))

import user_partition as up  # noqa: E402


def _load_module(name: str, filename: str):
    spec = importlib.util.spec_from_file_location(name, DIST_DIR / filename)
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


fte = _load_module("fetch_temporal_eval", "fetch-temporal-eval.py")


def _make_source_db(path: Path, user_ids: list[int]) -> None:
    con = sqlite3.connect(str(path))
    con.executescript(
        """
        CREATE TABLE user_state (
            user_id INTEGER PRIMARY KEY,
            status TEXT NOT NULL,
            entries INTEGER NOT NULL DEFAULT 0,
            fetched_at TEXT NOT NULL
        );
        """
    )
    con.executemany(
        "INSERT INTO user_state(user_id, status, entries, fetched_at) VALUES (?, 'ok', 40, '2026-01-01')",
        [(u,) for u in user_ids],
    )
    con.commit()
    con.close()


class FetchTemporalEvalTests(unittest.TestCase):
    def test_select_eval_readers_excludes_reserve_and_other_folds(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "coread-graph.db"
            uids = list(range(1, 2001))
            _make_source_db(src, uids)

            spec = up.DEFAULT_RESERVE_SPEC
            picked = fte.select_eval_readers(
                source_db=src,
                reserve_spec=spec,
                fold_idx=0,
                fold_count=4,
                min_entries=20,
                max_users=500,
                seed=20261217,
            )
            self.assertGreater(len(picked), 0)
            for u in picked:
                self.assertFalse(up.is_reserved(u, spec))
                self.assertEqual(up.user_fold(u, 4), 0)

    def test_select_eval_readers_refuses_none_reserve(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "coread-graph.db"
            _make_source_db(src, [1, 2, 3])
            with self.assertRaises(ValueError):
                fte.select_eval_readers(src, "none", 0, 4, 1, 10, 1)

    def test_blame_aliases_identifies_exact_404_offender_and_retries_survivors(self):
        user_ids = [101, 202, 303]
        calls: list[str] = []

        def fake_poster(query: str):
            calls.append(query)
            if len(calls) == 1:
                _, cols = fte.build_batch_query(user_ids)
                # Blame alias index 1 (user 202)
                return {
                    "data": {"u0": None, "u1": None, "u2": None},
                    "errors": [
                        {
                            "message": "Private User",
                            "status": 404,
                            "locations": [{"line": 1, "column": cols[1]}],
                        }
                    ],
                }
            # Second call should only ask for [101, 303]
            self.assertIn("userId: 101", query)
            self.assertIn("userId: 303", query)
            self.assertNotIn("userId: 202", query)
            return {
                "data": {
                    "u0": {
                        "lists": [
                            {
                                "isCustomList": False,
                                "entries": [
                                    {
                                        "mediaId": 50001,
                                        "status": "COMPLETED",
                                        "score": 85,
                                        "progress": 100,
                                        "repeat": 0,
                                        "startedAt": {"year": 2024, "month": 1, "day": 5},
                                        "completedAt": {"year": 2024, "month": 2, "day": 10},
                                        "createdAt": 1704412800,
                                        "updatedAt": 1707523200,
                                    }
                                ],
                            }
                        ]
                    },
                    "u1": {
                        "lists": [
                            {
                                "isCustomList": False,
                                "entries": [
                                    {
                                        "mediaId": 50002,
                                        "status": "CURRENT",
                                        "score": 0,
                                        "progress": 12,
                                        "repeat": 0,
                                        "startedAt": {"year": 2025, "month": 3, "day": 1},
                                        "completedAt": {"year": None, "month": None, "day": None},
                                        "createdAt": 1740787200,
                                        "updatedAt": 1740873600,
                                    }
                                ],
                            }
                        ]
                    },
                }
            }

        outcomes, reqs = fte.fetch_batch(user_ids, fake_poster)
        self.assertEqual(reqs, 2)
        self.assertEqual(outcomes[0][0], "ok")
        self.assertEqual(outcomes[1][0], "404_private")
        self.assertEqual(outcomes[2][0], "ok")
        self.assertEqual(outcomes[0][1][0]["media_id"], 50001)
        self.assertEqual(outcomes[2][1][0]["started_y"], 2025)

    def test_parse_user_collection_prefers_non_custom_and_richer_dates(self):
        collection = {
            "lists": [
                {
                    "isCustomList": True,
                    "entries": [
                        {
                            "mediaId": 77,
                            "status": "PLANNING",
                            "score": 0,
                            "progress": 0,
                            "repeat": 0,
                            "startedAt": {"year": None, "month": None, "day": None},
                            "completedAt": {"year": None, "month": None, "day": None},
                        }
                    ],
                },
                {
                    "isCustomList": False,
                    "entries": [
                        {
                            "mediaId": 77,
                            "status": "COMPLETED",
                            "score": 90,
                            "progress": 42,
                            "repeat": 1,
                            "startedAt": {"year": 2024, "month": 5, "day": 1},
                            "completedAt": {"year": 2024, "month": 6, "day": 2},
                        }
                    ],
                },
            ]
        }
        status, rows = fte.parse_user_collection(collection)
        self.assertEqual(status, "ok")
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["status"], "COMPLETED")
        self.assertEqual(rows[0]["completed_y"], 2024)
        self.assertNotIn("OrbitMPGH", fte.USER_AGENT)

        # Float GraphQL scores should round cleanly instead of dropping to 0
        st_f, rows_f = fte.parse_user_collection(
            {"lists": [{"isCustomList": False, "entries": [{"mediaId": 88, "status": "COMPLETED", "score": 85.5, "progress": 10, "repeat": 0}]}]}
        )
        self.assertEqual(st_f, "ok")
        self.assertEqual(rows_f[0]["score"], 86)

    def test_open_out_db_rejects_mismatched_reserve_or_fold(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "temporal.db"
            con = fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20])
            con.close()
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v1:1500", "0/4", 20261217, min_entries=20, selected=[10, 20])
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "1/4", 20261217, min_entries=20, selected=[10, 20])
            # Changing sampleSeed, minEntries, or shrinking selected users must fail
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 99999, min_entries=20, selected=[10, 20])
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=10, selected=[10, 20])
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10])
            # Expanding prefix with same seed/minEntries succeeds
            con2 = fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20, 30])
            con2.close()
            # Changing unfetched tail at same sample size must fail selectionDigest validation
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20, 99])

    def test_empty_public_collection_is_ok_and_non_404_singleton_is_retryable_error(self):
        status, rows = fte.parse_user_collection({"lists": []})
        self.assertEqual(status, "ok")
        self.assertEqual(rows, [])

        # Non-404 GraphQL error on singleton must stay retryable 'error', never permanent '404_private'
        outcomes, _ = fte.fetch_batch(
            [123],
            lambda q, cost=1: {"data": {"u0": None}, "errors": [{"message": "Internal error", "status": 500}]},
        )
        self.assertEqual(outcomes[0][0], "error")

        # Explicit 404 GraphQL error on singleton becomes '404_private'
        _, cols = fte.build_batch_query([123])
        outcomes404, _ = fte.fetch_batch(
            [123],
            lambda q, cost=1: {
                "data": {"u0": None},
                "errors": [{"message": "Not Found", "status": 404, "locations": [{"line": 1, "column": cols[0]}]}],
            },
        )
        self.assertEqual(outcomes404[0][0], "404_private")

    def test_open_out_db_refuses_unrelated_existing_db_without_wal_mutation(self):
        with tempfile.TemporaryDirectory() as tmp:
            other = Path(tmp) / "coread-graph.db"
            _make_source_db(other, [1, 2, 3])
            before_bytes = other.read_bytes()
            with self.assertRaises(ValueError):
                fte.open_out_db(other, "maki-reserve-v2:1500", "0/4", 20261217)
            self.assertEqual(other.read_bytes(), before_bytes)
            self.assertFalse(Path(str(other) + "-wal").exists())

    def test_hardlink_samefile_refused_and_low_upm_preserved_and_budget_strict(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "source.db"
            _make_source_db(src, [1, 2, 3])
            link = Path(tmp) / "hardlink.db"
            os.link(src, link)
            rc = fte.main(["fetch", "--source", str(src), "--out", str(link)])
            self.assertEqual(rc, 2)

        pacer = fte.Pacer(upm=8)
        self.assertEqual(pacer.upm, 8)
        self.assertEqual(pacer.min_upm, 8)

        budget = fte.RequestBudget(2)
        budget.consume()
        budget.consume()
        with self.assertRaises(fte.BudgetExhausted):
            budget.consume()

    def test_build_ease_table_refuses_eval_only_temporal_db(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            tdb = tdir / "temporal.db"
            con = fte.open_out_db(tdb, "maki-reserve-v2:1500", "0/4", 20261217)
            con.close()
            dump = tdir / "mangabaka.db"
            dcon = sqlite3.connect(str(dump))
            dcon.execute(
                "CREATE TABLE series (id INTEGER, state TEXT, type TEXT, source_anilist_id INTEGER, popularity_global_current INTEGER)"
            )
            dcon.commit()
            dcon.close()
            proc = subprocess.run(
                [
                    sys.executable,
                    str(DIST_DIR / "build-ease-table.py"),
                    "--work",
                    str(tdb),
                    "--dump",
                    str(dump),
                    "--out",
                    str(tdir / "ease.db"),
                ],
                capture_output=True,
                text=True,
            )
            self.assertNotEqual(proc.returncode, 0)
            self.assertIn("eval-only", proc.stderr + proc.stdout)


if __name__ == "__main__":
    unittest.main()
