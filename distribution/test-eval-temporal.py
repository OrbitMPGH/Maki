"""Unit tests for Wave 0b retrospective temporal harness (distribution/eval-temporal.py)."""

from __future__ import annotations

import contextlib
from datetime import date, datetime, timezone
import importlib.util
import io
import json
import math
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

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
        # The last read before the cutoff, never the completion after it.
        self.assertEqual(res["seed_dates"], {"1": "2024-01-15", "2": "2024-11-01"})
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

    def returning(self, entries, **kwargs):
        return et.split_reader_temporal(
            entries, mode="returning", global_cutoff=None, global_end=None, pick="0:7", **kwargs)

    def test_returning_cuts_after_the_first_read_that_follows_a_pause(self):
        old = [_entry(i, "COMPLETED", date(2020, 1, i), date(2020, 1, i)) for i in range(1, 21)]
        back = _entry(50, "CURRENT", date(2022, 1, 1), None)
        later = [_entry(60 + i, "CURRENT", date(2022, 3, 1), None) for i in range(3)]
        beyond = _entry(70, "CURRENT", date(2023, 6, 1), None)
        res = self.returning([*old, back, *later, beyond])
        self.assertEqual((res["t_cut"], res["t_end"]), ("2022-01-02", "2023-01-01"))
        self.assertEqual(set(res["seeds"]), {*range(1, 21), 50})
        self.assertEqual(res["outcome_a"], [60, 61, 62])
        self.assertFalse(self.returning([*old, back, *later], min_seeds=22)["valid_split"])

    def test_returning_leaves_out_readers_without_such_a_day_or_without_later_starts(self):
        old = [_entry(i, "COMPLETED", date(2020, 1, i), date(2020, 1, i)) for i in range(1, 21)]
        steady = [_entry(60 + i, "CURRENT", date(2020, 2, 1 + i), None) for i in range(5)]
        self.assertFalse(self.returning([*old, *steady])["valid_split"])
        back = _entry(50, "CURRENT", date(2022, 1, 1), None)
        self.assertFalse(self.returning([*old, back, _entry(60, "CURRENT", date(2022, 3, 1), None)])["valid_split"])

    def test_top_share_counts_the_last_read_of_a_title(self):
        days = {i: [date(2020, 1, 1)] for i in range(15)}
        self.assertEqual(et.top_share_days(days, 0.2), [])
        # Re-reading one of them two years later leaves the other fourteen with a sixteenth each.
        days[0].append(date(2021, 12, 21))
        self.assertEqual(et.top_share_days(days, 0.2), [date(2021, 12, 21)])
        self.assertEqual(et.top_share_days(days, 0.6), [])

    def test_states_only_count_entries_unchanged_since_before_the_cutoff(self):
        def row(sid, status, updated, score=0, progress=3, repeat=0):
            at = datetime(*updated, tzinfo=timezone.utc).timestamp()
            return {"series_id": sid, "status": status, "score": score, "progress": progress, "repeat": repeat, "updated": int(at)}
        old, new = (2023, 5, 1), (2024, 1, 1)
        got = et.known_states([
            row(1, "DROPPED", old),
            row(2, "DROPPED", new),
            row(3, "DROPPED", old, progress=6),
            row(4, "DROPPED", old, score=40),
            row(5, "DROPPED", old, score=70),
            row(6, "DROPPED", old), row(6, "CURRENT", new),
            row(7, "COMPLETED", old, repeat=1),
            row(8, "COMPLETED", new, repeat=1),
            row(9, "REPEATING", old),
            row(10, "DROPPED", old, progress=0),
            row(11, "DROPPED", old, score=9),
            row(12, "DROPPED", old), row(12, "PAUSED", old),
        ], date(2024, 1, 1))
        self.assertEqual(got, {
            "low_scored": [4], "low_scores": {"4": 40}, "drops": [1, 3, 6, 10, 11], "early_drops": [1, 6, 10, 11], "rereads": [7, 9]})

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

    def test_released_cohort_drops_titles_that_were_not_out_at_the_cutoff(self):
        info = {i: {"published_start_date": d, "year": None} for i, d in {
            1: "2020-01-01", 2: "2024-12-31", 3: "2025-01-01", 4: "2025-01-02", 5: "2025-06-01", 6: None,
        }.items()}

        def reader(row, uid, a, b):
            return {"row_idx": row, "user_id": uid, "t_cut": "2025-01-01", "t_end": "2025-12-31", "seeds": [1],
                    "outcome_a": a, "outcome_a_retained": a[:1], "outcome_b": b}

        readers = [reader(0, 7, [4, 5, 2], [5]), reader(1, 8, [2, 4, 3, 6], [5, 2])]
        requests = [{"user": r["user_id"], "seeds": [1], "cutoff": "2025-01-01", "positives": [2],
                     "max_publish_date": "2025-12-31"} for r in readers]
        with tempfile.TemporaryDirectory() as tmp:
            src, out = Path(tmp) / "full", Path(tmp) / "released"
            src.mkdir()
            (src / "requests.jsonl").write_text("".join(json.dumps(r) + "\n" for r in requests), encoding="utf-8")
            sha = et.sha256_file(src / "requests.jsonl")
            (src / "cohort.json").write_text(json.dumps({
                "dumpSeriesDigest": et.compute_dump_series_digest(info), "requestsJsonlSha256": sha,
                "filters": {"min_targets": 2}, "readers": readers,
            }), encoding="utf-8")

            def run(source, target):
                with mock.patch.object(et, "load_index_meta", return_value={}), \
                        mock.patch.object(et, "load_dump_crossref_and_series", return_value=({}, info)), \
                        contextlib.redirect_stderr(io.StringIO()):
                    return et.main(["released", "--cohort-dir", str(source), "--dump", "x", "--index-meta", "x",
                                    "--out-dir", str(target)])

            self.assertEqual(run(src, out), 0)
            cohort = json.loads((out / "cohort.json").read_text(encoding="utf-8"))
            request, = [json.loads(line) for line in (out / "requests.jsonl").read_text(encoding="utf-8").splitlines()]
            kept, = cohort["readers"]
            self.assertEqual((kept["row_idx"], kept["user_id"], kept["max_publish_date"]), (0, 8, "2024-12-31"))
            self.assertEqual((kept["outcome_a"], kept["outcome_a_retained"], kept["outcome_b"]), ([2, 6], [2], [2]))
            self.assertEqual((request["user"], request["positives"], request["max_publish_date"]), (8, [2, 6], "2024-12-31"))
            self.assertEqual(cohort["releasedFrom"], sha)
            self.assertEqual(cohort["requestsJsonlSha256"], et.sha256_file(out / "requests.jsonl"))

            # Not onto itself, not twice, and not from requests that were edited.
            self.assertEqual(run(src, src), 2)
            self.assertEqual(run(out, Path(tmp) / "again"), 2)
            (src / "requests.jsonl").write_text("{}\n", encoding="utf-8")
            self.assertEqual(run(src, out), 2)

        # A title out after the cutoff is a leak on these pages, and is allowed on the full ones.
        for limit, leaks in ((None, 0), ("2024-12-31", 1)):
            row = reader(0, 7, [], []) | {"all_listed": [1], "all_dropped": [], "single_day_share": 0.1}
            row |= {"max_publish_date": limit} if limit else {}
            ev = et.evaluate_variant_on_subset(
                readers=[row], pages=[[4]], subset_indices=[0], index_meta={}, series_info=info, awareness={},
                ref_readers=100, household_share=0.10, limit=40, page_size=20, min_targets=3,
            )
            self.assertEqual(ev["future_leaks"], leaks)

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
            con.execute(
                "INSERT INTO meta VALUES ('purpose', 'wave0b-temporal-eval'), ('trainingFold', 'eval-only'), "
                "('reserveSpec', ?), ('evalFold', '0/4')",
                (up.DEFAULT_RESERVE_SPEC,),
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
        # Mid-month cutoff + YYYY-MM publication date -> ambiguous (None), 1st-of-month cutoff -> post (True)
        self.assertIsNone(et.is_post_cutoff_release("2024-06", 2024, date(2024, 6, 15)))
        self.assertTrue(et.is_post_cutoff_release("2024-06", 2024, date(2024, 6, 1)))
        # Malformed non-ASCII-digit dates rejected in Python (parity with C#)
        self.assertIsNone(et.parse_iso_date("2025-+1-01"))
        self.assertIsNone(et.parse_iso_date("2025- 1-01"))

    def test_duplicate_alias_preserves_pre_cutoff_evidence_and_reader80_keeps_late_dropped_starts(self):
        # Duplicate AniList->MangaBaka mapping: pre-cutoff DROPPED + post-cutoff COMPLETED -> must stay excluded
        entries = [
            _entry(1, "COMPLETED", date(2024, 1, 1), date(2024, 1, 2)),
            _entry(50, "DROPPED", date(2024, 5, 1), None),
            _entry(50, "COMPLETED", date(2025, 3, 1), date(2025, 3, 5)),
        ]
        res = et.split_reader_temporal(
            entries,
            mode="global",
            global_cutoff=date(2025, 1, 1),
            global_end=date(2025, 12, 31),
        )
        self.assertIn(50, res["exclude"])
        self.assertNotIn(50, res["outcome_a"])
        self.assertNotIn(50, res["outcome_b"])

        # reader80: DROPPED start after the last positive-status start day must remain inside t_end
        r80_entries = [
            _entry(1, "COMPLETED", date(2023, 1, 1), date(2023, 1, 2)),
            _entry(2, "COMPLETED", date(2023, 2, 1), date(2023, 2, 2)),
            _entry(3, "COMPLETED", date(2023, 3, 1), date(2023, 3, 2)),
            _entry(4, "COMPLETED", date(2023, 4, 1), date(2023, 4, 2)),
            _entry(5, "CURRENT", date(2024, 1, 1), None),
            _entry(6, "DROPPED", date(2024, 8, 1), None),
        ]
        r80 = et.split_reader_temporal(
            r80_entries,
            mode="reader80",
            global_cutoff=None,
            global_end=None,
            snapshot_date=date(2026, 12, 17),
        )
        self.assertEqual(r80["t_end"], "2024-08-01")
        self.assertIn(6, r80["outcome_a"])
        self.assertNotIn(6, r80["outcome_a_retained"])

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

            index_meta = et.load_index_meta(imeta)
            in_index = set(index_meta.keys())
            _, sinfo = et.load_dump_crossref_and_series(dump, in_index)
            idx_dig = et.compute_index_id_digest(in_index)
            idx_meta_dig = et.compute_index_meta_digest(index_meta)
            dump_dig = et.compute_dump_series_digest(sinfo)
            listed_sha = et.sha256_file(listed)
            (tdir / "listed.tsv.json").write_text(
                json.dumps(
                    {
                        "reserveSpec": "maki-reserve-v2:1500",
                        "foldUsers": "0/4",
                        "referenceReaders": 100,
                        "indexIdDigest": idx_dig,
                        "listedSha256": listed_sha,
                    }
                ),
                encoding="utf-8",
            )

            cohort = {
                "protocol": "wave0b-retrospective-ordering-test",
                "mode": "global",
                "cutoff": "2025-01-01",
                "end": "2025-12-31",
                "reserveSpec": "maki-reserve-v2:1500",
                "evalFold": "0/4",
                "requestsJsonlSha256": "abc123",
                "indexCount": 2,
                "indexIdDigest": idx_dig,
                "indexMetaDigest": idx_meta_dig,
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
            picks_tsv = picks_dir / "picks-shipped-library.tsv"
            picks_tsv.write_text("0;2;2;1;;1\n", encoding="utf-8")
            picks_sha = et.sha256_file(picks_tsv)

            base_sidecar = {
                "requestDigest": "deadbeef",
                "picksTsvSha256": picks_sha,
                "reserveSpec": "maki-reserve-v2:1500",
                "foldUsers": "0/4",
                "commonUnchecked": False,
                "requestsJsonlSha256": "abc123",
                "indexIdDigest": idx_dig,
                "indexMetaDigest": idx_meta_dig,
                "dumpSeriesDigest": dump_dig,
                "readerIds": [42],
                "limit": 40,
                "pageSize": 20,
                "appParity": True,
                "artifactFolds": {"taste": "1,2,3", "feel": "1,2,3", "ease": "1,2,3", "coread": "1,2,3", "common": "all"},
            }
            grade_argv = [
                "grade",
                "--cohort", str(cohort_p),
                "--picks-dir", str(picks_dir),
                "--variants", "shipped",
                "--index-meta", str(imeta),
                "--dump", str(dump),
                "--listed", str(listed),
            ]

            # Missing requestDigest must fail
            bad_sc = dict(base_sidecar)
            del bad_sc["requestDigest"]
            (picks_dir / "picks-shipped-library.json").write_text(json.dumps(bad_sc), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 2)

            # Leaking artifactFolds (ease trained on fold 0) must fail
            leak_fold = dict(base_sidecar)
            leak_fold["artifactFolds"] = {"taste": "1,2,3", "feel": "1,2,3", "ease": "0,1,2,3", "coread": "1,2,3", "common": "all"}
            (picks_dir / "picks-shipped-library.json").write_text(json.dumps(leak_fold), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 2)

            # A ranker trained on the graded fold must fail
            leak_ranker = dict(base_sidecar, artifactFolds=dict(base_sidecar["artifactFolds"], ranker="all"))
            (picks_dir / "picks-shipped-library.json").write_text(json.dumps(leak_ranker), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 2)

            # commonUnchecked=True must fail
            leak_common = dict(base_sidecar, commonUnchecked=True)
            (picks_dir / "picks-shipped-library.json").write_text(json.dumps(leak_common), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 2)

            # Valid sidecar succeeds
            (picks_dir / "picks-shipped-library.json").write_text(json.dumps(base_sidecar), encoding="utf-8")
            self.assertEqual(et.main(grade_argv), 0)

            # Showing the confirm readers too needs a log, and leaves a row in it
            looks = tdir / "looks.jsonl"
            self.assertEqual(et.main([*grade_argv, "--split", "all"]), 2)
            self.assertEqual(et.main([*grade_argv, "--split", "all", "--looks", str(looks)]), 0)
            self.assertEqual(len(looks.read_text(encoding="utf-8").splitlines()), 1)

            # Mutate dump publication date -> grade must fail on dumpSeriesDigest mismatch
            dcon = sqlite3.connect(str(dump))
            dcon.execute("UPDATE series SET published_start_date = '2026-06-01' WHERE id = 2")
            dcon.commit()
            dcon.close()
            self.assertEqual(et.main(grade_argv), 2)


if __name__ == "__main__":
    unittest.main()
