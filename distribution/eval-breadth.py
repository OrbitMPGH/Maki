"""Breadth gate: kept/lost/drift of second-taste facets and per-taste recall over picks dumps.

Usage: python distribution/eval-breadth.py <picks dir> <base> <variant> --dump <mangabaka.db> [--depth 40]
"""
import argparse
import glob
import os
from collections import Counter

from dist_common import bootstrap_ci, chunked, connect_ro, parse_json_list

GENRES = [
    "Action", "Adventure", "Comedy", "Drama", "Fantasy", "Romance", "Slice of Life", "Supernatural",
    "Mystery", "Psychological", "Sci-Fi", "Sports", "Horror", "Historical", "Ecchi", "Harem",
    "School Life", "Boys Love", "Girls Love", "Shoujo", "Seinen", "Josei", "Shounen", "Isekai",
]
FACETS = ["manhwa", "manhua", *GENRES]
BOOT_SEED = 20261120


def load_meta(ids, dump):
    meta, cells = {}, {}
    with connect_ro(dump) as con:
        for chunk in chunked(list(ids), 900):
            q = f"select id, type, genres from series where id in ({','.join('?' * len(chunk))})"
            for i, t, g in con.execute(q, chunk):
                gs = set(parse_json_list(g))
                meta[i] = {f for f in FACETS if f == t or f in gs}
                cells[i] = (t, "Action" if "Action" in gs else "Romance" if "Romance" in gs else "")
    return meta, cells


def shares(ids, meta):
    ids = [i for i in ids if i in meta]
    return {f: sum(f in meta[i] for i in ids) / len(ids) for f in FACETS} if ids else None


def read_picks(path):
    with open(path, encoding="utf-8") as fh:
        return {
            int(p[0]): {k: [int(x) for x in p[i].split(",") if x] for k, i in (("page", 1), ("next", 2), ("seeds", 3))}
            for line in fh if len(p := line.rstrip("\n").split(";")) >= 6
        }


def reader_scores(page, ref):
    second = [f for f in FACETS if 0.15 <= ref[f] <= 0.5]
    return (sum(min(page[f] / ref[f], 1) for f in second) / len(second), sum(page[f] < ref[f] / 3 for f in second) / len(second)) if second else None


def per_reader(rows, meta, cells, depth):
    out = {}
    for i, r in rows.items():
        if len(r["seeds"]) < 10 or (s := shares(r["seeds"], meta)) is None or (p := shares(r["page"][:depth], meta)) is None:
            continue
        rec = {"web": (s["manhwa"], p["manhwa"]), "action": (s["Action"], p["Action"])}
        if sc := reader_scores(p, s):
            rec["kept"], rec["lost"] = sc
        both = [f for f in FACETS if s[f] >= 0.05 or p[f] >= 0.05]
        rec["drift"] = sum(abs(p[f] - s[f]) for f in both) / len(both)
        if len(r["next"]) >= 5 and (n := shares(r["next"], meta)):
            if sc := reader_scores(p, n):
                rec["kept_next"], rec["lost_next"] = sc
            if sc := reader_scores(n, s):
                rec["next_kept_shelf"], rec["next_lost_shelf"] = sc
        page_set = set(r["page"][:depth])
        nxt = [x for x in r["next"] if x in meta]
        second, main_f = {f for f in FACETS if 0.15 <= s[f] <= 0.5}, {f for f in FACETS if s[f] > 0.5}
        for name, test in (("rec_second", lambda f: f & second), ("rec_outside", lambda f: (f & second) and not (f & main_f)), ("rec_main", lambda f: f & main_f)):
            if items := [x for x in nxt if test(meta[x])]:
                rec[name] = (sum(x in page_set for x in items), len(items))
        if counts := Counter(cells[seed] for seed in r["seeds"] if seed in cells):
            total = sum(counts.values())
            main_cell = max(counts, key=counts.get)
            side = {c for c, v in counts.items() if c != main_cell and v >= 3 and v / total >= 0.05}
            for name, test in (("cell_second", lambda c: c in side), ("cell_main", lambda c: c == main_cell)):
                if items := [x for x in r["next"] if x in cells and test(cells[x])]:
                    rec[name] = (sum(x in page_set for x in items), len(items))
        out[i] = rec
    return out


