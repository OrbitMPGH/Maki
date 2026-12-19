"""Acceptance gates for a ranking change, read off next-read per-request files.

Usage: python distribution/eval-next-gates.py <baseline> <variant> [variant ...]
"""
import json
import sys

import numpy as np

from dist_common import artifacts_dir, read_csv_map

EVAL, BOOTSTRAP, SEED, RUNAWAY = artifacts_dir() / "eval", 20000, 20260803, 0.30
THIRDS = ("niche", "middle", "mainstream")
GATED = ("wantn", "wantt", "passed", "house", "overlap")
EVERY_REQUEST = ("wantn", "passed", "house", "overlap")


def column(variant: str, name: str) -> dict[int, float]:
    path = EVAL / f"rr-{variant}-next-{name}.csv"
    if not path.exists():
        sys.exit(f"{path} is missing. Score `{variant}` with --next --csv ndcg first.")
    return read_csv_map(path)


def digest(name: str) -> dict:
    path = EVAL / f"{name}.requests.json"
    if not path.exists():
        sys.exit(f"{path} is missing, so nothing says which requests these rows belong to. Score again with the current eval-reco-labels.cs, which writes it.")
    return json.loads(path.read_text(encoding="utf-8"))


def describe(about: dict) -> str:
    return f"{about.get('requests')} requests, {about.get('shelfStatus')} shelves, split {about.get('split')}, fold {about.get('fold')}, holdout {about.get('holdout')}, digest {str(about.get('digest'))[:12]}"


def check_requests(base: str, variants: list[str], shelf: dict[int, float]) -> None:
    readers, problems, mismatched = digest("next-readers"), [], []
    if len(shelf) != readers.get("requests"):
        problems.append(f"next-readers.tsv has {len(shelf)} rows and its digest says {readers.get('requests')}")
    for name in [base, *variants]:
        if (about := digest(f"rr-{name}-next")).get("digest") != readers.get("digest"):
            mismatched.append(name)
            problems.append(f"{name} was scored on {describe(about)}")
    if mismatched:
        problems.append(f"next-readers.tsv is {describe(readers)}")
    shelf_keys = set(shelf)
    for name in (n for n in [base, *variants] if n not in mismatched):
        for metric in GATED:
            keys = set(column(name, metric))
            if metric in EVERY_REQUEST and keys != shelf_keys:
                extra = f", {len(keys - shelf_keys)} not in next-readers.tsv" if keys - shelf_keys else ""
                problems.append(f"{name} {metric}: rows for {len(keys & shelf_keys)} of {len(shelf)} requests{extra}")
            elif name != base and base not in mismatched and keys != (theirs := set(column(base, metric))):
                problems.append(f"{name} {metric}: {len(keys & theirs)} rows shared with {base}'s {len(theirs)}")
    if problems:
        sys.exit("refusing to compare runs on different requests:\n  " + "\n  ".join(problems))


def interval(values: np.ndarray) -> tuple[float, float, float]:
    picks = np.random.default_rng(SEED).integers(0, len(values), size=(BOOTSTRAP, len(values)))
    means = np.sort(values[picks].mean(axis=1))
    return float(values.mean()), float(means[int(0.025 * BOOTSTRAP)]), float(means[int(0.975 * BOOTSTRAP)])


def main() -> None:
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    base, variants = sys.argv[1], sys.argv[2:]
    with (EVAL / "next-readers.tsv").open(encoding="utf-8") as fh:
        next(fh)
        shelf = {int(c[0]): float(c[4]) for line in fh for c in (line.split("\t"),)}
    check_requests(base, variants, shelf)
    ordered = sorted(shelf, key=shelf.get)
    third = len(ordered) // 3
    groups = {"niche": set(ordered[:third]), "middle": set(ordered[third:len(ordered) - third]), "mainstream": set(ordered[len(ordered) - third:])}

    def paired(variant: str, name: str, keys=None, transform=None):
        a, b = column(variant, name), column(base, name)
        shared = sorted(k for k in set(a) & set(b) if keys is None or k in keys)
        x, y = np.array([a[k] for k in shared]), np.array([b[k] for k in shared])
        if transform is not None:
            own = np.array([shelf[k] for k in shared])
            x, y = transform(x, own), transform(y, own)
        return interval(x - y), float(y.mean()), float(x.mean())

    runaway = lambda house, own: (house - own >= RUNAWAY).astype(float)
    specs = [
        ("wantN", "wantn", None, None, "fall", False), ("wantT", "wantt", None, None, "fall", False),
        *((f"wantN, {t}", "wantn", groups[t], None, "fall", False) for t in THIRDS),
        ("passed", "passed", None, None, "rise", True),
        *((f"passed, {t}", "passed", groups[t], None, "rise", True) for t in THIRDS),
        ("runaway pages", "house", None, runaway, "rise", True), ("overlap", "overlap", None, None, "rise", True),
    ]

    print(f"baseline {base}, {len(shelf)} readers, thirds of {third} by the household share of their own shelf\n")
    for variant in variants:
        rows, failed, lowers = [], [], False
        for label, metric, keys, transform, wrong, pct in specs:
            (diff, lo, hi), before, after = paired(variant, metric, keys, transform)
            bad = hi < 0 if wrong == "fall" else lo > 0
            good = lo > 0 if wrong == "fall" else hi < 0
            if bad:
                failed.append(label)
            if label == "passed":
                lowers = good
            shown = (
                f"{before * 100:6.1f}% -> {after * 100:5.1f}%   {diff * 100:+5.1f} [{lo * 100:+5.1f}, {hi * 100:+5.1f}]"
                if pct else f"{before:7.3f} -> {after:6.3f}   {diff:+.4f} [{lo:+.4f}, {hi:+.4f}]"
            )
            rows.append(f"  {label:22} {shown:52} {'FAIL' if bad else 'better' if good else 'no certain change'}")

        house = column(variant, "house")
        excess, lo, hi = interval(np.array([house[k] - shelf[k] for k in sorted(set(house) & set(shelf))]))
        if hi < 0:
            failed.append("floor")
        floor_txt = f"{excess * 100:+5.1f} [{lo * 100:+5.1f}, {hi * 100:+5.1f}] points"
        rows.append(f"  {'floor (page - shelf)':22} {floor_txt:52} {'FAIL' if hi < 0 else 'ok'}")
        verdict = "PASS" if not failed else f"FAIL ({', '.join(failed)})"
        print(f"{variant}: {verdict}{', lowers fame' if lowers and not failed else ''}\n" + "\n".join(rows) + "\n")


if __name__ == "__main__":
    main()
