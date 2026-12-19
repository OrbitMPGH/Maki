"""Cross-reader overlap of recommendation pages and conditional page-frequency table builder.

Subcommands: stats, table, compare. Also imported by distribution/build-page-share.py.
"""
import argparse
import json
import sys
from collections import Counter
from pathlib import Path

if str(Path(__file__).resolve().parent) not in sys.path:
    sys.path.insert(0, str(Path(__file__).resolve().parent))

from dist_common import bootstrap_ci, connect_ro

_SKIP_VALS = (None, "", "off", "absent")
_ints = lambda s: [int(x) for x in s.split(",") if x]


def _read_sidecar(picks):
    sidecar = Path(picks).with_suffix(".json")
    return json.loads(sidecar.read_text(encoding="utf-8")) if sidecar.exists() else {}


def load(path, first=None, skip=0, top=40):
    pages = []
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            if len(c := line.rstrip("\n").split(";")) < 2:
                continue
            held = set(_ints(c[2])) if len(c) > 2 else set()
            seeds = set(_ints(c[3])) if len(c) > 3 else set()
            shelf = set(_ints(c[5])) if len(c) > 5 else seeds | held
            pages.append((_ints(c[1])[:top], held, shelf))
    pages = pages[skip:]
    return pages[:first] if first else pages


def positions(path, skip=0):
    with open(path, encoding="utf-8") as fh:
        return [int(line.split(";", 1)[0]) for line in fh if ";" in line][skip:]


def provenance(picks, skip=0):
    about = _read_sidecar(picks)
    out = {
        "picks": Path(picks).name, "skip": skip, "foldUsers": about.get("foldUsers"),
        "reserveSpec": (about.get("reserveSpec") or "none").strip() or "none",
        "legacyUnreservedArtifacts": bool(about.get("legacyUnreservedArtifacts", False)),
        "commonUnchecked": bool(about.get("commonUnchecked", False)),
        "split": about.get("split"), "shelfStatus": about.get("shelfStatus"),
        "buildPages": bool(about.get("buildPages", False)), "requestDigest": about.get("requestDigest"),
        "artifactFolds": dict(about.get("artifactFolds") or {}),
        "artifactReserves": dict(about.get("artifactReserves") or {}),
    }
    if (readers := about.get("readerIds")) is not None:
        out["readerIds"] = [readers[i] for i in positions(picks, skip)]
    return out


def validate_provenance(part):
    label = part.get("picks", "<unknown>")
    if str(part.get("split") or "").strip().lower() == "reserve":
        sys.exit(f"error: {label} came from --split reserve (outer test readers) and must never build a page-share table")
    for flag, cli in (("legacyUnreservedArtifacts", "--allow-legacy-unreserved-artifacts"), ("commonUnchecked", "--common-unchecked")):
        if part.get(flag):
            sys.exit(f"error: {label} was scored with {cli} and cannot build a page-share table")
    reserve = (part.get("reserveSpec") or "none").strip() or "none"
    for art_name, art_val in sorted((part.get("artifactReserves") or {}).items()):
        if art_val not in _SKIP_VALS and (norm := str(art_val).strip() or "none") != reserve:
            sys.exit(f"error: {label} declares reserveSpec '{reserve}', but upstream {art_name} artifact declares reserveSpec '{norm}'. Rebuild with matching --exclude-reserve.")
    return reserve


def merge_artifact_lineage(parts, key):
    merged = {}
    for part in parts:
        for art_name, art_val in (part.get(key) or {}).items():
            if art_val not in _SKIP_VALS and merged.setdefault(art_name, art_val) != art_val:
                sys.exit(f"error: combined dumps disagree on {key}.{art_name}: '{merged[art_name]}' vs '{art_val}'")
    return merged


def write_provenance(table_path, about):
    path = Path(f"{table_path}.provenance.json")
    path.write_text(json.dumps(about, indent=1) + "\n", encoding="utf-8")
    if "readerIds" not in about:
        print(f"warning: {Path(about['picks']).name} names no readers (a dump from an older harness), so {path.name} only records the fold, and the harness refuses this table on readers of that fold")
    return path


