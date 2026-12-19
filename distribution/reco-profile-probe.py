"""Held-out AniList reading lists as Maki libraries for RecommendationServiceProfileProbe.

Subcommands: select, prepare, report. Keep --out git-ignored (third-party AniList data).
"""
import argparse
import json
import math
import random
import shutil
import sys
from collections import Counter, defaultdict
from pathlib import Path

from dist_common import connect_ro, parse_fold_spec, parse_json_list, read_meta, read_picks_file
from user_partition import user_fold

READ = ("COMPLETED", "REPEATING", "CURRENT", "PAUSED")
PRIORITY = {"COMPLETED": 0, "REPEATING": 1, "CURRENT": 2, "PAUSED": 3, "DROPPED": 4, "PLANNING": 5}
READER_TRAINED = ("coread-edges.db", "taste-vectors.db", "ease-table.db", "reader-cohorts.db")
DEPTH_CAP = 30
READ_SHARE = {"COMPLETED": 1.0, "REPEATING": 1.0, "CURRENT": 0.5, "PAUSED": 0.25, "DROPPED": 0.1, "PLANNING": 0.0}


def load_browse(dump):
    rows, cross = {}, {}
    with connect_ro(dump) as conn:
        for mid, typ, genres, pop, total, anilist, state, title in conn.execute(
            "SELECT id, type, genres, popularity_global_current, total_chapters, source_anilist_id, state, title "
            "FROM maki_browse ORDER BY COALESCE(popularity_global_current, 2147483647)"
        ):
            if state != "active":
                continue
            try:
                chapters = int(float(total)) if total not in (None, "") else None
            except ValueError:
                chapters = None
            rows[mid] = {"type": typ, "genres": parse_json_list(genres), "pop": pop, "chapters": chapters, "title": title}
            if anilist is not None and typ != "novel":
                cross.setdefault(anilist, mid)
    return rows, cross


def load_indexed(embeddings, browse):
    with connect_ro(embeddings) as conn:
        return {r[0] for r in conn.execute("SELECT id FROM series_vectors") if r[0] in browse}


def load_users(work, cross, fold, folds):
    users, folds_seen = defaultdict(dict), {}
    with connect_ro(work) as conn:
        for user, media, score, status in conn.execute("SELECT user_id, media_id, score, status FROM user_entry"):
            if (held := folds_seen.get(user)) is None:
                held = folds_seen[user] = user_fold(user, folds) == fold
            if not held or (mid := cross.get(media)) is None:
                continue
            entry = users[user].get(mid)
            if entry is None or PRIORITY.get(status, 9) < PRIORITY.get(entry[0], 9):
                users[user][mid] = (status, max(score, entry[1]) if entry else score)
            elif score > entry[1]:
                users[user][mid] = (entry[0], score)
    return users


def match_picks(paths, users, indexed):
    current, by_title = {}, defaultdict(set)
    for user, entries in users.items():
        if ids := {mid for mid, (st, _) in entries.items() if st == "CURRENT" and mid in indexed}:
            current[user] = ids
            for mid in ids:
                by_title[mid].add(user)
    matched, weak = set(), 0
    for path in paths:
        for _, _, held, seeds in read_picks_file(Path(path)):
            if not (row := set(held) | set(seeds)):
                continue
            rare = sorted(row, key=lambda m: len(by_title.get(m, ())))[:3]
            cands = set().union(*(by_title.get(m, set()) for m in rare))
            best, best_share = max(((u, len(row & current[u]) / len(row)) for u in cands), key=lambda x: x[1], default=(None, 0.0))
            if best is not None and best_share >= 0.9:
                matched.add(best)
            else:
                weak += 1
    return matched, weak


def profile(entries, browse, indexed):
    read = [mid for mid, (st, _) in entries.items() if st in READ and mid in indexed]
    n = len(read)
    shares = Counter(g for mid in read for g in set(browse[mid]["genres"]))
    manhwa = sum(browse[mid]["type"] == "manhwa" for mid in read)
    action = sum(browse[mid]["type"] == "manhwa" and "Action" in browse[mid]["genres"] for mid in read)
    return (n, {g: c / n for g, c in shares.items()} if n else {}, manhwa / n if n else 0.0, action / n if n else 0.0)


