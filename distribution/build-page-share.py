"""Builds page-share.db from --build-pages --dump-picks outputs (one --picks per shelf kind).
Refuses grading runs and enforces consistent trainingFold / reserveSpec lineage."""

import argparse
import datetime
import json
import sqlite3
import sys
from contextlib import closing
from pathlib import Path

from dist_common import load_script


def training_fold(about):
    if (reserve := (about.get("reserveSpec") or "none").strip()) and reserve != "none":
        return f"reserve {reserve}"
    if about.get("foldUsers") != "all":
        return f"readers {about.get('foldUsers')}"
    if not about.get("buildPages"):
        return "channels off (no --build-pages)"
    if limited := {k: v for k, v in about.get("artifactFolds", {}).items() if v not in ("all", "off")}:
        return "; ".join(f"{k} {v}" for k, v in sorted(limited.items()))
    if limited_res := {k: v for k, v in about.get("artifactReserves", {}).items() if v not in ("none", "off", "", None)}:
        return "; ".join(f"{k} reserve {v}" for k, v in sorted(limited_res.items()))
    return "all"


def reserve_spec_of(abouts):
    specs, fold_users, splits = set(), set(), set()
    for about in abouts:
        if str(about.get("split") or "").strip().lower() == "reserve":
            sys.exit("error: input picks came from --split reserve (outer test readers) and must never build a page-share table")
        if about.get("legacyUnreservedArtifacts"):
            sys.exit("error: input picks were scored with --allow-legacy-unreserved-artifacts and cannot build a page-share table")
        if about.get("commonUnchecked"):
            sys.exit("error: input picks were scored with --common-unchecked and cannot build a page-share table")
        fold_users.add(str(about.get("foldUsers")))
        splits.add(str(about.get("split")))
        reserve = (about.get("reserveSpec") or "none").strip() or "none"
        specs.add(reserve)
        for art_name, art_val in sorted((about.get("artifactReserves") or {}).items()):
            if art_val not in (None, "", "off", "absent") and (norm := str(art_val).strip() or "none") != reserve:
                sys.exit(f"error: picks sidecar declares reserveSpec '{reserve}', but upstream {art_name} "
                         f"declares reserveSpec '{norm}'. Rebuild with matching --exclude-reserve.")
    for label, vals in (("reserveSpec", specs), ("foldUsers", fold_users), ("split", splits)):
        if len(vals) > 1:
            sys.exit(f"error: picks dumps disagree on {label}: {sorted(vals)}")
    return next(iter(specs), "none")


def read_dump(picks, args, overlap):
    sidecar = Path(picks).with_suffix(".json")
    if not sidecar.exists():
        sys.exit(f"error: {sidecar} is missing, so nothing says which readers and artifacts made these pages")
    about = json.loads(sidecar.read_text(encoding="utf-8"))
    if not about.get("shelfExcluded"):
        sys.exit(f"error: {sidecar} does not say the pages excluded each reader's whole shelf. Dump the pages again with --build-pages.")
    pages = overlap.load(picks, skip=args.skip, top=args.top)
    if any(held for _, held, _ in pages):
        sys.exit(f"error: {picks} holds held-out titles, so it came from a grading run. Dump it with --build-pages.")
    if len(pages) < args.min_readers:
        sys.exit(f"error: {picks} has {len(pages)} pages, fewer than --min-readers {args.min_readers}")
    return pages, about


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--picks", required=True, action="append", help="picks-<variant>-library.tsv; once per shelf kind")
    p.add_argument("--out", required=True)
    p.add_argument("--skip", type=int, default=0)
    p.add_argument("--top", type=int, default=40)
    p.add_argument("--min-open", type=int, default=30)
    p.add_argument("--min-readers", type=int, default=1000)
    p.add_argument("--combine", choices=("max", "pool"), default="max")
    p.add_argument("--bundle-version", default=None)
    args = p.parse_args()

    overlap = load_script("eval-overlap.py", "eval_overlap")
    dumps = [read_dump(picks, args, overlap) for picks in args.picks]
    if len(dumps) == 1:
        share = overlap.conditional(dumps[0][0], min_open=args.min_open)
    elif args.combine == "pool":
        share = overlap.conditional([pg for pages, _ in dumps for pg in pages], min_open=args.min_open)
    else:
        share = overlap.combine_max([overlap.conditional(pages, min_open=args.min_open) for pages, _ in dumps])

    abouts = [about for _, about in dumps]
    distinct_folds = sorted({training_fold(a) for a in abouts})
    if len(distinct_folds) > 1:
        sys.exit(f"error: picks dumps disagree on trainingFold: {distinct_folds}")
    fold = distinct_folds[0] if distinct_folds else "all"
    reserve = reserve_spec_of(abouts)
    joined = lambda key: "+".join(dict.fromkeys(str(a.get(key)) for a in abouts))

    out = Path(args.out)
    out.unlink(missing_ok=True)
    Path(f"{out}.provenance.json").unlink(missing_ok=True)

    meta = {
        "schemaVersion": "1", "formatVersion": "1",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "trainingFold": fold, "reserveSpec": reserve,
        "readers": str(sum(len(pages) for pages, _ in dumps)),
        "shelfStatus": "+".join(str(a.get("shelfStatus")) for a in abouts),
        "pageDepth": str(args.top), "minOpen": str(args.min_open),
        "engine": joined("variant"), "split": joined("split"),
    }
    if args.bundle_version:
        meta["bundleVersion"] = args.bundle_version
    if len(dumps) > 1:
        meta["combine"] = args.combine

    with closing(sqlite3.connect(out)) as conn:
        conn.executescript(
            "CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL);"
            "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);"
        )
        conn.executemany("INSERT INTO share VALUES (?, ?)", sorted((int(i), float(s)) for i, s in share.items()))
        conn.executemany("INSERT INTO meta VALUES (?, ?)", sorted(meta.items()))
        conn.commit()
        conn.execute("VACUUM")

    if fold != "all" or reserve != "none":
        parts = [overlap.provenance(picks, args.skip) for picks in args.picks]
        for part in parts:
            overlap.validate_provenance(part)
        prov = parts[0] if len(parts) == 1 else {
            "picks": [pt["picks"] for pt in parts], "skip": args.skip,
            "foldUsers": joined("foldUsers"), "reserveSpec": reserve, "split": joined("split"),
            "shelfStatus": meta["shelfStatus"], "combine": args.combine,
            "artifactFolds": overlap.merge_artifact_lineage(parts, "artifactFolds"),
            "artifactReserves": overlap.merge_artifact_lineage(parts, "artifactReserves"),
            "readerIds": sorted({r for pt in parts for r in pt.get("readerIds", [])}),
        }
        overlap.write_provenance(out, prov)

    top = sorted(share.items(), key=lambda kv: -kv[1])[:5]
    print(f"{len(share)} series from {meta['readers']} pages ({meta['shelfStatus']}) written to {out}")
    print(f"trainingFold: {fold}" + ("" if fold == "all" else "  (evaluation build: not publishable)"))
    print("highest shares: " + ", ".join(f"{i} {s:.3f}" for i, s in top))


if __name__ == "__main__":
    main()
