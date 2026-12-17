"""Deterministic quality-regression checks for the series-page rail (beyond-accuracy failure modes).

Reads a picks TSV (seed_id<TAB>pick1,pick2,...) produced from `eval-reco-labels.cs single --dump-picks`
or a custom seed list, and reports per-seed and aggregate failure rates from mangabaka.db:
  - title_leak     : top-10 picks sharing a rare non-stopword title token with the seed (outside franchise)
  - audience_leak  : top-10 picks carrying Boys Love / Girls Love / Ecchi / Erotica when the seed does not,
                     or a stricter content rating than the seed
  - ancillary_leak : top-10 picks with type == 'other' (doujinshi) or anthology/guide/artbook/fanbook titles
  - pop / top1k    : median popularity rank and top-1k share

Zero API spend, zero private data.
"""
import argparse
import json
import os
import re
import sqlite3
import statistics
import sys
from pathlib import Path

STOPWORDS = {
    "the", "and", "for", "with", "from", "into", "that", "this", "your", "our", "his", "her", "its",
    "you", "are", "not", "all", "can", "was", "were", "has", "have", "had", "one", "two", "new",
    "story", "tales", "tale", "world", "life", "days", "love", "girl", "girls", "boy", "boys",
    "manga", "comic", "series", "volume", "part", "chapter", "special", "edition", "complete",
    "no", "wa", "ga", "wo", "ni", "de", "to", "ka", "mo", "na", "kara", "made", "san", "kun", "chan",
}
ANCILLARY_RE = re.compile(
    r"\b(anthology|art\s*book|fan\s*book|official\s+guide|guide\s*book|character\s+book|dj\s*-|doujinshi|visual\s+book)\b",
    re.IGNORECASE,
)
SENSITIVE_GENRES = {"Boys Love", "Girls Love", "Hentai", "Erotica"}
RATING_ORDER = {"safe": 0, "suggestive": 1, "erotica": 2, "pornographic": 3}


def tokens(title: str) -> set[str]:
    return {
        w for w in re.findall(r"[a-z]{4,}", (title or "").lower())
        if w not in STOPWORDS
    }


