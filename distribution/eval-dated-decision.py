"""The deciding test for whole-shelf ranking changes: what readers started next.

Every page is built from a reader's titles before a date and graded on the titles they started after
it (startN@40, novelty-weighted nDCG, from eval-temporal.py). readN@40, which hides random titles
from any year, stays as an equal-weight guard through its own eval-decision.py report.

  python eval-dated-decision.py --base bc_c05 --cand p50_d3_leg --split confirm
      --global-cohort <cohort.json> --global-picks <dir>
      --reader80-cohort <cohort.json> --reader80-picks <dir>
      --index-meta <tsv> --dump <mangabaka.db> --listed <next-listed.tsv>
      --readn <eval-decision.py --json report, from readers on the same split> --looks <confirm-looks.jsonl>

The dated readers are split once, by reader (user_partition.dated_split): a third is `dev`, for
choosing and tuning, and the rest is `confirm`, for one look per finished candidate. `dev` never
accepts anything. Every confirm look is logged to --looks before its result is shown, because these
readers get reused.

Both arms must be scored with the app's seed weights. A candidate that changes the weights needs
--weighting-change; when nothing else changes, its equal-weight readN@40 pages are the baseline's own
and no readN report is asked for.

A candidate that changes anything but the seed weights also needs --released <dir>, holding global/ and
reader80/ from `eval-temporal.py released` with the picks of both arms beside each cohort.json. The app
can only show titles that are out, 15 to 22% of the starts are not, and a model can learn to spot those.

A ranker trained on dated readers names their cohort files. Its readN report must have dropped them, and
dev, where they live, can only be a diagnostic for it.

The rule on `confirm`:
  primary   startN@40, the mean of the two cohorts: interval above 0 and gain at least MIN_GAIN.
  direction neither cohort's startN@40 goes down.
  guards    startN@40 on series that share no franchise or creator with the shelf, on series
            released before the cutoff, and per third of readers by how famous their shelf is; famous
            titles the reader passed over; pages shared between readers; the readN@40 report; the
            primary again on titles released before the cutoff, unless only seed weights changed.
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

# The parts of an engine record (eval-reco-labels.cs `EngineOf`), for naming what differs.
ENGINE_PARTS = ("settings", "votes", "coread", "taste", "feel", "ease", "common", "prior", "ranker")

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
APP_WEIGHTS = "shelf:halflife=180,undated=0.1"

MISSING_RELEASED = "missing_released_pages"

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


def load_slice(
    name: str, cohort_path: str, picks_dir: str, base: str, cand: str, cat, split: str, weighting_change: bool = False,
) -> tuple[DatedSlice, dict]:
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
        weighting = sidecar.get("seedWeighting", "equal")
        if weighting != APP_WEIGHTS and not (v == cand and weighting_change):
            problems.append(f"{name}:{v}:not_app_weighted({weighting})")
        if not sidecar.get("engine"):
            problems.append(f"{name}:{v}:engine_not_recorded")

    seed_household = np.array([
        sum(1 for s in readers[i]["seeds"] if cat.awareness.get(s, 0.0) >= 0.10) / len(readers[i]["seeds"])
        for i in rows
    ])
    about = {
        v: {k: loaded[v][1].get(k) for k in ("picksTsvSha256", "seedWeighting", "engine")}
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


def engine_differences(a: dict | None, b: dict | None) -> list[str]:
    """Which parts of two engine records differ. An unrecorded engine differs from everything."""
    if not a or not b:
        return ["not recorded"]
    return [part for part in ENGINE_PARTS if a.get(part) != b.get(part)]


def readn_gate(
    report: dict | None, base: str, cand: str, engines: dict[str, dict | None], split: str,
) -> tuple[dict, list[str]]:
    """The equal-weight readN@40 guard: not worse overall, and the page guards of its report hold.

    Its per-third readN gates are left out. Thirds are judged on dated reading here, and a thousand
    readers per shelf kind give each of those an interval wider than its own margin.
    """
    gate = {
        "name": "readN@40 (equal weights)", "kind": "guard", "point": math.nan, "ci95": [math.nan, math.nan],
        "margin": MARGINS["readn"], "direction": "lb>=margin", "passed": False,
    }
    if not engine_differences(engines["base"], engines["cand"]):
        # The arms differ in seed weights alone, and this guard scores every seed equally.
        return gate | {"point": 0.0, "ci95": [0.0, 0.0], "passed": True, "same_engine": True}, []
    if report is None:
        return gate, ["missing_readn_report"]
    problems = []
    if report.get("diagnostic") or report.get("missing_guards"):
        problems.append("readn_report_is_diagnostic")
    if report.get("primary") != "readn":
        problems.append(f"readn_report_primary({report.get('primary')})")
    if (report.get("base"), report.get("cand")) != (base, cand):
        problems.append(f"readn_report_names({report.get('base')} vs {report.get('cand')})")
    for name, arms in (report.get("pages") or {"no slice": {}}).items():
        for role in ("base", "cand"):
            about = arms.get(role) or {}
            wrong = engine_differences(about.get("engine"), engines[role])
            if wrong:
                problems.append(f"readn_report_engine({name}:{role}: {'+'.join(wrong)})")
            if about.get("seedWeighting") != "equal":
                problems.append(f"readn_report_weights({name}:{role}: {about.get('seedWeighting')})")
            if (about.get("limit"), about.get("pageSize")) != (40, 20):
                problems.append(f"readn_report_cutoffs({name}:{role}: {about.get('limit')}/{about.get('pageSize')})")
            if about.get("split") != split:
                problems.append(f"readn_report_split({name}:{role}: {about.get('split')}, needs {split})")
    lo, hi = report["pooled"]["primary_ci95"]
    gate["point"], gate["ci95"] = report["pooled"]["primary_delta"], [lo, hi]
    failed = [
        g["name"] for g in report["gates"]
        if g["kind"] == "guard" and ":readn:" not in g["name"] and not g["passed"]
    ]
    gate["failed_guards"] = failed
    gate["passed"] = bool(math.isfinite(lo) and lo >= MARGINS["readn"] and not failed)
    return gate, problems


def training_reader_problems(engines: dict[str, dict | None], readn_report: dict | None, split: str) -> list[str]:
    """Whether a new ranker is graded on dated readers it was trained on."""
    a, b = (engines[role] or {} for role in ("base", "cand"))
    if a.get("ranker") == b.get("ranker"):
        return []
    named = [e.get("rankerCohorts") for e in (a, b)]
    if None in named:
        return ["ranker_training_not_recorded"]
    cohorts = {c for text in named for c in text.split(",") if c}
    problems = ["ranker_trained_on_dev_readers"] if cohorts and split == "dev" else []
    if not cohorts <= set((readn_report or {}).get("droppedCohorts") or []):
        problems.append("readn_report_keeps_training_readers")
    return problems


def released_gate(slices: list[DatedSlice], split: str, reps: int) -> dict:
    """The primary's own rule on pages and starts limited to titles released before the cutoff."""
    primary = evaluate(slices, split, {"name": "", "passed": True}, reps=reps)["gates"][0]
    return primary | {"name": "startN@40, released titles only", "kind": "guard"}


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
    released: list[DatedSlice] | None = None,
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
    if released:
        gates.append(released_gate(released, split, reps))
        problems += [f"released:{x}" for s in released for x in s.problems]
    elif MISSING_RELEASED in problems:
        gates.append({
            "name": "startN@40, released titles only", "kind": "guard", "point": math.nan, "ci95": [math.nan, math.nan],
            "rule": "not scored", "passed": False,
        })

    def mean(column: np.ndarray) -> float:
        # Released-only slices have no start after the cutoff.
        return float(np.nanmean(column)) if np.isfinite(column).any() else math.nan

    reported = {}
    for name in ("start_hit10", "startn10", "startn40_post"):
        pt, ci = pooled(name)
        reported[name] = {
            "point": pt, "ci95": ci,
            "base": float(np.mean([mean(s.base[name]) for s in slices])),
            "cand": float(np.mean([mean(s.cand[name]) for s in slices])),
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
    for role in ("base", "cand"):
        arms = [about[rep[role]] for about in rep.get("provenance", {}).values()]
        if arms:
            ranker = ((arms[0]["engine"] or {}).get("ranker") or "unknown")[:12]
            lines.append(f"{role:<9}: {rep[role]}, ranker {ranker}, seed weights {arms[0]['seedWeighting']}")
    lines += ["", f"{'gate':<42}{'delta':>10}{'95% CI':>22}{'check':>24}{'':>6}", "-" * 104]
    for g in rep["gates"]:
        pp = g["name"] in ("passed", "overlap")
        k, unit = (100.0, "pp") if pp else (1.0, "")
        lo, hi = g["ci95"]
        ci = f"[{lo * k:+.4f}, {hi * k:+.4f}]" if math.isfinite(lo) else ""
        check = g["rule"] if "rule" in g else f"{'ub<=' if g['direction'].startswith('ub') else 'lb>='}{g['margin'] * k:+.4f}{unit}"
        lines.append(f"{g['name']:<42}{g['point'] * k:>+10.4f}{ci:>22}{check:>24}{'PASS' if g['passed'] else 'FAIL':>6}")
        if g.get("same_engine"):
            lines.append("    not run: the arms are the same engine and differ only in seed weights")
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


def _pages_looked_at(row: dict) -> tuple | None:
    """The page files of both arms, or None for a row that is not a decision (eval-temporal.py grade)."""
    if "base" not in row:
        return None
    full = tuple(
        (cohort, about[row[role]]["picksTsvSha256"])
        for cohort, about in sorted(row["pages"].items()) for role in ("base", "cand")
    )
    return full + tuple(
        (f"released:{cohort}", pages[row[role]])
        for cohort, pages in sorted(row.get("released", {}).items()) for role in ("base", "cand")
    )


def log_look(path: Path, rep: dict) -> str:
    """Append this confirm look and say how it relates to the earlier ones."""
    pages = {c: {v: {**a, "engine": None} for v, a in about.items()} for c, about in rep["provenance"].items()}
    row = {
        "base": rep["base"], "cand": rep["cand"], "verdict": rep["verdict"],
        "startn40": rep["gates"][0]["point"], "ci95": rep["gates"][0]["ci95"], "pages": pages,
    }
    if rep.get("releasedProvenance"):
        row["released"] = {
            c: {v: a["picksTsvSha256"] for v, a in about.items()} for c, about in rep["releasedProvenance"].items()
        }
    return look_note(et.append_look(path, row), row)


def look_note(earlier: list[dict], row: dict) -> str:
    """How a confirm look relates to the ones logged before it."""
    seen = [_pages_looked_at(r) for r in earlier]
    if _pages_looked_at(row) in seen:
        return f"repeat of look {seen.index(_pages_looked_at(row)) + 1}, same pages on both arms"
    same_name = sum(1 for r in earlier if all(r.get(k) == row.get(k) for k in ("row", "base", "cand")))
    again = f"; {same_name} earlier with other pages under these names" if same_name else ""
    return f"look {len(earlier) + 1}{again}"


def load_released(a: argparse.Namespace, cat, provenance: dict) -> tuple[list[DatedSlice], dict]:
    """The released-only slices, once they are known to be the same cohorts and engines."""
    slices, abouts = [], {}
    for name, full in (("global", a.global_cohort), ("reader80", a.reader80_cohort)):
        path = a.released / name / "cohort.json"
        parent = json.loads(Path(full).read_text(encoding="utf-8"))["requestsJsonlSha256"]
        cohort = json.loads(path.read_text(encoding="utf-8"))
        if cohort.get("releasedFrom") != parent or any(
            r.get("max_publish_date") != et.released_by(et.parse_iso_date(r["t_cut"])).isoformat() for r in cohort["readers"]
        ):
            raise et.GradeError(f"{path} was not derived from {full} (eval-temporal.py released)")
        part, about = load_slice(name, str(path), str(path.parent), a.base, a.cand, cat, a.split, a.weighting_change)
        for v in (a.base, a.cand):
            if any(about[v][k] != provenance[name][v][k] for k in ("engine", "seedWeighting")):
                raise et.GradeError(f"the released-only '{name}' pages of '{v}' come from another engine or seed weights")
        slices.append(part)
        abouts[name] = about
    return slices, abouts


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
    p.add_argument("--released", type=Path,
                   help="folder with the released-only global/ and reader80/ cohorts and picks; needed unless only seed weights change")
    p.add_argument("--looks", type=Path, help="log of confirm looks; required for --split confirm")
    p.add_argument("--weighting-change", action="store_true",
                   help="the candidate's seed weights are part of the change under test")
    p.add_argument("--json", type=Path)
    a = p.parse_args(argv)
    if a.split == "confirm" and a.looks is None:
        p.error("--split confirm needs --looks, the log every confirm look is written to")

    try:
        cat = et.Catalogue(a.index_meta, a.dump, a.listed)
        loaded = [
            load_slice("global", a.global_cohort, a.global_picks, a.base, a.cand, cat, a.split, a.weighting_change),
            load_slice("reader80", a.reader80_cohort, a.reader80_picks, a.base, a.cand, cat, a.split, a.weighting_change),
        ]
        provenance = {name: about for name, (_, about) in zip(("global", "reader80"), loaded)}
        for v in (a.base, a.cand):
            one, two = (provenance[c][v] for c in provenance)
            if one["engine"] != two["engine"] or one["seedWeighting"] != two["seedWeighting"]:
                raise et.GradeError(f"the two cohorts scored '{v}' with different engines or seed weights")
        engines = {role: provenance["global"][v]["engine"] for role, v in (("base", a.base), ("cand", a.cand))}
        released, released_about = load_released(a, cat, provenance) if a.released else (None, None)
    except (et.GradeError, FileNotFoundError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2

    readn_report = json.loads(a.readn.read_text(encoding="utf-8")) if a.readn else None
    readn, problems = readn_gate(readn_report, a.base, a.cand, engines, a.split)
    problems += training_reader_problems(engines, readn_report, a.split)
    if released is None and engine_differences(engines["base"], engines["cand"]):
        problems.append(MISSING_RELEASED)
    rep = evaluate([s for s, _ in loaded], a.split, readn, problems, released=released)
    rep["base"], rep["cand"], rep["provenance"] = a.base, a.cand, provenance
    rep["releasedProvenance"] = released_about
    rep["readnSha256"] = hashlib.sha256(a.readn.read_bytes()).hexdigest() if a.readn else None
    look = f"\nconfirm {log_look(a.looks, rep)} in {a.looks}" if a.split == "confirm" else ""
    print(format_report(rep) + look)
    if a.json:
        a.json.parent.mkdir(parents=True, exist_ok=True)
        a.json.write_text(json.dumps(rep, indent=2) + "\n", encoding="utf-8")
    return 0 if rep["verdict"] in ("ACCEPT", "DEV-GO") else 1


if __name__ == "__main__":
    raise SystemExit(main())
