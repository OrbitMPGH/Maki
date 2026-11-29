"""Builds a fixed set of public, multi-taste synthetic shelves from mangabaka.db alone.

    python distribution/build-synthetic-shelves.py --out distribution/synthetic-shelves.tsv

WHY THIS EXISTS
Evaluating "what this reader most likely wants to read next, by feel, keeping minority tastes"
needs whole-shelf and whole-page judgements. Real AniList reading lists in coread-graph.db are
private per-user data and must never leave the machine. These shelves are constructed strictly
from public catalogue metadata (type, genres, popularity band, description length) so they can
be checked into the repo and judged whole-page by an external LLM judge with zero user data.

Half the archetypes are visible to ShelfLanes (type x Action/Romance/neither), and half are
same-format non-Action/Romance combinations that ShelfLanes lumps into one bucket, so the
benchmark tests both what the current engine already tries to protect and what it cannot see.
"""
import argparse
import json
import os
import random
import sqlite3
from pathlib import Path


ARCHETYPES = [
    # --- Mixed format & Action/Romance (visible to ShelfLanes) ---
    {
        "id": "rom-manga-rom-act-manhwa-mid",
        "label": "Romance manga majority with romance and action webtoon side tastes (mid-tier)",
        "lanes_visible": True,
        "strands": [
            {"name": "Romance manga", "type": "manga", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love", "Horror"], "count": 20, "min_rank": 300, "max_rank": 6000},
            {"name": "Romance manhwa", "type": "manhwa", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 6, "min_rank": 500, "max_rank": 8000},
            {"name": "Action manhwa", "type": "manhwa", "req": ["Action"], "forbid": ["Romance", "Boys Love", "Girls Love"], "count": 4, "min_rank": 300, "max_rank": 6000},
        ],
    },
    {
        "id": "rom-manga-rom-manhwa-niche",
        "label": "Niche romance manga majority with niche romance webtoons",
        "lanes_visible": True,
        "strands": [
            {"name": "Romance manga", "type": "manga", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 18, "min_rank": 3000, "max_rank": 20000},
            {"name": "Romance manhwa", "type": "manhwa", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 6, "min_rank": 3000, "max_rank": 20000},
        ],
    },
    {
        "id": "act-manga-rom-manga-main",
        "label": "Mainstream action manga with a romance manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Action manga", "type": "manga", "req": ["Action"], "forbid": ["Romance", "Boys Love", "Girls Love"], "count": 18, "min_rank": 50, "max_rank": 2500},
            {"name": "Romance manga", "type": "manga", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 6, "min_rank": 100, "max_rank": 4000},
        ],
    },
    {
        "id": "act-manhwa-sol-manga-mid",
        "label": "Action manhwa majority with slice-of-life manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Action manhwa", "type": "manhwa", "req": ["Action"], "forbid": ["Romance", "Slice of Life"], "count": 18, "min_rank": 200, "max_rank": 6000},
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance"], "count": 6, "min_rank": 300, "max_rank": 8000},
        ],
    },
    {
        "id": "sol-manga-act-manhwa-mid",
        "label": "Slice-of-life manga majority with action manhwa side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance"], "count": 18, "min_rank": 300, "max_rank": 8000},
            {"name": "Action manhwa", "type": "manhwa", "req": ["Action"], "forbid": ["Romance", "Slice of Life"], "count": 6, "min_rank": 200, "max_rank": 6000},
        ],
    },
    {
        "id": "rom-manhwa-fan-manhua-mid",
        "label": "Romance manhwa majority with fantasy manhua side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Romance manhwa", "type": "manhwa", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 18, "min_rank": 300, "max_rank": 8000},
            {"name": "Fantasy Action manhua", "type": "manhua", "req": ["Action", "Fantasy"], "forbid": ["Romance", "Boys Love"], "count": 6, "min_rank": 500, "max_rank": 15000},
        ],
    },
    {
        "id": "fan-manga-rom-manhwa-main",
        "label": "Mainstream fantasy manga with romance manhwa side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Fantasy manga", "type": "manga", "req": ["Fantasy"], "forbid": ["Action", "Romance", "Boys Love"], "count": 18, "min_rank": 100, "max_rank": 5000},
            {"name": "Romance manhwa", "type": "manhwa", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 6, "min_rank": 200, "max_rank": 5000},
        ],
    },
    {
        "id": "act-manga-hor-manga-mid",
        "label": "Action manga majority with horror manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Action manga", "type": "manga", "req": ["Action"], "forbid": ["Horror", "Romance"], "count": 18, "min_rank": 200, "max_rank": 6000},
            {"name": "Horror manga", "type": "manga", "req": ["Horror"], "forbid": ["Action", "Romance"], "count": 6, "min_rank": 300, "max_rank": 10000},
        ],
    },
    {
        "id": "rom-manga-mys-manga-mid",
        "label": "Romance manga majority with mystery manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Romance manga", "type": "manga", "req": ["Romance"], "forbid": ["Action", "Mystery", "Horror"], "count": 18, "min_rank": 300, "max_rank": 7000},
            {"name": "Mystery manga", "type": "manga", "req": ["Mystery"], "forbid": ["Action", "Romance"], "count": 6, "min_rank": 300, "max_rank": 9000},
        ],
    },
    {
        "id": "act-manga-spo-manga-mid",
        "label": "Action manga majority with sports manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Action manga", "type": "manga", "req": ["Action"], "forbid": ["Sports", "Romance"], "count": 18, "min_rank": 200, "max_rank": 6000},
            {"name": "Sports manga", "type": "manga", "req": ["Sports"], "forbid": ["Action", "Romance"], "count": 6, "min_rank": 200, "max_rank": 10000},
        ],
    },
    {
        "id": "rom-manga-act-manga-niche",
        "label": "Niche romance manga majority with niche action manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Romance manga", "type": "manga", "req": ["Romance"], "forbid": ["Action", "Boys Love", "Girls Love"], "count": 18, "min_rank": 3000, "max_rank": 22000},
            {"name": "Action manga", "type": "manga", "req": ["Action"], "forbid": ["Romance", "Boys Love", "Girls Love"], "count": 6, "min_rank": 3000, "max_rank": 22000},
        ],
    },
    {
        "id": "bl-manhwa-act-manga-mid",
        "label": "Boys Love manhwa majority with action manga side taste",
        "lanes_visible": True,
        "strands": [
            {"name": "Boys Love manhwa", "type": "manhwa", "req": ["Boys Love"], "forbid": ["Action"], "count": 18, "min_rank": 300, "max_rank": 10000},
            {"name": "Action manga", "type": "manga", "req": ["Action"], "forbid": ["Boys Love", "Romance"], "count": 6, "min_rank": 200, "max_rank": 6000},
        ],
    },
    # --- Same-format non-Action/Romance combinations (INVISIBLE to ShelfLanes) ---
    {
        "id": "sol-manga-hor-manga-mid",
        "label": "Slice-of-life manga majority with horror manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance", "Horror", "Psychological"], "count": 18, "min_rank": 200, "max_rank": 8000},
            {"name": "Horror manga", "type": "manga", "req": ["Horror"], "forbid": ["Action", "Romance", "Slice of Life", "Comedy"], "count": 6, "min_rank": 200, "max_rank": 10000},
        ],
    },
    {
        "id": "mys-manga-spo-manga-mid",
        "label": "Mystery manga majority with sports manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Mystery manga", "type": "manga", "req": ["Mystery"], "forbid": ["Action", "Romance", "Sports"], "count": 18, "min_rank": 200, "max_rank": 10000},
            {"name": "Sports manga", "type": "manga", "req": ["Sports"], "forbid": ["Action", "Romance", "Mystery"], "count": 6, "min_rank": 200, "max_rank": 10000},
        ],
    },
    {
        "id": "fan-manga-scifi-manga-mid",
        "label": "Fantasy manga majority with sci-fi manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Fantasy manga", "type": "manga", "req": ["Fantasy"], "forbid": ["Action", "Romance", "Sci-Fi"], "count": 18, "min_rank": 200, "max_rank": 8000},
            {"name": "Sci-Fi manga", "type": "manga", "req": ["Sci-Fi"], "forbid": ["Action", "Romance", "Fantasy"], "count": 6, "min_rank": 200, "max_rank": 10000},
        ],
    },
    {
        "id": "hist-manga-com-manga-mid",
        "label": "Historical drama manga majority with slice-of-life comedy side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Historical Drama manga", "type": "manga", "req": ["Historical", "Drama"], "forbid": ["Action", "Romance", "Comedy"], "count": 18, "min_rank": 300, "max_rank": 15000},
            {"name": "Comedy Slice of Life manga", "type": "manga", "req": ["Comedy", "Slice of Life"], "forbid": ["Action", "Romance", "Historical", "Drama"], "count": 6, "min_rank": 200, "max_rank": 8000},
        ],
    },
    {
        "id": "spo-manga-sol-manga-main",
        "label": "Sports manga majority with slice-of-life manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Sports manga", "type": "manga", "req": ["Sports"], "forbid": ["Action", "Romance", "Slice of Life"], "count": 18, "min_rank": 100, "max_rank": 10000},
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance", "Sports"], "count": 6, "min_rank": 100, "max_rank": 6000},
        ],
    },
    {
        "id": "hor-manga-com-manga-niche",
        "label": "Niche horror manga majority with niche comedy manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Horror manga", "type": "manga", "req": ["Horror"], "forbid": ["Action", "Romance", "Comedy"], "count": 18, "min_rank": 2000, "max_rank": 20000},
            {"name": "Comedy manga", "type": "manga", "req": ["Comedy"], "forbid": ["Action", "Romance", "Horror"], "count": 6, "min_rank": 2000, "max_rank": 20000},
        ],
    },
    {
        "id": "psy-manga-sol-manga-mid",
        "label": "Psychological drama manga majority with cozy slice-of-life side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Psychological manga", "type": "manga", "req": ["Psychological"], "forbid": ["Action", "Romance", "Slice of Life", "Comedy"], "count": 18, "min_rank": 200, "max_rank": 10000},
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance", "Psychological", "Horror"], "count": 6, "min_rank": 200, "max_rank": 8000},
        ],
    },
    {
        "id": "gl-manga-hor-manga-mid",
        "label": "Girls Love manga majority with horror/mystery manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Girls Love manga", "type": "manga", "req": ["Girls Love"], "forbid": ["Action", "Romance", "Horror", "Mystery"], "count": 14, "min_rank": 200, "max_rank": 15000},
            {"name": "Horror Mystery manga", "type": "manga", "req": ["Horror"], "forbid": ["Action", "Romance", "Girls Love"], "count": 6, "min_rank": 300, "max_rank": 10000},
        ],
    },
    {
        "id": "bl-manga-psy-manga-mid",
        "label": "Boys Love manga majority with psychological mystery manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Boys Love manga", "type": "manga", "req": ["Boys Love"], "forbid": ["Action", "Romance", "Mystery", "Horror"], "count": 18, "min_rank": 300, "max_rank": 12000},
            {"name": "Mystery manga", "type": "manga", "req": ["Mystery"], "forbid": ["Action", "Romance", "Boys Love"], "count": 6, "min_rank": 300, "max_rank": 10000},
        ],
    },
    {
        "id": "com-manga-mys-manga-niche",
        "label": "Niche comedy manga majority with niche mystery manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Comedy manga", "type": "manga", "req": ["Comedy"], "forbid": ["Action", "Romance", "Mystery"], "count": 18, "min_rank": 2500, "max_rank": 20000},
            {"name": "Mystery manga", "type": "manga", "req": ["Mystery"], "forbid": ["Action", "Romance", "Comedy"], "count": 6, "min_rank": 2500, "max_rank": 20000},
        ],
    },
    {
        "id": "scifi-manga-hist-manga-mid",
        "label": "Sci-Fi manga majority with historical drama manga side taste",
        "lanes_visible": False,
        "strands": [
            {"name": "Sci-Fi manga", "type": "manga", "req": ["Sci-Fi"], "forbid": ["Action", "Romance", "Historical"], "count": 18, "min_rank": 200, "max_rank": 12000},
            {"name": "Historical Drama manga", "type": "manga", "req": ["Historical", "Drama"], "forbid": ["Action", "Romance", "Sci-Fi"], "count": 6, "min_rank": 300, "max_rank": 15000},
        ],
    },
    {
        "id": "fan-sol-hor-3way-mid",
        "label": "Three-taste non-Action/Romance shelf: Fantasy + Slice of Life + Horror manga",
        "lanes_visible": False,
        "strands": [
            {"name": "Fantasy manga", "type": "manga", "req": ["Fantasy"], "forbid": ["Action", "Romance", "Slice of Life", "Horror"], "count": 16, "min_rank": 200, "max_rank": 8000},
            {"name": "Slice of Life manga", "type": "manga", "req": ["Slice of Life"], "forbid": ["Action", "Romance", "Fantasy", "Horror"], "count": 6, "min_rank": 200, "max_rank": 8000},
            {"name": "Horror manga", "type": "manga", "req": ["Horror"], "forbid": ["Action", "Romance", "Fantasy", "Slice of Life"], "count": 6, "min_rank": 200, "max_rank": 10000},
        ],
    },
]


