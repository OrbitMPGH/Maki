"""Builds 24 deterministic public multi-taste synthetic shelves from mangabaka.db alone
(half visible to ShelfLanes, half in its single-format non-Action/Romance blind spot)."""

import argparse
import json
import random
from contextlib import closing
from pathlib import Path

from dist_common import config_dir, connect_ro, parse_json_list


def _st(name, typ, req, forbid, count, lo, hi):
    return {"name": name, "type": typ, "req": req, "forbid": forbid, "count": count, "min_rank": lo, "max_rank": hi}


def _arch(aid, label, vis, *strands):
    return {"id": aid, "label": label, "lanes_visible": vis, "strands": list(strands)}


ARCHETYPES = [
    # Mixed format & Action/Romance (visible to ShelfLanes)
    _arch("rom-manga-rom-act-manhwa-mid", "Romance manga majority with romance and action webtoon side tastes (mid-tier)", True,
          _st("Romance manga", "manga", ["Romance"], ["Action", "Boys Love", "Girls Love", "Horror"], 20, 300, 6000),
          _st("Romance manhwa", "manhwa", ["Romance"], ["Action", "Boys Love", "Girls Love"], 6, 500, 8000),
          _st("Action manhwa", "manhwa", ["Action"], ["Romance", "Boys Love", "Girls Love"], 4, 300, 6000)),
    _arch("rom-manga-rom-manhwa-niche", "Niche romance manga majority with niche romance webtoons", True,
          _st("Romance manga", "manga", ["Romance"], ["Action", "Boys Love", "Girls Love"], 18, 3000, 20000),
          _st("Romance manhwa", "manhwa", ["Romance"], ["Action", "Boys Love", "Girls Love"], 6, 3000, 20000)),
    _arch("act-manga-rom-manga-main", "Mainstream action manga with a romance manga side taste", True,
          _st("Action manga", "manga", ["Action"], ["Romance", "Boys Love", "Girls Love"], 18, 50, 2500),
          _st("Romance manga", "manga", ["Romance"], ["Action", "Boys Love", "Girls Love"], 6, 100, 4000)),
    _arch("act-manhwa-sol-manga-mid", "Action manhwa majority with slice-of-life manga side taste", True,
          _st("Action manhwa", "manhwa", ["Action"], ["Romance", "Slice of Life"], 18, 200, 6000),
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance"], 6, 300, 8000)),
    _arch("sol-manga-act-manhwa-mid", "Slice-of-life manga majority with action manhwa side taste", True,
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance"], 18, 300, 8000),
          _st("Action manhwa", "manhwa", ["Action"], ["Romance", "Slice of Life"], 6, 200, 6000)),
    _arch("rom-manhwa-fan-manhua-mid", "Romance manhwa majority with fantasy manhua side taste", True,
          _st("Romance manhwa", "manhwa", ["Romance"], ["Action", "Boys Love", "Girls Love"], 18, 300, 8000),
          _st("Fantasy Action manhua", "manhua", ["Action", "Fantasy"], ["Romance", "Boys Love"], 6, 500, 15000)),
    _arch("fan-manga-rom-manhwa-main", "Mainstream fantasy manga with romance manhwa side taste", True,
          _st("Fantasy manga", "manga", ["Fantasy"], ["Action", "Romance", "Boys Love"], 18, 100, 5000),
          _st("Romance manhwa", "manhwa", ["Romance"], ["Action", "Boys Love", "Girls Love"], 6, 200, 5000)),
    _arch("act-manga-hor-manga-mid", "Action manga majority with horror manga side taste", True,
          _st("Action manga", "manga", ["Action"], ["Horror", "Romance"], 18, 200, 6000),
          _st("Horror manga", "manga", ["Horror"], ["Action", "Romance"], 6, 300, 10000)),
    _arch("rom-manga-mys-manga-mid", "Romance manga majority with mystery manga side taste", True,
          _st("Romance manga", "manga", ["Romance"], ["Action", "Mystery", "Horror"], 18, 300, 7000),
          _st("Mystery manga", "manga", ["Mystery"], ["Action", "Romance"], 6, 300, 9000)),
    _arch("act-manga-spo-manga-mid", "Action manga majority with sports manga side taste", True,
          _st("Action manga", "manga", ["Action"], ["Sports", "Romance"], 18, 200, 6000),
          _st("Sports manga", "manga", ["Sports"], ["Action", "Romance"], 6, 200, 10000)),
    _arch("rom-manga-act-manga-niche", "Niche romance manga majority with niche action manga side taste", True,
          _st("Romance manga", "manga", ["Romance"], ["Action", "Boys Love", "Girls Love"], 18, 3000, 22000),
          _st("Action manga", "manga", ["Action"], ["Romance", "Boys Love", "Girls Love"], 6, 3000, 22000)),
    _arch("bl-manhwa-act-manga-mid", "Boys Love manhwa majority with action manga side taste", True,
          _st("Boys Love manhwa", "manhwa", ["Boys Love"], ["Action"], 18, 300, 10000),
          _st("Action manga", "manga", ["Action"], ["Boys Love", "Romance"], 6, 200, 6000)),
    # Same-format non-Action/Romance combinations (INVISIBLE to ShelfLanes)
    _arch("sol-manga-hor-manga-mid", "Slice-of-life manga majority with horror manga side taste", False,
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance", "Horror", "Psychological"], 18, 200, 8000),
          _st("Horror manga", "manga", ["Horror"], ["Action", "Romance", "Slice of Life", "Comedy"], 6, 200, 10000)),
    _arch("mys-manga-spo-manga-mid", "Mystery manga majority with sports manga side taste", False,
          _st("Mystery manga", "manga", ["Mystery"], ["Action", "Romance", "Sports"], 18, 200, 10000),
          _st("Sports manga", "manga", ["Sports"], ["Action", "Romance", "Mystery"], 6, 200, 10000)),
    _arch("fan-manga-scifi-manga-mid", "Fantasy manga majority with sci-fi manga side taste", False,
          _st("Fantasy manga", "manga", ["Fantasy"], ["Action", "Romance", "Sci-Fi"], 18, 200, 8000),
          _st("Sci-Fi manga", "manga", ["Sci-Fi"], ["Action", "Romance", "Fantasy"], 6, 200, 10000)),
    _arch("hist-manga-com-manga-mid", "Historical drama manga majority with slice-of-life comedy side taste", False,
          _st("Historical Drama manga", "manga", ["Historical", "Drama"], ["Action", "Romance", "Comedy"], 18, 300, 15000),
          _st("Comedy Slice of Life manga", "manga", ["Comedy", "Slice of Life"], ["Action", "Romance", "Historical", "Drama"], 6, 200, 8000)),
    _arch("spo-manga-sol-manga-main", "Sports manga majority with slice-of-life manga side taste", False,
          _st("Sports manga", "manga", ["Sports"], ["Action", "Romance", "Slice of Life"], 18, 100, 10000),
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance", "Sports"], 6, 100, 6000)),
    _arch("hor-manga-com-manga-niche", "Niche horror manga majority with niche comedy manga side taste", False,
          _st("Horror manga", "manga", ["Horror"], ["Action", "Romance", "Comedy"], 18, 2000, 20000),
          _st("Comedy manga", "manga", ["Comedy"], ["Action", "Romance", "Horror"], 6, 2000, 20000)),
    _arch("psy-manga-sol-manga-mid", "Psychological drama manga majority with cozy slice-of-life side taste", False,
          _st("Psychological manga", "manga", ["Psychological"], ["Action", "Romance", "Slice of Life", "Comedy"], 18, 200, 10000),
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance", "Psychological", "Horror"], 6, 200, 8000)),
    _arch("gl-manga-hor-manga-mid", "Girls Love manga majority with horror/mystery manga side taste", False,
          _st("Girls Love manga", "manga", ["Girls Love"], ["Action", "Romance", "Horror", "Mystery"], 14, 200, 15000),
          _st("Horror Mystery manga", "manga", ["Horror"], ["Action", "Romance", "Girls Love"], 6, 300, 10000)),
    _arch("bl-manga-psy-manga-mid", "Boys Love manga majority with psychological mystery manga side taste", False,
          _st("Boys Love manga", "manga", ["Boys Love"], ["Action", "Romance", "Mystery", "Horror"], 18, 300, 12000),
          _st("Mystery manga", "manga", ["Mystery"], ["Action", "Romance", "Boys Love"], 6, 300, 10000)),
    _arch("com-manga-mys-manga-niche", "Niche comedy manga majority with niche mystery manga side taste", False,
          _st("Comedy manga", "manga", ["Comedy"], ["Action", "Romance", "Mystery"], 18, 2500, 20000),
          _st("Mystery manga", "manga", ["Mystery"], ["Action", "Romance", "Comedy"], 6, 2500, 20000)),
    _arch("scifi-manga-hist-manga-mid", "Sci-Fi manga majority with historical drama manga side taste", False,
          _st("Sci-Fi manga", "manga", ["Sci-Fi"], ["Action", "Romance", "Historical"], 18, 200, 12000),
          _st("Historical Drama manga", "manga", ["Historical", "Drama"], ["Action", "Romance", "Sci-Fi"], 6, 300, 15000)),
    _arch("fan-sol-hor-3way-mid", "Three-taste non-Action/Romance shelf: Fantasy + Slice of Life + Horror manga", False,
          _st("Fantasy manga", "manga", ["Fantasy"], ["Action", "Romance", "Slice of Life", "Horror"], 16, 200, 8000),
          _st("Slice of Life manga", "manga", ["Slice of Life"], ["Action", "Romance", "Fantasy", "Horror"], 6, 200, 8000),
          _st("Horror manga", "manga", ["Horror"], ["Action", "Romance", "Fantasy", "Slice of Life"], 6, 200, 10000)),
]


def load_catalogue(cfg_dir: Path):
    with closing(connect_ro(cfg_dir / "embeddings.db")) as emb:
        indexed = {r[0] for r in emb.execute("SELECT id FROM series_vectors")}
    items = []
    with closing(connect_ro(cfg_dir / "mangabaka.db")) as dump:
        rows = dump.execute(
            "SELECT id, title, type, popularity_global_current, genres, tags_v2, description, content_rating, authors "
            "FROM series WHERE state = 'active' AND merged_with IS NULL AND type IN ('manga', 'manhwa', 'manhua') "
            "AND content_rating != 'pornographic' AND popularity_global_current BETWEEN 1 AND 30000"
        )
        for sid, title, kind, rank, graw, traw, desc, _, araw in rows:
            if sid not in indexed or not desc or len(desc) < 150:
                continue
            if sum(1 for t in parse_json_list(traw) if not t.get("is_spoiler")) < 3:
                continue
            items.append({
                "id": sid, "title": title or "", "type": kind, "rank": rank,
                "genres": set(parse_json_list(graw)), "authors": set(parse_json_list(araw)),
                "prefix": " ".join((title or "").lower().split()[:2]),
            })
    items.sort(key=lambda x: x["id"])
    return items


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config-dir", default=str(config_dir()))
    p.add_argument("--out", default="distribution/synthetic-shelves.tsv")
    p.add_argument("--seed", type=int, default=20261129)
    a = p.parse_args()

    rng = random.Random(a.seed)
    items = load_catalogue(Path(a.config_dir))
    print(f"Loaded {len(items):,} eligible public catalogue titles")

    out_rows = []
    for arch in ARCHETYPES:
        picked_ids, strand_meta = [], []
        used, used_authors, used_prefixes = set(), set(), set()
        total_cnt = sum(s["count"] for s in arch["strands"])
        for st in arch["strands"]:
            req, forb = set(st["req"]), set(st["forbid"])
            pool = [
                it for it in items
                if it["id"] not in used and it["type"] == st["type"]
                and st["min_rank"] <= it["rank"] <= st["max_rank"]
                and req.issubset(it["genres"]) and not (forb & it["genres"])
            ]
            rng.shuffle(pool)
            chosen = []
            for it in pool:
                if len(chosen) >= st["count"]:
                    break
                if (it["prefix"] and it["prefix"] in used_prefixes) or (it["authors"] & used_authors):
                    continue
                chosen.append(it)
                used.add(it["id"])
                if it["prefix"]:
                    used_prefixes.add(it["prefix"])
                used_authors.update(it["authors"])
            if len(chosen) < st["count"]:
                raise SystemExit(
                    f"Archetype {arch['id']} strand {st['name']} only found {len(chosen)} < {st['count']} distinct candidates"
                )
            ids = sorted(c["id"] for c in chosen)
            picked_ids.extend(ids)
            strand_meta.append({
                "name": st["name"], "type": st["type"], "req": st["req"], "forbid": st["forbid"],
                "count": len(ids), "share": round(len(ids) / total_cnt, 3), "seed_ids": ids,
            })
        out_rows.append((
            arch["id"], "1" if arch["lanes_visible"] else "0", arch["label"],
            json.dumps(strand_meta, ensure_ascii=False), ",".join(str(i) for i in picked_ids),
        ))
        print(f"  {arch['id']:32} lanes_vis={arch['lanes_visible']!s:5} total={len(picked_ids):2} "
              + ", ".join(f"{s['name']}={s['count']}" for s in strand_meta))

    out_path = Path(a.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("w", encoding="utf-8", newline="\n") as fh:
        fh.write("shelf_id\tlanes_visible\tlabel\tstrands_json\tseed_ids\n")
        for row in out_rows:
            fh.write("\t".join(row) + "\n")
    print(f"Wrote {len(out_rows)} public synthetic shelves to {out_path}")


if __name__ == "__main__":
    main()
