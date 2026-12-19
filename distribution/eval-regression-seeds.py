"""Deterministic quality-regression checks for the series-page rail (title/audience/ancillary leaks)."""
import argparse
import json
import re
import statistics
import sys
from pathlib import Path

from dist_common import chunked, config_dir, connect_ro, parse_json_list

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
    return {w for w in re.findall(r"[a-z]{4,}", (title or "").lower()) if w not in STOPWORDS}


def load_meta(ids: set[int], dump: Path) -> dict[int, dict]:
    meta = {}
    with connect_ro(dump) as con:
        for chunk in chunked(sorted(ids), 900):
            q = f"SELECT id, title, type, popularity_global_current, genres, content_rating FROM series WHERE id IN ({','.join('?' * len(chunk))})"
            for sid, title, kind, rank, genres, rating in con.execute(q, chunk):
                t = title or ""
                meta[sid] = {"title": t, "type": kind or "", "rank": rank or 300000, "genres": set(parse_json_list(genres)), "rating": (rating or "safe").lower(), "tokens": tokens(t)}
    return meta


def read_rows(path: str, depth: int) -> list[tuple[int, list[int]]]:
    rows = []
    with open(path, encoding="utf-8") as fh:
        for raw in fh:
            line = raw.strip()
            if not line or line.startswith("seed_id"):
                continue
            if ";" in line:
                parts = line.split(";")
                seeds = [int(x) for x in parts[3].split(",") if x]
                if len(seeds) == 1:
                    rows.append((seeds[0], [int(x) for x in parts[1].split(",") if x][:depth]))
            elif len(parts := line.split("\t")) >= 2 and parts[0].isdigit():
                rows.append((int(parts[0]), [int(x) for x in parts[1].split(",") if x][:depth]))
    return rows


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("picks", help="TSV: seed_id<TAB>pick1,pick2,... (or eval-reco-labels picks-*-single.tsv)")
    p.add_argument("--dump", default=str(config_dir() / "mangabaka.db"))
    p.add_argument("--depth", type=int, default=10)
    p.add_argument("--pack", type=Path, default=None, help="optional regression-seeds.json for per-seed invariant assertions")
    p.add_argument("--verbose", action="store_true")
    a = p.parse_args()

    pack_rules: dict[int, dict] = {}
    if a.pack is not None:
        for entry in json.loads(a.pack.read_text(encoding="utf-8")).get("seeds", []):
            sid = int(entry["id"])
            if sid in pack_rules:
                sys.exit(f"error: duplicate seed id {sid} in pack {a.pack}")
            pack_rules[sid] = entry

    rows = read_rows(a.picks, a.depth)
    meta = load_meta({s for s, _ in rows} | {c for _, ps in rows for c in ps}, Path(a.dump))
    title_leaks = aud_leaks = anc_leaks = total = top1k = pack_checked = 0
    ranks, pack_failures, seen_pack_ids = [], [], set()

    for sid, picks in rows:
        rule, sm = pack_rules.get(sid), meta.get(sid)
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

        s_toks, s_sens, s_rat = sm["tokens"], sm["genres"] & SENSITIVE_GENRES, RATING_ORDER.get(sm["rating"], 0)
        forbid = set(rule.get("forbid_genres", [])) if rule else set()
        tl = al = ancl = fmt_matches = forbid_hits = 0
        for cid in picks:
            if not (cm := meta.get(cid)):
                continue
            total += 1
            ranks.append(cm["rank"])
            top1k += cm["rank"] <= 1000
            tl += bool(s_toks and (s_toks & cm["tokens"]))
            c_rat = RATING_ORDER.get(cm["rating"], 0)
            al += bool(((cm["genres"] & SENSITIVE_GENRES) - s_sens) or (c_rat > s_rat and c_rat >= 2))
            ancl += bool(cm["type"] == "other" or ANCILLARY_RE.search(cm["title"]))
            fmt_matches += cm["type"] == sm["type"]
            forbid_hits += bool(forbid and (cm["genres"] & forbid))
        title_leaks, aud_leaks, anc_leaks = title_leaks + tl, aud_leaks + al, anc_leaks + ancl

        if rule is not None:
            pack_checked += 1
            for key, val, label in (("max_title_leak", tl, "title_leak"), ("max_audience_leak", al, "audience_leak"), ("max_ancillary", ancl, "ancillary")):
                if key in rule and val > rule[key]:
                    pack_failures.append(f"{sid} ({sm['title']}): {label}={val} > {rule[key]}")
            if forbid_hits > 0:
                pack_failures.append(f"{sid} ({sm['title']}): forbidden genre hit count={forbid_hits}")
            if "min_format_match" in rule and (fmt_ratio := fmt_matches / max(1, len(picks))) < rule["min_format_match"]:
                pack_failures.append(f"{sid} ({sm['title']}): format_match={fmt_ratio:.2f} < {rule['min_format_match']:.2f}")
        if a.verbose:
            print(f"  {sid:7} {sm['title'][:36]:36}  title_leak={tl:2}  aud_leak={al:2}  ancillary={ancl:2}")

    denom = max(total, 1)
    print(
        f"Seeds: {len(rows)}, picks@{a.depth}: {total}\n"
        f"  title_leak     : {title_leaks}/{total} ({title_leaks / denom:.1%})\n"
        f"  audience_leak  : {aud_leaks}/{total} ({aud_leaks / denom:.1%})\n"
        f"  ancillary_leak : {anc_leaks}/{total} ({anc_leaks / denom:.1%})\n"
        f"  median pop     : {statistics.median(ranks):.0f}, top1k: {top1k / denom:.1%}"
    )
    if a.pack is not None:
        pack_failures.extend(f"{sid} ({pack_rules[sid].get('title', '')}): missing from picks file" for sid in sorted(set(pack_rules) - seen_pack_ids))
        print(f"  pack checked   : {pack_checked}/{len(pack_rules)} seeds, failures: {len(pack_failures)}")
        for msg in pack_failures:
            print(f"    FAIL: {msg}")
        if pack_failures:
            sys.exit(1)


if __name__ == "__main__":
    main()