def load_catalogue(config_dir: Path):
    emb = sqlite3.connect(f"file:{config_dir / 'embeddings.db'}?mode=ro", uri=True)
    indexed = {r[0] for r in emb.execute("SELECT id FROM series_vectors")}
    emb.close()

    dump = sqlite3.connect(f"file:{config_dir / 'mangabaka.db'}?mode=ro", uri=True)
    rows = dump.execute(
        """SELECT id, title, type, popularity_global_current, genres, tags_v2, description, content_rating, authors
           FROM series
           WHERE state = 'active' AND merged_with IS NULL
             AND type IN ('manga', 'manhwa', 'manhua')
             AND content_rating != 'pornographic'
             AND popularity_global_current BETWEEN 1 AND 30000"""
    )
    items = []
    for sid, title, kind, rank, genres_raw, tags_raw, desc, rating, authors_raw in rows:
        if sid not in indexed:
            continue
        if not desc or len(desc) < 150:
            continue
        tags = json.loads(tags_raw or "[]")
        if sum(1 for t in tags if not t.get("is_spoiler")) < 3:
            continue
        genres = set(json.loads(genres_raw or "[]"))
        authors = set(json.loads(authors_raw or "[]"))
        prefix = " ".join((title or "").lower().split()[:2])
        items.append({
            "id": sid,
            "title": title or "",
            "type": kind,
            "rank": rank,
            "genres": genres,
            "authors": authors,
            "prefix": prefix,
        })
    dump.close()
    items.sort(key=lambda x: x["id"])
    return items


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config-dir", default=os.environ.get("MAKI_CONFIG_DIR", ".simulated"))
    p.add_argument("--out", default="distribution/synthetic-shelves.tsv")
    p.add_argument("--seed", type=int, default=20261129)
    a = p.parse_args()

    rng = random.Random(a.seed)
    items = load_catalogue(Path(a.config_dir))
    print(f"Loaded {len(items):,} eligible public catalogue titles")

    out_rows = []
    for arch in ARCHETYPES:
        picked_ids = []
        strand_meta = []
        used = set()
        used_authors = set()
        used_prefixes = set()
        for st in arch["strands"]:
            req = set(st["req"])
            forb = set(st["forbid"])
            pool = [
                it for it in items
                if it["id"] not in used
                and it["type"] == st["type"]
                and st["min_rank"] <= it["rank"] <= st["max_rank"]
                and req.issubset(it["genres"])
                and not (forb & it["genres"])
            ]
            rng.shuffle(pool)
            chosen = []
            for it in pool:
                if len(chosen) >= st["count"]:
                    break
                if it["prefix"] and it["prefix"] in used_prefixes:
                    continue
                if it["authors"] and (it["authors"] & used_authors):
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
                "name": st["name"],
                "type": st["type"],
                "req": st["req"],
                "forbid": st["forbid"],
                "count": len(ids),
                "share": round(len(ids) / sum(s["count"] for s in arch["strands"]), 3),
                "seed_ids": ids,
            })
        out_rows.append((
            arch["id"],
            "1" if arch["lanes_visible"] else "0",
            arch["label"],
            json.dumps(strand_meta, ensure_ascii=False),
            ",".join(str(i) for i in picked_ids),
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