def select(args):
    fold, folds = parse_fold_spec(args.fold)
    out = Path(args.out)
    print("loading the dump", file=sys.stderr)
    browse, cross = load_browse(args.dump)
    indexed = load_indexed(args.embeddings, browse)
    print(f"  {len(cross)} AniList ids map, {len(indexed)} indexed series\nloading reading lists", file=sys.stderr)
    users = load_users(args.work, cross, fold, folds)
    print(f"  {len(users)} readers in fold {fold}/{folds}", file=sys.stderr)
    excluded, weak = match_picks(args.exclude_picks or [], users, indexed)
    print(f"  {len(excluded)} readers matched to pick dumps ({weak} rows unmatched)", file=sys.stderr)
    if weak:
        sys.exit("error: some pick-dump rows match no reader of this fold; refusing to guess who built the table.")

    covered = None
    if args.coverage_table:
        with connect_ro(args.coverage_table) as conn:
            covered = {r[0] for r in conn.execute("SELECT DISTINCT seed_id FROM weight")}

    eligible, coverage = {}, {}
    for user, entries in users.items():
        if user in excluded:
            continue
        library = [m for m in entries if m in indexed]
        completed = [m for m in library if entries[m][0] == "COMPLETED"]
        if not (args.min_entries <= len(library) <= args.max_entries) or len(completed) < args.min_completed:
            continue
        n, shares, manhwa, action_manhwa = profile(entries, browse, indexed)
        if n < args.min_read:
            continue
        if covered is not None:
            read = [m for m in library if entries[m][0] in READ]
            coverage[user] = sum(m in covered for m in read) / len(read)
        eligible[user] = (len(library), len(completed), n, shares, manhwa, action_manhwa)

    lookalike = lambda p: (
        p[3].get("Romance", 0) >= args.romance and p[3].get("Comedy", 0) >= args.comedy
        and max(p[3].get("School Life", 0), p[3].get("Slice of Life", 0)) >= args.school
        and args.min_manhwa <= p[4] <= args.max_manhwa and p[5] >= args.min_action_manhwa
    )
    pool_look = sorted(u for u, p in eligible.items() if lookalike(p) and coverage.get(u, 0) < args.max_coverage)
    rng = random.Random(args.seed)
    look = sorted(rng.sample(pool_look, min(args.size, len(pool_look))))
    ctrl = sorted(rng.sample(sorted(set(eligible) - set(pool_look)), min(args.size, len(eligible) - len(pool_look))))
    print(f"  {len(eligible)} eligible, {len(pool_look)} pass the lookalike cut; {len(look)} lookalike and {len(ctrl)} control chosen", file=sys.stderr)

    skip, users_dir = set(args.skip_status or []), out / "users"
    if users_dir.exists():
        shutil.rmtree(users_dir)
    users_dir.mkdir(parents=True)
    manifest = ["key\tuser_id\tgroup\tlibrary\tcompleted\tread\thidden\tromance\tcomedy\tschool\tslice\taction\tmanhwa"]
    for group, members in ((args.group, look), ("ctrl", ctrl)):
        for i, user in enumerate(members):
            key, entries = f"{group}{i + 1:03d}", users[user]
            library = sorted(m for m in entries if m in indexed)
            completed = [m for m in library if entries[m][0] == "COMPLETED"]
            hidden = set(random.Random(f"{args.seed}:{user}").sample(completed, max(1, round(len(completed) * args.hide))))
            lines = ["mangabaka_id\tstatus\tscore\tchapters\tread"]
            for mid in library:
                status, score = entries[mid]
                if mid in hidden or status in skip:
                    continue
                chapters = max(1, min(browse[mid]["chapters"] or DEPTH_CAP, DEPTH_CAP))
                read = math.ceil(chapters * READ_SHARE.get(status, 0.0))
                lines.append(f"{mid}\t{status}\t{score}\t{chapters if read else 0}\t{read}")
            (users_dir / f"{key}.library.tsv").write_text("\n".join(lines) + "\n", encoding="utf-8")
            (users_dir / f"{key}.hidden.tsv").write_text("mangabaka_id\n" + "".join(f"{m}\n" for m in sorted(hidden)), encoding="utf-8")
            _, _, n, s, manhwa, _ = eligible[user]
            manifest.append("\t".join(str(x) for x in (
                key, user, group, len(lines) - 1, len(completed), n, len(hidden),
                *(f"{s.get(g, 0):.3f}" for g in ("Romance", "Comedy", "School Life", "Slice of Life", "Action")), f"{manhwa:.3f}",
            )))
    (out / "users.tsv").write_text("\n".join(manifest) + "\n", encoding="utf-8")
    (out / "page-table-readers.txt").write_text("".join(f"{u}\n" for u in sorted(excluded)), encoding="utf-8")
    n_elig = max(1, len(eligible))
    genre_means = {k: sum(p[3].get(g, 0) for p in eligible.values()) / n_elig for k, g in (("romance", "Romance"), ("comedy", "Comedy"), ("school", "School Life"), ("slice", "Slice of Life"), ("action", "Action"))}
    summary = {
        "fold": args.fold, "seed": args.seed, "hide": args.hide, "skipped_statuses": sorted(skip),
        "readers_in_fold": len(users), "excluded_builders": len(excluded), "eligible": len(eligible),
        "lookalike_pool": len(pool_look), "chosen": {args.group: len(look), "ctrl": len(ctrl)},
        "coverage_table": args.coverage_table, "max_coverage": args.max_coverage,
        "coverage_means": {nm: sum(coverage[u] for u in ms) / len(ms) for nm, ms in ((args.group, look), ("ctrl", ctrl), ("eligible", list(eligible))) if covered is not None and ms},
        "cuts": {k: getattr(args, k) for k in ("min_entries", "max_entries", "min_completed", "min_read", "romance", "comedy", "school", "min_manhwa", "max_manhwa", "min_action_manhwa")},
        "eligible_means": {**genre_means, "manhwa": sum(p[4] for p in eligible.values()) / n_elig, "action_manhwa": sum(p[5] for p in eligible.values()) / n_elig},
    }
    (out / "selection.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(json.dumps(summary, indent=2))


def _check_fold(path, want):
    got = read_meta(path).get("trainingFold")
    if got is None or ",".join(sorted(got.split(","))) != want:
        sys.exit(f"error: {path} was trained on folds '{got}', not exactly {want}.")


def prepare(args):
    out = Path(args.out)
    selection = json.loads((out / "selection.json").read_text(encoding="utf-8"))
    fold, folds = parse_fold_spec(selection["fold"])
    want = ",".join(str(f) for f in range(folds) if f != fold)
    cfg, source = out / "cfg", Path(args.cfg)
    cfg.mkdir(parents=True, exist_ok=True)
    copies = {
        **{f: source / f for f in ("coread-edges.db", "taste-vectors.db", "reco-edges.db", "embeddings.db")},
        "ease-table.db": Path(args.ease), "reader-cohorts.db": Path(args.cohorts),
    }
    for name, path in copies.items():
        if name in READER_TRAINED:
            _check_fold(path, want)
        shutil.copyfile(path, cfg / name)
    for extra in args.ease_extra or []:
        name, path = extra.split("=", 1)
        _check_fold(path, want)
        (cfg / "ease").mkdir(exist_ok=True)
        shutil.copyfile(path, cfg / "ease" / f"{name}.db")
    shutil.copyfile(args.page_table, cfg / "page-share-fold.tsv")
    (cfg / "page-share-fold.json").write_text(json.dumps({
        "foldUsers": selection["fold"], "source": str(Path(args.page_table).resolve()),
        "builtFrom": "readers listed in page-table-readers.txt, all in the held-out fold, none probed",
    }, indent=2), encoding="utf-8")
    if not (cases := out / "cases.tsv").exists():
        cases.write_text("".join(f"w{w}\teaseweight={w}\n" for w in (0, 1, 4)), encoding="utf-8")
    print(f"prepared {cfg}")


def bootstrap(diffs, rounds=5000, seed=7):
    if not (diffs := [d for d in diffs if not math.isnan(d)]):
        return float("nan"), float("nan"), float("nan")
    rng, n = random.Random(seed), len(diffs)
    means = sorted(sum(rng.choices(diffs, k=n)) / n for _ in range(rounds))
    return sum(diffs) / n, means[int(rounds * 0.025)], means[int(rounds * 0.975) - 1]


def tv(a, b):
    return 0.5 * sum(abs(a.get(k, 0) - b.get(k, 0)) for k in set(a) | set(b))


def genre_mix(ids, browse):
    mass = Counter()
    for mid in ids:
        for g in (names := browse.get(mid, {}).get("genres") or []):
            mass[g] += 1 / len(names)
    total = sum(mass.values())
    return {g: v / total for g, v in mass.items()} if total else {}


def _md_table(headers, body_rows):
    return ["| " + " | ".join(headers) + " |", "|" + "---|" * len(headers), *("| " + " | ".join(r) + " |" for r in body_rows)]


def report(args):
    out = Path(args.out)
    browse, _ = load_browse(args.dump)
    with open(args.listed, encoding="utf-8") as fh:
        listed = {int(c[0]): float(c[1]) for line in fh for c in (line.rstrip("\n").split("\t"),) if c and c[0].isdigit()}
    users = [l.rstrip("\n").split("\t") for l in (out / "users.tsv").read_text(encoding="utf-8").splitlines()[1:]]
    variants = [l.split("\t")[0] for l in (out / "cases.tsv").read_text(encoding="utf-8").splitlines() if l.strip() and not l.startswith("#")]
    pages_dir, long_cut = out / "pages", args.long_chapters

    manhwa = lambda m: browse.get(m, {}).get("type") == "manhwa"
    household = lambda m: listed.get(m, 0.0) >= args.household
    preds = {
        "manhwa": manhwa, "action": lambda m: manhwa(m) and "Action" in (browse.get(m, {}).get("genres") or []),
        "top1k": lambda m: (pop := browse.get(m, {}).get("pop")) is not None and 0 < pop <= 1000,
        "house": household, "long": lambda m: (ch := browse.get(m, {}).get("chapters")) is not None and ch >= long_cut,
    }
    share = lambda fn, xs: sum(map(fn, xs)) / max(1, len(xs))
    fields = [
        ("hit40", "hidden back @40"), ("hit20", "hidden back @20"), ("manhwa", "Korean webtoons @40"),
        ("action", "action webtoons @40"), ("top1k", "top 1k @40"), ("house", "household @20"),
        ("passed", "passed @20"), ("long", f"{long_cut}+ chapters @40"), ("tv", "genre TV vs shelf"),
    ]
    rows, shelf = defaultdict(dict), {}
    for cells in users:
        key, group = cells[0], cells[2]
        lib = [l.split("\t") for l in (out / "users" / f"{key}.library.tsv").read_text(encoding="utf-8").splitlines()[1:]]
        read = [int(c[0]) for c in lib if c[1] in READ]
        hidden = {int(l.strip()) for l in (out / "users" / f"{key}.hidden.tsv").read_text(encoding="utf-8").splitlines() if l.strip().isdigit()}
        shelf[key] = {"group": group, "n": len(lib), "hidden": len(hidden), "mix": genre_mix(read, browse), **{k: share(fn, read) for k, fn in preds.items()}}
        for variant in variants:
            if not (path := pages_dir / variant / f"{key}.tsv").exists():
                continue
            page = [l.rstrip("\n").split("\t") for l in path.read_text(encoding="utf-8").splitlines()[1:41]]
            if not (ids := [int(c[1]) for c in page]):
                continue
            top20 = ids[:20]
            rows[key][variant] = {
                "hit40": len(set(ids) & hidden) / len(hidden), "hit20": len(set(top20) & hidden) / len(hidden),
                "n40": len(set(ids) & hidden), "house": share(household, top20),
                "passed": sum(household(m) and m not in hidden for m in top20) / len(top20),
                "tv": tv(genre_mix(ids, browse), shelf[key]["mix"]), "kinds": Counter(c[2] for c in page[:20]),
                **{k: share(preds[k], ids) for k in ("manhwa", "action", "top1k", "long")},
            }

    mean = lambda vals: sum(v for v in vals if not math.isnan(v)) / n if (n := sum(not math.isnan(v) for v in vals)) else float("nan")
    cell = lambda f, v: f"{v:.3f}" if f == "tv" else f"{v * 100:.1f}%"
    diff = lambda f, d, lo, hi: f"{d:+.3f} [{lo:+.3f}, {hi:+.3f}]" if f == "tv" else f"{d * 100:+.1f} [{lo * 100:+.1f}, {hi * 100:+.1f}]"

    lines, base = [], (args.baseline if args.baseline in variants else variants[0])
    labels, field_headers = {"look": "Lookalike shelves", "ctrl": "Control shelves"}, [name for _, name in fields]
    kinds = ["feels", "fans", "readers", "author", "recommended", "taste", "similar"]
    for group in dict.fromkeys(c[2] for c in users):
        keys = [k for k, s in shelf.items() if s["group"] == group and all(v in rows[k] for v in variants)]
        lines.append(f"## {labels.get(group, f'Group {group}')} (n = {len(keys)})\n")
        lines.append(
            "Shelf, over read titles: " + ", ".join(f"{nm} {mean([shelf[k][nm] for k in keys]) * 100:.1f}%" for nm in ("manhwa", "action", "top1k", "house", "long"))
            + f"; mean library {mean([shelf[k]['n'] for k in keys]):.0f} titles, mean hidden {mean([shelf[k]['hidden'] for k in keys]):.1f}.\n"
        )
        lines += _md_table(["variant", "hits@40 per reader", *field_headers],
                           [[v, f"{mean([rows[k][v]['n40'] for k in keys]):.2f}", *(cell(f, mean([rows[k][v][f] for k in keys])) for f, _ in fields)] for v in variants])
        lines.append(f"\nPaired against {base}, mean difference in points (TV in its own units), [95% bootstrap over readers]:\n")
        lines += _md_table(["variant", *field_headers],
                           [[v, *(diff(f, *bootstrap([rows[k][v][f] - rows[k][base][f] for k in keys])) for f, _ in fields)] for v in variants if v != base])
        lines.append("\nCaptions in the top 20 (share of cards):\n")
        cap_rows = []
        for v in variants:
            tot = sum((rows[k][v]["kinds"] for k in keys), Counter())
            cap_rows.append([v, *(f"{tot[c] / (sum(tot.values()) or 1) * 100:.0f}%" for c in kinds)])
        lines += _md_table(["variant", *kinds], cap_rows)
        floods = {v: sum(rows[k][v]["manhwa"] - shelf[k]["manhwa"] >= args.flood for k in keys) for v in variants}
        lines.append(f"\nReaders whose top 40 holds {args.flood * 100:.0f}+ points more Korean webtoons than their read shelf: " + ", ".join(f"{v} {floods[v]}" for v in variants) + ".\n")
    text = "\n".join(lines)
    (out / "report.md").write_text(text, encoding="utf-8")
    print(text)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    specs = {
        "select": [
            ("--work", {"required": True}), ("--dump", {"required": True}), ("--embeddings", {"required": True}),
            ("--fold", {"default": "0/4"}), ("--exclude-picks", {"action": "append"}), ("--out", {"required": True}),
            ("--size", {"type": int, "default": 75}), ("--seed", {"type": int, "default": 20261119}),
            ("--hide", {"type": float, "default": 0.25}), ("--min-entries", {"type": int, "default": 60}),
            ("--max-entries", {"type": int, "default": 600}), ("--min-completed", {"type": int, "default": 20}),
            ("--min-read", {"type": int, "default": 30}), ("--romance", {"type": float, "default": 0.75}),
            ("--comedy", {"type": float, "default": 0.7}), ("--school", {"type": float, "default": 0.5}),
            ("--min-manhwa", {"type": float, "default": 0.0}), ("--max-manhwa", {"type": float, "default": 0.08}),
            ("--min-action-manhwa", {"type": float, "default": 0.0}), ("--group", {"default": "look"}),
            ("--coverage-table", {}), ("--max-coverage", {"type": float, "default": 1.01}), ("--skip-status", {"action": "append"}),
        ],
        "prepare": [
            ("--out", {"required": True}), ("--cfg", {"required": True}), ("--ease", {"required": True}),
            ("--cohorts", {"required": True}), ("--page-table", {"required": True}), ("--ease-extra", {"action": "append"}),
        ],
        "report": [
            ("--out", {"required": True}), ("--dump", {"required": True}), ("--listed", {"required": True}),
            ("--baseline", {"default": "w1"}), ("--household", {"type": float, "default": 0.10}),
            ("--long-chapters", {"type": int, "default": 150}), ("--flood", {"type": float, "default": 0.15}),
        ],
    }
    for cmd, opts in specs.items():
        sp = sub.add_parser(cmd)
        for flag, kw in opts:
            sp.add_argument(flag, **kw)
    args = parser.parse_args()
    {"select": select, "prepare": prepare, "report": report}[args.command](args)


if __name__ == "__main__":
    main()
