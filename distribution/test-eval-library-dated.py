"""Unit tests for the rolling library benchmark (distribution/eval-library-dated.py)."""

from __future__ import annotations

import contextlib
from datetime import date
import importlib.util
import io
from pathlib import Path
import sys
import unittest
from unittest import mock

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
_spec = importlib.util.spec_from_file_location("eval_library_dated", HERE / "eval-library-dated.py")
ld = importlib.util.module_from_spec(_spec)
sys.modules["eval_library_dated"] = ld
_spec.loader.exec_module(ld)

CUT = date(2025, 1, 1).toordinal()
END = CUT + 365
OLD = {s: date(2010, 1, 1).toordinal() for s in range(1, 200)}


def entry(sid, status="COMPLETED", started=0, completed=0, created=0, updated=0, score=0):
    return {"series_id": sid, "status": status, "score": score, "started": started, "completed": completed,
            "created": created, "updated": updated}


def reads(n=6, first=1):
    """Reads on different days, enough to pass the shelf minimum."""
    return [entry(first + i, started=CUT - 100 - i, completed=CUT - 90 - i, updated=CUT - 90 - i) for i in range(n)]


def shelf(*extra, starts=3, released=OLD, base=None):
    later = [entry(100 + i, "CURRENT", started=CUT + 5 + i, updated=CUT + 5 + i) for i in range(starts)]
    return ld.shelf_at([*(reads() if base is None else base), *later, *extra], CUT, END, released)


class ShelfTests(unittest.TestCase):
    def test_reads_unread_and_starts_are_told_apart_by_the_cutoff(self):
        s = shelf(
            entry(20, "PLANNING", created=CUT - 40, updated=CUT - 40),
            entry(21, "PLANNING", created=CUT + 10, updated=CUT + 10),
            entry(22, "COMPLETED", started=CUT + 3, completed=CUT + 9, created=CUT - 40, updated=CUT + 9))
        self.assertEqual(set(s["reads"]), {1, 2, 3, 4, 5, 6})
        self.assertEqual(s["reads"][1], CUT - 90)
        # Added before the cutoff and opened after it: still unread on that day, so it stays on the shelf.
        self.assertEqual(s["unread"], {20: CUT - 40, 22: CUT - 40})
        self.assertEqual(s["starts"], [100, 101, 102])
        # Planned after the cutoff: unknown on that day, and free to be recommended.
        self.assertNotIn(21, s["exclude"])

    def test_a_title_dropped_after_the_cutoff_was_still_being_read(self):
        s = shelf(
            entry(20, "DROPPED", started=CUT - 30, updated=CUT + 30, score=20),
            entry(21, "DROPPED", started=CUT - 30, updated=CUT - 10, score=20))
        self.assertIn(20, s["reads"])
        self.assertNotIn(20, s["low"])
        self.assertNotIn(21, s["reads"])
        self.assertEqual(s["low"], {21: 20})
        self.assertTrue({20, 21} <= s["exclude"])

    def test_an_old_drop_that_was_edited_later_is_no_seed(self):
        s = shelf(entry(20, "DROPPED", started=CUT - 900, updated=CUT + 30, score=20))
        self.assertNotIn(20, s["reads"])
        self.assertIn(20, s["exclude"])

    def test_a_title_finished_in_the_window_without_a_start_date_is_no_miss(self):
        s = shelf(entry(20, completed=CUT + 20, created=CUT + 20, updated=CUT + 20),
                  entry(21, completed=END + 20, created=END + 20, updated=END + 20))
        self.assertIn(20, s["exclude"])
        self.assertNotIn(20, s["starts"])
        # Finished after the window: not read within it as far as anyone can tell, so it stays a candidate.
        self.assertNotIn(21, s["exclude"])

    def test_scores_given_after_the_cutoff_are_unknown(self):
        s = shelf(entry(20, started=CUT - 30, completed=CUT - 20, updated=CUT + 1, score=90),
                  entry(21, started=CUT - 30, completed=CUT - 20, updated=CUT - 20, score=80))
        self.assertEqual(s["ratings"], {21: 80})

    def test_undated_reads_count_only_when_the_entry_was_closed_before_the_cutoff(self):
        s = shelf(entry(20, created=CUT - 50, updated=CUT - 50), entry(21, created=CUT - 50, updated=CUT + 2))
        self.assertEqual(set(s["undated"]), {20})
        # Read, but nobody knows when: neither a seed, a candidate nor a target.
        self.assertIn(21, s["exclude"])
        self.assertNotIn(21, s["starts"])

    def test_titles_from_after_the_cutoff_are_neither_seed_nor_target(self):
        released = OLD | {20: CUT + 1, 100: CUT, 21: CUT + 1}
        s = shelf(entry(20, started=CUT + 9, updated=CUT + 9), entry(21, "PLANNING", created=CUT - 9, updated=CUT - 9),
                  starts=5, released=released)
        self.assertEqual(s["starts"], [101, 102, 103, 104])
        self.assertNotIn(21, s["unread"])

    def test_a_shelf_filled_in_one_day_or_with_too_few_starts_is_left_out(self):
        self.assertIsNone(shelf(starts=2))
        bulk = [entry(1 + i, started=CUT - 50, completed=CUT - 50, updated=CUT - 50) for i in range(8)]
        self.assertIsNone(shelf(base=[*bulk, *reads(3, first=30)]))

    def test_shapes_cut_the_seeds_and_keep_every_exclusion(self):
        s = shelf(entry(20, "PLANNING", created=CUT - 40, updated=CUT - 40), entry(21, created=CUT - 50, updated=CUT - 50),
                  base=reads(30, first=30))
        small = ld.shape_shelf(s, "small")
        self.assertEqual(set(small["reads"]), set(range(30, 50)))
        self.assertEqual((small["undated"], set(small["unread"])), ({}, {20}))
        self.assertEqual(small["exclude"], s["exclude"])
        self.assertEqual(ld.shape_shelf(s, "reads")["unread"], {})
        request, reader = ld.rows_for(7, ld.shape_shelf(s, "nodates"), date.fromordinal(CUT), 0)
        self.assertEqual(set(request["undated"]), {*range(30, 60), 21})
        self.assertEqual(request["max_publish_date"], "2024-12-31")
        self.assertEqual((reader["reads"], reader["undated"], reader["unread"]), (31, 31, 1))


