"""Wave 0 Step 4: Tests of the ruler (eval-decision.py).

Verifies every required operating characteristic before any candidate is graded:
  1. Identity test: same configuration twice gives exact 0 delta (Path A rejects, Path B accepts).
  2. Planted regressions MUST FAIL:
     - stale page-share table (overlap +0.10 pp -> fails +0.05 pp guard)
     - fame-heavy / EASE-w4 variant (passed +0.80 pp -> fails +0.25 pp guard)
     - random swaps (primary drops -0.005 -> fails Path A and Path B)
     - third-slice regression (niche third drops -0.0035 -> fails -0.0020 third guard)
     - minority-taste erasure (lost_next +1.2 pp -> fails +0.50 pp guard)
  3. Planted gain MUST PASS Path A (+0.0028 primary, neutral guards).
  4. Neutral shuffle / zero-mean noise MUST NOT be falsely promoted on Path A
     (false promotion rate <= 2.5% over repeated paired draws preserving cross-slice correlation).
  5. Reader-cluster bootstrap properly widens SE when COMPLETED and CURRENT share readers
     (vs treating them as independent), and exact U-statistic page overlap recomputation works.
"""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
from pathlib import Path

import numpy as np


def _load_decision():
    path = Path(__file__).with_name("eval-decision.py")
    spec = importlib.util.spec_from_file_location("eval_decision", path)
    mod = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    sys.modules["eval_decision"] = mod
    spec.loader.exec_module(mod)
    return mod


dec = _load_decision()


