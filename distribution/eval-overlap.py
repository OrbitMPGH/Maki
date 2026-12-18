"""Cross-reader overlap of recommendation pages, and the page-frequency table built from it.

Reads the files `eval-reco-labels.cs library --dump-picks <dir>` writes: one line per reader,
`position;ranked ids;held-out ids;seed ids;other list entries;whole shelf`. A page that is the same
for everybody shows up here as a high pairwise Jaccard and a few titles on a large share of all
pages, which no relevance column sees. A dump from before the last field reads its shelf as the
seeds plus the held-out titles.

  python distribution/eval-overlap.py stats <picks.tsv> [--first N] [--top K] [--titles DUMP]
  python distribution/eval-overlap.py table <picks.tsv> [<picks.tsv> ...] --skip N --out <file> [--top K]
                                           [--combine max|pool]
  python distribution/eval-overlap.py compare <a.tsv> <b.tsv> [--first N] [--top K]

`stats`   mean pairwise Jaccard, how concentrated the slots are, and the most common titles.
`table`   id<TAB>share for every title on a page of the readers AFTER the first N, so the readers
          a penalty is graded on are not the ones it was measured from. The input for
          `commonpath` / PageFrequency. The share is conditional: pages of readers who had not
          already read the title that hold it, over those readers, because a title most readers
          own can only reach the few pages left and would look rare. A held-out title on its own
          reader's page is not counted. Writes `<out>.provenance.json` with the readers whose pages
          made the table (from the dump's `.json`), which eval-reco-labels.cs checks against the
          readers it grades. Several dumps (one per shelf kind, say COMPLETED and CURRENT) make
          one table: a reader inside the first N of ANY dump is graded and leaves every dump, since
          the same reader often has shelves of both kinds. `--combine max` (the default) takes each
          title's larger share across the dumps, so a hub of either shelf kind is held at the rate
          it hubs there; `pool` puts every page into one conditional share, which averages a hub
          of one kind down by the pages of the other. `--graded-from <picks...>` names dumps that
          add no pages but whose first N readers are graded too, for a one-kind table graded on
          both kinds.
`compare` paired difference in each reader's mean Jaccard against every other reader, with a
          bootstrap interval over readers.
"""
import argparse
import json
import random
import sqlite3
import sys
from collections import Counter
from pathlib import Path


def load(path, first=None, skip=0, top=40):
    pages = []
    with open(path, encoding="utf-8") as handle:
        for line in handle:
            cells = line.rstrip("\n").split(";")
            if len(cells) < 2:
                continue
            ids = [int(x) for x in cells[1].split(",") if x][:top]
            held = {int(x) for x in cells[2].split(",") if x} if len(cells) > 2 else set()
            seeds = {int(x) for x in cells[3].split(",") if x} if len(cells) > 3 else set()
            shelf = {int(x) for x in cells[5].split(",") if x} if len(cells) > 5 else seeds | held
            pages.append((ids, held, shelf))
    pages = pages[skip:]
    return pages[:first] if first else pages


def positions(path, skip=0):
    """The request position of each dumped page after --skip, in file order."""
    with open(path, encoding="utf-8") as handle:
        rows = [int(line.split(";", 1)[0]) for line in handle if ";" in line]
    return rows[skip:]


def provenance(picks, skip=0):
    """Which readers and artifacts made the pages after --skip, from the `.json` sidecar."""
    sidecar = Path(picks).with_suffix(".json")
    about = json.loads(sidecar.read_text(encoding="utf-8")) if sidecar.exists() else {}
    out = {
        "picks": Path(picks).name,
        "skip": skip,
        "foldUsers": about.get("foldUsers"),
        "reserveSpec": (about.get("reserveSpec") or "none").strip() or "none",
        "legacyUnreservedArtifacts": bool(about.get("legacyUnreservedArtifacts", False)),
        "commonUnchecked": bool(about.get("commonUnchecked", False)),
        "split": about.get("split"),
        "shelfStatus": about.get("shelfStatus"),
        "buildPages": bool(about.get("buildPages", False)),
        "requestDigest": about.get("requestDigest"),
        "artifactFolds": dict(about.get("artifactFolds") or {}),
        "artifactReserves": dict(about.get("artifactReserves") or {}),
    }
    readers = about.get("readerIds")
    if readers is not None:
        out["readerIds"] = [readers[i] for i in positions(picks, skip)]
    return out


