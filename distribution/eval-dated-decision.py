"""The deciding test for whole-shelf ranking changes: what readers started next.

Every page is built from a reader's titles before a date and graded on the titles they started after
it (startN@40, novelty-weighted nDCG, from eval-temporal.py). readN@40, which hides random titles
from any year, stays as an equal-weight guard through its own eval-decision.py report.

  python eval-dated-decision.py --base bc_c05 --cand p50_d3_leg --split confirm
      --global-cohort <cohort.json> --global-picks <dir>
      --reader80-cohort <cohort.json> --reader80-picks <dir>
      --index-meta <tsv> --dump <mangabaka.db> --listed <next-listed.tsv>
      --readn <eval-decision.py --json report> --looks <confirm-looks.jsonl>

The dated readers are split once, by reader (user_partition.dated_split): a third is `dev`, for
choosing and tuning, and the rest is `confirm`, for one look per finished candidate. `dev` never
accepts anything. Every confirm look is logged to --looks, because these readers get reused.

The rule on `confirm`:
  primary   startN@40, the mean of the two cohorts: interval above 0 and gain at least MIN_GAIN.
  direction neither cohort's startN@40 goes down.
  guards    startN@40 on series that share no franchise or creator with the shelf, on series
            released before the cutoff, and per third of readers by how famous their shelf is; famous
            titles the reader passed over; pages shared between readers; the readN@40 report.
  reported  readers with a start in the first ten picks, and startN@10. Too noisy to gate: the
            confirm interval is about 1.5 points either way.

Intervals resample readers, not rows, since most readers are in both cohorts. History and the numbers
behind the margins: distribution/history/v12-dated-ruler.md.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import math
import sys
from dataclasses import dataclass, field
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

DIST = Path(__file__).resolve().parent
sys.path.insert(0, str(DIST))

import user_partition as up  # noqa: E402


def _load(name: str, filename: str):
    if name in sys.modules:
        return sys.modules[name]
    spec = importlib.util.spec_from_file_location(name, DIST / filename)
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


et = _load("eval_temporal", "eval-temporal.py")
dec = _load("eval_decision", "eval-decision.py")

MIN_GAIN = 0.0020
MARGINS = {
    "new_only": -0.0020,
    "older_releases": -0.0020,
    "third": -0.0040,
    # Twice the readN rule's margin: a neutral change is only known to 0.3 points on this many readers.
    # The readN report still holds it to 0.25 on more of them.
    "passed": 0.0050,
    "overlap": 0.0005,
    "readn": -0.0010,
}
REPS = 4000
SEED = 20261222
# The page weights both arms are scored with unless the change under test is the weighting itself.
APP_WEIGHTS = "dates:halflife=240,floor=0.5"

METRICS = ("startn40", "startn_new40", "startn40_pre", "startn40_post", "startn10", "start_hit10", "passed")


@dataclass
class DatedSlice:
    """One cohort's graded readers on one side of the split."""

    name: str
    users: list[int]
    seed_household: np.ndarray
    base: dict[str, np.ndarray]
    cand: dict[str, np.ndarray]
    base_pages: list[list[int]]
    cand_pages: list[list[int]]
    problems: list[str] = field(default_factory=list)


