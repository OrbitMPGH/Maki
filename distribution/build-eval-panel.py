"""Builds the fixed stratified seed panel (dev + holdout) for judged single-seed evaluation."""

import argparse
import math
import random
import re
import sys
from collections import Counter, defaultdict
from contextlib import closing
from pathlib import Path

from dist_common import config_dir, connect_ro, parse_json_list

SEED = 20261115
BANDS = [("top1k", 1_000), ("1k-5k", 5_000), ("5k-20k", 20_000), ("20k-60k", 60_000)]
LINKS = re.compile(r"https?://\S+|\[([^\]]*)\]\([^)]*\)")


def band_of(rank: int) -> str | None:
    return next((name for name, upper in BANDS if rank <= upper), None)


def era_of(year: int) -> str:
    return "pre2005" if year < 2005 else "2005-17" if year < 2018 else "2018+"


def allocate(cells: dict[tuple, int], budget: int, floor: int) -> dict[tuple, int]:
    """A floor per populated cell, the rest by sqrt(size), largest remainder first."""
    quota = {c: min(floor, sz) for c, sz in cells.items()}
    left = budget - sum(quota.values())
    weights = {c: math.sqrt(sz) for c, sz in cells.items() if sz > quota[c]}
    total = sum(weights.values())
    shares = {c: left * w / total for c, w in weights.items()}
    for c, share in shares.items():
        quota[c] += min(int(share), cells[c] - quota[c])
    for c in sorted(shares, key=lambda c: shares[c] - int(shares[c]), reverse=True):
        if sum(quota.values()) >= budget:
            break
        if quota[c] < cells[c]:
            quota[c] += 1
    return quota


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--config", default=str(config_dir()))
    p.add_argument("--out", default=str(Path(__file__).with_name("eval-panel.tsv")))
    p.add_argument("--dev", type=int, default=300)
    p.add_argument("--holdout", type=int, default=100)
    args = p.parse_args()

    cfg = Path(args.config)
    with closing(connect_ro(cfg / "embeddings.db")) as idx:
        indexed = {r[0] for r in idx.execute("SELECT id FROM series_vectors")}

    cells: dict[tuple, list] = defaultdict(list)
    with closing(connect_ro(cfg / "mangabaka.db")) as dump:
        rows = dump.execute(
            "SELECT id, title, type, year, popularity_global_current, content_rating, description, tags_v2 "
            "FROM series WHERE state = 'active' AND merged_with IS NULL AND year IS NOT NULL "
            "AND type IN ('manga', 'manhwa', 'manhua', 'oel') AND popularity_global_current BETWEEN 1 AND 60000 "
            "ORDER BY id"
        )
        for sid, title, kind, year, rank, rating, desc, tags in rows:
            if sid not in indexed or rating == "pornographic":
                continue
            if len(LINKS.sub(lambda m: m.group(1) or "", desc or "").strip()) < 200:
                continue
            if sum(1 for t in parse_json_list(tags) if not t.get("is_spoiler")) < 3:
                continue
            kind = kind if kind in ("manga", "manhwa") else "manhua"
            cells[(band_of(rank), kind, era_of(year))].append((sid, rank, year, title))

    rng = random.Random(SEED)
    picked: list[tuple] = []
    for set_name, total, floor in (("dev", args.dev, 4), ("holdout", args.holdout, 1)):
        for band, _ in BANDS:
            in_band = {c: len(m) for c, m in cells.items() if c[0] == band and m}
            for cell, count in sorted(allocate(in_band, total // len(BANDS), floor).items()):
                members = cells[cell]
                rng.shuffle(members)
                picked.extend((sid, set_name, cell[0], cell[1], cell[2], rank, year, title)
                              for sid, rank, year, title in members[:count])
                del members[:count]

    band_order = [name for name, _ in BANDS]
    picked.sort(key=lambda r: (r[1], band_order.index(r[2]), r[3], r[4], r[0]))
    with open(args.out, "w", encoding="utf-8", newline="\n") as out:
        out.write("id\tset\tband\ttype\tera\trank\tyear\ttitle\n")
        for row in picked:
            out.write("\t".join(str(c).replace("\t", " ") for c in row) + "\n")

    for set_name in ("dev", "holdout"):
        members = [r for r in picked if r[1] == set_name]
        print(f"{set_name}: {len(members)} seeds")
        for band, _ in BANDS:
            in_band = [r for r in members if r[2] == band]
            print(f"  {band:8} {len(in_band):4}  {dict(Counter(r[3] for r in in_band))}  {dict(Counter(r[4] for r in in_band))}")
    print(f"written to {args.out}")


if __name__ == "__main__":
    sys.exit(main())
