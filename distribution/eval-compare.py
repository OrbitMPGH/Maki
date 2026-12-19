"""Paired comparison of two variants scored by eval-embeddings, eval-search, or eval-reco-labels.

Usage: python distribution/eval-compare.py <variant_a> <variant_b> [mode=clean] [metric=MRR@10]
"""
import math
import random
import sys

from dist_common import artifacts_dir, read_csv_map

RESULTS, BOOTSTRAP, SEED = artifacts_dir() / "eval", 20000, 20260803


def load(candidate: str, mode: str) -> dict[int, float]:
    path = RESULTS / f"rr-{candidate}-{mode}.csv"
    if not path.exists():
        sys.exit(f"missing {path}. Run: dotnet run distribution/eval-embeddings.cs -- {candidate} 10000 2000")
    return read_csv_map(path)


def main() -> None:
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    a_name, b_name = sys.argv[1], sys.argv[2]
    mode = sys.argv[3] if len(sys.argv) > 3 else "clean"
    metric = sys.argv[4] if len(sys.argv) > 4 else "MRR@10"

    a, b = load(a_name, mode), load(b_name, mode)
    shared = sorted(set(a) & set(b))
    if not shared:
        sys.exit("no queries in common - were both scored with the same pool and query count?")
    if len(shared) != len(a) or len(shared) != len(b):
        print(f"warning: {len(a)} vs {len(b)} queries, comparing the {len(shared)} in common")

    diffs = [a[q] - b[q] for q in shared]
    n = len(diffs)
    mean = sum(diffs) / n
    rng = random.Random(SEED)
    means = sorted(sum(rng.choices(diffs, k=n)) / n for _ in range(BOOTSTRAP))
    lo, hi = means[int(0.025 * BOOTSTRAP)], means[int(0.975 * BOOTSTRAP)]

    stderr = math.sqrt(sum((d - mean) ** 2 for d in diffs) / (n - 1) / n)
    t = 0.0 if stderr == 0 and mean == 0 else (mean / stderr if stderr else float("inf"))
    a_only = sum(a[q] == 1.0 and b[q] != 1.0 for q in shared)
    b_only = sum(b[q] == 1.0 and a[q] != 1.0 for q in shared)
    disc = a_only + b_only
    p_mc = min(1.0, 2 * sum(math.comb(disc, i) for i in range(min(a_only, b_only) + 1)) / (2 ** disc)) if disc else 1.0
    p_text = f"{p_mc:.2e}" if p_mc < 0.001 else f"{p_mc:.4f}"
    verdict = f"{a_name} better" if lo > 0 else (f"{b_name} better" if hi < 0 else "indistinguishable (interval spans zero)")

    print(
        f"mode          : {mode}   ({n} paired queries)\n"
        f"{metric:<14}: {a_name} {sum(a[q] for q in shared) / n:.4f}   {b_name} {sum(b[q] for q in shared) / n:.4f}\n"
        f"paired diff   : {mean:+.4f}   bootstrap 95% [{lo:+.4f}, {hi:+.4f}]\n"
        f"paired t      : t={t:.2f} on {n - 1} df\n"
        f"perfect wins  : {a_name} {a_only}, {b_name} {b_only}  (McNemar exact p={p_text}, on {metric} == 1.0)\n"
        f"verdict       : {verdict}"
    )


if __name__ == "__main__":
    main()