def load_slice(name: str, cohort_path: str, picks_dir: str, base: str, cand: str, cat, split: str) -> tuple[DatedSlice, dict]:
    cohort, _, loaded = et.load_graded_pages(cohort_path, picks_dir, [base, cand], cat)
    if cohort["mode"] != name:
        raise et.GradeError(f"{cohort_path} is the '{cohort['mode']}' cohort, expected '{name}'")
    readers = cohort["readers"]
    min_targets = int(cohort["filters"]["min_targets"])
    rows = [
        i for i, r in enumerate(readers)
        if r["single_day_share"] < 0.50
        and len(r["outcome_a"]) >= min_targets
        and up.dated_split(r["user_id"]) == split
    ]
    if not rows:
        raise et.GradeError(f"no graded readers on the '{split}' side of the '{name}' cohort")

    problems: list[str] = []
    if cohort.get("datedSplitSpec") != up.DATED_DEV_SPEC:
        problems.append(f"{name}:cohort_predates_dated_split")
    columns = {}
    for v in (base, cand):
        pages, sidecar = loaded[v]
        ev = et.evaluate_variant_on_subset(
            readers, pages, rows, cat.index_meta, cat.series_info, cat.awareness, cat.ref_readers,
            household_share=0.10, limit=40, page_size=20, min_targets=min_targets,
        )
        if ev["future_leaks"] or ev["owned_leaks"] or ev["impossible_targets"]:
            raise et.GradeError(f"variant '{v}' shows owned or unpublished titles on '{name}'")
        columns[v] = {m: np.asarray(ev["columns"][m], dtype=np.float64) for m in METRICS}
        if sidecar.get("appParity") is not True:
            problems.append(f"{name}:{v}:not_app_parity")
        if sidecar.get("legacyUnreservedArtifacts"):
            problems.append(f"{name}:{v}:legacy_unreserved_artifacts")
        if any(not pages[i] for i in rows):
            problems.append(f"{name}:{v}:empty_pages")
    if loaded[base][1].get("seedWeighting", "equal") != APP_WEIGHTS:
        problems.append(f"{name}:baseline_not_app_weighted({loaded[base][1].get('seedWeighting', 'equal')})")

    seed_household = np.array([
        sum(1 for s in readers[i]["seeds"] if cat.awareness.get(s, 0.0) >= 0.10) / len(readers[i]["seeds"])
        for i in rows
    ])
    about = {
        v: {k: loaded[v][1].get(k) for k in ("picksTsvSha256", "rankerPayloadSha256", "seedWeighting")}
        for v in (base, cand)
    }
    return DatedSlice(
        name=name,
        users=[readers[i]["user_id"] for i in rows],
        seed_household=seed_household,
        base=columns[base],
        cand=columns[cand],
        base_pages=[loaded[base][0][i][:20] for i in rows],
        cand_pages=[loaded[cand][0][i][:20] for i in rows],
        problems=problems,
    ), about


def readn_gate(report: dict | None, base: str, cand: str, rankers: dict[str, str | None] | None) -> tuple[dict, list[str]]:
    """The equal-weight readN@40 guard: not worse overall, and the page guards of its report hold.

    Its per-third readN gates are left out. Thirds are judged on dated reading here, and a thousand
    readers per shelf kind give each of those an interval wider than its own margin.
    """
    gate = {
        "name": "readN@40 (equal weights)", "kind": "guard", "point": math.nan, "ci95": [math.nan, math.nan],
        "margin": MARGINS["readn"], "direction": "lb>=margin", "passed": False,
    }
    if report is None:
        return gate, ["missing_readn_report"]
    problems = []
    if report.get("missing_guards"):
        problems.append("readn_report_is_diagnostic")
    if report.get("primary") != "readn":
        problems.append(f"readn_report_primary({report.get('primary')})")
    if (report.get("base"), report.get("cand")) != (base, cand):
        problems.append(f"readn_report_names({report.get('base')} vs {report.get('cand')})")
    if rankers is not None and report.get("rankers") != rankers:
        problems.append("readn_report_ranker_mismatch")
    lo, hi = report["pooled"]["primary_ci95"]
    gate["point"], gate["ci95"] = report["pooled"]["primary_delta"], [lo, hi]
    failed = [
        g["name"] for g in report["gates"]
        if g["kind"] == "guard" and ":readn:" not in g["name"] and not g["passed"]
    ]
    gate["failed_guards"] = failed
    gate["passed"] = bool(math.isfinite(lo) and lo >= MARGINS["readn"] and not failed)
    return gate, problems


class PageOverlap:
    """Mean share of a page another reader also gets, for many reader weightings at once.

    The same statistic as eval-decision.py's `_overlap_for_weights`, as one matrix product per batch.
    """

    def __init__(self, pages: list[list[int]]) -> None:
        titles = {t: i for i, t in enumerate(sorted({t for page in pages for t in page}))}
        self.on_page = np.zeros((len(pages), len(titles)))
        for i, page in enumerate(pages):
            self.on_page[i, [titles[t] for t in page]] = 1.0
        self.share = self.on_page / np.maximum(self.on_page.sum(axis=1, keepdims=True), 1.0)

    def __call__(self, weights: np.ndarray) -> np.ndarray:
        total = weights.sum(axis=1)
        met = ((weights @ self.on_page) * (weights @ self.share)).sum(axis=1)
        own = weights @ self.share.sum(axis=1)
        return (met - own) / (total * (total - 1.0))