def recall_rows(pb, pv, common, keys, label):
    print(label)
    for key in keys:
        both = [i for i in common if key in pb[i] and key in pv[i]]
        if not both:
            continue
        nb, nv = sum(pb[i][key][0] for i in both), sum(pv[i][key][0] for i in both)
        total = sum(pb[i][key][1] for i in both)
        per = [i for i in both if pb[i][key][1] >= 3]
        line = f"  {key.split('_')[1]:7} pooled {total:5} next reads {nb / total:.4f} -> {nv / total:.4f} ({(nv - nb) / max(nb, 1):+.1%}); "
        if not per:
            print(line + "per reader (0 with 3+) n/a")
            continue
        rb_r = [pb[i][key][0] / pb[i][key][1] for i in per]
        rv_r = [pv[i][key][0] / pv[i][key][1] for i in per]
        m, lo, hi = bootstrap_ci([v - b for b, v in zip(rb_r, rv_r)], 2000, BOOT_SEED)
        print(line + f"per reader ({len(per)} with 3+) {sum(rb_r) / len(per):.4f} -> {sum(rv_r) / len(per):.4f} {m:+.4f} [{lo:+.4f}, {hi:+.4f}]")


def main():
    ap = argparse.ArgumentParser()
    for arg, kw in (("picks", {}), ("base", {}), ("variant", {}), ("--dump", {"required": True}), ("--depth", {"type": int, "default": 40})):
        ap.add_argument(arg, **kw)
    a = ap.parse_args()
    find_path = lambda v: next(p for p in glob.glob(os.path.join(a.picks, f"picks-{v}-*.tsv")) if "-" not in os.path.basename(p)[len(f"picks-{v}-"):])
    rb, rv = read_picks(find_path(a.base)), read_picks(find_path(a.variant))
    mismatched = [i for i in sorted(set(rb) & set(rv)) if sorted(rb[i]["seeds"]) != sorted(rv[i]["seeds"]) or sorted(rb[i]["next"]) != sorted(rv[i]["next"])]
    if mismatched:
        raise SystemExit(f"{a.base} and {a.variant} disagree on the seeds or held-out reads of {len(mismatched)} request(s) (first: {mismatched[0]}); the dumps are not from one run over the same requests")

    ids = {x for rows in (rb, rv) for r in rows.values() for x in (*r["page"][:a.depth], *r["next"], *r["seeds"])}
    meta, cells = load_meta(ids, a.dump)
    pb, pv = per_reader(rb, meta, cells, a.depth), per_reader(rv, meta, cells, a.depth)
    common = sorted(set(pb) & set(pv))
    print(f"readers {len(common)} (10+ seeds), depth {a.depth}\n{'metric':22}{'n':>6}{a.base:>10}{a.variant:>10}   diff [95%]")
    for key in ("kept", "lost", "drift", "kept_next", "lost_next"):
        if pairs := [(pb[i][key], pv[i][key]) for i in common if key in pb[i] and key in pv[i]]:
            m, lo, hi = bootstrap_ci([y - x for x, y in pairs], 2000, BOOT_SEED)
            print(f"{key:22}{len(pairs):6}{sum(x for x, _ in pairs) / len(pairs):10.3f}{sum(y for _, y in pairs) / len(pairs):10.3f}   {m:+.3f} [{lo:+.3f}, {hi:+.3f}]")
    if ref := [pb[i]["next_kept_shelf"] for i in common if "next_kept_shelf" in pb[i]]:
        refl = [pb[i]["next_lost_shelf"] for i in common if "next_lost_shelf" in pb[i]]
        print(f"{'next reads vs shelf':22}{len(ref):6}  kept {sum(ref) / len(ref):.3f}, lost {sum(refl) / len(refl):.3f}  (the readers themselves)")
    recall_rows(pb, pv, common, ("rec_second", "rec_outside", "rec_main"), f"per-taste recall@{a.depth} of held-out next reads (this script's facets)")
    recall_rows(pb, pv, common, ("cell_second", "cell_main"), f"per-taste recall@{a.depth}, lanes cells (type by Action/Romance/neither, by seed count)")
    for facet, key in (("webtoons", "web"), ("Action", "action")):
        if sub := [i for i in common if 0.15 <= pb[i][key][0] <= 0.5]:
            sh, b, v = (sum(src[i][key][idx] for i in sub) / len(sub) for src, idx in ((pb, 0), (pb, 1), (pv, 1)))
            m, lo, hi = bootstrap_ci([pv[i][key][1] - pb[i][key][1] for i in sub], 2000, BOOT_SEED)
            print(f"{facet} as a second taste: {len(sub)} readers, shelf {sh:.1%}, page {b:.1%} -> {v:.1%}, diff {m * 100:+.1f} [{lo * 100:+.1f}, {hi * 100:+.1f}] points")


if __name__ == "__main__":
    main()
