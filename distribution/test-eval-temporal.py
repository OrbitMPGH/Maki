"""Unit tests for Wave 0b retrospective temporal harness (distribution/eval-temporal.py)."""

from __future__ import annotations

from datetime import date
import json
import math
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
from dist_common import load_script  # noqa: E402
import user_partition as up  # noqa: E402

et = load_script("eval-temporal.py", "eval_temporal")


def _entry(sid: int, status: str, sa: date | None = None, ca: date | None = None, score: int = 80):
    return {"series_id": sid, "status": status, "score": score, "started": sa, "completed": ca}


def _meta(franchise: int, type_id: int = 1, authors: list[int] | None = None, artists: list[int] | None = None, pop: int = 10):
    return {"franchise": franchise, "type_id": type_id, "authors": authors or [], "artists": artists or [], "popularity": pop}


def _sinfo(year: int, pub: str | None = None, stype: str = "manga"):
    return {"type": stype, "year": year, "published_start_date": pub or f"{year}-01-01"}


def _reader(seeds: list[int], outcome_a: list[int] | None = None, outcome_b: list[int] | None = None, **extra):
    oa, ob = outcome_a or [], outcome_b or []
    rec = {
        "row_idx": 0, "cluster": "u1", "t_cut": "2025-01-01", "t_end": "2025-12-31",
        "single_day_share": 0.2, "seeds": seeds, "outcome_a": oa, "outcome_b": ob,
        "all_listed": sorted(set(seeds) | set(oa) | set(ob)), "all_dropped": [],
    }
    rec.update(extra)
    return rec


def _make_dump(path: Path, rows: list[tuple[int, int, str, int, int]] = ()):
    con = sqlite3.connect(str(path))
    con.execute(
        "CREATE TABLE series (id INTEGER, state TEXT, type TEXT, year INTEGER, "
        "published_start_date TEXT, source_anilist_id INTEGER, popularity_global_current INTEGER)"
    )
    if rows:
        con.executemany("INSERT INTO series VALUES (?, 'active', 'manga', ?, ?, ?, ?)", rows)
    con.commit()
    con.close()


