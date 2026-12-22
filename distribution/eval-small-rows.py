"""Grade the small rows (Recent activity, Side interests, Discover Weekly focus) on dated readers.

The requests come from build-small-row-requests.cs, the pages from eval-reco-labels.cs. Both roots are
laid out as <root>/<released|full>/<global|reader80>/<recent|side|weekly|whole>. `whole` holds the
Recommended page of the same readers, 200 deep: the weekly picks have to come from outside it, and no
row may drift toward repeating it.

The rule and its limits are in history/v15-small-rows.md. `--blind` prints reader counts and interval
widths without any difference, which is how the limits were set. `--split confirm` needs `--looks`.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import math
import sys
from collections import defaultdict
from pathlib import Path

import numpy as np

import user_partition as up

DIST = Path(__file__).resolve().parent


def _load(name: str, filename: str):
    if name in sys.modules:
        return sys.modules[name]
    spec = importlib.util.spec_from_file_location(name, DIST / filename)
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


dated = _load("eval_dated_decision", "eval-dated-decision.py")
et = dated.et

COHORTS = ("global", "reader80")
REFERENCE = 200
FIRST_PAGE = 40
MIN_CARDS = 3
REPS = 4000
SEED = 20261222

# The number of cards each row shows, or for the weekly focus how deep the selector reads it.
LENGTH = {"recent": 40, "side": 20, "weekly": 160}
MIN_GAIN = 0.0020


class Rows:
    """One row's requests and pages in one cohort, checked against what the harness recorded."""

    def __init__(self, requests: Path, pages: Path, arms: list[str]) -> None:
        self.requests = [json.loads(line) for line in requests.read_text(encoding="utf-8").splitlines()]
        self.pages: dict[str, list[list[int]]] = {}
        self.about: dict[str, dict] = {}
        for arm in arms:
            tsv = pages / f"picks-{arm}-library.tsv"
            about = json.loads(tsv.with_suffix(".json").read_text(encoding="utf-8"))
            if about["picksTsvSha256"] != et.sha256_file(tsv) or about["requestsJsonlSha256"] != et.sha256_file(requests):
                raise et.GradeError(f"{tsv} was not scored from {requests}")
            if about["commonUnchecked"] or not about["appParity"]:
                raise et.GradeError(f"{tsv} is not an app-parity run with a checked page-share table")
            for channel in ("taste", "feel", "ease", "coread", "ranker"):
                folds = str(about["artifactFolds"][channel])
                if folds == "all" or "0" in folds.split(","):
                    raise et.GradeError(f"{tsv}: {channel} saw the graded readers")
            rows = [line.split(";") for line in tsv.read_text(encoding="utf-8").splitlines()]
            if [int(r[0]) for r in rows] != list(range(len(self.requests))):
                raise et.GradeError(f"{tsv} does not hold one page per request")
            self.pages[arm] = [[int(x) for x in r[1].split(",") if x] for r in rows]
            self.about[arm] = about
        parts = [{k: v for k, v in a["engine"].items() if k != "settings"} for a in self.about.values()]
        if any(p != parts[0] for p in parts):
            raise et.GradeError(f"the arms in {pages} read different artifacts")


def gains_of(ids: list[int], cat) -> dict[int, float]:
    return {i: et.novelty_gain(i, cat.awareness, cat.ref_readers) for i in ids}


