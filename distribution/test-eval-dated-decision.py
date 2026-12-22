"""Tests of the dated ruler (eval-dated-decision.py): what must pass, what must fail, and how often
noise alone gets through."""

from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

DIST = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST))

import user_partition as up  # noqa: E402

spec = importlib.util.spec_from_file_location("eval_dated_decision", DIST / "eval-dated-decision.py")
dd = importlib.util.module_from_spec(spec)
sys.modules["eval_dated_decision"] = dd
spec.loader.exec_module(dd)

GOOD_READN = {
    "name": "readN@40 (equal weights)", "kind": "guard", "point": 0.0, "ci95": [-0.0005, 0.0005],
    "margin": -0.0010, "direction": "lb>=margin", "passed": True,
}


def make(gain=0.0, new=None, older=None, niche=0.0, passed=0.0, hubs=0, reader80_gain=None, noise=0.0, seed=7, n=900):
    """Two cohorts over mostly the same readers, with the paired spread the real ones have at noise=0.035."""
    rng = np.random.default_rng(seed)
    shared = rng.normal(0, noise * 0.6, 2 * n)
    slices = []
    for name, users, shift in (
        ("global", list(range(n)), gain),
        ("reader80", list(range(2 * n)), gain if reader80_gain is None else reader80_gain),
    ):
        m = len(users)
        famous = np.linspace(0, 0.6, m)[rng.permutation(m)]
        delta = shared[users] + rng.normal(0, noise * 0.8, m) + shift
        delta = delta + np.where(dd.dec._third_masks(famous)["niche"], niche, 0.0)
        base = {k: np.full(m, 0.06) for k in dd.METRICS}
        base["passed"] = np.full(m, 0.05)
        cand = {
            "startn40": base["startn40"] + delta,
            "startn_new40": base["startn_new40"] + (delta if new is None else new),
            "startn40_pre": base["startn40_pre"] + (delta if older is None else older),
            "startn40_post": base["startn40_post"] + delta,
            "startn10": base["startn10"] + delta,
            "start_hit10": base["start_hit10"],
            "passed": base["passed"] + passed,
        }
        pages = [[10_000 + (u * 13 + j * 97) % 1500 for j in range(20)] for u in users]
        moved = [[1 + h for h in range(hubs)] + p[hubs:] if i % 2 == 0 else p for i, p in enumerate(pages)]
        slices.append(dd.DatedSlice(name, users, famous, base, cand, pages, moved))
    return slices


def judge(slices, split="confirm", readn=GOOD_READN, problems=None):
    return dd.evaluate(slices, split, dict(readn), problems, reps=2000)


def failed(rep):
    return {g["name"] for g in rep["gates"] if not g["passed"]}


