"""Builds the page-share table (page-share.db) from the engine's own Recommended pages.

The penalty (RecommenderTuning.CommonWeight) takes weight x share off a pick's score, where share is
how often that series lands on a reader's page. Only the engine can say that, so the table is made
in two steps: the eval harness writes pages for many readers, and this turns them into the artifact.

  1. Pages, from the repository root, with MAKI_CONFIG_DIR naming a config dir that holds the
     PUBLISHED artifacts (taste vectors, feel vectors, co-read graph; EASE at the path you pass) and
     the dump, once per shelf kind:
       dotnet run distribution/eval-reco-labels.cs -- library --work .artifacts/coread-graph.db \\
         --ease <published ease-table.db> --shelf-status CURRENT --split all --requests 3000 \\
         --app-parity --build-pages --dump-picks .artifacts/page-share-pages/current "pages:commonweight=0"
     and the same with --shelf-status COMPLETED into .artifacts/page-share-pages/completed.
     In library mode `pages` automatically uses the shipped Wave 2 `PersonalShelf` weights and
     eligible-only normalization (`--app-parity` matches `RecommendationService` compact paging).
     For the text-engine fallback table (`page-share-v2-latest`), pass `pages:commonweight=0,feelvectors=false`.
     No --fold-users: a published table comes from every reader, and --build-pages keeps co-read,
     the taste vectors and EASE on, which library mode otherwise forces off without a fold (the
     numbers that run prints are not results). --build-pages also holds nothing out: each reader's
     whole shelf seeds and is excluded from their page, as an install excludes its library, and the
     same shelf is the denominator below. EASE runs at the weight in `PersonalShelf` (16 when the table
     carries factors, else 8), the `pages` variant's default; pass `easeweight=` only to build a table for another engine.
     commonweight=0, because the table
     measures what everybody gets before the penalty acts; built from penalised pages it would hold
     the hub titles lower and the next build would penalise them less. The cap stays at its default.
     Both shelf kinds, because each has hubs of its own: a CURRENT-only table left the titles every
     finished shelf gets undamped, and that is what held feel vectors back on COMPLETED shelves.
     The `pages` variant runs the shipped RecommenderTuning, feel vectors and blind-spot lanes
     included, so the config dir must hold the published feel-vectors.db or the pages describe the
     text-vector engine.
  2. The artifact, each title keeping the larger of its two shares:
       python distribution/build-page-share.py \\
         --picks .artifacts/page-share-pages/current/picks-pages-library.tsv \\
         --picks .artifacts/page-share-pages/completed/picks-pages-library.tsv \\
         --combine max --out .artifacts/page-share-feel.db
     `--combine pool` (one share over every page) halves the CURRENT hubs and failed the CURRENT
     gates; it is kept for measurement.
  3. Pack and publish with `graph-artifact.cs pagesharefeel` / `pageshare`
     (`publish-graph.ps1 -Graph pagesharefeel` -> `page-share-feel-v2-latest`,
      `publish-graph.ps1 -Graph pageshare` -> `page-share-v2-latest`).

The share is conditional, as in `eval-overlap.py table`: of the readers who had not already read the
title, the share whose page held it, kept only where at least --min-open readers had not. A dump from
a grading run (part of each shelf held out, so a held-out title can sit on its own reader's page) is
refused. meta.trainingFold is `all` only when the pages came from every reader and every
reader-trained artifact behind them saw every reader (the `.json` the harness writes beside the dump
says which); anything else is an evaluation build that the installer and graph-artifact.cs refuse,
and gets `<out>.provenance.json` naming its readers so the eval harness can refuse it on them.
Rebuild the table whenever the ranking changes.

The pages are derived from AniList reading lists. The artifact holds only per-series shares.
"""
import argparse
import datetime
import importlib.util
import json
import os
import sqlite3
import sys
from pathlib import Path