def score(row: str, rows: Rows, arm: str, whole: dict[int, list[int]], cat) -> dict[int, dict]:
    """reader row -> its metrics, averaged over that reader's requests, and the cards it was shown."""
    size = LENGTH[row]
    metrics: dict[int, dict[str, list[float]]] = defaultdict(lambda: defaultdict(list))
    shown: dict[int, list[int]] = defaultdict(list)
    users: dict[int, int] = {}

    def famous(title: int) -> bool:
        return 0 < cat.index_meta.get(title, {}).get("popularity", 0) <= 1000

    for request, page in zip(rows.requests, rows.pages[arm], strict=True):
        reader = request["reader_row"]
        users[reader] = request["user"]
        reference = whole[reader]
        gains = gains_of(request["positives"], cat)
        m = metrics[reader]

        def ndcg(cards: list[int], wanted: dict[int, float], k: int) -> float:
            return et.ndcg_at_k(cards, wanted, k) if wanted else math.nan

        if row == "recent":
            m["similar"].append(ndcg(page, {i: g for i, g in gains.items() if i not in request["about"]["lead"]}, size))
            cards = (request["about"]["lead"] + page)[:size]
        elif row == "side":
            # The second interest skips what the first row already shows, and a short row is dropped.
            cards = [i for i in page if i not in shown[reader]][:size]
            cards = cards if len(cards) >= MIN_CARDS else []
        else:
            top = set(reference[:REFERENCE])
            cards = page[:size]
            outside = [i for i in cards if i not in top]
            m["outside"].append(ndcg(outside, {i: g for i, g in gains.items() if i not in top}, size))
            m["outside10"].append(ndcg(outside, {i: g for i, g in gains.items() if i not in top}, 10))
        m["start"].append(ndcg(cards, gains, size))
        m["start10"].append(ndcg(cards, gains, 10))
        m["hit10"].append(float(any(i in gains for i in cards[:10])) if gains else math.nan)
        m["rare"].append(ndcg(cards, {i: g for i, g in gains.items() if not famous(i)}, size))
        # Everything about fame and sameness is read off the cards a reader can meet: for the weekly
        # focus that is the head of the list outside the reference, where its two or three picks come from.
        seen = outside[:10] if row == "weekly" else cards
        if seen:
            m["top1k"].append(float(np.mean([famous(i) for i in seen])))
            m["top1k_10"].append(float(np.mean([famous(i) for i in seen[:10]])))
            m["repeats"].append(float(np.mean(
                [i in top for i in cards] if row == "weekly" else [i in reference[:FIRST_PAGE] for i in cards])))
        shown[reader] += [i for i in seen if i not in shown[reader]]

    def mean(values: list[float]) -> float:
        finite = [v for v in values if math.isfinite(v)]
        return float(np.mean(finite)) if finite else math.nan

    return {r: {"user": users[r], "shown": shown[r], **{k: mean(v) for k, v in m.items()}} for r, m in metrics.items()}


class Comparison:
    """Paired differences between two arms, both cohorts, resampled by reader."""

    def __init__(self, base: list[dict[int, dict]], cand: list[dict[int, dict]], reps: int = REPS, seed: int = SEED) -> None:
        self.base, self.cand, self.reps = base, cand, reps
        self.keys = [sorted(b) for b in base]
        users = [[b[k]["user"] for k in keys] for b, keys in zip(base, self.keys)]
        cluster = {u: i for i, u in enumerate(sorted({u for us in users for u in us}))}
        self.index = [np.array([cluster[u] for u in us]) for us in users]
        n = len(cluster)
        self.weights = np.random.default_rng(seed).multinomial(n, np.full(n, 1.0 / n), size=reps).astype(np.float64)

    def column(self, arms: list[dict[int, dict]], k: int, name: str) -> np.ndarray:
        return np.array([arms[k][r].get(name, math.nan) for r in self.keys[k]], dtype=np.float64)

    def metric(self, name: str) -> dict:
        points, draws, before, after, readers = [], [], [], [], set()
        for k in range(len(self.base)):
            b, c = self.column(self.base, k, name), self.column(self.cand, k, name)
            valid = np.isfinite(b) & np.isfinite(c)
            diff = np.where(valid, c - b, 0.0)
            w = self.weights[:, self.index[k]]
            points.append(diff[valid].mean())
            draws.append((w @ diff) / (w @ valid.astype(np.float64)))
            before.append(b[valid].mean())
            after.append(c[valid].mean())
            readers |= set(self.index[k][valid].tolist())
        return self.report(points, draws, before, after, len(readers), [int(np.isfinite(self.column(self.base, k, name)).sum()) for k in range(len(self.base))])

    def overlap(self) -> dict:
        points, draws, before, after = [], [], [], []
        for k in range(len(self.base)):
            pages = [dated.PageOverlap([arms[k][r]["shown"] for r in self.keys[k]]) for arms in (self.base, self.cand)]
            w = self.weights[:, self.index[k]]
            ones = np.ones((1, len(self.keys[k])))
            b, c = (float(p(ones)[0]) for p in pages)
            points.append(c - b)
            before.append(b)
            after.append(c)
            draws.append(np.concatenate([pages[1](w[i:i + 500]) - pages[0](w[i:i + 500]) for i in range(0, self.reps, 500)]))
        return self.report(points, draws, before, after, self.weights.shape[1], [len(k) for k in self.keys])

    @staticmethod
    def report(points, draws, before, after, readers, rows) -> dict:
        lo, hi = np.percentile(np.mean(draws, axis=0), [2.5, 97.5])
        return {
            "point": float(np.mean(points)), "ci95": [float(lo), float(hi)], "se": float(np.std(np.mean(draws, axis=0))),
            "base": float(np.mean(before)), "cand": float(np.mean(after)),
            "cohorts": [float(p) for p in points], "readers": readers, "rows": rows,
        }