def load_meta(ids: set[int], dump: Path) -> dict[int, dict]:
    con = sqlite3.connect(f"file:{dump}?mode=ro", uri=True)
    meta = {}
    todo = sorted(ids)
    for k in range(0, len(todo), 900):
        chunk = todo[k:k + 900]
        rows = con.execute(
            f"SELECT id, title, type, popularity_global_current, genres, content_rating FROM series WHERE id IN ({','.join('?' * len(chunk))})",
            chunk,
        )
        for sid, title, kind, rank, genres, rating in rows:
            meta[sid] = {
                "title": title or "",
                "type": kind or "",
                "rank": rank or 300000,
                "genres": set(json.loads(genres or "[]")),
                "rating": (rating or "safe").lower(),
                "tokens": tokens(title or ""),
            }
    con.close()
    return meta


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("picks", help="TSV: seed_id<TAB>pick1,pick2,... (or eval-reco-labels picks-*-single.tsv)")
    p.add_argument("--dump", default=os.path.join(os.environ.get("MAKI_CONFIG_DIR", ".simulated"), "mangabaka.db"))
    p.add_argument("--depth", type=int, default=10)
    p.add_argument("--pack", type=Path, default=None, help="optional regression-seeds.json for per-seed invariant assertions")
    p.add_argument("--verbose", action="store_true")
    a = p.parse_args()

    pack_rules: dict[int, dict] = {}
    if a.pack is not None:
        pack_data = json.loads(a.pack.read_text(encoding="utf-8"))
        for entry in pack_data.get("seeds", []):
            sid = int(entry["id"])
            if sid in pack_rules:
                sys.exit(f"error: duplicate seed id {sid} in pack {a.pack}")
            pack_rules[sid] = entry

    rows = []
    with open(a.picks, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if not line or line.startswith("seed_id"):
                continue
            if ";" in line:
                parts = line.split(";")
                seeds = [int(x) for x in parts[3].split(",") if x]
                picks = [int(x) for x in parts[1].split(",") if x]
                if len(seeds) == 1:
                    rows.append((seeds[0], picks[:a.depth]))
            else:
                parts = line.split("\t")
                if len(parts) >= 2 and parts[0].isdigit():
                    rows.append((int(parts[0]), [int(x) for x in parts[1].split(",") if x][:a.depth]))

    ids = {s for s, _ in rows} | {c for _, ps in rows for c in ps}
    meta = load_meta(ids, Path(a.dump))

    title_leaks = aud_leaks = anc_leaks = total = 0
    ranks = []
    top1k = 0
    pack_failures: list[str] = []
    pack_checked = 0
    seen_pack_ids: set[int] = set()
    for sid, picks in rows:
        rule = pack_rules.get(sid)
        sm = meta.get(sid)
        if rule is not None:
            if sid in seen_pack_ids:
                pack_failures.append(f"{sid}: duplicate seed row in picks file")
                continue
            seen_pack_ids.add(sid)
            if not sm:
                pack_failures.append(f"{sid}: seed missing from dump metadata")
                continue
            if not picks:
                pack_failures.append(f"{sid} ({sm['title']}): empty picks list")
                continue
        elif not sm or not picks:
            continue
        s_toks = sm["tokens"]
        s_sens = sm["genres"] & SENSITIVE_GENRES
        s_rat = RATING_ORDER.get(sm["rating"], 0)
        tl = al = ancl = 0
        fmt_matches = 0
        forbid_hits = 0
        rule = pack_rules.get(sid)
        forbid_genres = set(rule.get("forbid_genres", [])) if rule else set()
        for cid in picks:
            cm = meta.get(cid)
            if not cm:
                continue
            total += 1
            ranks.append(cm["rank"])
            if cm["rank"] <= 1000:
                top1k += 1
            if s_toks and (s_toks & cm["tokens"]):
                tl += 1
            c_sens = cm["genres"] & SENSITIVE_GENRES
            c_rat = RATING_ORDER.get(cm["rating"], 0)
            if (c_sens - s_sens) or (c_rat > s_rat and c_rat >= 2):
                al += 1
            if cm["type"] == "other" or ANCILLARY_RE.search(cm["title"]):
                ancl += 1
            if cm["type"] == sm["type"]:
                fmt_matches += 1
            if forbid_genres and (cm["genres"] & forbid_genres):
                forbid_hits += 1
        title_leaks += tl
        aud_leaks += al
        anc_leaks += ancl
        if rule is not None:
            pack_checked += 1
            n_p = max(1, len(picks))
            if "max_title_leak" in rule and tl > rule["max_title_leak"]:
                pack_failures.append(f"{sid} ({sm['title']}): title_leak={tl} > {rule['max_title_leak']}")
            if "max_audience_leak" in rule and al > rule["max_audience_leak"]:
                pack_failures.append(f"{sid} ({sm['title']}): audience_leak={al} > {rule['max_audience_leak']}")
            if "max_ancillary" in rule and ancl > rule["max_ancillary"]:
                pack_failures.append(f"{sid} ({sm['title']}): ancillary={ancl} > {rule['max_ancillary']}")
            if forbid_hits > 0:
                pack_failures.append(f"{sid} ({sm['title']}): forbidden genre hit count={forbid_hits}")
            if "min_format_match" in rule and (fmt_matches / n_p) < rule["min_format_match"]:
                pack_failures.append(
                    f"{sid} ({sm['title']}): format_match={fmt_matches / n_p:.2f} < {rule['min_format_match']:.2f}"
                )
        if a.verbose:
            print(f"  {sid:7} {sm['title'][:36]:36}  title_leak={tl:2}  aud_leak={al:2}  ancillary={ancl:2}")

    print(f"Seeds: {len(rows)}, picks@{a.depth}: {total}")
    print(f"  title_leak     : {title_leaks}/{total} ({title_leaks / max(total, 1):.1%})")
    print(f"  audience_leak  : {aud_leaks}/{total} ({aud_leaks / max(total, 1):.1%})")
    print(f"  ancillary_leak : {anc_leaks}/{total} ({anc_leaks / max(total, 1):.1%})")
    print(f"  median pop     : {statistics.median(ranks):.0f}, top1k: {top1k / max(total, 1):.1%}")
    if a.pack is not None:
        missing_pack = sorted(set(pack_rules) - seen_pack_ids)
        for sid in missing_pack:
            title = pack_rules[sid].get("title", "")
            pack_failures.append(f"{sid} ({title}): missing from picks file")
        print(f"  pack checked   : {pack_checked}/{len(pack_rules)} seeds, failures: {len(pack_failures)}")
        for msg in pack_failures:
            print(f"    FAIL: {msg}")
        if pack_failures:
            sys.exit(1)


if __name__ == "__main__":
    main()