def validate_provenance(part):
    """Refuse a dump whose reader split, unchecked override, or artifacts violate reserve provenance."""
    label = part.get("picks", "<unknown>")
    if str(part.get("split") or "").strip().lower() == "reserve":
        sys.exit(f"error: {label} came from --split reserve (outer test readers) and must never build a page-share table")
    if part.get("legacyUnreservedArtifacts"):
        sys.exit(f"error: {label} was scored with --allow-legacy-unreserved-artifacts and cannot build a page-share table")
    if part.get("commonUnchecked"):
        sys.exit(f"error: {label} was scored with --common-unchecked and cannot build a page-share table")
    reserve = (part.get("reserveSpec") or "none").strip() or "none"
    art_reserves = part.get("artifactReserves") or {}
    for art_name, art_val in sorted(art_reserves.items()):
        if art_val in (None, "", "off", "absent"):
            continue
        norm_val = str(art_val).strip() or "none"
        if norm_val != reserve:
            sys.exit(
                f"error: {label} declares reserveSpec '{reserve}', but upstream {art_name} artifact "
                f"declares reserveSpec '{norm_val}'. Rebuild with matching --exclude-reserve."
            )
    return reserve


def merge_artifact_lineage(parts, key):
    merged = {}
    for part in parts:
        for art_name, art_val in (part.get(key) or {}).items():
            if art_val in (None, "", "off", "absent"):
                continue
            prev = merged.get(art_name)
            if prev is None:
                merged[art_name] = art_val
            elif prev != art_val:
                sys.exit(f"error: combined dumps disagree on {key}.{art_name}: '{prev}' vs '{art_val}'")
    return merged


def write_provenance(table_path, about):
    path = Path(str(table_path) + ".provenance.json")
    path.write_text(json.dumps(about, indent=1) + "\n", encoding="utf-8")
    if "readerIds" not in about:
        print(f"warning: {Path(about['picks']).name} names no readers (a dump from an older harness), so {path.name} "
              "only records the fold, and the harness refuses this table on readers of that fold")
    return path


def frequency(pages):
    counts = Counter()
    for ids, _, _ in pages:
        counts.update(set(ids))
    return counts


def conditional(pages, min_open=30):
    """Of the readers who had not read a title, the share whose page held it."""
    owned = Counter()
    shown = Counter()
    for ids, _, shelf in pages:
        owned.update(shelf)
        shown.update(i for i in set(ids) if i not in shelf)
    n = len(pages)
    return {i: c / (n - owned[i]) for i, c in shown.items() if n - owned[i] >= min_open}


def reader_jaccard(pages):
    """Each reader's mean Jaccard against every other reader's page."""
    sets = [set(ids) for ids, _, _ in pages]
    n = len(sets)
    out = [0.0] * n
    for a in range(n):
        for b in range(a + 1, n):
            union = len(sets[a] | sets[b])
            j = len(sets[a] & sets[b]) / union if union else 0.0
            out[a] += j
            out[b] += j
    return [x / (n - 1) for x in out] if n > 1 else out


def titles_for(dump, ids):
    if not dump or not ids:
        return {}
    conn = sqlite3.connect(f"file:{dump}?mode=ro&immutable=1", uri=True)
    q = ",".join(str(i) for i in ids)
    return {
        row[0]: (row[1], row[2])
        for row in conn.execute(f"select id, title, popularity_global_current from series where id in ({q})")
    }