def overlap_module():
    path = Path(__file__).with_name("eval-overlap.py")
    spec = importlib.util.spec_from_file_location("eval_overlap", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def training_fold(about, allow_reserved_ranker=False):
    folds = about.get("artifactFolds", {})
    reserves = about.get("artifactReserves", {})
    reserve = (about.get("reserveSpec") or "none").strip()
    if reserve and reserve != "none":
        return f"reserve {reserve}"
    if about.get("foldUsers") != "all":
        return f"readers {about.get('foldUsers')}"
    if not about.get("buildPages"):
        return "channels off (no --build-pages)"
    limited = {k: v for k, v in folds.items() if v not in ("all", "off")}
    if limited:
        return "; ".join(f"{k} {v}" for k, v in sorted(limited.items()))
    limited_res = {k: v for k, v in reserves.items()
                   if v not in ("none", "off", "", None) and not (allow_reserved_ranker and k == "ranker")}
    if limited_res:
        return "; ".join(f"{k} reserve {v}" for k, v in sorted(limited_res.items()))
    return "all"


def reserve_spec_of(abouts, allow_reserved_ranker=False):
    specs = set()
    fold_users = set()
    splits = set()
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
            if art_val in (None, "", "off", "absent"):
                continue
            norm_val = str(art_val).strip() or "none"
            # The shipped ranker keeps the reserve held out on purpose; its production table still
            # comes from every reader's pages, and only this one upstream may differ.
            if allow_reserved_ranker and art_name == "ranker" and reserve == "none":
                continue
            if norm_val != reserve:
                sys.exit(
                    f"error: picks sidecar declares reserveSpec '{reserve}', but upstream {art_name} "
                    f"declares reserveSpec '{norm_val}'. Rebuild with matching --exclude-reserve."
                )
    ordered = sorted(specs)
    if len(ordered) > 1:
        sys.exit(f"error: picks dumps disagree on reserveSpec: {ordered}")
    if len(fold_users) > 1:
        sys.exit(f"error: picks dumps disagree on foldUsers: {sorted(fold_users)}")
    if len(splits) > 1:
        sys.exit(f"error: picks dumps disagree on split: {sorted(splits)}")
    return ordered[0] if ordered else "none"


def read_dump(picks, args, overlap):
    """One dump's pages and the sidecar that says what made them, refusing a grading run."""
    sidecar = Path(picks).with_suffix(".json")
    if not sidecar.exists():
        sys.exit(f"error: {sidecar} is missing, so nothing says which readers and artifacts made these pages")
    about = json.loads(sidecar.read_text(encoding="utf-8"))
    if not about.get("shelfExcluded"):
        sys.exit(f"error: {sidecar} does not say the pages excluded each reader's whole shelf. A grading run holds "
                 "part of each shelf out, and a held-out title then counts as a pick for its own reader. "
                 "Dump the pages again with --build-pages.")
    pages = overlap.load(picks, skip=args.skip, top=args.top)
    if any(held for _, held, _ in pages):
        sys.exit(f"error: {picks} holds held-out titles, so it came from a grading run. Dump it with --build-pages.")
    if len(pages) < args.min_readers:
        sys.exit(f"error: {picks} has {len(pages)} pages, fewer than --min-readers {args.min_readers}")
    return pages, about


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--picks", required=True, action="append",
                        help="picks-<variant>-library.tsv from --dump-picks; once per shelf kind")
    parser.add_argument("--out", required=True)
    parser.add_argument("--skip", type=int, default=0, help="readers to leave out from the start of each dump")
    parser.add_argument("--top", type=int, default=40, help="the page: how many leading picks count")
    parser.add_argument("--min-open", type=int, default=30)
    parser.add_argument("--min-readers", type=int, default=1000, help="pages each dump must hold")
    parser.add_argument("--combine", choices=("max", "pool"), default="max",
                        help="with several dumps: each title's larger share (max) or one share over every page (pool)")
    parser.add_argument("--allow-reserved-ranker", action="store_true",
                        help="production table for the shipped ranker: its model may hold the reserve out "
                             "while the pages come from every reader")
    parser.add_argument("--bundle-version", default=None,
                        help="optional release bundle identifier recorded in meta.bundleVersion")
    args = parser.parse_args()

    overlap = overlap_module()
    dumps = [read_dump(picks, args, overlap) for picks in args.picks]
    if len(dumps) == 1:
        share = overlap.conditional(dumps[0][0], min_open=args.min_open)
    elif args.combine == "pool":
        share = overlap.conditional([page for pages, _ in dumps for page in pages], min_open=args.min_open)
    else:
        share = overlap.combine_max([overlap.conditional(pages, min_open=args.min_open) for pages, _ in dumps])
    abouts = [about for _, about in dumps]
    folds = [training_fold(about, args.allow_reserved_ranker) for about in abouts]
    distinct_folds = sorted(set(folds))
    if len(distinct_folds) > 1:
        sys.exit(f"error: picks dumps disagree on trainingFold: {distinct_folds}")
    fold = distinct_folds[0] if distinct_folds else "all"
    reserve = reserve_spec_of(abouts, args.allow_reserved_ranker)

    def joined(key):
        values = []
        for about in abouts:
            value = str(about.get(key))
            if value not in values:
                values.append(value)
        return "+".join(values)

    out = Path(args.out)
    if out.exists():
        out.unlink()
    stale = Path(str(out) + ".provenance.json")
    if stale.exists():
        stale.unlink()
    conn = sqlite3.connect(out)
    conn.execute("CREATE TABLE share (series_id INTEGER PRIMARY KEY, share REAL NOT NULL)")
    conn.execute("CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)")
    conn.executemany("INSERT INTO share VALUES (?, ?)", sorted((int(i), float(s)) for i, s in share.items()))
    meta = {
        "schemaVersion": "1",
        "formatVersion": "1",
        "generatedAt": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"),
        "trainingFold": fold,
        "reserveSpec": reserve,
        "readers": str(sum(len(pages) for pages, _ in dumps)),
        "shelfStatus": "+".join(str(about.get("shelfStatus")) for about in abouts),
        "pageDepth": str(args.top),
        "minOpen": str(args.min_open),
        "engine": joined("variant"),
        "split": joined("split"),
    }
    if args.bundle_version:
        meta["bundleVersion"] = args.bundle_version
    if args.allow_reserved_ranker:
        ranker_reserves = sorted({str((about.get("artifactReserves") or {}).get("ranker") or "off") for about in abouts})
        meta["rankerReserveSpec"] = "+".join(ranker_reserves)
    ranker_used = [about for about in abouts if str((about.get("artifactFolds") or {}).get("ranker") or "off") != "off"]
    if ranker_used:
        hashes = sorted({str(about.get("rankerPayloadSha256") or "") for about in abouts})
        if len(ranker_used) != len(abouts) or len(hashes) != 1 or not hashes[0]:
            sys.exit("error: every dump must come from the same ranker and record its rankerPayloadSha256 "
                     f"(found {hashes}); re-run the page dump with this eval-reco-labels.cs")
        meta["rankerPayloadSha256"] = hashes[0]
    if len(dumps) > 1:
        meta["combine"] = args.combine
    conn.executemany("INSERT INTO meta VALUES (?, ?)", sorted(meta.items()))
    conn.commit()
    conn.execute("VACUUM")
    conn.close()
    if fold != "all" or reserve != "none":
        parts = [overlap.provenance(picks, args.skip) for picks in args.picks]
        for part in parts:
            overlap.validate_provenance(part)
        about = parts[0] if len(parts) == 1 else {
            "picks": [part["picks"] for part in parts],
            "skip": args.skip,
            "foldUsers": joined("foldUsers"),
            "reserveSpec": reserve,
            "split": joined("split"),
            "shelfStatus": meta["shelfStatus"],
            "combine": args.combine,
            "artifactFolds": overlap.merge_artifact_lineage(parts, "artifactFolds"),
            "artifactReserves": overlap.merge_artifact_lineage(parts, "artifactReserves"),
            "readerIds": sorted({r for part in parts for r in part.get("readerIds", [])}),
        }
        overlap.write_provenance(out, about)

    top = sorted(share.items(), key=lambda kv: -kv[1])[:5]
    print(f"{len(share)} series from {meta['readers']} pages ({meta['shelfStatus']}) written to {out}")
    print(f"trainingFold: {fold}" + ("" if fold == "all" else "  (evaluation build: not publishable)"))
    print("highest shares: " + ", ".join(f"{i} {s:.3f}" for i, s in top))


if __name__ == "__main__":
    main()
