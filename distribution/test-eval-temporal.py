"""Unit tests for Wave 0b retrospective temporal harness (distribution/eval-temporal.py)."""

from __future__ import annotations

from datetime import date
import importlib.util
import json
import math
import sqlite3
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


et = _load_module("eval_temporal", "eval-temporal.py")


def _entry(sid: int, status: str, sa: date | None = None, ca: date | None = None, score: int = 80):
    return {"series_id": sid, "status": status, "score": score, "started": sa, "completed": ca}


class EvalTemporalTests(unittest.TestCase):
    def test_global_cutoff_censors_undated_and_keeps_continuations_out_of_discovery(self):
        entries = [
            # Pre-cutoff completed
            _entry(1, "COMPLETED", date(2024, 1, 10), date(2024, 1, 15)),
            # Started pre-cutoff, completed post-cutoff -> known continuation, stays in pre-cutoff seeds/exclude
            _entry(2, "COMPLETED", date(2024, 11, 1), date(2025, 2, 10)),
            # Undated COMPLETED -> censored from targets and excluded from candidates
            _entry(3, "COMPLETED", None, None),
            # Pre-cutoff DROPPED -> excluded from seeds and candidates
            _entry(4, "DROPPED", date(2024, 5, 1), None),
            # Post-cutoff dated start (CURRENT) -> Outcome A only
            _entry(5, "CURRENT", date(2025, 3, 1), None),
            # Post-cutoff dated start & completion -> Outcome A and Outcome B
            _entry(6, "COMPLETED", date(2025, 4, 1), date(2025, 4, 20)),
            # Post-cutoff completion without start date -> Outcome B only
            _entry(7, "COMPLETED", None, date(2025, 5, 1)),
            # Post-cutoff dated start outside T_end (2026) -> ignored
            _entry(8, "CURRENT", date(2026, 2, 1), None),
            # Undated Planning -> not censored
            _entry(9, "PLANNING", None, None),
            # Pre-cutoff dated PLANNING -> MUST be excluded from candidates (read evidence before cutoff)
            _entry(10, "PLANNING", date(2024, 6, 1), None),
            # Post-cutoff dated start later DROPPED -> included in Outcome A (all starts), excluded from retained
            _entry(11, "DROPPED", date(2025, 6, 1), None),
        ]
        res = et.split_reader_temporal(
            entries,
            mode="global",
            global_cutoff=date(2025, 1, 1),
            global_end=date(2025, 12, 31),
        )
        self.assertTrue(res["valid_split"])
        self.assertEqual(set(res["seeds"]), {1, 2})
        self.assertEqual(set(res["exclude"]), {1, 2, 3, 4, 10})
        self.assertEqual(res["known_continuations"], 1)
        self.assertEqual(res["undated_censored"], 1)
        self.assertEqual(res["outcome_a"], [5, 6, 11])
        self.assertEqual(res["outcome_a_retained"], [5, 6])
        self.assertEqual(res["outcome_b"], [6, 7])

    def test_reader80_never_splits_same_day_block(self):
        entries = [
            _entry(1, "COMPLETED", date(2024, 1, 1), date(2024, 1, 1)),
            _entry(2, "COMPLETED", date(2024, 1, 2), date(2024, 1, 2)),
            _entry(3, "COMPLETED", date(2024, 1, 3), date(2024, 1, 3)),
            # Same-day tie block of 4 entries on 2024-02-01 (crosses 80% boundary)
            _entry(4, "COMPLETED", date(2024, 2, 1), date(2024, 2, 1)),
            _entry(5, "COMPLETED", date(2024, 2, 1), date(2024, 2, 1)),
            _entry(6, "COMPLETED", date(2024, 2, 1), date(2024, 2, 1)),
            _entry(7, "COMPLETED", date(2024, 2, 1), date(2024, 2, 1)),
            # Final day block
            _entry(8, "CURRENT", date(2024, 3, 1), None),
        ]
        res = et.split_reader_temporal(entries, mode="reader80", global_cutoff=None, global_end=None)
        self.assertTrue(res["valid_split"])
        # All four entries on 2024-02-01 land together on the pre side; none are split
        self.assertEqual(set(res["seeds"]), {1, 2, 3, 4, 5, 6, 7})
        self.assertEqual(res["outcome_a"], [8])
        self.assertEqual(res["t_cut"], "2024-02-02")

    def test_discovery_only_and_passed_exp_and_catalog_era_stratification(self):
        # 2 readers, 10 titles
        index_meta = {
            1: {"franchise": 100, "type_id": 1, "authors": [10], "artists": [10], "popularity": 50},
            2: {"franchise": 101, "type_id": 1, "authors": [11], "artists": [11], "popularity": 60},
            # Target 10: same franchise as seed 1 (affinity -> excluded from startN_new@40), pre-cutoff release
            10: {"franchise": 100, "type_id": 1, "authors": [99], "artists": [99], "popularity": 500},
            # Target 11: brand-new franchise/creator, pre-cutoff release
            11: {"franchise": 200, "type_id": 1, "authors": [20], "artists": [20], "popularity": 800},
            # Target 12: brand-new franchise/creator, post-cutoff release (2025)
            12: {"franchise": 201, "type_id": 1, "authors": [21], "artists": [21], "popularity": 900},
            # Household miss on exposed type 1
            20: {"franchise": 300, "type_id": 1, "authors": [30], "artists": [30], "popularity": 10},
            # Household miss on unexposed type 2 (manhwa when reader only has manga seeds)
            21: {"franchise": 301, "type_id": 2, "authors": [31], "artists": [31], "popularity": 12},
        }
        series_info = {
            1: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            2: {"type": "manga", "year": 2021, "published_start_date": "2021-01-01"},
            10: {"type": "manga", "year": 2022, "published_start_date": "2022-01-01"},
            11: {"type": "manga", "year": 2023, "published_start_date": "2023-05-01"},
            12: {"type": "manga", "year": 2025, "published_start_date": "2025-02-01"},
            20: {"type": "manga", "year": 2015, "published_start_date": "2015-01-01"},
            21: {"type": "manhwa", "year": 2018, "published_start_date": "2018-01-01"},
        }
        awareness = {10: 0.02, 11: 0.01, 12: 0.01, 20: 0.25, 21: 0.25}
        readers = [
            {
                "row_idx": 0,
                "cluster": "u1",
                "t_cut": "2025-01-01",
                "t_end": "2025-12-31",
                "single_day_share": 0.2,
                "seeds": [1, 2],
                "outcome_a": [10, 11, 12],
                "outcome_b": [10, 11, 12],
                "all_listed": [1, 2, 10, 11, 12],
                "all_dropped": [],
            }
        ]
        # Page puts household unexposed (21), household exposed (20), affinity target (10), then new targets (11, 12)
        pages = [[21, 20, 10, 11, 12]]
        ev = et.evaluate_variant_on_subset(
            readers=readers,
            pages=pages,
            subset_indices=[0],
            index_meta=index_meta,
            series_info=series_info,
            awareness=awareness,
            ref_readers=1000,
            household_share=0.10,
            limit=40,
            page_size=5,
            min_targets=3,
        )
        m = ev["means"]
        self.assertGreater(m["startN@40"], 0.0)
        # Discovery-only drops rank-3 affinity hit (10) so it scores lower than full startN@40
        self.assertLess(m["startN_new@40"], m["startN@40"])
        # 1 of 3 hits is affinity (title 10)
        self.assertAlmostEqual(m["aff_hit_A"], 1.0 / 3.0, places=6)
        # 2 of 5 picks are household misses (20, 21), only 1 of 5 (20) matches exposed type 1
        self.assertAlmostEqual(m["passed"], 2.0 / 5.0, places=6)
        self.assertAlmostEqual(m["passed_exp"], 1.0 / 5.0, places=6)
        # Pre-cutoff (10, 11) and post-cutoff (12) both present and finite
        self.assertTrue(math.isfinite(m["startN@40_pre"]))
        self.assertTrue(math.isfinite(m["startN@40_post"]))
        self.assertEqual(ev["future_leaks"], 0)
        self.assertEqual(ev["owned_leaks"], 0)

    def test_detects_future_and_owned_leaks(self):
        index_meta = {
            1: {"franchise": 1, "type_id": 1, "authors": [], "artists": [], "popularity": 10},
            50: {"franchise": 2, "type_id": 1, "authors": [], "artists": [], "popularity": 20},
        }
        series_info = {
            1: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            50: {"type": "manga", "year": 2026, "published_start_date": "2026-03-01"},
        }
        readers = [
            {
                "row_idx": 0,
                "cluster": "u1",
                "t_cut": "2025-01-01",
                "t_end": "2025-12-31",
                "single_day_share": 0.1,
                "seeds": [1],
                "exclude": [1],
                "outcome_a": [],
                "outcome_b": [],
                "all_listed": [1],
                "all_dropped": [],
            }
        ]
        ev = et.evaluate_variant_on_subset(
            readers=readers,
            pages=[[1, 50]],
            subset_indices=[0],
            index_meta=index_meta,
            series_info=series_info,
            awareness={},
            ref_readers=100,
            household_share=0.10,
            limit=40,
            page_size=20,
            min_targets=3,
        )
        self.assertEqual(ev["owned_leaks"], 1)
        self.assertEqual(ev["future_leaks"], 1)

    def test_prepare_refuses_reserved_reader_in_temporal_db(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            # Find a guaranteed reserved user ID under default spec
            res_uid = next(u for u in range(1, 10000) if up.is_reserved(u, up.DEFAULT_RESERVE_SPEC))
            tdb = tdir / "temporal.db"
            con = sqlite3.connect(str(tdb))
            con.executescript(
                """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE user_state (user_id INTEGER PRIMARY KEY, fetch_status TEXT NOT NULL, entries INTEGER, fetched_at TEXT, error TEXT);
                CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT, score INTEGER, progress INTEGER, repeat INTEGER,
                    started_y INTEGER, started_m INTEGER, started_d INTEGER, completed_y INTEGER, completed_m INTEGER, completed_d INTEGER,
                    created_at INTEGER, updated_at INTEGER);
                """
            )
            con.execute("INSERT INTO user_state VALUES (?, 'ok', 1, '2026-01-01', NULL)", (res_uid,))
            con.commit()
            con.close()

            dump = tdir / "mangabaka.db"
            dcon = sqlite3.connect(str(dump))
            dcon.execute(
                "CREATE TABLE series (id INTEGER, state TEXT, type TEXT, year INTEGER, published_start_date TEXT, source_anilist_id INTEGER, popularity_global_current INTEGER)"
            )
            dcon.commit()
            dcon.close()

            imeta = tdir / "index-meta.tsv"
            imeta.write_text("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n", encoding="utf-8")

            rc = et.main(
                [
                    "prepare",
                    "--temporal-db",
                    str(tdb),
                    "--dump",
                    str(dump),
                    "--index-meta",
                    str(imeta),
                    "--out-dir",
                    str(tdir / "out"),
                ]
            )
            self.assertEqual(rc, 2)

    def test_rejects_future_snapshot_dates_and_contradictory_pub_targets(self):
        entries = [
            _entry(1, "COMPLETED", date(2023, 1, 1), date(2023, 1, 2)),
            _entry(2, "COMPLETED", date(2023, 2, 1), date(2023, 2, 2)),
            _entry(3, "COMPLETED", date(2023, 3, 1), date(2023, 3, 2)),
            _entry(7, "COMPLETED", date(2023, 4, 1), date(2023, 4, 2)),
            _entry(8, "COMPLETED", date(2023, 5, 1), date(2023, 5, 2)),
            # Contradictory seed published in 2026 > t_end -> excluded from pre_seeds
            _entry(9, "COMPLETED", date(2023, 6, 1), date(2023, 6, 2)),
            # Future-dated event in 2050 > snapshot_date 2026-12-17 -> rejected and censored as undated
            _entry(4, "COMPLETED", date(2050, 12, 31), date(2050, 12, 31)),
            # Valid 2024 start (post-cutoff)
            _entry(5, "CURRENT", date(2024, 6, 1), None),
            # Contradictory post-cutoff target published in 2026 > t_end (2024-06-01) -> excluded from Outcome A
            _entry(6, "CURRENT", date(2024, 5, 15), None),
        ]
        series_info = {
            1: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            2: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            3: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            4: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            5: {"type": "manga", "year": 2024, "published_start_date": "2024-01-01"},
            6: {"type": "manga", "year": 2026, "published_start_date": "2026-01-01"},
            7: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            8: {"type": "manga", "year": 2020, "published_start_date": "2020-01-01"},
            9: {"type": "manga", "year": 2026, "published_start_date": "2026-01-01"},
        }
        res = et.split_reader_temporal(
            entries,
            mode="reader80",
            global_cutoff=None,
            global_end=None,
            series_info=series_info,
            snapshot_date=date(2026, 12, 17),
        )
        self.assertTrue(res["valid_split"])
        self.assertEqual(res["t_end"], "2024-06-01")
        self.assertEqual(res["future_events_rejected"], 2)
        self.assertIn(4, res["exclude"])
        self.assertNotIn(9, res["seeds"])
        self.assertNotIn(6, res["outcome_a"])
        self.assertEqual(res["contradictory_pub_seeds"], 1)
        self.assertEqual(res["contradictory_pub_targets"], 1)

    def test_affinity_uses_all_pre_seeds_and_midyear_year_only_era_is_ambiguous(self):
        # Older seed 1 (franchise 100) falls outside max_seeds=1, but still blocks discovery credit on target 10
        entries = [
            _entry(1, "COMPLETED", date(2020, 1, 1), date(2020, 1, 2)),
            _entry(2, "COMPLETED", date(2024, 1, 1), date(2024, 1, 2)),
            _entry(10, "CURRENT", date(2025, 2, 1), None),
        ]
        res = et.split_reader_temporal(
            entries,
            mode="global",
            global_cutoff=date(2025, 1, 1),
            global_end=date(2025, 12, 31),
            max_seeds=1,
        )
        self.assertEqual(res["seeds"], [2])
        self.assertEqual(res["all_pre_seeds"], [1, 2])

        index_meta = {
            1: {"franchise": 100, "type_id": 1, "authors": [], "artists": [], "popularity": 10},
            2: {"franchise": 200, "type_id": 1, "authors": [], "artists": [], "popularity": 20},
            10: {"franchise": 100, "type_id": 1, "authors": [], "artists": [], "popularity": 30},
        }
        series_info = {
            1: {"type": "manga", "year": 2019, "published_start_date": "2019-01-01"},
            2: {"type": "manga", "year": 2023, "published_start_date": "2023-01-01"},
            10: {"type": "manga", "year": 2022, "published_start_date": "2022-01-01"},
        }
        reader = {
            "row_idx": 0,
            "user_id": 1,
            "cluster": "u1",
            "t_cut": "2025-01-01",
            "t_end": "2025-12-31",
            "single_day_share": 0.2,
            "seeds": [2],
            "all_pre_seeds": [1, 2],
            "exclude": [1, 2],
            "outcome_a": [10],
            "outcome_a_retained": [10],
            "outcome_b": [],
            "all_listed": [1, 2, 10],
            "all_dropped": [],
        }
        ev = et.evaluate_variant_on_subset(
            readers=[reader],
            pages=[[10]],
            subset_indices=[0],
            index_meta=index_meta,
            series_info=series_info,
            awareness={10: 0.01},
            ref_readers=100,
            household_share=0.10,
            limit=40,
            page_size=20,
            min_targets=1,
        )
        # Target 10 matches older seed 1's franchise 100 -> 100% affinity, no discovery targets
        self.assertAlmostEqual(ev["means"]["aff_hit_A"], 1.0, places=6)
        self.assertTrue(math.isnan(ev["means"]["startN_new@40"]))

        # Midyear cutoff + year-only publication date -> ambiguous (None), Jan 1 cutoff -> post (True)
        self.assertIsNone(et.is_post_cutoff_release(None, 2024, date(2024, 6, 15)))
        self.assertTrue(et.is_post_cutoff_release(None, 2025, date(2025, 1, 1)))
        self.assertFalse(et.is_post_cutoff_release(None, 2024, date(2025, 1, 1)))

    def test_grade_refuses_mismatched_catalogue_or_missing_request_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            imeta = tdir / "index.tsv"
            imeta.write_text("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n1\t1\t1\t\t\t10\n2\t2\t1\t\t\t20\n", encoding="utf-8")
            dump = tdir / "dump.db"
            dcon = sqlite3.connect(str(dump))
            dcon.execute("CREATE TABLE series (id INTEGER, state TEXT, type TEXT, year INTEGER, published_start_date TEXT, source_anilist_id INTEGER, popularity_global_current INTEGER)")
            dcon.executemany(
                "INSERT INTO series VALUES (?, 'active', 'manga', ?, ?, ?, ?)",
                [(1, 2020, "2020-01-01", 101, 10), (2, 2022, "2022-01-01", 102, 20)],
            )
            dcon.commit()
            dcon.close()

            listed = tdir / "listed.tsv"
            listed.write_text("id\tshare\tcount\n1\t0.05\t5\n2\t0.02\t2\n", encoding="utf-8")

            in_index = {1, 2}
            _, sinfo = et.load_dump_crossref_and_series(dump, in_index)
            idx_dig = et.compute_index_id_digest(in_index)
            dump_dig = et.compute_dump_series_digest(sinfo)

            cohort = {
                "protocol": "wave0b-retrospective-ordering-test",
                "mode": "global",
                "cutoff": "2025-01-01",
                "end": "2025-12-31",
                "reserveSpec": "maki-reserve-v2:1500",
                "requestsJsonlSha256": "abc123",
                "indexCount": 2,
                "indexIdDigest": idx_dig,
                "dumpSeriesDigest": dump_dig,
                "filters": {"min_targets": 1},
                "attrition": {"overall": {}, "by_list_size": {}, "by_format": {}, "by_date_completeness": {}},
                "readers": [
                    {
                        "row_idx": 0,
                        "user_id": 42,
                        "cluster": "u42",
                        "t_cut": "2025-01-01",
                        "t_end": "2025-12-31",
                        "single_day_share": 0.1,
                        "seeds": [1],
                        "all_pre_seeds": [1],
                        "exclude": [1],
                        "outcome_a": [2],
                        "outcome_a_retained": [2],
                        "outcome_b": [],
                        "all_listed": [1, 2],
                        "all_dropped": [],
                    }
                ],
            }
            cohort_p = tdir / "cohort.json"
            cohort_p.write_text(json.dumps(cohort), encoding="utf-8")

            picks_dir = tdir / "picks"
            picks_dir.mkdir()
            (picks_dir / "picks-shipped-library.tsv").write_text("0;2;2;1;;1\n", encoding="utf-8")
            # Missing requestDigest must fail
            (picks_dir / "picks-shipped-library.json").write_text(
                json.dumps(
                    {
                        "reserveSpec": "maki-reserve-v2:1500",
                        "requestsJsonlSha256": "abc123",
                        "indexIdDigest": idx_dig,
                        "dumpSeriesDigest": dump_dig,
                        "readerIds": [42],
                        "limit": 40,
                        "pageSize": 20,
                        "appParity": True,
                    }
                ),
                encoding="utf-8",
            )
            rc = et.main(
                [
                    "grade",
                    "--cohort", str(cohort_p),
                    "--picks-dir", str(picks_dir),
                    "--variants", "shipped",
                    "--index-meta", str(imeta),
                    "--dump", str(dump),
                    "--listed", str(listed),
                ]
            )
            self.assertEqual(rc, 2)

            # Valid sidecar succeeds, then mutating dump publish date must fail
            (picks_dir / "picks-shipped-library.json").write_text(
                json.dumps(
                    {
                        "requestDigest": "deadbeef",
                        "reserveSpec": "maki-reserve-v2:1500",
                        "requestsJsonlSha256": "abc123",
                        "indexIdDigest": idx_dig,
                        "dumpSeriesDigest": dump_dig,
                        "readerIds": [42],
                        "limit": 40,
                        "pageSize": 20,
                        "appParity": True,
                    }
                ),
                encoding="utf-8",
            )
            rc_ok = et.main(
                [
                    "grade",
                    "--cohort", str(cohort_p),
                    "--picks-dir", str(picks_dir),
                    "--variants", "shipped",
                    "--index-meta", str(imeta),
                    "--dump", str(dump),
                    "--listed", str(listed),
                ]
            )
            self.assertEqual(rc_ok, 0)

            # Mutate dump publication date -> grade must fail on dumpSeriesDigest mismatch
            dcon = sqlite3.connect(str(dump))
            dcon.execute("UPDATE series SET published_start_date = '2026-06-01' WHERE id = 2")
            dcon.commit()
            dcon.close()
            rc_bad_dump = et.main(
                [
                    "grade",
                    "--cohort", str(cohort_p),
                    "--picks-dir", str(picks_dir),
                    "--variants", "shipped",
                    "--index-meta", str(imeta),
                    "--dump", str(dump),
                    "--listed", str(listed),
                ]
            )
            self.assertEqual(rc_bad_dump, 2)


if __name__ == "__main__":
    unittest.main()