# How much the 95% interval may allow a candidate to add, and to lose on starts outside the top 1,000.
LIMITS = {"top1k": 0.0050, "top1k_10": 0.0050, "overlap": 0.0005, "repeats": 0.0100}
RARE_MARGIN = -0.0020
REPORTED = ("start10", "hit10")


def judge(row: str, split: str, released: Comparison, full: Comparison) -> tuple[list[dict], dict[str, dict]]:
    primary = ["start", "outside"] if row == "weekly" else ["start"]
    gates, info = [], {}
    for name in primary:
        for view, comparison in (("released", released), ("all titles", full)):
            r = comparison.metric(name)
            gates.append(r | {
                "name": f"{name}, {view}", "rule": f"point>={MIN_GAIN:+.4f}" + ("" if split == "dev" else ", lb>0"),
                "passed": r["point"] >= MIN_GAIN and min(r["cohorts"]) >= 0 and (split == "dev" or r["ci95"][0] > 0),
            })
    r = released.metric("rare")
    gates.append(r | {"name": "start, outside top 1k", "rule": f"lb>={RARE_MARGIN:+.4f}", "passed": r["ci95"][0] >= RARE_MARGIN})
    for name, limit in LIMITS.items():
        r = released.overlap() if name == "overlap" else released.metric(name)
        gates.append(r | {"name": name, "rule": f"ub<={limit:+.4f}", "passed": r["ci95"][1] <= limit})
    for name in (*REPORTED, *(["similar"] if row == "recent" else ["outside10"] if row == "weekly" else [])):
        info[name] = released.metric(name)
    return gates, info


