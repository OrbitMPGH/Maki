"""Builds MangaUpdates per-series quality priors (bayes, drop, and popularity/status residuals)
from the MangaBaka FULL dump over ids present in embeddings.db."""

import argparse
import math
import statistics
from collections import defaultdict
from pathlib import Path

from dist_common import connect_ro

P = "source_manga_updates_response_"


def num(x):
    try:
        return float(x)
    except (TypeError, ValueError):
        return None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dump", required=True)
    ap.add_argument("--index", required=True, help="embeddings.db whose series_vectors ids bound the output")
    ap.add_argument("--out-dir", required=True)
    ap.add_argument("--drop-pseudo", type=float, default=50)
    ap.add_argument("--drop-unit", type=float, default=0.04)
    args = ap.parse_args()

    con = connect_ro(args.dump)
    if P + "bayesian_rating" not in {r[1] for r in con.execute("pragma table_info(series)")}:
        raise SystemExit("no MangaUpdates response columns: this needs the FULL dump (series.full.sqlite.zst)")
    con.execute("attach ? as e", (f"file:{Path(args.index).resolve().as_posix()}?mode=ro",))
    rows = con.execute(
        f"select s.id, {P}rating_votes, {P}bayesian_rating, {P}rank_lists_reading, "
        f"{P}rank_lists_complete, {P}rank_lists_unfinished, s.popularity_global_current, s.status "
        f"from series s join e.series_vectors v on v.id = s.id"
    ).fetchall()
    con.close()
    if not any(num(r[2]) for r in rows):
        raise SystemExit("MangaUpdates columns are present but empty: that is the STANDARD dump")

    centre = statistics.median(num(r[2]) for r in rows if num(r[1]) in (1.0, 2.0) and num(r[2]))
    lists = [(r[0], (num(r[3]) or 0) + (num(r[4]) or 0) + (num(r[5]) or 0), num(r[5]) or 0) for r in rows]
    total_n = sum(n for _, n, _ in lists)
    pooled = sum(u for _, _, u in lists) / total_n if total_n else 0

    bayes = {
        r[0]: max(-1.5, min(2.5, b - centre))
        for r in rows
        if (votes := num(r[1])) and votes >= 1 and (b := num(r[2]))
    }
    drop = {
        sid: max(-2.0, min(1.0, -((un + args.drop_pseudo * pooled) / (n + args.drop_pseudo) - pooled) / args.drop_unit))
        for sid, n, un in lists
        if n > 0
    }
    meta = {r[0]: (r[6], r[7]) for r in rows}

    def popbin(sid):
        rank = meta[sid][0]
        return -1 if not rank else int(math.log(max(1, rank)) * 2)

    def residual(table, key):
        groups = defaultdict(list)
        for sid, v in table.items():
            groups[key(sid)].append(v)
        means = {k: statistics.mean(v) for k, v in groups.items()}
        return {sid: v - means[key(sid)] for sid, v in table.items()}

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    tables = (
        ("bayes", bayes),
        ("drop", drop),
        ("bayes-res", residual(bayes, popbin)),
        ("drop-res", residual(drop, lambda sid: (popbin(sid), meta[sid][1]))),
    )
    for name, table in tables:
        path = out_dir / f"mu-{name}.tsv"
        with path.open("w", encoding="utf-8", newline="\n") as f:
            for sid in sorted(table):
                f.write(f"{sid}\t{table[sid]:.4f}\n")
        vals = list(table.values())
        q = statistics.quantiles(vals, n=10)
        print(f"{name}: {len(vals)} of {len(rows)} index rows, mean {statistics.mean(vals):+.3f}, "
              f"sd {statistics.pstdev(vals):.3f}, deciles {' '.join(f'{x:+.2f}' for x in q)} -> {path}")
    print(f"bayes centre {centre:.3f}; pooled drop rate {pooled:.4f}")


if __name__ == "__main__":
    main()