class DatedDecisionTests(unittest.TestCase):
    def test_same_engine_twice_is_not_a_gain(self):
        rep = judge(make())
        self.assertEqual(rep["verdict"], "REJECT")
        self.assertEqual(failed(rep), {"startN@40"})
        self.assertEqual(rep["gates"][0]["point"], 0.0)

    def test_planted_gain_is_accepted_on_confirm_and_only_screened_on_dev(self):
        self.assertEqual(judge(make(gain=0.005, noise=0.035))["verdict"], "ACCEPT")
        dev = judge(make(gain=0.005, noise=0.035), split="dev")
        self.assertEqual(dev["verdict"], "DEV-GO")
        self.assertFalse(dev["accepted"])

    def test_each_planted_regression_fails_its_own_guard(self):
        for name, kwargs in {
            "startN@40, no shared franchise/creator": {"new": -0.004},
            "startN@40, older releases": {"older": -0.004},
            "startN@40, niche shelves": {"niche": -0.012},
            "passed": {"passed": 0.008},
            "overlap": {"hubs": 1},
        }.items():
            with self.subTest(name):
                rep = judge(make(gain=0.008, **kwargs))
                self.assertEqual(rep["verdict"], "REJECT")
                self.assertEqual(failed(rep), {name})

    def test_a_loss_and_a_split_result_fail(self):
        self.assertIn("startN@40", failed(judge(make(gain=-0.004))))
        self.assertEqual(
            failed(judge(make(gain=0.012, reader80_gain=-0.001))), {"startN@40, both cohorts up"}
        )

    def test_noise_alone_is_rarely_accepted(self):
        accepted = sum(judge(make(noise=0.035, seed=s, n=300))["accepted"] for s in range(40))
        self.assertLessEqual(accepted, 3)

    def test_readers_in_both_cohorts_are_drawn_together(self):
        shared = make(noise=0.035)
        apart = make(noise=0.035)
        apart[1].users = [u + 1_000_000 for u in apart[1].users]
        width = lambda rep: rep["gates"][0]["ci95"][1] - rep["gates"][0]["ci95"][0]  # noqa: E731
        self.assertGreater(width(judge(shared)), width(judge(apart)) * 1.03)

    def test_overlap_matches_the_other_ruler(self):
        rng = np.random.default_rng(3)
        pages = [list(rng.choice(60, size=int(rng.integers(1, 20)), replace=False)) for _ in range(50)]
        weights = rng.multinomial(50, np.full(50, 0.02), size=8).astype(float)
        inc = dd.dec._build_page_incidence(pages)
        expected = [dd.dec._overlap_for_weights(w, *inc) for w in weights]
        np.testing.assert_allclose(dd.PageOverlap(pages)(weights), expected, atol=1e-12)

    def test_missing_pieces_never_accept(self):
        good = make(gain=0.005)
        self.assertEqual(judge(good, problems=["missing_readn_report"])["verdict"], "DIAGNOSTIC-PASS")
        with self.assertRaises(ValueError):
            judge(good[:1])
        good[0].cand["startn40"][3] = np.nan
        with self.assertRaises(ValueError):
            judge(good)

    def test_readn_guard(self):
        engines = {"base": {"settings": "s", "ranker": "off"}, "cand": {"settings": "s", "ranker": "ff"}}
        arm = {"seedWeighting": "equal", "split": "confirm", "limit": 40, "pageSize": 20}
        report = {
            "base": "a", "cand": "b", "primary": "readn", "missing_guards": [], "diagnostic": False,
            "pages": {"completed": {r: {**arm, "engine": e} for r, e in engines.items()}},
            "pooled": {"primary_delta": 0.0, "primary_ci95": [-0.0008, 0.0008]},
            "gates": [
                {"name": "pooled:readn(Path A)", "kind": "primary", "passed": False},
                {"name": "completed:passed", "kind": "guard", "passed": True},
                {"name": "completed:readn:niche", "kind": "guard", "passed": False},
            ],
        }

        def ask(rep=report, cand="b", engines=engines, split="confirm"):
            return dd.readn_gate(rep, "a", cand, engines, split)

        gate, problems = ask()
        self.assertTrue(gate["passed"])
        self.assertEqual(problems, [])
        self.assertEqual(len(ask(cand="c")[1]), 1)
        self.assertEqual(ask(None)[1], ["missing_readn_report"])

        # The same names over another engine, other readers, other weights or a diagnostic run.
        other = {**engines, "cand": {**engines["cand"], "settings": "commonweight=0.3"}}
        self.assertEqual(ask(engines=other)[1], ["readn_report_engine(completed:cand: settings)"])
        self.assertEqual(ask(split="dev")[1], [
            "readn_report_split(completed:base: confirm, needs dev)", "readn_report_split(completed:cand: confirm, needs dev)",
        ])
        self.assertEqual(ask({**report, "diagnostic": True})[1], ["readn_report_is_diagnostic"])
        for key, bad in {"seedWeighting": "score", "limit": 20, "engine": None}.items():
            with self.subTest(key):
                pages = {"completed": {**report["pages"]["completed"]}}
                pages["completed"]["cand"] = {**pages["completed"]["cand"], key: bad}
                self.assertEqual(len(ask({**report, "pages": pages})[1]), 1)
        self.assertEqual(len(ask({**report, "pages": {}})[1]), 8)

        # Two arms that differ only in seed weights have the same equal-weight pages.
        same = {"base": engines["base"], "cand": dict(engines["base"])}
        gate, problems = ask(None, engines=same)
        self.assertTrue(gate["passed"])
        self.assertEqual(problems, [])
        self.assertFalse(ask(None, engines={"base": None, "cand": None})[0]["passed"])

        report["pooled"]["primary_ci95"] = [-0.0011, 0.0008]
        self.assertFalse(ask()[0]["passed"])
        report["pooled"]["primary_ci95"] = [0.001, 0.002]
        report["gates"][1]["passed"] = False
        self.assertFalse(ask()[0]["passed"])

    def test_another_ranker_must_also_win_on_released_titles(self):
        def verdict(released):
            return dd.evaluate(make(gain=0.008, noise=0.035), "confirm", dict(GOOD_READN), reps=2000, released=released)

        self.assertEqual(verdict(make(gain=0.005, noise=0.035))["verdict"], "ACCEPT")
        rep = verdict(make(gain=0.0005, noise=0.035))
        self.assertEqual((rep["verdict"], failed(rep)), ("REJECT", {"startN@40, released titles only"}))
        self.assertIn("released titles only", dd.format_report(rep | {"base": "a", "cand": "b"}))
        rep = dd.evaluate(make(gain=0.008), "confirm", dict(GOOD_READN), [dd.MISSING_RELEASED], reps=2000)
        self.assertEqual((rep["verdict"], failed(rep)), ("DIAGNOSTIC-FAIL", {"startN@40, released titles only"}))
        slices = make(gain=0.005)
        slices[0].problems.append("global:cand:empty_pages")
        self.assertEqual(verdict(slices)["problems"], ["released:global:cand:empty_pages"])

    def test_a_ranker_is_not_graded_on_the_readers_it_was_trained_on(self):
        def ask(base, cand, split="confirm", dropped=()):
            engines = {"base": {"ranker": "a", "rankerCohorts": base}, "cand": {"ranker": "b", "rankerCohorts": cand}}
            return dd.training_reader_problems(engines, {"droppedCohorts": list(dropped)}, split)

        self.assertEqual(ask("", ""), [])
        self.assertEqual(ask("", "g,r", dropped="gr"), [])
        for dropped in ((), "g"):
            self.assertEqual(ask("", "g,r", dropped=dropped), ["readn_report_keeps_training_readers"])
        self.assertEqual(ask("g", "", dropped=()), ["readn_report_keeps_training_readers"])
        self.assertEqual(ask("", "g", split="dev", dropped="g"), ["ranker_trained_on_dev_readers"])
        self.assertEqual(ask("", None), ["ranker_training_not_recorded"])
        same = {"ranker": "a", "rankerCohorts": "g"}
        self.assertEqual(dd.training_reader_problems({"base": same, "cand": same}, None, "dev"), [])

    def test_released_pages_must_come_from_the_same_cohorts_and_engines(self):
        with tempfile.TemporaryDirectory() as tmp:
            for name in ("global", "reader80"):
                (Path(tmp) / name).mkdir()
                (Path(tmp) / f"{name}.json").write_text(json.dumps({"requestsJsonlSha256": name}), encoding="utf-8")
                (Path(tmp) / name / "cohort.json").write_text(json.dumps({"releasedFrom": name, "readers": [
                    {"t_cut": "2025-01-01", "max_publish_date": "2024-12-31"}]}), encoding="utf-8")
            a = mock.Mock(released=Path(tmp), global_cohort=Path(tmp) / "global.json",
                          reader80_cohort=Path(tmp) / "reader80.json", base="a", cand="b")
            about = {v: {"engine": {"ranker": v}, "seedWeighting": dd.APP_WEIGHTS} for v in "ab"}
            full = {"global": about, "reader80": about}
            with mock.patch.object(dd, "load_slice", return_value=("slice", about)):
                self.assertEqual(dd.load_released(a, None, full), (["slice", "slice"], full))
                other = {**full, "reader80": {**about, "b": {**about["b"], "engine": {"ranker": "c"}}}}
                with self.assertRaises(dd.et.GradeError):
                    dd.load_released(a, None, other)
                a.reader80_cohort = a.global_cohort
                with self.assertRaises(dd.et.GradeError):
                    dd.load_released(a, None, full)

                # The full cohort relabelled as the released one.
                a.reader80_cohort = Path(tmp) / "reader80.json"
                for row in ({"t_cut": "2025-01-01"}, {"t_cut": "2025-01-01", "max_publish_date": "2025-12-31"}):
                    (Path(tmp) / "reader80" / "cohort.json").write_text(
                        json.dumps({"releasedFrom": "reader80", "readers": [row]}), encoding="utf-8")
                    with self.assertRaises(dd.et.GradeError):
                        dd.load_released(a, None, full)

    def test_a_weighting_change_is_allowed_for_the_candidate_only(self):
        reader = next(u for u in range(1, 99) if up.dated_split(u) == "dev")
        cohort = {
            "mode": "global", "filters": {"min_targets": 1}, "datedSplitSpec": up.DATED_DEV_SPEC,
            "readers": [{"user_id": reader, "single_day_share": 0.1, "outcome_a": [9], "seeds": [1]}],
        }

        def problems(base_weights, cand_weights, weighting_change):
            about = lambda w: {"appParity": True, "seedWeighting": w, "engine": {"ranker": "r"}}  # noqa: E731
            loaded = {"base": ([[5]], about(base_weights)), "cand": ([[6]], about(cand_weights))}
            graded = {"future_leaks": 0, "owned_leaks": 0, "impossible_targets": 0,
                      "columns": {m: [0.1] for m in dd.METRICS}}
            cat = mock.Mock(awareness={1: 0.2})
            with mock.patch.object(dd.et, "load_graded_pages", return_value=(cohort, None, loaded)), \
                    mock.patch.object(dd.et, "evaluate_variant_on_subset", return_value=graded):
                part, _ = dd.load_slice("global", "", "", "base", "cand", cat, "dev", weighting_change)
            return part.problems

        decay = "decay:halflife=180,floor=0"
        self.assertEqual(problems(dd.APP_WEIGHTS, decay, True), [])
        self.assertEqual(problems(dd.APP_WEIGHTS, decay, False), [f"global:cand:not_app_weighted({decay})"])
        for base in (decay, dd.APP_WEIGHTS + ",undated:share=0.5,older=0,weight=1"):
            self.assertEqual(problems(base, decay, True), [f"global:base:not_app_weighted({base})"])

    def test_split_is_fixed(self):
        # These readers must never change sides: a moved reader has been tuned on.
        self.assertEqual(up.DATED_DEV_SPEC, "maki-dated-split-v1:3333")
        dev = [u for u in range(1, 31) if up.dated_split(u) == "dev"]
        self.assertEqual(dev, [4, 8, 12, 16, 21, 25, 28, 29])
        share = sum(up.dated_split(u) == "dev" for u in range(20_000)) / 20_000
        self.assertAlmostEqual(share, 1 / 3, delta=0.015)

    def test_looks_are_counted(self):
        rep = judge(make(gain=0.005))

        def look(log, pages, released=None):
            about = {v: {"picksTsvSha256": v + pages, "seedWeighting": "equal", "engine": {"ranker": "off"}} for v in "ab"}
            again = {"global": {v: {"picksTsvSha256": v + released} for v in "ab"}} if released else None
            return dd.log_look(log, rep | {"base": "a", "cand": "b", "provenance": {"global": about}, "releasedProvenance": again})

        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "looks" / "confirm.jsonl"
            self.assertEqual(look(log, "1"), "look 1")
            dd.et.append_look(log, {"tool": "eval-temporal.py grade", "pages": {}})
            self.assertIn("repeat of look 1", look(log, "1"))
            self.assertIn("2 earlier with other pages", look(log, "2"))
            self.assertIn("3 earlier with other pages", look(log, "1", released="1"))
            self.assertIn("repeat of look 5", look(log, "1", released="1"))
            self.assertNotIn("repeat", look(log, "1", released="2"))
            self.assertEqual(json.loads(log.read_text(encoding="utf-8").splitlines()[0])["verdict"], "ACCEPT")

    def test_the_look_is_logged_before_the_result_is_shown(self):
        about = {v: {"picksTsvSha256": v, "seedWeighting": dd.APP_WEIGHTS, "engine": {"settings": v}} for v in "ab"}
        original = dd.et.Catalogue, dd.load_slice
        dd.et.Catalogue = lambda *_: None
        dd.load_slice = lambda name, *_: (next(s for s in make(gain=0.005) if s.name == name), about)
        try:
            with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()) as shown:
                paths = [f"--{c}-{k}=x" for c in ("global", "reader80") for k in ("cohort", "picks")]
                args = ["--base=a", "--cand=b", "--split=confirm", "--index-meta=x", "--dump=x", "--listed=x", *paths]
                with self.assertRaises(OSError):
                    dd.main([*args, f"--looks={tmp}"])
                self.assertEqual(shown.getvalue(), "")
                self.assertEqual(dd.main([*args, f"--looks={tmp}/looks.jsonl"]), 1)
                self.assertIn("DIAGNOSTIC-FAIL", shown.getvalue())
                self.assertIn("missing_released_pages", shown.getvalue())
                self.assertIn("confirm look 1", shown.getvalue())
        finally:
            dd.et.Catalogue, dd.load_slice = original


if __name__ == "__main__":
    unittest.main()