def frequency(pages):
    counts = Counter()
    for ids, _, _ in pages:
        counts.update(set(ids))
    return counts


def conditional(pages, min_open=30):
    owned, shown = Counter(), Counter()
    for ids, _, shelf in pages:
        owned.update(shelf)
        shown.update(i for i in set(ids) if i not in shelf)
    n = len(pages)
    return {i: c / (n - owned[i]) for i, c in shown.items() if n - owned[i] >= min_open}


def reader_jaccard(pages):
    sets = [set(ids) for ids, _, _ in pages]
    n = len(sets)
    out = [0.0] * n
    for a in range(n):
        for b in range(a + 1, n):
            j = len(sets[a] & sets[b]) / u if (u := len(sets[a] | sets[b])) else 0.0
            out[a] += j
            out[b] += j
    return [x / (n - 1) for x in out] if n > 1 else out


def titles_for(dump, ids):
    if not dump or not ids:
        return {}
    with connect_ro(dump) as conn:
        q = ",".join(str(int(i)) for i in ids)
        return {row[0]: (row[1], row[2]) for row in conn.execute(f"select id, title, popularity_global_current from series where id in ({q})")}


def stats(args):
    pages = load(args.picks, args.first, top=args.top)
    n, counts, slots = len(pages), frequency(pages), sum(len(ids) for ids, _, _ in pages)
    print(f"readers           {n}\nmean pairwise Jaccard@{args.top}   {sum(reader_jaccard(pages)) / n:.4f}\ndistinct titles   {len(counts)} over {slots} slots ({len(counts) / slots:.3f} per slot)")
    for bar in (0.5, 0.25, 0.10, 0.05):
        common = {i for i, c in counts.items() if c / n >= bar}
        print(f"titles on >= {bar:.0%} of pages: {len(common):>4}, taking {sum(i in common for ids, _, _ in pages for i in ids) / slots:.1%} of all slots")
    shared = sum(counts[i] - 1 for ids, _, _ in pages for i in ids) / slots / max(1, n - 1)
    print(f"mean share of other pages holding a slot's title   {shared:.3f}")
    open_share = conditional(pages)
    for bar in ((0.5, 0.25) if open_share else ()):
        common = {i for i, v in open_share.items() if v >= bar}
        print(f"titles on >= {bar:.0%} of the pages they could reach: {len(common):>4}, taking {sum(i in common for ids, _, _ in pages for i in ids) / slots:.1%} of all slots")
    if held_all := sum(len(h) for _, h, _ in pages):
        common10 = {i for i, c in counts.items() if c / n >= 0.10}
        held_common = sum(i in common10 for _, h, _ in pages for i in h)
        hits = sum(i in h for ids, h, _ in pages for i in ids)
        hits_common = sum(i in h and i in common10 for ids, h, _ in pages for i in ids)
        print(f"held-out titles that are >= 10% titles   {held_common / held_all:.1%}\nhits@{args.top} that are >= 10% titles          {hits_common / max(1, hits):.1%} of {hits}")
    ranked = sorted(open_share.items(), key=lambda kv: -kv[1]) if open_share else counts.most_common()
    top = [i for i, _ in ranked[: args.show]]
    names = titles_for(args.titles, top)
    print("\nmost common titles: share of pages, share of the pages of readers who had not read it,\nmean rank when shown, popularity rank")
    for i in top:
        ranks = [ids.index(i) + 1 for ids, _, _ in pages if i in ids]
        title, pop = names.get(i, ("", ""))
        print(f"  {counts[i] / n:6.1%}  {open_share.get(i, 0):6.1%}  rank {sum(ranks) / len(ranks):5.1f}  pop {pop!s:>6}  {i:>7}  {title}")


def reader_ids(picks):
    readers = _read_sidecar(picks).get("readerIds")
    return None if readers is None else [readers[i] for i in positions(picks)]


def share_of(pages):
    return conditional(pages) if any(shelf for _, _, shelf in pages) else {i: c / len(pages) for i, c in frequency(pages).items()}


def combine_max(shares):
    out = {}
    for share in shares:
        for i, value in share.items():
            out[i] = max(value, out.get(i, 0.0))
    return out


