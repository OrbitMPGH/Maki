"""Unit tests for Wave 0b temporal fetcher (distribution/fetch-temporal-eval.py)."""

from __future__ import annotations

import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest

DIST_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST_DIR))
from dist_common import load_script  # noqa: E402
import user_partition as up  # noqa: E402

fte = load_script("fetch-temporal-eval.py", "fetch_temporal_eval")


def _make_source_db(path: Path, user_ids: list[int]) -> None:
    con = sqlite3.connect(str(path))
    con.execute("CREATE TABLE user_state (user_id INTEGER PRIMARY KEY, status TEXT NOT NULL, entries INTEGER NOT NULL DEFAULT 0, fetched_at TEXT NOT NULL)")
    con.executemany("INSERT INTO user_state VALUES (?, 'ok', 40, '2026-01-01')", [(u,) for u in user_ids])
    con.commit()
    con.close()


def _gql_entry(mid: int, status: str, score: int | float = 0, prog: int = 0, rep: int = 0, sy=None, sm=None, sd=None, cy=None, cm=None, cd=None, cr=None, up_at=None):
    e = {
        "mediaId": mid, "status": status, "score": score, "progress": prog, "repeat": rep,
        "startedAt": {"year": sy, "month": sm, "day": sd}, "completedAt": {"year": cy, "month": cm, "day": cd},
    }
    if cr is not None:
        e["createdAt"] = cr
    if up_at is not None:
        e["updatedAt"] = up_at
    return e


def _gql_list(entries: list[dict], is_custom: bool = False) -> dict:
    return {"isCustomList": is_custom, "entries": entries}


class FetchTemporalEvalTests(unittest.TestCase):
    def test_select_eval_readers_excludes_reserve_and_other_folds(self):
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / "coread-graph.db"
            _make_source_db(src, list(range(1, 2001)))
            spec = up.DEFAULT_RESERVE_SPEC
            picked = fte.select_eval_readers(src, spec, fold_idx=0, fold_count=4, min_entries=20, max_users=500, seed=20261217)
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
                return {
                    "data": {"u0": None, "u1": None, "u2": None},
                    "errors": [{"message": "Private User", "status": 404, "locations": [{"line": 1, "column": cols[1]}]}],
                }
            self.assertIn("userId: 101", query)
            self.assertIn("userId: 303", query)
            self.assertNotIn("userId: 202", query)
            return {
                "data": {
                    "u0": {"lists": [_gql_list([_gql_entry(50001, "COMPLETED", 85, 100, 0, 2024, 1, 5, 2024, 2, 10, 1704412800, 1707523200)])]},
                    "u1": {"lists": [_gql_list([_gql_entry(50002, "CURRENT", 0, 12, 0, 2025, 3, 1, cr=1740787200, up_at=1740873600)])]},
                }
            }

        outcomes, reqs = fte.fetch_batch(user_ids, fake_poster)
        self.assertEqual(reqs, 2)
        self.assertEqual([o[0] for o in outcomes], ["ok", "404_private", "ok"])
        self.assertEqual(outcomes[0][1][0]["media_id"], 50001)
        self.assertEqual(outcomes[2][1][0]["started_y"], 2025)

    def test_parse_user_collection_prefers_non_custom_and_richer_dates(self):
        collection = {
            "lists": [
                _gql_list([_gql_entry(77, "PLANNING")], is_custom=True),
                _gql_list([_gql_entry(77, "COMPLETED", 90, 42, 1, 2024, 5, 1, 2024, 6, 2)]),
            ]
        }
        status, rows = fte.parse_user_collection(collection)
        self.assertEqual(status, "ok")
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["status"], "COMPLETED")
        self.assertEqual(rows[0]["completed_y"], 2024)
        self.assertNotIn("OrbitMPGH", fte.USER_AGENT)

        st_f, rows_f = fte.parse_user_collection({"lists": [_gql_list([{"mediaId": 88, "status": "COMPLETED", "score": 85.5, "progress": 10, "repeat": 0}])]})
        self.assertEqual(st_f, "ok")
        self.assertEqual(rows_f[0]["score"], 86)

    def test_open_out_db_rejects_mismatched_reserve_or_fold(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "temporal.db"
            fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20]).close()
            bad_calls = [
                ("maki-reserve-v1:1500", "0/4", 20261217, 20, [10, 20]),
                ("maki-reserve-v2:1500", "1/4", 20261217, 20, [10, 20]),
                ("maki-reserve-v2:1500", "0/4", 99999, 20, [10, 20]),
                ("maki-reserve-v2:1500", "0/4", 20261217, 10, [10, 20]),
                ("maki-reserve-v2:1500", "0/4", 20261217, 20, [10]),
            ]
            for res, fold, seed, min_e, sel in bad_calls:
                with self.assertRaises(ValueError):
                    fte.open_out_db(out, res, fold, seed, min_entries=min_e, selected=sel)
            fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20, 30]).close()
            with self.assertRaises(ValueError):
                fte.open_out_db(out, "maki-reserve-v2:1500", "0/4", 20261217, min_entries=20, selected=[10, 20, 99])

    def test_empty_public_collection_is_ok_and_non_404_singleton_is_retryable_error(self):
        self.assertEqual(fte.parse_user_collection({"lists": []}), ("ok", []))

        outcomes, _ = fte.fetch_batch([123], lambda q, cost=1: {"data": {"u0": None}, "errors": [{"message": "Internal error", "status": 500}]})
        self.assertEqual(outcomes[0][0], "error")

        _, cols = fte.build_batch_query([123])
        outcomes404, _ = fte.fetch_batch(
            [123],
            lambda q, cost=1: {"data": {"u0": None}, "errors": [{"message": "Not Found", "status": 404, "locations": [{"line": 1, "column": cols[0]}]}]},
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
            self.assertFalse(Path(f"{other}-wal").exists())

    def test_hardlink_samefile_refused_and_low_upm_preserved_and_budget_strict(self):
        with tempfile.TemporaryDirectory() as tmp:
            src, link = Path(tmp) / "source.db", Path(tmp) / "hardlink.db"
            _make_source_db(src, [1, 2, 3])
            os.link(src, link)
            self.assertEqual(fte.main(["fetch", "--source", str(src), "--out", str(link)]), 2)

        pacer = fte.Pacer(upm=8)
        self.assertEqual((pacer.upm, pacer.min_upm), (8, 8))

        budget = fte.RequestBudget(2)
        budget.consume()
        budget.consume()
        with self.assertRaises(fte.BudgetExhausted):
            budget.consume()

    def test_build_ease_table_refuses_eval_only_temporal_db(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            tdb, dump = tdir / "temporal.db", tdir / "mangabaka.db"
            fte.open_out_db(tdb, "maki-reserve-v2:1500", "0/4", 20261217).close()
            dcon = sqlite3.connect(str(dump))
            dcon.execute("CREATE TABLE series (id INTEGER, state TEXT, type TEXT, source_anilist_id INTEGER, popularity_global_current INTEGER)")
            dcon.commit()
            dcon.close()
            proc = subprocess.run(
                [sys.executable, str(DIST_DIR / "build-ease-table.py"), "--work", str(tdb), "--dump", str(dump), "--out", str(tdir / "ease.db")],
                capture_output=True, text=True,
            )
            self.assertNotEqual(proc.returncode, 0)
            self.assertIn("eval-only", proc.stderr + proc.stdout)


if __name__ == "__main__":
    unittest.main()