def stats(args):
    pages = load(args.picks, args.first, top=args.top)
    n = len(pages)
    counts = frequency(pages)
    slots = sum(len(ids) for ids, _, _ in pages)
    per_reader = reader_jaccard(pages)
    print(f"readers           {n}")
    print(f"mean pairwise Jaccard@{args.top}   {sum(per_reader) / n:.4f}")
    print(f"distinct titles   {len(counts)} over {slots} slots ({len(counts) / slots:.3f} per slot)")
    for bar in (0.5, 0.25, 0.10, 0.05):
        common = {i for i, c in counts.items() if c / n >= bar}
        taken = sum(1 for ids, _, _ in pages for i in ids if i in common)
        print(f"titles on >= {bar:.0%} of pages: {len(common):>4}, taking {taken / slots:.1%} of all slots")
    # The share of other readers who got the same title, averaged over slots: what a reader sees.
    shared = sum(counts[i] - 1 for ids, _, _ in pages for i in ids) / slots / max(1, n - 1)
    print(f"mean share of other pages holding a slot's title   {shared:.3f}")
    open_share = conditional(pages)
    if open_share:
        for bar in (0.5, 0.25):
            common = {i for i, v in open_share.items() if v >= bar}
            taken = sum(1 for ids, _, _ in pages for i in ids if i in common)
            print(f"titles on >= {bar:.0%} of the pages they could reach: {len(common):>4}, "
                  f"taking {taken / slots:.1%} of all slots")
    held_all = sum(len(h) for _, h, _ in pages)
    if held_all:
        common10 = {i for i, c in counts.items() if c / n >= 0.10}
        held_common = sum(1 for _, h, _ in pages for i in h if i in common10)
        hits = sum(1 for ids, h, _ in pages for i in ids if i in h)
        hits_common = sum(1 for ids, h, _ in pages for i in ids if i in h and i in common10)
        print(f"held-out titles that are >= 10% titles   {held_common / held_all:.1%}")
        print(f"hits@{args.top} that are >= 10% titles          {hits_common / max(1, hits):.1%} of {hits}")
    ranked = sorted(open_share.items(), key=lambda kv: -kv[1]) if open_share else counts.most_common()
    top = [i for i, _ in ranked[: args.show]]
    names = titles_for(args.titles, top)
    print()
    print("most common titles: share of pages, share of the pages of readers who had not read it,")
    print("mean rank when shown, popularity rank")
    for i in top:
        ranks = [ids.index(i) + 1 for ids, _, _ in pages if i in ids]
        title, pop = names.get(i, ("", ""))
        print(f"  {counts[i] / n:6.1%}  {open_share.get(i, 0):6.1%}  rank {sum(ranks) / len(ranks):5.1f}  "
              f"pop {pop!s:>6}  {i:>7}  {title}")


def reader_ids(picks):
    """Each dumped page's AniList id, in file order, or None for a dump that names no readers."""
    sidecar = Path(picks).with_suffix(".json")
    about = json.loads(sidecar.read_text(encoding="utf-8")) if sidecar.exists() else {}
    readers = about.get("readerIds")
    return None if readers is None else [readers[i] for i in positions(picks)]


def share_of(pages):
    n = len(pages)
    with_shelves = any(shelf for _, _, shelf in pages)
    return conditional(pages) if with_shelves else {i: c / n for i, c in frequency(pages).items()}