def evaluate(
    slices: list[DatedSlice],
    split: str,
    readn: dict,
    problems: list[str] | None = None,
    reps: int = REPS,
    seed: int = SEED,
) -> dict:
    if {s.name for s in slices} != {"global", "reader80"} or len(slices) != 2:
        raise ValueError("the rule needs both dated cohorts: global and reader80")
    problems = list(problems or [])
    for s in slices:
        problems += s.problems
        if len(set(s.users)) != len(s.users):
            raise ValueError(f"{s.name}: a reader appears twice")
        if not np.isfinite(s.cand["startn40"] - s.base["startn40"]).all():
            raise ValueError(f"{s.name}: startN@40 is missing for some readers")
    if reps < 2000:
        problems.append(f"low_bootstrap_reps({reps})")

    clusters = {u: i for i, u in enumerate(sorted({u for s in slices for u in s.users}))}
    index = [np.array([clusters[u] for u in s.users]) for s in slices]

    # name -> per slice (difference, rows that count)
    series: dict[str, list[tuple[np.ndarray, np.ndarray]]] = {}
    for m in METRICS:
        series[m] = [(d := s.cand[m] - s.base[m], np.isfinite(d)) for s in slices]
    for third in ("niche", "middle", "mainstream"):
        series[third] = [
            (s.cand["startn40"] - s.base["startn40"], dec._third_masks(s.seed_household)[third]) for s in slices
        ]
    pages = [(PageOverlap(s.cand_pages), PageOverlap(s.base_pages)) for s in slices]

    draws: dict[str, list[np.ndarray]] = {name: [np.empty(reps) for _ in slices] for name in [*series, "overlap"]}
    rng = np.random.default_rng(seed)
    n = len(clusters)
    for start in range(0, reps, 500):
        size = min(500, reps - start)
        weights = rng.multinomial(n, np.full(n, 1.0 / n), size=size).astype(np.float64)
        for k in range(len(slices)):
            w = weights[:, index[k]]
            # One product for every metric: weighted sums over weighted counts of the rows that count.
            counted = np.column_stack([valid for _, valid in (series[name][k] for name in series)]).astype(np.float64)
            summed = np.column_stack([np.where(valid, diff, 0.0) for diff, valid in (series[name][k] for name in series)])
            with np.errstate(invalid="ignore", divide="ignore"):
                means = (w @ summed) / (w @ counted)
            for j, name in enumerate(series):
                draws[name][k][start:start + size] = means[:, j]
            cand_overlap, base_overlap = pages[k]
            draws["overlap"][k][start:start + size] = cand_overlap(w) - base_overlap(w)

    def point(name: str, k: int) -> float:
        if name == "overlap":
            ones = np.ones((1, len(slices[k].users)))
            return float((pages[k][0](ones) - pages[k][1](ones))[0])
        diff, valid = series[name][k]
        return float(diff[valid].mean()) if valid.any() else math.nan

    def interval(sample: np.ndarray) -> list[float]:
        if not np.isfinite(sample).all():
            return [math.nan, math.nan]
        lo, hi = np.percentile(sample, [2.5, 97.5])
        return [float(lo), float(hi)]

    def pooled(name: str) -> tuple[float, list[float]]:
        return (
            float(np.mean([point(name, k) for k in range(len(slices))])),
            interval(np.mean(draws[name], axis=0)),
        )

    gain, gain_ci = pooled("startn40")
    per_cohort = {
        s.name: {
            "readers": len(s.users),
            "base": float(s.base["startn40"].mean()),
            "cand": float(s.cand["startn40"].mean()),
            "point": point("startn40", k),
            "ci95": interval(draws["startn40"][k]),
        }
        for k, s in enumerate(slices)
    }
    # dev is a screen, so it asks for the gain and not for the interval that a third of the readers
    # can rarely give.
    significant = split == "dev" or gain_ci[0] > 0
    gates = [
        {
            "name": "startN@40", "kind": "primary", "point": gain, "ci95": gain_ci,
            "rule": f"point>={MIN_GAIN:+.4f}" + ("" if split == "dev" else ", lb>0"),
            "passed": bool(gain >= MIN_GAIN and significant),
        },
        {
            "name": "startN@40, both cohorts up", "kind": "direction",
            "point": min(c["point"] for c in per_cohort.values()), "ci95": [math.nan, math.nan],
            "rule": "both points>=0",
            "passed": all(c["point"] >= 0 for c in per_cohort.values()),
        },
    ]
    for label, name, margin, upper in (
        ("startN@40, no shared franchise/creator", "startn_new40", MARGINS["new_only"], False),
        ("startN@40, older releases", "startn40_pre", MARGINS["older_releases"], False),
        ("startN@40, niche shelves", "niche", MARGINS["third"], False),
        ("startN@40, middle shelves", "middle", MARGINS["third"], False),
        ("startN@40, mainstream shelves", "mainstream", MARGINS["third"], False),
        ("passed", "passed", MARGINS["passed"], True),
        ("overlap", "overlap", MARGINS["overlap"], True),
    ):
        pt, ci = pooled(name)
        ok = math.isfinite(ci[0]) and (ci[1] <= margin if upper else ci[0] >= margin)
        gates.append({
            "name": label, "kind": "guard", "point": pt, "ci95": ci, "margin": margin,
            "direction": "ub<=margin" if upper else "lb>=margin", "passed": bool(ok),
        })
    gates.append(readn)

    reported = {}
    for name in ("start_hit10", "startn10", "startn40_post"):
        pt, ci = pooled(name)
        reported[name] = {
            "point": pt, "ci95": ci,
            "base": float(np.mean([np.nanmean(s.base[name]) for s in slices])),
            "cand": float(np.mean([np.nanmean(s.cand[name]) for s in slices])),
        }

    passed = all(g["passed"] for g in gates)
    if problems:
        verdict = "DIAGNOSTIC-PASS" if passed else "DIAGNOSTIC-FAIL"
    elif split == "dev":
        verdict = "DEV-GO" if passed else "DEV-NO"
    else:
        verdict = "ACCEPT" if passed else "REJECT"
    return {
        "verdict": verdict,
        "accepted": verdict == "ACCEPT",
        "split": split,
        "splitSpec": up.DATED_DEV_SPEC,
        "problems": problems,
        "minGain": MIN_GAIN,
        "margins": MARGINS,
        "reps": reps,
        "seed": seed,
        "clusters": n,
        "gates": gates,
        "cohorts": per_cohort,
        "reported": reported,
    }


