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
    p.add_argument("--verbose", action="store_true")
    a = p.parse_args()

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
    for sid, picks in rows:
        sm = meta.get(sid)
        if not sm or not picks:
            continue
        s_toks = sm["tokens"]
        s_sens = sm["genres"] & SENSITIVE_GENRES
        s_rat = RATING_ORDER.get(sm["rating"], 0)
        tl = al = ancl = 0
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
        title_leaks += tl
        aud_leaks += al
        anc_leaks += ancl
        if a.verbose:
            print(f"  {sid:7} {sm['title'][:36]:36}  title_leak={tl:2}  aud_leak={al:2}  ancillary={ancl:2}")

    print(f"Seeds: {len(rows)}, picks@{a.depth}: {total}")
    print(f"  title_leak     : {title_leaks}/{total} ({title_leaks / max(total, 1):.1%})")
    print(f"  audience_leak  : {aud_leaks}/{total} ({aud_leaks / max(total, 1):.1%})")
    print(f"  ancillary_leak : {anc_leaks}/{total} ({anc_leaks / max(total, 1):.1%})")
    print(f"  median pop     : {statistics.median(ranks):.0f}, top1k: {top1k / max(total, 1):.1%}")


if __name__ == "__main__":
    main()