def combine_max(shares):
    """Each title's larger share across several tables."""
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
        share = share_of(pages)
        n = len(pages)
    else:
        ids = [reader_ids(picks) for picks in args.picks]
        others = [reader_ids(picks) for picks in args.graded_from]
        if any(each is None for each in ids + others):
            sys.exit("every dump must name its readers (readerIds in its .json) to make one table from several")
        parts = [provenance(picks, args.skip) for picks in args.picks]
        reserves = sorted({validate_provenance(part) for part in parts})
        if len(reserves) > 1:
            sys.exit(f"error: combined dumps disagree on reserveSpec: {reserves}")
        fold_users = sorted({str(part.get("foldUsers")) for part in parts})
        if len(fold_users) > 1:
            sys.exit(f"error: combined dumps disagree on foldUsers: {fold_users}")
        splits = sorted({str(part.get("split")) for part in parts})
        if len(splits) > 1:
            sys.exit(f"error: combined dumps disagree on split: {splits}")
        merged_reserves = merge_artifact_lineage(parts, "artifactReserves")
        merged_folds = merge_artifact_lineage(parts, "artifactFolds")

        graded = {reader for each in ids + others for reader in each[:args.skip]}
        kept = []
        for picks, each in zip(args.picks, ids):
            pages = load(picks, top=args.top)
            kept.append([(page, reader) for page, reader in zip(pages, each) if reader not in graded])
        if any(not dump for dump in kept):
            sys.exit("a dump has no readers left once the graded ones are removed")
        if args.combine == "pool":
            share = share_of([page for dump in kept for page, _ in dump])
        else:
            share = combine_max([share_of([page for page, _ in dump]) for dump in kept])
        n = sum(len(dump) for dump in kept)
        about = {
            "picks": [part["picks"] for part in parts],
            "gradedFrom": [Path(picks).name for picks in args.graded_from],
            "skip": args.skip,
            "foldUsers": fold_users[0],
            "reserveSpec": reserves[0],
            "split": splits[0],
            "shelfStatus": "+".join(str(part["shelfStatus"]) for part in parts),
            "combine": args.combine,
            "pages": [len(dump) for dump in kept],
            "gradedExcluded": len(graded),
            "requestDigest": [part["requestDigest"] for part in parts],
            "artifactFolds": merged_folds,
            "artifactReserves": merged_reserves,
            "readerIds": sorted({reader for dump in kept for _, reader in dump}),
        }
    with open(args.out, "w", encoding="utf-8", newline="\n") as out:
        for i, value in sorted(share.items(), key=lambda kv: -kv[1]):
            out.write(f"{i}\t{value:.6f}\n")
    sidecar = write_provenance(args.out, about)
    print(f"{len(share)} titles from {n} pages written to {args.out} (readers in {sidecar.name})")


def compare(args):
    a = reader_jaccard(load(args.a, args.first, top=args.top))
    b = reader_jaccard(load(args.b, args.first, top=args.top))
    n = min(len(a), len(b))
    diffs = [b[i] - a[i] for i in range(n)]
    rng = random.Random(20260827)
    boots = sorted(sum(rng.choice(diffs) for _ in range(n)) / n for _ in range(2000))
    print(f"Jaccard@{args.top}: a {sum(a[:n]) / n:.4f}  b {sum(b[:n]) / n:.4f}  "
          f"b - a {sum(diffs) / n:+.4f} [{boots[50]:+.4f}, {boots[1949]:+.4f}]  n {n}")


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="mode", required=True)
    s = sub.add_parser("stats")
    s.add_argument("picks")
    s.add_argument("--first", type=int)
    s.add_argument("--top", type=int, default=40)
    s.add_argument("--show", type=int, default=25)
    s.add_argument("--titles", help="mangabaka.db, to print titles beside ids")
    s.set_defaults(run=stats)
    t = sub.add_parser("table")
    t.add_argument("picks", nargs="+")
    t.add_argument("--skip", type=int, required=True)
    t.add_argument("--combine", choices=("max", "pool"), default="max")
    t.add_argument("--graded-from", nargs="*", default=[],
                   help="dumps of the other graded shelf kinds: their first --skip readers leave this table too")
    t.add_argument("--out", required=True)
    t.add_argument("--top", type=int, default=40)
    t.set_defaults(run=table)
    c = sub.add_parser("compare")
    c.add_argument("a")
    c.add_argument("b")
    c.add_argument("--first", type=int)
    c.add_argument("--top", type=int, default=40)
    c.set_defaults(run=compare)
    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
