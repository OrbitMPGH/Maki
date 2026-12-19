"""Wave 0 Step 4: Tests of the ruler (eval-decision.py)."""
from __future__ import annotations

import json
import tempfile
from pathlib import Path

import numpy as np

from dist_common import load_script

dec = load_script("eval-decision.py", "eval_decision")


def _assert_raises_val(fn, expected_tok: str, label: str = "") -> None:
    try:
        fn()
    except ValueError as ex:
        assert expected_tok in str(ex), f"{label}: expected '{expected_tok}' in {ex}"
    else:
        raise AssertionError(f"{label or expected_tok} must raise ValueError")


def _make_synthetic_slices(
    n: int = 1200, seed: int = 101, primary_shift: float = 0.0, passed_shift: float = 0.0,
    niche_shift: float = 0.0, overlap_hub_extra: int = 0, breadth_shift: float = 0.0,
    noise_sd: float = 0.015, shared_clusters: bool = True,
):
    rng = np.random.default_rng(seed)
    clusters = [f"c{i}" for i in range(n)]
    shared_reader_noise = rng.normal(0.0, noise_sd * 0.7, size=n)

    def make_one(name: str, cluster_prefix: str, offset: int):
        keys = list(range(offset, offset + n))
        cl = clusters if shared_clusters else [f"{cluster_prefix}{i}" for i in range(n)]
        seed_hh = rng.uniform(0.0, 0.5, size=n)
        niche_mask = np.zeros(n, dtype=bool)
        niche_mask[np.argsort(seed_hh)[: n // 3]] = True
        base_readn = rng.uniform(0.15, 0.35, size=n)
        ind_noise = rng.normal(0.0, noise_sd * 0.7, size=n)
        cand_readn = base_readn + primary_shift + shared_reader_noise + ind_noise + np.where(niche_mask, niche_shift, 0.0)
        base_passed = rng.uniform(0.02, 0.12, size=n)
        cand_passed = base_passed + passed_shift + (rng.normal(0.0, 0.008, size=n) if noise_sd > 0 else 0.0)
        ov_col = np.full(n, 0.010, dtype=np.float64)
        base_pages = [[10000 + (i * 13 + j * 97) % 1500 for j in range(20)] for i in range(n)]
        cand_pages = [
            (list(range(1, 1 + overlap_hub_extra)) + bp[overlap_hub_extra:]) if (overlap_hub_extra > 0 and i % 2 == 0) else list(bp)
            for i, bp in enumerate(base_pages)
        ]
        base_lost = rng.uniform(0.10, 0.30, size=n)
        cand_lost = base_lost + breadth_shift + (rng.normal(0.0, 0.01, size=n) if noise_sd > 0 else 0.0)
        return dec.SliceData(
            name=name, keys=keys, clusters=cl, seed_household=seed_hh, meta={},
            base_metrics={"readn": base_readn, "passed": base_passed, "overlap": ov_col.copy()},
            cand_metrics={"readn": cand_readn, "passed": cand_passed, "overlap": ov_col.copy()},
            base_pages=base_pages, cand_pages=cand_pages, base_lost_next=base_lost, cand_lost_next=cand_lost,
            shelf_status=name.upper(), reserve_spec="maki-reserve-v2:1500", app_parity=True,
        )

    return [make_one("completed", "comp_", 100000), make_one("current", "curr_", 200000)]


def test_identity():
    sl = _make_synthetic_slices(n=600, noise_sd=0.0)
    rep_a = dec.evaluate(sl, primary="readn", path="A", reps=2000, seed=1)
    assert rep_a["pooled"]["primary_delta"] == 0.0 and rep_a["pooled"]["passed_delta"] == 0.0
    assert not rep_a["accepted"], "Identity must NOT be promoted on Path A"
    rep_b = dec.evaluate(sl, primary="readn", path="B", reps=2000, seed=1, goal="identity non-inferiority check")
    assert rep_b["accepted"], f"Identity must pass non-inferiority Path B: {rep_b['gates']}"


def test_planted_regressions_must_fail():
    for seed, kw, expected_gate, label in (
        (2, {"n": 600, "primary_shift": 0.003, "overlap_hub_extra": 2, "noise_sd": 0.005}, "overlap", "stale page-share overlap"),
        (3, {"n": 600, "primary_shift": 0.004, "passed_shift": 0.0080, "noise_sd": 0.005}, "passed", "fame-heavy"),
        (5, {"n": 1200, "primary_shift": 0.0025, "niche_shift": -0.0065, "noise_sd": 0.005}, "niche", "niche-third"),
        (6, {"n": 600, "primary_shift": 0.003, "breadth_shift": 0.012, "noise_sd": 0.005}, "lost_next", "minority-taste breadth"),
    ):
        rep = dec.evaluate(_make_synthetic_slices(**kw), primary="readn", path="A", reps=2000, seed=seed)
        assert not rep["accepted"], f"Planted {label} regression must FAIL"
        failed = [g["name"] for g in rep["gates"] if not g["passed"]]
        assert any(expected_gate in name for name in failed), f"expected {expected_gate} guard failure, got {failed}"
    sl_swap = _make_synthetic_slices(n=600, primary_shift=-0.005, noise_sd=0.005)
    assert not dec.evaluate(sl_swap, primary="readn", path="A", reps=2000, seed=4)["accepted"]
    assert not dec.evaluate(sl_swap, primary="readn", path="B", reps=2000, seed=4, goal="regression check")["accepted"]


def test_planted_gain_must_pass():
    rep = dec.evaluate(_make_synthetic_slices(n=1200, primary_shift=0.0030, passed_shift=-0.0005, noise_sd=0.010), primary="readn", path="A", reps=2000, seed=7)
    assert rep["accepted"], f"Planted clean +0.0030 gain must PASS Path A: {rep['gates']}"


def test_neutral_false_promotion_rate():
    trials = 40
    promoted = sum(
        dec.evaluate(_make_synthetic_slices(n=600, seed=500 + t, primary_shift=0.0, noise_sd=0.020), primary="readn", path="A", reps=2000, seed=900 + t)["accepted"]
        for t in range(trials)
    )
    assert promoted <= 2, f"Neutral false-promotion rate too high: {promoted}/{trials}"


def test_cluster_bootstrap_widens_correlated_se():
    ci_s = dec.evaluate(_make_synthetic_slices(n=800, seed=77, primary_shift=0.002, noise_sd=0.025, shared_clusters=True), primary="readn", path="A", reps=2000, seed=88)["pooled"]["primary_ci95"]
    ci_i = dec.evaluate(_make_synthetic_slices(n=800, seed=77, primary_shift=0.002, noise_sd=0.025, shared_clusters=False), primary="readn", path="A", reps=2000, seed=88)["pooled"]["primary_ci95"]
    w_s, w_i = ci_s[1] - ci_s[0], ci_i[1] - ci_i[0]
    assert w_s > w_i * 1.10, f"expected cluster CI ({w_s:.5f}) > independent CI ({w_i:.5f})"


def test_incomplete_guards_refused_unless_diagnostic():
    sl_ok = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    _assert_raises_val(lambda: dec.evaluate([sl_ok[0]], primary="readn", path="A", reps=2000, seed=1), "requires_both_statuses", "single_slice")

    sl_no_pages = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    sl_no_pages[0].base_pages = None
    _assert_raises_val(lambda: dec.evaluate(sl_no_pages, primary="readn", path="A", reps=2000, seed=1), "missing_raw_pages", "missing_raw_pages")
    diag = dec.evaluate(sl_no_pages, primary="readn", path="A", reps=200, seed=1, allow_incomplete=True)
    assert not diag["accepted"] and diag["diagnostic"] is True and diag["verdict"].startswith("DIAGNOSTIC-")

    kw_a, kw_b = {"n": 400, "seed": 31, "primary_shift": 0.003, "noise_sd": 0.005}, {"n": 200, "seed": 33, "noise_sd": 0.0}
    for label, mutator, tok, extra_kw in (
        ("missing_lost_next", lambda s: setattr(s[1], "cand_lost_next", None), "missing_lost_next", kw_a),
        ("legacy_unreserved", lambda s: setattr(s[0], "legacy_unreserved", True), "legacy_unreserved_artifacts", kw_a),
        ("missing_status", lambda s: setattr(s[0], "shelf_status", None), "missing_shelf_status", kw_b),
        ("missing_reserve", lambda s: setattr(s[0], "reserve_spec", None), "reserve_not_excluded", kw_b),
        ("empty_pages", lambda s: setattr(s[0], "base_pages", [[] for _ in s[0].keys]), "empty_or_mismatched_raw_pages", kw_b),
        ("common_unchecked", lambda s: setattr(s[1], "common_unchecked", True), "common_unchecked", kw_b),
        ("dup_keys", lambda s: s[0].keys.__setitem__(1, s[0].keys[0]), "duplicate_or_empty_keys", kw_b),
        ("nan_metric", lambda s: s[0].cand_metrics["readn"].__setitem__(0, float("nan")), "incomplete_primary_coverage", kw_b),
    ):
        sl_bad = _make_synthetic_slices(**extra_kw)
        mutator(sl_bad)
        pkw = {"path": "A"} if extra_kw is kw_a else {"path": "B", "goal": "check"}
        _assert_raises_val(lambda sl=sl_bad, kw=pkw: dec.evaluate(sl, primary="readn", reps=2000, seed=1, **kw), tok, label)

    for label, kwargs, tok in (
        ("loosened_min_gain", {"min_gain": 0.0, "reps": 2000}, "non_default_min_gain"),
        ("low_reps", {"reps": 100}, "low_bootstrap_reps"),
        ("path_b_no_goal", {"path": "B", "reps": 2000, "goal": None}, "path_b_missing_declared_goal"),
    ):
        _assert_raises_val(lambda kw=kwargs: dec.evaluate(sl_ok, primary="readn", seed=1, **kw), tok, label)


def test_loader_rejects_mixed_runs_cutoffs_and_reordered_picks():
    wj = lambda p, obj: p.write_text(json.dumps(obj), encoding="utf-8")
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        edir, pdir, dump = root / "eval", root / "picks", root / "dump.db"
        edir.mkdir()
        pdir.mkdir()
        dump.write_bytes(b"")
        dig = {"digest": "abc123", "shelfStatus": "COMPLETED", "reserveSpec": "maki-reserve-v2:1500", "appParity": True, "limit": 40, "pageSize": 20}
        sc = {"requestDigest": "abc123", "reserveSpec": "maki-reserve-v2:1500", "shelfStatus": "COMPLETED", "appParity": True, "limit": 40, "pageSize": 20}
        wj(edir / "next-readers.requests.json", dig)
        (edir / "next-readers.tsv").write_text("key\tseeds\tpos\tplan\tseed_household\tmed\treader_cluster\n10\t5\t2\t1\t0.1\t0.05\tc1\n20\t5\t2\t1\t0.2\t0.05\tc2\n", encoding="utf-8")
        for v in ("base", "cand"):
            wj(edir / f"rr-{v}-next.requests.json", {**dig, "runId": f"run-{v}"})
            for m in ("readn", "passed", "overlap"):
                (edir / f"rr-{v}-next-{m}.csv").write_text("10,0.2\n20,0.2\n", encoding="utf-8")
            (pdir / f"picks-{v}-library.tsv").write_text("0;1,2;3;4\n1;2,3;4;5\n", encoding="utf-8")
            wj(pdir / f"picks-{v}-library.json", {**sc, "runId": f"run-{v}"})

        load = lambda: dec.load_slice("completed", edir, "base", "cand", "readn", pdir, dump)
        wj(pdir / "picks-cand-library.json", {**sc, "runId": "stale-run"})
        _assert_raises_val(load, "runId mismatch", "stale_runId")
        wj(pdir / "picks-cand-library.json", {**sc, "runId": "run-cand"})
        (pdir / "picks-cand-library.tsv").write_text("1;2,3;4;5\n0;1,2;3;4\n", encoding="utf-8")
        _assert_raises_val(load, "row positions", "reordered_picks")
        wj(edir / "next-readers.requests.json", {**dig, "limit": 20})
        for v in ("base", "cand"):
            wj(edir / f"rr-{v}-next.requests.json", {**dig, "limit": 20, "runId": f"run-{v}"})
        _assert_raises_val(load, "limit=40", "wrong_cutoff")


def main():
    for fn in (
        test_identity, test_planted_regressions_must_fail, test_planted_gain_must_pass,
        test_neutral_false_promotion_rate, test_cluster_bootstrap_widens_correlated_se,
        test_incomplete_guards_refused_unless_diagnostic, test_loader_rejects_mixed_runs_cutoffs_and_reordered_picks,
    ):
        fn()
    print("OK: all Wave 0 ruler tests passed (identity, 5 planted regressions, planted gain, false-promotion <=2.5%, cluster bootstrap, fail-closed completeness, run/cutoff binding)")


if __name__ == "__main__":
    main()