class EvalTemporalTests(unittest.TestCase):
    def test_global_cutoff_censors_undated_and_keeps_continuations_out_of_discovery(self):
        entries = [
            _entry(1, "COMPLETED", date(2024, 1, 10), date(2024, 1, 15)),
            _entry(2, "COMPLETED", date(2024, 11, 1), date(2025, 2, 10)),
            _entry(3, "COMPLETED"),
            _entry(4, "DROPPED", date(2024, 5, 1)),
            _entry(5, "CURRENT", date(2025, 3, 1)),
            _entry(6, "COMPLETED", date(2025, 4, 1), date(2025, 4, 20)),
            _entry(7, "COMPLETED", None, date(2025, 5, 1)),
            _entry(8, "CURRENT", date(2026, 2, 1)),
            _entry(9, "PLANNING"),
            _entry(10, "PLANNING", date(2024, 6, 1)),
            _entry(11, "DROPPED", date(2025, 6, 1)),
        ]
        res = et.split_reader_temporal(entries, mode="global", global_cutoff=date(2025, 1, 1), global_end=date(2025, 12, 31))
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
            *(_entry(i, "COMPLETED", date(2024, 1, i), date(2024, 1, i)) for i in (1, 2, 3)),
            *(_entry(i, "COMPLETED", date(2024, 2, 1), date(2024, 2, 1)) for i in (4, 5, 6, 7)),
            _entry(8, "CURRENT", date(2024, 3, 1)),
        ]
        res = et.split_reader_temporal(entries, mode="reader80", global_cutoff=None, global_end=None)
        self.assertTrue(res["valid_split"])
        self.assertEqual(set(res["seeds"]), {1, 2, 3, 4, 5, 6, 7})
        self.assertEqual(res["outcome_a"], [8])
        self.assertEqual(res["t_cut"], "2024-02-02")

    def test_discovery_only_and_passed_exp_and_catalog_era_stratification(self):
        index_meta = {
            1: _meta(100, 1, [10], [10], 50), 2: _meta(101, 1, [11], [11], 60),
            10: _meta(100, 1, [99], [99], 500), 11: _meta(200, 1, [20], [20], 800),
            12: _meta(201, 1, [21], [21], 900), 20: _meta(300, 1, [30], [30], 10),
            21: _meta(301, 2, [31], [31], 12),
        }
        series_info = {
            1: _sinfo(2020), 2: _sinfo(2021), 10: _sinfo(2022), 11: _sinfo(2023, "2023-05-01"),
            12: _sinfo(2025, "2025-02-01"), 20: _sinfo(2015), 21: _sinfo(2018, stype="manhwa"),
        }
        ev = et.evaluate_variant_on_subset(
            readers=[_reader([1, 2], [10, 11, 12], [10, 11, 12])],
            pages=[[21, 20, 10, 11, 12]], subset_indices=[0], index_meta=index_meta, series_info=series_info,
            awareness={10: 0.02, 11: 0.01, 12: 0.01, 20: 0.25, 21: 0.25},
            ref_readers=1000, household_share=0.10, limit=40, page_size=5, min_targets=3,
        )
        m = ev["means"]
        self.assertGreater(m["startN@40"], 0.0)
        self.assertLess(m["startN_new@40"], m["startN@40"])
        self.assertAlmostEqual(m["aff_hit_A"], 1.0 / 3.0, places=6)
        self.assertAlmostEqual(m["passed"], 2.0 / 5.0, places=6)
        self.assertAlmostEqual(m["passed_exp"], 1.0 / 5.0, places=6)
        self.assertTrue(math.isfinite(m["startN@40_pre"]))
        self.assertTrue(math.isfinite(m["startN@40_post"]))
        self.assertEqual(ev["future_leaks"], 0)
        self.assertEqual(ev["owned_leaks"], 0)

    def test_detects_future_and_owned_leaks(self):
        ev = et.evaluate_variant_on_subset(
            readers=[_reader([1], single_day_share=0.1, exclude=[1])],
            pages=[[1, 50]], subset_indices=[0],
            index_meta={1: _meta(1), 50: _meta(2, pop=20)},
            series_info={1: _sinfo(2020), 50: _sinfo(2026, "2026-03-01")},
            awareness={}, ref_readers=100, household_share=0.10, limit=40, page_size=20, min_targets=3,
        )
        self.assertEqual(ev["owned_leaks"], 1)
        self.assertEqual(ev["future_leaks"], 1)

    def test_prepare_refuses_reserved_reader_in_temporal_db(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            res_uid = next(u for u in range(1, 10000) if up.is_reserved(u, up.DEFAULT_RESERVE_SPEC))
            tdb = tdir / "temporal.db"
            con = sqlite3.connect(str(tdb))
            con.executescript(
                "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
                "CREATE TABLE user_state (user_id INTEGER PRIMARY KEY, fetch_status TEXT NOT NULL, entries INTEGER, fetched_at TEXT, error TEXT);"
                "CREATE TABLE user_entry (user_id INTEGER, media_id INTEGER, status TEXT, score INTEGER, progress INTEGER, repeat INTEGER,"
                " started_y INTEGER, started_m INTEGER, started_d INTEGER, completed_y INTEGER, completed_m INTEGER, completed_d INTEGER, created_at INTEGER, updated_at INTEGER);"
            )
            con.execute(
                "INSERT INTO meta VALUES ('purpose','wave0b-temporal-eval'),('trainingFold','eval-only'),('reserveSpec',?),('evalFold','0/4')",
                (up.DEFAULT_RESERVE_SPEC,),
            )
            con.execute("INSERT INTO user_state VALUES (?, 'ok', 1, '2026-01-01', NULL)", (res_uid,))
            con.commit()
            con.close()

            dump, imeta = tdir / "mangabaka.db", tdir / "index-meta.tsv"
            _make_dump(dump)
            imeta.write_text("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n", encoding="utf-8")
            rc = et.main(["prepare", "--temporal-db", str(tdb), "--dump", str(dump), "--index-meta", str(imeta), "--out-dir", str(tdir / "out")])
            self.assertEqual(rc, 2)

    def test_rejects_future_snapshot_dates_and_contradictory_pub_targets(self):
        entries = [
            _entry(1, "COMPLETED", date(2023, 1, 1), date(2023, 1, 2)),
            _entry(2, "COMPLETED", date(2023, 2, 1), date(2023, 2, 2)),
            _entry(3, "COMPLETED", date(2023, 3, 1), date(2023, 3, 2)),
            _entry(7, "COMPLETED", date(2023, 4, 1), date(2023, 4, 2)),
            _entry(8, "COMPLETED", date(2023, 5, 1), date(2023, 5, 2)),
            _entry(9, "COMPLETED", date(2023, 6, 1), date(2023, 6, 2)),
            _entry(4, "COMPLETED", date(2050, 12, 31), date(2050, 12, 31)),
            _entry(5, "CURRENT", date(2024, 6, 1)),
            _entry(6, "CURRENT", date(2024, 5, 15)),
        ]
        series_info = {sid: _sinfo(2026 if sid in (6, 9) else (2024 if sid == 5 else 2020)) for sid in range(1, 10)}
        res = et.split_reader_temporal(
            entries, mode="reader80", global_cutoff=None, global_end=None,
            series_info=series_info, snapshot_date=date(2026, 12, 17),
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
        entries = [
            _entry(1, "COMPLETED", date(2020, 1, 1), date(2020, 1, 2)),
            _entry(2, "COMPLETED", date(2024, 1, 1), date(2024, 1, 2)),
            _entry(10, "CURRENT", date(2025, 2, 1)),
        ]
        res = et.split_reader_temporal(entries, mode="global", global_cutoff=date(2025, 1, 1), global_end=date(2025, 12, 31), max_seeds=1)
        self.assertEqual(res["seeds"], [2])
        self.assertEqual(res["all_pre_seeds"], [1, 2])

        reader = _reader([2], [10], user_id=1, all_pre_seeds=[1, 2], exclude=[1, 2], outcome_a_retained=[10], all_listed=[1, 2, 10])
        ev = et.evaluate_variant_on_subset(
            readers=[reader], pages=[[10]], subset_indices=[0],
            index_meta={1: _meta(100), 2: _meta(200, pop=20), 10: _meta(100, pop=30)},
            series_info={1: _sinfo(2019), 2: _sinfo(2023), 10: _sinfo(2022)},
            awareness={10: 0.01}, ref_readers=100, household_share=0.10, limit=40, page_size=20, min_targets=1,
        )
        self.assertAlmostEqual(ev["means"]["aff_hit_A"], 1.0, places=6)
        self.assertTrue(math.isnan(ev["means"]["startN_new@40"]))

        self.assertIsNone(et.is_post_cutoff_release(None, 2024, date(2024, 6, 15)))
        self.assertTrue(et.is_post_cutoff_release(None, 2025, date(2025, 1, 1)))
        self.assertFalse(et.is_post_cutoff_release(None, 2024, date(2025, 1, 1)))
        self.assertIsNone(et.is_post_cutoff_release("2024-06", 2024, date(2024, 6, 15)))
        self.assertTrue(et.is_post_cutoff_release("2024-06", 2024, date(2024, 6, 1)))
        self.assertIsNone(et.parse_iso_date("2025-+1-01"))
        self.assertIsNone(et.parse_iso_date("2025- 1-01"))

    def test_duplicate_alias_preserves_pre_cutoff_evidence_and_reader80_keeps_late_dropped_starts(self):
        entries = [
            _entry(1, "COMPLETED", date(2024, 1, 1), date(2024, 1, 2)),
            _entry(50, "DROPPED", date(2024, 5, 1)),
            _entry(50, "COMPLETED", date(2025, 3, 1), date(2025, 3, 5)),
        ]
        res = et.split_reader_temporal(entries, mode="global", global_cutoff=date(2025, 1, 1), global_end=date(2025, 12, 31))
        self.assertIn(50, res["exclude"])
        self.assertNotIn(50, res["outcome_a"])
        self.assertNotIn(50, res["outcome_b"])

        r80_entries = [
            *(_entry(i, "COMPLETED", date(2023, i, 1), date(2023, i, 2)) for i in (1, 2, 3, 4)),
            _entry(5, "CURRENT", date(2024, 1, 1)),
            _entry(6, "DROPPED", date(2024, 8, 1)),
        ]
        r80 = et.split_reader_temporal(r80_entries, mode="reader80", global_cutoff=None, global_end=None, snapshot_date=date(2026, 12, 17))
        self.assertEqual(r80["t_end"], "2024-08-01")
        self.assertIn(6, r80["outcome_a"])
        self.assertNotIn(6, r80["outcome_a_retained"])

    def test_grade_refuses_mismatched_catalogue_or_missing_request_digest(self):
        with tempfile.TemporaryDirectory() as tmp:
            tdir = Path(tmp)
            imeta, dump, listed = tdir / "index.tsv", tdir / "dump.db", tdir / "listed.tsv"
            imeta.write_text("id\tfranchise\ttype_id\tauthors\tartists\tpopularity\n1\t1\t1\t\t\t10\n2\t2\t1\t\t\t20\n", encoding="utf-8")
            _make_dump(dump, [(1, 2020, "2020-01-01", 101, 10), (2, 2022, "2022-01-01", 102, 20)])
            listed.write_text("id\tshare\tcount\n1\t0.05\t5\n2\t0.02\t2\n", encoding="utf-8")

            index_meta = et.load_index_meta(imeta)
            in_index = set(index_meta)
            _, sinfo = et.load_dump_crossref_and_series(dump, in_index)
            idx_dig, idx_meta_dig, dump_dig = (
                et.compute_index_id_digest(in_index),
                et.compute_index_meta_digest(index_meta),
                et.compute_dump_series_digest(sinfo),
            )
            (tdir / "listed.tsv.json").write_text(json.dumps({
                "reserveSpec": "maki-reserve-v2:1500", "foldUsers": "0/4", "referenceReaders": 100,
                "indexIdDigest": idx_dig, "listedSha256": et.sha256_file(listed),
            }), encoding="utf-8")

            cohort_p = tdir / "cohort.json"
            cohort_p.write_text(json.dumps({
                "protocol": "wave0b-retrospective-ordering-test", "mode": "global", "cutoff": "2025-01-01",
                "end": "2025-12-31", "reserveSpec": "maki-reserve-v2:1500", "evalFold": "0/4",
                "requestsJsonlSha256": "abc123", "indexCount": 2, "indexIdDigest": idx_dig,
                "indexMetaDigest": idx_meta_dig, "dumpSeriesDigest": dump_dig, "filters": {"min_targets": 1},
                "attrition": {"overall": {}, "by_list_size": {}, "by_format": {}, "by_date_completeness": {}},
                "readers": [_reader([1], [2], user_id=42, cluster="u42", single_day_share=0.1, all_pre_seeds=[1], exclude=[1], outcome_a_retained=[2])],
            }), encoding="utf-8")

            picks_dir = tdir / "picks"
            picks_dir.mkdir()
            picks_tsv = picks_dir / "picks-shipped-library.tsv"
            picks_tsv.write_text("0;2;2;1;;1\n", encoding="utf-8")
            sc_path = picks_dir / "picks-shipped-library.json"
            base_sc = {
                "requestDigest": "deadbeef", "picksTsvSha256": et.sha256_file(picks_tsv),
                "reserveSpec": "maki-reserve-v2:1500", "foldUsers": "0/4", "commonUnchecked": False,
                "requestsJsonlSha256": "abc123", "indexIdDigest": idx_dig, "indexMetaDigest": idx_meta_dig,
                "dumpSeriesDigest": dump_dig, "readerIds": [42], "limit": 40, "pageSize": 20, "appParity": True,
                "artifactFolds": {"taste": "1,2,3", "feel": "1,2,3", "ease": "1,2,3", "coread": "1,2,3", "common": "all"},
            }
            grade_argv = [
                "grade", "--cohort", str(cohort_p), "--picks-dir", str(picks_dir), "--variants", "shipped",
                "--index-meta", str(imeta), "--dump", str(dump), "--listed", str(listed),
            ]

            bad_cases = [
                {k: v for k, v in base_sc.items() if k != "requestDigest"},
                {**base_sc, "artifactFolds": {**base_sc["artifactFolds"], "ease": "0,1,2,3"}},
                {**base_sc, "commonUnchecked": True},
            ]
            for bad_sc in bad_cases:
                sc_path.write_text(json.dumps(bad_sc), encoding="utf-8")
                self.assertEqual(et.main(grade_argv), 2)

            sc_path.write_text(json.dumps(base_sc), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 0)

            dcon = sqlite3.connect(str(dump))
            dcon.execute("UPDATE series SET published_start_date = '2026-06-01' WHERE id = 2")
            dcon.commit()
            dcon.close()
            self.assertEqual(et.main(grade_argv), 2)


if __name__ == "__main__":
    unittest.main()