def format_report(rep: dict) -> str:
    lines = [f"VERDICT  : {rep['verdict']}  ({rep['split']} side, {rep['clusters']} readers, {rep['reps']} reps)"]
    if rep["problems"]:
        lines.append("NOTE     : diagnostic only, never an acceptance: " + ", ".join(rep["problems"]))
    lines += ["", f"{'gate':<42}{'delta':>10}{'95% CI':>22}{'check':>24}{'':>6}", "-" * 104]
    for g in rep["gates"]:
        pp = g["name"] in ("passed", "overlap")
        k, unit = (100.0, "pp") if pp else (1.0, "")
        lo, hi = g["ci95"]
        ci = f"[{lo * k:+.4f}, {hi * k:+.4f}]" if math.isfinite(lo) else ""
        check = g["rule"] if "rule" in g else f"{'ub<=' if g['direction'].startswith('ub') else 'lb>='}{g['margin'] * k:+.4f}{unit}"
        lines.append(f"{g['name']:<42}{g['point'] * k:>+10.4f}{ci:>22}{check:>24}{'PASS' if g['passed'] else 'FAIL':>6}")
        if g.get("failed_guards"):
            lines.append(f"    failed inside the readN report: {', '.join(g['failed_guards'])}")
    lines += ["", "per cohort"]
    for name, c in rep["cohorts"].items():
        lines.append(
            f"  {name:<9} n={c['readers']:<5} startN@40 {c['base']:.4f} -> {c['cand']:.4f}  "
            f"{c['point']:+.4f} [{c['ci95'][0]:+.4f}, {c['ci95'][1]:+.4f}]"
        )
    lines += ["", "reported, not gated"]
    for name, label, k in (
        ("start_hit10", "a start in the first ten, % of readers", 100.0),
        ("startn10", "startN@10", 1.0),
        ("startn40_post", "startN@40, releases after the cutoff", 1.0),
    ):
        r = rep["reported"][name]
        lines.append(
            f"  {label:<40} {r['base'] * k:.4f} -> {r['cand'] * k:.4f}  "
            f"{r['point'] * k:+.4f} [{r['ci95'][0] * k:+.4f}, {r['ci95'][1] * k:+.4f}]"
        )
    return "\n".join(lines)