def run(a: argparse.Namespace) -> int:
    if a.split == "confirm" and (a.looks is None or len(a.rows) != 1 or len(a.cand) != 1 or a.blind):
        print("error: a confirm look takes one row, one candidate and --looks", file=sys.stderr)
        return 2
    cat = et.Catalogue(a.index_meta, a.dump, a.listed)
    whole = []
    for cohort in COHORTS:
        w = Rows(a.requests / "released" / cohort / "whole/requests.jsonl", a.pages / "released" / cohort / "whole", ["page"])
        whole.append({r["reader_row"]: p for r, p in zip(w.requests, w.pages["page"], strict=True)})

    views = ("released",) if a.blind else ("released", "full")
    out = {}
    for row in a.rows:
        arms = [a.base, *a.cand]
        loaded = {
            view: [Rows(a.requests / view / c / row / "requests.jsonl", a.pages / view / c / row, arms) for c in COHORTS]
            for view in views
        }
        # Released and full requests share reader rows; readers without a released page are left out of both.
        scored = {
            (view, arm): [
                score(row, keep(rows, whole[k]), arm, whole[k], cat) for k, rows in enumerate(loaded[view])
            ]
            for view in loaded for arm in arms
        }
        wrong = {u["user"] for s in scored.values() for c in s for u in c.values() if up.dated_split(u["user"]) != a.split}
        if wrong:
            raise et.GradeError(f"{row}: {len(wrong)} readers are not on the {a.split} side")
        for cand in a.cand:
            released, *rest = (Comparison(scored[view, a.base], scored[view, cand]) for view in views)
            if a.blind:
                names = {"recent": ["start", "similar"], "side": ["start"], "weekly": ["start", "outside", "outside10"]}[row]
                print(f"\n{row}: {cand}, {a.split}, widths only")
                for name in (*names, "start10", "hit10", "top1k", "rare", "top1k_10", "repeats"):
                    r = released.metric(name)
                    print(f"  {name:<12} base {r['base']:.4f}  readers {r['readers']:<5} rows {r['rows']}  half-width {1.96 * r['se']:.4f}  80% power at {2.8 * r['se']:.4f}")
                r = released.overlap()
                print(f"  {'overlap':<12} base {r['base']:.4f}  half-width {1.96 * r['se']:.5f}")
                continue
            gates, info = judge(row, a.split, released, rest[0])
            verdict = "PASS" if all(g["passed"] for g in gates) else "FAIL"
            if a.split == "confirm":
                verdict = "ACCEPT" if verdict == "PASS" else "REJECT"
                et.append_look(a.looks, {
                    "row": row, "base": a.base, "cand": cand, "verdict": verdict,
                    "startn40": gates[0]["point"], "ci95": gates[0]["ci95"],
                    "pages": {
                        c: {
                            arm: {k: loaded["released"][i].about[arm][k] for k in ("picksTsvSha256", "seedWeighting", "engine")}
                            for arm in arms
                        } for i, c in enumerate(COHORTS)
                    },
                })
            out[f"{row}:{cand}"] = {"verdict": verdict, "gates": gates, "reported": info}
            print(f"\n{row}: {cand} against {a.base}, {a.split}: {verdict}")
            for r in (*gates, *({"name": f"({k})", **v} for k, v in info.items())):
                tail = f"{r['rule']:<22}{'PASS' if r['passed'] else 'FAIL'}" if "rule" in r else ""
                print(f"  {r['name']:<22}{r['base']:.4f} -> {r['cand']:.4f}  {r['point']:+.4f} [{r['ci95'][0]:+.4f}, {r['ci95'][1]:+.4f}]"
                      f"  cohorts {r['cohorts'][0]:+.4f} {r['cohorts'][1]:+.4f}  n={r['readers']:<5}{tail}")
    if a.json and out:
        a.json.write_text(json.dumps(out, indent=1), encoding="utf-8")
    return 0


def keep(rows: Rows, whole: dict[int, list[int]]) -> Rows:
    mask = [r["reader_row"] in whole for r in rows.requests]
    if not all(mask):
        rows.requests = [r for r, m in zip(rows.requests, mask) if m]
        rows.pages = {arm: [p for p, m in zip(pages, mask) if m] for arm, pages in rows.pages.items()}
    return rows


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--requests", type=Path, required=True, help="request root of one split")
    p.add_argument("--pages", type=Path, required=True, help="page root of one split")
    p.add_argument("--split", choices=("dev", "confirm"), required=True)
    p.add_argument("--base", default="legacyblend")
    p.add_argument("--cand", nargs="+", required=True)
    p.add_argument("--rows", nargs="+", choices=tuple(LENGTH), default=list(LENGTH))
    p.add_argument("--index-meta", required=True)
    p.add_argument("--dump", required=True)
    p.add_argument("--listed", required=True)
    p.add_argument("--looks", type=Path)
    p.add_argument("--blind", action="store_true")
    p.add_argument("--json", type=Path)
    try:
        return run(p.parse_args(argv))
    except et.GradeError as e:
        print(f"error: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
