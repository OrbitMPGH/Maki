"""Tests of the small-row grader (eval-small-rows.py): what each row counts, and what the pairing sees."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import math
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

DIST = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST))

spec = importlib.util.spec_from_file_location("eval_small_rows", DIST / "eval-small-rows.py")
sr = importlib.util.module_from_spec(spec)
sys.modules["eval_small_rows"] = sr
spec.loader.exec_module(sr)

CAT = SimpleNamespace(
    awareness={}, ref_readers=1000,
    index_meta={i: {"popularity": i if i <= 1000 else 50_000} for i in range(1, 5000)},
)


def rows(*requests):
    """(reader, positives, page, about) per request."""
    return SimpleNamespace(
        requests=[{"reader_row": 9 - r, "user": r, "positives": pos, "about": about} for r, pos, _, about in requests],
        pages={"a": [page for _, _, page, _ in requests]},
    )


class Scoring(unittest.TestCase):
    def test_recent_leads_with_relations_and_grades_the_rest_alone(self):
        got = sr.score("recent", rows((1, [7], [2000, 7], {"lead": [2001]})), "a", {1: []}, CAT)[1]
        self.assertAlmostEqual(got["start"], 1 / math.log2(4))
        self.assertAlmostEqual(got["similar"], 1 / math.log2(3))
        lead_hit = sr.score("recent", rows((1, [7], [2000], {"lead": [7]})), "a", {1: []}, CAT)[1]
        self.assertAlmostEqual(lead_hit["start"], 1.0)
        self.assertTrue(math.isnan(lead_hit["similar"]))

    def test_recent_shows_forty_cards(self):
        page = list(range(2000, 2060))
        got = sr.score("recent", rows((1, [2039], page, {"lead": [3000, 3001]})), "a", {1: []}, CAT)[1]
        self.assertEqual(got["start"], 0.0)
        self.assertEqual(len(got["shown"]), 40)

    def test_second_interest_skips_what_the_first_shows(self):
        got = sr.score("side", rows((1, [], [10, 11, 12], {}), (1, [2005], [10, 11, 2005, 2006, 2007], {})), "a", {1: []}, CAT)[1]
        self.assertAlmostEqual(got["start"], 1.0)
        self.assertEqual(got["shown"], [10, 11, 12, 2005, 2006, 2007])

    def test_showing_fewer_starts_never_scores_higher(self):
        """The second interest can only match start 11. Showing both starts must beat showing 11 alone."""
        fill = list(range(3000, 3018))
        def start(first, second):
            return sr.score("side", rows((1, [10, 11], first, {}), (1, [11], second, {})), "a", {1: []}, CAT)[1]["start"]
        both = start([10, *fill], [2000, *range(2001, 2019), 11])
        self.assertGreater(both, start([11, *fill], [2000, *range(2001, 2019), 11]))

    def test_a_start_is_credited_once_and_stays_a_target(self):
        got = sr.score("side", rows((1, [10], [10, 11, 12], {}), (1, [10], [10, 2005, 2006, 2007], {})), "a", {1: []}, CAT)[1]
        self.assertAlmostEqual(got["start"], 0.5)

    def test_recent_is_also_graded_without_the_first_recommended_page(self):
        got = sr.score("recent", rows((1, [7, 2000], [7, 2000], {"lead": []})), "a", {1: [7]}, CAT)[1]
        self.assertAlmostEqual(got["offpage"], 1.0)
        self.assertAlmostEqual(got["repeats"], 0.5)

    def test_a_week_that_only_repeats_the_reference_counts_as_repeating(self):
        whole = {1: list(range(1, 201))}
        got = sr.score("weekly", rows((1, [], [5, 6], {}), (1, [], [2000, 2001], {})), "a", whole, CAT)[1]
        self.assertAlmostEqual(got["repeats"], 0.5)

    def test_a_row_left_with_two_cards_is_not_shown(self):
        got = sr.score("side", rows((1, [], [10, 11, 12], {}), (1, [2005], [10, 2005, 2006], {})), "a", {1: []}, CAT)[1]
        self.assertEqual(got["start"], 0.0)
        self.assertEqual(got["shown"], [10, 11, 12])

    def test_weekly_grades_the_list_outside_the_reference(self):
        whole = {1: list(range(1, 201))}
        got = sr.score("weekly", rows((1, [5, 2000], [5, 6, 2000, 700], {})), "a", whole, CAT)[1]
        self.assertAlmostEqual(got["outside"], 1.0)
        self.assertEqual(got["shown"], [2000, 700])
        self.assertAlmostEqual(got["top1k"], 0.5)
        self.assertAlmostEqual(got["repeats"], 0.5)
        self.assertAlmostEqual(got["rare"], (1 / math.log2(4)))
        inside_only = sr.score("weekly", rows((1, [5], [5, 2000], {})), "a", whole, CAT)[1]
        self.assertTrue(math.isnan(inside_only["outside"]))


    def test_views_are_matched_by_reader_not_by_row_number(self):
        both = rows((1, [7], [7], {"lead": []}), (2, [8], [8], {"lead": []}))
        self.assertEqual([r["user"] for r in sr.keep(both, {2: []}).requests], [2])
        self.assertEqual(both.pages["a"], [[8]])


class CutShelves(unittest.TestCase):
    def test_uncapped_leaves_out_cut_shelves_and_refuses_a_cohort_of_full_ones(self):
        def shelves(*sizes):
            return SimpleNamespace(requests=[{"user": u, "seeds": list(range(n))} for u, n in enumerate(sizes)])
        self.assertEqual(sr.uncut(shelves(299, 300)), {0})
        with self.assertRaises(sr.et.GradeError):
            sr.uncut(shelves(299, 301))


class Pairing(unittest.TestCase):
    def arms(self, gain):
        import numpy as np
        noise = np.random.default_rng(3).normal(0, 0.02, 600)
        base = [{r: {"user": r, "shown": [r, r + 1], "start": 0.05} for r in range(n)} for n in (200, 600)]
        cand = [{r: {**v, "start": v["start"] + gain + noise[r]} for r, v in c.items()} for c in base]
        return base, cand

    def test_same_pages_differ_by_nothing(self):
        base, _ = self.arms(0)
        c = sr.Comparison(base, base, reps=500)
        self.assertEqual(c.metric("start")["ci95"], [0.0, 0.0])
        self.assertEqual(c.overlap()["ci95"], [0.0, 0.0])

    def test_planted_gain_is_found_and_the_cohorts_count_equally(self):
        r = sr.Comparison(*self.arms(0.01), reps=1000).metric("start")
        self.assertGreater(r["ci95"][0], 0)
        self.assertAlmostEqual(r["point"], sum(r["cohorts"]) / 2)
        self.assertEqual(r["readers"], 600)
        self.assertEqual(r["rows"], [200, 600])

    def test_readers_without_a_target_are_left_out(self):
        base, cand = self.arms(0.01)
        for arm in (base, cand):
            arm[0][0]["start"] = arm[1][0]["start"] = math.nan
        self.assertEqual(sr.Comparison(base, cand, reps=500).metric("start")["readers"], 599)


class Judge(unittest.TestCase):
    class Fixed:
        """A comparison where every line reads the same: a small mean with a wide interval."""

        def __init__(self, point):
            self.point = point

        def metric(self, name):
            point = self.point if name in ("rare", "start10") else 0.0
            return {"point": point, "ci95": [point - 0.005, point + 0.004], "cohorts": [point, point]}

        def overlap(self):
            return {"point": 0.0, "ci95": [0.0, 0.0], "cohorts": [0.0, 0.0]}

    def passed(self, row, split, point):
        gates, _ = sr.judge(row, split, self.Fixed(point), self.Fixed(point))
        return {g["name"]: g["passed"] for g in gates}

    def test_side_interests_reads_the_rare_line_by_its_mean_on_tuning_readers_only(self):
        self.assertTrue(self.passed("side", "dev", 0.001)["start, outside top 1k"])
        self.assertFalse(self.passed("side", "dev", -0.001)["start, outside top 1k"])
        self.assertFalse(self.passed("side", "confirm", 0.001)["start, outside top 1k"])
        self.assertFalse(self.passed("recent", "dev", 0.001)["start, outside top 1k"])

    def test_only_side_interests_is_held_to_its_first_ten(self):
        self.assertFalse(self.passed("side", "confirm", -0.001)["start, first ten"])
        self.assertNotIn("start, first ten", self.passed("recent", "dev", 0.001))


class Inputs(unittest.TestCase):
    """What a page file has to say about itself before it is graded."""

    ABOUT = {
        "commonUnchecked": False, "legacyUnreservedArtifacts": False, "appParity": True, "limit": 40, "seedWeighting": sr.WEIGHTS["recent"],
        "artifactFolds": {"taste": "1,2,3", "feel": "1,2,3", "ease": "1,2,3", "coread": "1,2,3", "ranker": "off"},
        "engine": {"settings": "s", "taste": "t"},
    }

    def load(self, row="recent", **about):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "requests.jsonl").write_text('{"user": 1}\n', encoding="utf-8")
            tsv = root / "picks-a-library.tsv"
            tsv.write_text("0;5,6\n", encoding="utf-8")
            digests = {"picksTsvSha256": sr.et.sha256_file(tsv), "requestsJsonlSha256": sr.et.sha256_file(root / "requests.jsonl")}
            tsv.with_suffix(".json").write_text(json.dumps(self.ABOUT | digests | about), encoding="utf-8")
            return sr.Rows(row, root / "requests.jsonl", root, ["a"])

    def test_the_pages_of_the_app_are_read(self):
        self.assertEqual(self.load().pages["a"], [[5, 6]])

    def test_other_depths_weights_and_rankers_are_refused(self):
        for bad in ({"limit": 20}, {"seedWeighting": "equal"}, {"row": "weekly"}, {"row": "whole", "limit": 200},
                    {"artifactFolds": self.ABOUT["artifactFolds"] | {"ranker": "1,2,3"}}):
            with self.assertRaises(sr.et.GradeError, msg=str(bad)):
                self.load(**bad)

    def test_every_cohort_reads_the_same_engine(self):
        one = self.load()
        sr.same_engines([one, self.load()], "recent")
        for engine in ({"settings": "s", "taste": "other"}, {"settings": "other", "taste": "t"}):
            with self.assertRaises(sr.et.GradeError):
                sr.same_engines([one, self.load(engine=engine)], "recent")


class Looks(unittest.TestCase):
    def test_confirm_needs_a_log_one_row_and_one_candidate(self):
        common = ["--requests", ".", "--pages", ".", "--split", "confirm", "--index-meta", "x", "--dump", "x", "--listed", "x"]
        for extra in (["--cand", "a", "--rows", "recent"], ["--cand", "a", "b", "--rows", "recent", "--looks", "l"],
                      ["--cand", "a", "--rows", "recent", "side", "--looks", "l"]):
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(sr.main([*common, *extra]), 2)


if __name__ == "__main__":
    unittest.main()