def log_look(path: Path, rep: dict) -> int:
    """Append this confirm look and return how many the log now holds."""
    path.parent.mkdir(parents=True, exist_ok=True)
    row = {
        "at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "base": rep["base"], "cand": rep["cand"], "verdict": rep["verdict"],
        "startn40": rep["gates"][0]["point"], "ci95": rep["gates"][0]["ci95"], "pages": rep["provenance"],
    }
    with path.open("a", encoding="utf-8") as fh:
        fh.write(json.dumps(row) + "\n")
    return sum(1 for line in path.read_text(encoding="utf-8").splitlines() if line.strip())


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--base", required=True)
    p.add_argument("--cand", required=True)
    p.add_argument("--split", choices=("dev", "confirm"), required=True)
    for cohort in ("global", "reader80"):
        p.add_argument(f"--{cohort}-cohort", required=True)
        p.add_argument(f"--{cohort}-picks", required=True)
    p.add_argument("--index-meta", required=True)
    p.add_argument("--dump", required=True)
    p.add_argument("--listed", required=True)
    p.add_argument("--readn", type=Path, help="JSON report of eval-decision.py for the same two variants")
    p.add_argument("--looks", type=Path, help="log of confirm looks; required for --split confirm")
    p.add_argument("--json", type=Path)
    a = p.parse_args(argv)
    if a.split == "confirm" and a.looks is None:
        p.error("--split confirm needs --looks, the log every confirm look is written to")

    try:
        cat = et.Catalogue(a.index_meta, a.dump, a.listed)
        loaded = [
            load_slice("global", a.global_cohort, a.global_picks, a.base, a.cand, cat, a.split),
            load_slice("reader80", a.reader80_cohort, a.reader80_picks, a.base, a.cand, cat, a.split),
        ]
        provenance = {name: about for name, (_, about) in zip(("global", "reader80"), loaded)}
        payloads = {
            v: {provenance[c][v]["rankerPayloadSha256"] for c in provenance} for v in (a.base, a.cand)
        }
        weightings = {
            v: {provenance[c][v]["seedWeighting"] for c in provenance} for v in (a.base, a.cand)
        }
        if any(len(s) != 1 for s in (*payloads.values(), *weightings.values())):
            raise et.GradeError("the two cohorts were scored with different rankers or seed weights")
    except (et.GradeError, FileNotFoundError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2

    readn_report = json.loads(a.readn.read_text(encoding="utf-8")) if a.readn else None
    readn, problems = readn_gate(
        readn_report, a.base, a.cand,
        {"base": next(iter(payloads[a.base])), "cand": next(iter(payloads[a.cand]))},
    )
    rep = evaluate([s for s, _ in loaded], a.split, readn, problems)
    rep["base"], rep["cand"], rep["provenance"] = a.base, a.cand, provenance
    rep["readnSha256"] = hashlib.sha256(a.readn.read_bytes()).hexdigest() if a.readn else None
    print(format_report(rep))
    if a.split == "confirm":
        print(f"\nconfirm look {log_look(a.looks, rep)} in {a.looks}")
    if a.json:
        a.json.parent.mkdir(parents=True, exist_ok=True)
        a.json.write_text(json.dumps(rep, indent=2) + "\n", encoding="utf-8")
    return 0 if rep["verdict"] in ("ACCEPT", "DEV-GO") else 1


if __name__ == "__main__":
    raise SystemExit(main())