def table(args):
    if len(args.picks) == 1 and not args.graded_from:
        pages = load(args.picks[0], skip=args.skip, top=args.top)
        if not pages:
            sys.exit("no readers left after --skip")
        about = provenance(args.picks[0], args.skip)
        validate_provenance(about)
        share, n = share_of(pages), len(pages)
    else:
        ids, others = [reader_ids(p) for p in args.picks], [reader_ids(p) for p in args.graded_from]
        if any(each is None for each in ids + others):
            sys.exit("every dump must name its readers (readerIds in its .json) to make one table from several")
        parts = [provenance(p, args.skip) for p in args.picks]
        reserves = sorted({validate_provenance(part) for part in parts})
        if len(reserves) > 1:
            sys.exit(f"error: combined dumps disagree on reserveSpec: {reserves}")
        vals = {}
        for field in ("foldUsers", "split"):
            uniq = sorted({str(part.get(field)) for part in parts})
            if len(uniq) > 1:
                sys.exit(f"error: combined dumps disagree on {field}: {uniq}")
            vals[field] = uniq[0]
        graded = {reader for each in ids + others for reader in each[:args.skip]}
        kept = [[(pg, r) for pg, r in zip(load(p, top=args.top), each) if r not in graded] for p, each in zip(args.picks, ids)]
        if any(not d for d in kept):
            sys.exit("a dump has no readers left once the graded ones are removed")
        share = share_of([pg for d in kept for pg, _ in d]) if args.combine == "pool" else combine_max([share_of([pg for pg, _ in d]) for d in kept])
        n = sum(len(d) for d in kept)
        about = {
            "picks": [p["picks"] for p in parts], "gradedFrom": [Path(p).name for p in args.graded_from],
            "skip": args.skip, "foldUsers": vals["foldUsers"], "reserveSpec": reserves[0], "split": vals["split"],
            "shelfStatus": "+".join(str(p["shelfStatus"]) for p in parts), "combine": args.combine,
            "pages": [len(d) for d in kept], "gradedExcluded": len(graded), "requestDigest": [p["requestDigest"] for p in parts],
            "artifactFolds": merge_artifact_lineage(parts, "artifactFolds"), "artifactReserves": merge_artifact_lineage(parts, "artifactReserves"),
            "readerIds": sorted({r for d in kept for _, r in d}),
        }
    with open(args.out, "w", encoding="utf-8", newline="\n") as out:
        out.writelines(f"{i}\t{v:.6f}\n" for i, v in sorted(share.items(), key=lambda kv: -kv[1]))
    sidecar = write_provenance(args.out, about)
    print(f"{len(share)} titles from {n} pages written to {args.out} (readers in {sidecar.name})")


def compare(args):
    a, b = reader_jaccard(load(args.a, args.first, top=args.top)), reader_jaccard(load(args.b, args.first, top=args.top))
    n = min(len(a), len(b))
    m, lo, hi = bootstrap_ci([b[i] - a[i] for i in range(n)], 2000, 20260827)
    print(f"Jaccard@{args.top}: a {sum(a[:n]) / n:.4f}  b {sum(b[:n]) / n:.4f}  b - a {m:+.4f} [{lo:+.4f}, {hi:+.4f}]  n {n}")


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="mode", required=True)
    cmds = {
        "stats": (stats, [("picks", {}), ("--first", {"type": int}), ("--top", {"type": int, "default": 40}), ("--show", {"type": int, "default": 25}), ("--titles", {"help": "mangabaka.db, to print titles beside ids"})]),
        "table": (table, [("picks", {"nargs": "+"}), ("--skip", {"type": int, "required": True}), ("--combine", {"choices": ("max", "pool"), "default": "max"}), ("--graded-from", {"nargs": "*", "default": []}), ("--out", {"required": True}), ("--top", {"type": int, "default": 40})]),
        "compare": (compare, [("a", {}), ("b", {}), ("--first", {"type": int}), ("--top", {"type": int, "default": 40})]),
    }
    for name, (fn, opts) in cmds.items():
        sp = sub.add_parser(name)
        for arg, kw in opts:
            sp.add_argument(arg, **kw)
        sp.set_defaults(run=fn)
    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