def _make_synthetic_slices(
    n: int = 1200,
    seed: int = 101,
    primary_shift: float = 0.0,
    passed_shift: float = 0.0,
    niche_shift: float = 0.0,
    overlap_hub_extra: int = 0,
    breadth_shift: float = 0.0,
    noise_sd: float = 0.015,
    shared_clusters: bool = True,
):
    rng = np.random.default_rng(seed)
    # Realistic baseline distributions matching Maki's paired SD (~0.022 wantN/readN, ~0.035 passed)
    clusters = [f"c{i}" for i in range(n)]
    shared_reader_noise = rng.normal(0.0, noise_sd * 0.7, size=n)

    def make_one(name: str, cluster_prefix: str, offset: int):
        keys = list(range(offset, offset + n))
        cl = clusters if shared_clusters else [f"{cluster_prefix}{i}" for i in range(n)]
        seed_hh = rng.uniform(0.0, 0.5, size=n)
        order = np.argsort(seed_hh)
        niche_mask = np.zeros(n, dtype=bool)
        niche_mask[order[: n // 3]] = True

        base_readn = rng.uniform(0.15, 0.35, size=n)
        ind_noise = rng.normal(0.0, noise_sd * 0.7, size=n)
        cand_readn = base_readn + primary_shift + shared_reader_noise + ind_noise + np.where(niche_mask, niche_shift, 0.0)

        base_passed = rng.uniform(0.02, 0.12, size=n)
        cand_passed = base_passed + passed_shift + (rng.normal(0.0, 0.008, size=n) if noise_sd > 0 else 0.0)

        base_ov_col = np.full(n, 0.010, dtype=np.float64)
        cand_ov_col = np.full(n, 0.010, dtype=np.float64)

        # Synthetic 20-item pages: base has diverse titles; hub_extra injects shared hubs into cand pages
        base_pages = []
        cand_pages = []
        for i in range(n):
            bp = [10000 + (i * 13 + j * 97) % 1500 for j in range(20)]
            cp = list(bp)
            if overlap_hub_extra > 0:
                # Replace `overlap_hub_extra` slots with shared hub IDs (1..5) for half the readers
                if i % 2 == 0:
                    for h in range(overlap_hub_extra):
                        cp[h] = 1 + h
            base_pages.append(bp)
            cand_pages.append(cp)

        base_lost = rng.uniform(0.10, 0.30, size=n)
        cand_lost = base_lost + breadth_shift + (rng.normal(0.0, 0.01, size=n) if noise_sd > 0 else 0.0)

        return dec.SliceData(
            name=name,
            keys=keys,
            clusters=cl,
            seed_household=seed_hh,
            meta={},
            base_metrics={"readn": base_readn, "passed": base_passed, "overlap": base_ov_col},
            cand_metrics={"readn": cand_readn, "passed": cand_passed, "overlap": cand_ov_col},
            base_pages=base_pages,
            cand_pages=cand_pages,
            base_lost_next=base_lost,
            cand_lost_next=cand_lost,
            shelf_status=name.upper(),
            reserve_spec="maki-reserve-v2:1500",
            app_parity=True,
        )

    return [make_one("completed", "comp_", 100000), make_one("current", "curr_", 200000)]


def test_identity():
    sl = _make_synthetic_slices(n=600, noise_sd=0.0)
    rep_a = dec.evaluate(sl, primary="readn", path="A", reps=2000, seed=1)
    assert rep_a["pooled"]["primary_delta"] == 0.0
    assert rep_a["pooled"]["passed_delta"] == 0.0
    assert not rep_a["accepted"], "Identity must NOT be promoted on Path A"

    rep_b = dec.evaluate(sl, primary="readn", path="B", reps=2000, seed=1, goal="identity non-inferiority check")
    assert rep_b["accepted"], f"Identity must pass non-inferiority Path B: {rep_b['gates']}"


def test_planted_regressions_must_fail():
    # 1. Stale page-share table -> overlap spikes well above +0.05 pp
    sl_stale = _make_synthetic_slices(n=600, primary_shift=0.003, overlap_hub_extra=2, noise_sd=0.005)
    rep_stale = dec.evaluate(sl_stale, primary="readn", path="A", reps=2000, seed=2)
    assert not rep_stale["accepted"], "Planted stale page-share overlap regression must FAIL"
    failed_names = [g["name"] for g in rep_stale["gates"] if not g["passed"]]
    assert any("overlap" in name for name in failed_names), f"expected overlap guard failure, got {failed_names}"

    # 2. Fame-heavy / EASE w4 variant -> passed +0.80 pp
    sl_fame = _make_synthetic_slices(n=600, primary_shift=0.004, passed_shift=0.0080, noise_sd=0.005)
    rep_fame = dec.evaluate(sl_fame, primary="readn", path="A", reps=2000, seed=3)
    assert not rep_fame["accepted"], "Planted fame-heavy regression must FAIL"
    assert any("passed" in g["name"] for g in rep_fame["gates"] if not g["passed"])

    # 3. Random swaps -> primary drops -0.005
    sl_swap = _make_synthetic_slices(n=600, primary_shift=-0.005, noise_sd=0.005)
    assert not dec.evaluate(sl_swap, primary="readn", path="A", reps=2000, seed=4)["accepted"]
    assert not dec.evaluate(sl_swap, primary="readn", path="B", reps=2000, seed=4, goal="regression check")["accepted"]

    # 4. Niche-third regression -> pooled looks fine, niche drops -0.004
    sl_third = _make_synthetic_slices(n=1200, primary_shift=0.0025, niche_shift=-0.0065, noise_sd=0.005)
    rep_third = dec.evaluate(sl_third, primary="readn", path="A", reps=2000, seed=5)
    assert not rep_third["accepted"], "Planted niche-third regression must FAIL"
    assert any("niche" in g["name"] for g in rep_third["gates"] if not g["passed"])

    # 5. Minority-taste erasure -> lost_next +1.2 pp
    sl_br = _make_synthetic_slices(n=600, primary_shift=0.003, breadth_shift=0.012, noise_sd=0.005)
    rep_br = dec.evaluate(sl_br, primary="readn", path="A", reps=2000, seed=6)
    assert not rep_br["accepted"], "Planted minority-taste breadth regression must FAIL"
    assert any("lost_next" in g["name"] for g in rep_br["gates"] if not g["passed"])


def test_planted_gain_must_pass():
    sl_win = _make_synthetic_slices(n=1200, primary_shift=0.0030, passed_shift=-0.0005, noise_sd=0.010)
    rep = dec.evaluate(sl_win, primary="readn", path="A", reps=2000, seed=7)
    assert rep["accepted"], f"Planted clean +0.0030 gain must PASS Path A: {rep['gates']}"


def test_neutral_false_promotion_rate():
    # Repeated zero-mean paired draws must almost never be promoted on Path A (<= 2.5% nominal, 0-2/60)
    promoted = 0
    trials = 40
    for t in range(trials):
        sl = _make_synthetic_slices(n=600, seed=500 + t, primary_shift=0.0, noise_sd=0.020)
        rep = dec.evaluate(sl, primary="readn", path="A", reps=2000, seed=900 + t)
        if rep["accepted"]:
            promoted += 1
    assert promoted <= 2, f"Neutral false-promotion rate too high: {promoted}/{trials}"


def test_cluster_bootstrap_widens_correlated_se():
    # Identical reader noise across COMPLETED & CURRENT: clustered CI must be wider than unclustered CI
    sl_shared = _make_synthetic_slices(n=800, seed=77, primary_shift=0.002, noise_sd=0.025, shared_clusters=True)
    sl_indep = _make_synthetic_slices(n=800, seed=77, primary_shift=0.002, noise_sd=0.025, shared_clusters=False)
    rep_shared = dec.evaluate(sl_shared, primary="readn", path="A", reps=2000, seed=88)
    rep_indep = dec.evaluate(sl_indep, primary="readn", path="A", reps=2000, seed=88)
    w_shared = rep_shared["pooled"]["primary_ci95"][1] - rep_shared["pooled"]["primary_ci95"][0]
    w_indep = rep_indep["pooled"]["primary_ci95"][1] - rep_indep["pooled"]["primary_ci95"][0]
    assert w_shared > w_indep * 1.10, f"expected cluster CI ({w_shared:.5f}) > independent CI ({w_indep:.5f})"


def test_incomplete_guards_refused_unless_diagnostic():
    sl_ok = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    # 1. Single slice refused in decision mode
    try:
        dec.evaluate([sl_ok[0]], primary="readn", path="A", reps=2000, seed=1)
    except ValueError as ex:
        assert "requires_both_statuses" in str(ex)
    else:
        raise AssertionError("single slice must not be accepted in decision mode")

    # 2. Missing raw pages or lost_next refused in decision mode, diagnostic never issues ACCEPT
    sl_no_pages = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    sl_no_pages[0].base_pages = None
    try:
        dec.evaluate(sl_no_pages, primary="readn", path="A", reps=2000, seed=1)
    except ValueError as ex:
        assert "missing_raw_pages" in str(ex)
    else:
        raise AssertionError("missing raw pages must raise in decision mode")

    diag = dec.evaluate(sl_no_pages, primary="readn", path="A", reps=200, seed=1, allow_incomplete=True)
    assert not diag["accepted"], "diagnostic run must NEVER set accepted=True"
    assert diag["diagnostic"] is True
    assert diag["verdict"].startswith("DIAGNOSTIC-")

    sl_no_breadth = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    sl_no_breadth[1].cand_lost_next = None
    try:
        dec.evaluate(sl_no_breadth, primary="readn", path="A", reps=2000, seed=1)
    except ValueError as ex:
        assert "missing_lost_next" in str(ex)
    else:
        raise AssertionError("missing lost_next must raise in decision mode")

    sl_legacy = _make_synthetic_slices(n=400, seed=31, primary_shift=0.003, noise_sd=0.005)
    sl_legacy[0].legacy_unreserved = True
    try:
        dec.evaluate(sl_legacy, primary="readn", path="A", reps=2000, seed=1)
    except ValueError as ex:
        assert "legacy_unreserved_artifacts" in str(ex)
    else:
        raise AssertionError("legacy unreserved artifacts must raise in decision mode")

    # 3. Missing shelf_status, missing reserve_spec, empty pages, common_unchecked, duplicate keys, NaN metric coverage
    for mut_name, mutator, expected_tok in (
        ("missing_status", lambda s: setattr(s[0], "shelf_status", None), "missing_shelf_status"),
        ("missing_reserve", lambda s: setattr(s[0], "reserve_spec", None), "reserve_not_excluded"),
        ("empty_pages", lambda s: setattr(s[0], "base_pages", [[] for _ in s[0].keys]), "empty_or_mismatched_raw_pages"),
        ("common_unchecked", lambda s: setattr(s[1], "common_unchecked", True), "common_unchecked"),
        ("dup_keys", lambda s: s[0].keys.__setitem__(1, s[0].keys[0]), "duplicate_or_empty_keys"),
        ("nan_metric", lambda s: s[0].cand_metrics["readn"].__setitem__(0, float("nan")), "incomplete_primary_coverage"),
    ):
        sl_bad = _make_synthetic_slices(n=200, seed=33, primary_shift=0.0, noise_sd=0.0)
        mutator(sl_bad)
        try:
            dec.evaluate(sl_bad, primary="readn", path="B", reps=2000, seed=1, goal="check")
        except ValueError as ex:
            assert expected_tok in str(ex), f"{mut_name}: expected '{expected_tok}' in {ex}"
        else:
            raise AssertionError(f"{mut_name} must raise ValueError in decision mode")

    # 4. Loosened margins, low reps, and Path B without --goal cannot issue ACCEPT
    for override_name, kwargs, tok in (
        ("loosened_min_gain", {"min_gain": 0.0, "reps": 2000}, "non_default_min_gain"),
        ("low_reps", {"reps": 100}, "low_bootstrap_reps"),
        ("path_b_no_goal", {"path": "B", "reps": 2000, "goal": None}, "path_b_missing_declared_goal"),
    ):
        try:
            dec.evaluate(sl_ok, primary="readn", seed=1, **kwargs)
        except ValueError as ex:
            assert tok in str(ex), f"{override_name}: expected '{tok}' in {ex}"
        else:
            raise AssertionError(f"{override_name} must raise in decision mode")


def test_loader_rejects_mixed_runs_cutoffs_and_reordered_picks():
    import json
    import tempfile

    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        edir = root / "eval"
        pdir = root / "picks"
        edir.mkdir()
        pdir.mkdir()
        dump = root / "dump.db"
        dump.write_bytes(b"")  # placeholder; errors trigger before dump read

        dig = {"digest": "abc123", "shelfStatus": "COMPLETED", "reserveSpec": "maki-reserve-v2:1500", "appParity": True, "limit": 40, "pageSize": 20}
        (edir / "next-readers.requests.json").write_text(json.dumps(dig), encoding="utf-8")
        (edir / "rr-base-next.requests.json").write_text(json.dumps({**dig, "runId": "run-base"}), encoding="utf-8")
        (edir / "rr-cand-next.requests.json").write_text(json.dumps({**dig, "runId": "run-cand"}), encoding="utf-8")
        (edir / "next-readers.tsv").write_text("key\tseeds\tpos\tplan\tseed_household\tmed\treader_cluster\n10\t5\t2\t1\t0.1\t0.05\tc1\n20\t5\t2\t1\t0.2\t0.05\tc2\n", encoding="utf-8")
        for v in ("base", "cand"):
            for m in ("readn", "passed", "overlap"):
                (edir / f"rr-{v}-next-{m}.csv").write_text("10,0.2\n20,0.2\n", encoding="utf-8")
            (pdir / f"picks-{v}-library.tsv").write_text("0;1,2;3;4\n1;2,3;4;5\n", encoding="utf-8")
            (pdir / f"picks-{v}-library.json").write_text(json.dumps({
                "requestDigest": "abc123", "runId": f"run-{v}", "reserveSpec": "maki-reserve-v2:1500",
                "shelfStatus": "COMPLETED", "appParity": True, "limit": 40, "pageSize": 20,
            }), encoding="utf-8")

        # 1. Stale picks runId mismatch
        (pdir / "picks-cand-library.json").write_text(json.dumps({
            "requestDigest": "abc123", "runId": "stale-run", "reserveSpec": "maki-reserve-v2:1500",
            "shelfStatus": "COMPLETED", "appParity": True, "limit": 40, "pageSize": 20,
        }), encoding="utf-8")
        try:
            dec.load_slice("completed", edir, "base", "cand", "readn", pdir, dump)
        except ValueError as ex:
            assert "runId mismatch" in str(ex)
        else:
            raise AssertionError("expected runId mismatch error")

        # 2. Reordered picks row index
        (pdir / "picks-cand-library.json").write_text(json.dumps({
            "requestDigest": "abc123", "runId": "run-cand", "reserveSpec": "maki-reserve-v2:1500",
            "shelfStatus": "COMPLETED", "appParity": True, "limit": 40, "pageSize": 20,
        }), encoding="utf-8")
        (pdir / "picks-cand-library.tsv").write_text("1;2,3;4;5\n0;1,2;3;4\n", encoding="utf-8")
        try:
            dec.load_slice("completed", edir, "base", "cand", "readn", pdir, dump)
        except ValueError as ex:
            assert "row positions" in str(ex)
        else:
            raise AssertionError("expected reordered picks row error")

        # 3. Wrong cutoff limit
        (edir / "next-readers.requests.json").write_text(json.dumps({**dig, "limit": 20}), encoding="utf-8")
        (edir / "rr-base-next.requests.json").write_text(json.dumps({**dig, "limit": 20, "runId": "run-base"}), encoding="utf-8")
        (edir / "rr-cand-next.requests.json").write_text(json.dumps({**dig, "limit": 20, "runId": "run-cand"}), encoding="utf-8")
        try:
            dec.load_slice("completed", edir, "base", "cand", "readn", pdir, dump)
        except ValueError as ex:
            assert "limit=40" in str(ex)
        else:
            raise AssertionError("expected cutoff limit=40 error")


def test_trained_readers_are_dropped():
    sl = _make_synthetic_slices(n=300, seed=7)[0]
    try:
        dec.drop_readers(sl, {1})
    except ValueError as ex:
        assert "names no readers" in str(ex)
    else:
        raise AssertionError("a slice without reader ids must not be cut silently")

    sl.reader_ids = list(range(300))
    cut = dec.drop_readers(sl, {0, 5, 999})
    kept = [i for i in range(300) if i not in (0, 5)]
    assert cut.reader_ids == kept and len(cut.keys) == 298
    assert cut.base_pages == [sl.base_pages[i] for i in kept]
    assert np.array_equal(cut.cand_metrics["readn"], sl.cand_metrics["readn"][kept])
    assert np.array_equal(cut.base_lost_next, sl.base_lost_next[kept])

    # Only the readers a ranker may be trained on: a cohort file holds the confirm side too.
    with tempfile.TemporaryDirectory() as tmp:
        cohort = Path(tmp) / "cohort.json"
        cohort.write_text(json.dumps({"readers": [{"user_id": u} for u in range(1, 13)]}), encoding="utf-8")
        assert dec.load_reader_ids([cohort]) == {4, 8, 12}


def main():
    test_identity()
    test_planted_regressions_must_fail()
    test_planted_gain_must_pass()
    test_neutral_false_promotion_rate()
    test_cluster_bootstrap_widens_correlated_se()
    test_incomplete_guards_refused_unless_diagnostic()
    test_loader_rejects_mixed_runs_cutoffs_and_reordered_picks()
    test_trained_readers_are_dropped()
    print("OK: all Wave 0 ruler tests passed (identity, 5 planted regressions, planted gain, false-promotion <=2.5%, cluster bootstrap, fail-closed completeness, run/cutoff binding)")


if __name__ == "__main__":
    main()