class GradeTests(unittest.TestCase):
    META = {s: {"franchise": s, "authors": (), "artists": (), "titles": ()} for s in range(1, 60)}

    def reader(self, **extra):
        return {"user_id": 1, "t_cut": "2025-01-01", "seeds": [1], "outcome_a": [10, 11], "outcome_a_retained": [10],
                "all_listed": [1, 10, 11], "exclude": [1], "outcome_b": []} | extra

    def score(self, page, released=OLD, meta=None, **extra):
        row = ld.page_scores(self.reader(**extra), page, meta or self.META, {20: 0.5}, 1000, released)
        return dict(zip(ld.METRICS, row, strict=True))

    def test_a_page_that_leads_with_the_starts_scores_one(self):
        got = self.score([10, 11, *range(20, 58)])
        for name in ("startn40", "startn20", "startn10", "startn_new40", "startn_old40", "startn_kept40", "hit10"):
            self.assertAlmostEqual(got[name], 1.0, msg=name)
        self.assertEqual(got["found40"], 2.0)
        # Title 20 is famous and never listed: one of the first twenty.
        self.assertAlmostEqual(got["passed"], 0.05)

    def test_new_and_old_starts_are_graded_apart(self):
        meta = self.META | {10: self.META[10] | {"franchise": 1}}
        recent = OLD | {11: CUT - 100}
        self.assertEqual(self.score([10, *range(20, 59)], meta=meta)["startn_new40"], 0.0)
        self.assertAlmostEqual(self.score([10, *range(20, 59)], released=recent)["startn_old40"], 1.0)
        self.assertTrue(np.isnan(self.score([10], released=recent | {10: 0})["startn_old40"]))

    def test_a_reader_counts_once_whatever_their_number_of_cutoffs(self):
        ids, means = ld.by_reader(np.array([1, 1, 1, 2]), np.array([0.0, 0.0, np.nan, 1.0]))
        self.assertEqual((list(ids), list(means)), ([1, 2], [0.0, 1.0]))

    def test_overlap_is_the_share_of_a_page_other_readers_get(self):
        same, apart = ld.shared([[1, 2], [1, 2], [1, 2]]), ld.shared([[1, 2], [3, 4], [1, 5]])
        self.assertEqual(ld.shared([[1, 2], [3, 4]]).sum(), 0.0)
        point, lo, hi = ld.overlap_interval([apart], [same], [np.array([1, 2, 3])], reps=200)
        self.assertAlmostEqual(point, 1 - 2 * 0.5 / 6, places=6)
        self.assertTrue(lo <= point <= hi)

    def test_pages_that_did_not_run_as_the_app_does_are_refused(self):
        cohort = {"cutoff": "2025-01-01", "readers": [self.reader()]}
        good = {"appParity": True, "rankerFallbacks": 0, "seedWeighting": "shelf:halflife=180,undated=0.1"}

        def load(page=(20, 21), released=OLD, **side):
            with mock.patch.object(ld.et, "load_graded_pages", return_value=(cohort, {}, {"x": ([list(page)], good | side)})):
                return ld.load_pages(Path("cohort.json"), Path("."), ["x"], None, released)[1]

        self.assertEqual(load(), {"x": [[20, 21]]})
        for name, arm in {
            "blend instead of the ranker": {"rankerFallbacks": 1}, "fallbacks not recorded": {"rankerFallbacks": None},
            "not as the app": {"appParity": False}, "no shelf weights": {"seedWeighting": "equal"},
            "a shelf title": {"page": (1, 20)}, "a title not out yet": {"released": OLD | {21: CUT}},
        }.items():
            with self.subTest(name), self.assertRaises(ld.et.GradeError):
                load(**arm)

    def test_a_look_at_the_confirm_readers_needs_a_log(self):
        args = ["grade", "--cohorts", "x", "--picks", "x", "--base", "x", "--listed", "x", "--index-meta", "x", "--dump", "x"]
        with contextlib.redirect_stderr(io.StringIO()) as err, self.assertRaises(SystemExit):
            ld.main([*args, "--split", "confirm"])
        self.assertIn("--looks", err.getvalue())


if __name__ == "__main__":
    unittest.main()
