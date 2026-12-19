"""Card caption policy evaluation over judged shelf panels.

Usage: python distribution/eval-captions.py <dump dir> <judgements.db> <completed|current>
           [--depth 10] [--curve] [--queue out.tsv] [--titles mangabaka.db --show "today,near65u"]
"""
import argparse
from collections import Counter, defaultdict

from dist_common import connect_ro

WINDOW, CAP = 20, 2
SCOPES = {"readers": {"readers"}, "unnamed": {"readers", "other"}, "crowd": {"readers", "fans"}, "all": {"readers", "other", "fans"}}
_parse_ids = lambda v: [int(x) for x in v.split(";") if x and x != "?"]
_opt_int = lambda v: int(v) if v not in ("", "?") else None


def load_judgements(path):
    with connect_ro(path) as conn:
        judge = conn.execute("SELECT judge FROM judgement WHERE rubric='v1' GROUP BY judge ORDER BY COUNT(*) DESC LIMIT 1").fetchone()[0]
        return {(int(s), int(c)): None if ins else (feel or 0) for s, c, feel, ins in conn.execute("SELECT seed_id, cand_id, feel, insufficient FROM judgement WHERE judge=? AND rubric='v1'", (judge,))}


def load_dump(path):
    shelves = defaultdict(list)
    with open(path, encoding="utf-8") as f:
        head = f.readline().rstrip("\n").split("\t")
        for line in f:
            r = dict(zip(head, line.rstrip("\n").split("\t")))
            shelves[r["shelf"]].append({
                "rank": int(r["rank"]), "pick": int(r["pick"]), "relation": r["relation"] == "1",
                "feel": _opt_int(r["feel"]), "feelSeeds": _parse_ids(r["feelSeeds"]), "author": r["author"] == "1",
                "coRead": r["coRead"] == "1", "fans": _opt_int(r["fans"]), "fansSeeds": _parse_ids(r["fansSeeds"]),
                "coRec": r["coRecommended"] == "1", "taste": r["taste"] == "1",
                "near": [(int(s), float(c)) for p in r["nearest"].split(";") if p for s, c in (p.split(":"),)],
            })
    for cards in shelves.values():
        cards.sort(key=lambda c: c["rank"])
    return shelves


def kind_of(card):
    if card["relation"]: return "relation"
    if card["feel"] is not None: return "feels"
    if card["author"]: return "author"
    return ("fans" if card["fans"] is not None else "readers") if card["coRead"] else "other"


def apply_near(card, floor, scope, gap=None):
    if kind_of(card) not in SCOPES[scope] or not card["near"]:
        return card
    best = card["near"][0][1]
    if best < floor or (gap is not None and len(card["near"]) > 1 and best - card["near"][1][1] < gap):
        return card
    seeds = [s for s, c in card["near"] if c >= floor]
    return {**card, "feel": seeds[0], "feelSeeds": seeds, "converted": True}


def gated(today, lowered, floor):
    if kind_of(today) not in ("readers", "other") or kind_of(lowered) != "feels":
        return today
    return lowered if dict(lowered["near"]).get(lowered["feel"], -1) >= floor else today


def balance(cards, cap=CAP):
    counts, named, out = Counter(), [None] * len(cards), []
    for i, card in enumerate(cards):
        if i >= WINDOW and named[i - WINDOW] is not None:
            counts[named[i - WINDOW]] -= 1
        k = kind_of(card)
        if k == "feels":
            if not (seeds := card["feelSeeds"]):
                out.append((k, card["feel"]))
                continue
        elif k == "fans":
            seeds = card["fansSeeds"] or [card["fans"]]
        else:
            out.append((k, None))
            continue
        chosen = next((s for s in seeds if counts[s] < cap), seeds[0])
        named[i] = chosen
        counts[chosen] += 1
        out.append((k, chosen))
    return out


def evaluate(shelves, judgements, policy, queue, depth=10, cap=CAP, today=None):
    mix, claims, added, top_share, top_count, added_missing, total = Counter(), defaultdict(list), [], [], [], 0, 0
    for key, cards in shelves.items():
        base_kinds = [kind_of(c) for c in (today or shelves)[key]]
        changed = [policy(c, i, key) for i, c in enumerate(cards)]
        per_seed = Counter()
        for i, (k, seed) in enumerate(balance(changed, cap)[:depth]):
            mix[k] += 1
            total += 1
            if seed is None:
                continue
            per_seed[seed] += 1
            j = judgements.get((seed, changed[i]["pick"]), "missing")
            if j == "missing":
                queue.add((seed, changed[i]["pick"]))
                added_missing += k != base_kinds[i]
            elif j is not None:
                claims[k].append(j)
                if k != base_kinds[i]:
                    added.append(j)
        if per_seed:
            mx = max(per_seed.values())
            top_count.append(mx)
            top_share.append(mx / sum(per_seed.values()))
    return {
        "mix": {k: mix[k] / total for k in ("feels", "fans", "readers", "author", "other", "relation")},
        "claims": claims, "added": added, "added_missing": added_missing,
        "top": sum(top_count) / max(1, len(top_count)),
        "topshare": sum(top_share) / max(1, len(top_share)),
        "maxtop": max(top_count) if top_count else 0,
    }


def stats(values):
    return f"{sum(values) / len(values):5.2f}  {sum(v >= 2 for v in values) / len(values):5.0%}  {len(values):4d}" if values else "   -       -     0"


def _print_curve(header, edges, groups, rows, val_idx):
    print(header)
    for lo, hi in zip(edges, edges[1:]):
        cells = [
            f"{sum(v) / len(v):4.2f} {sum(x >= 2 for x in v) / len(v):4.0%} {len(v):3d}" if (v := [r[3] for r in rows if r[0] in ks and lo <= r[val_idx] < hi]) else "   -          "
            for ks in groups
        ]
        print(f"  [{lo:.2f},{hi:.2f})  " + " | ".join(cells))


def curve(shelves, judgements):
    rows = [
        (kind_of(c), c["near"][0][1], c["near"][0][1] - c["near"][1][1] if len(c["near"]) > 1 else 1, j, c["feel"] == c["near"][0][0])
        for cards in shelves.values() for c in cards[:10]
        if c["near"] and (j := judgements.get((c["near"][0][0], c["pick"]))) is not None
    ]
    _print_curve("nearest-series feel by cosine (top 10):  bucket  readers | other | fans | feels | author",
                 [0, 0.50, 0.55, 0.60, 0.65, 0.70, 0.75, 0.80, 2], [("readers",), ("other",), ("fans",), ("feels",), ("author",)], rows, 1)
    _print_curve("nearest-series feel by gap to the second nearest (top 10): readers+other | feels",
                 [0, 0.01, 0.02, 0.04, 0.06, 0.10, 2], [("readers", "other"), ("feels",)], rows, 2)


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    for arg, kw in (("dump", {}), ("db", {}), ("kind", {}), ("--depth", {"type": int, "default": 10}), ("--titles", {}), ("--show", {"default": ""}), ("--curve", {"action": "store_true"}), ("--queue", {})):
        ap.add_argument(arg, **kw)
    a = ap.parse_args()
    judgements = load_judgements(a.db)
    titles = None
    if a.titles:
        with connect_ro(a.titles) as conn:
            titles = dict(conn.execute("SELECT id, title FROM series"))
    show = a.show.split(",") if a.show else []
    base = load_dump(f"{a.dump}/captions-default-{a.kind}.tsv")
    if a.curve:
        curve(base, judgements)
        print()

    dumps = {v: load_dump(f"{a.dump}/captions-{v}-{a.kind}.tsv") for v in ("am25", "am0", "amn25", "amn50")}
    id_fn = lambda c, i, k: c
    policies = [
        ("today", base, id_fn, CAP), *((v, s, id_fn, CAP) for v, s in dumps.items()),
        *((f"near{int(f * 100)}", base, lambda c, i, k, f=f: apply_near(c, f, "readers"), CAP) for f in (0.55, 0.60, 0.65, 0.70, 0.75)),
        *(item for f in (0.60, 0.65, 0.70) for item in (
            (f"near{int(f * 100)}u", base, lambda c, i, k, f=f: apply_near(c, f, "unnamed"), CAP),
            (f"near{int(f * 100)}a", base, lambda c, i, k, f=f: apply_near(c, f, "all"), CAP),
        )),
        *((f"near{int(f * 100)}u cap1", base, lambda c, i, k, f=f: apply_near(c, f, "unnamed"), 1) for f in (0.65, 0.70)),
        *((f"near60 gap{int(g * 100)}", base, lambda c, i, k, g=g: apply_near(c, 0.60, "unnamed", g), CAP) for g in (0.02, 0.04, 0.06)),
        *((f"{v} noauth" + (f" cos{int(f * 100)}" if f else ""), dumps[v], lambda c, i, k, f=f: gated(base[k][i], c, f), CAP)
          for v in ("am25", "am0", "amn50") for f in (0.0, 0.65, 0.70)),
    ]

    queue, shown = set(), {}
    print(f"{'policy':22} feels  fans  readers author other |  claim: feels  2+    n | fans  2+   n | added  2+   n unj | top/10 share max")
    for name, shelves, policy, cap in policies:
        r = evaluate(shelves, judgements, policy, queue, depth=a.depth, cap=cap, today=base)
        if titles and name in show:
            shown[name] = (shelves, policy, cap)
        m = r["mix"]
        print(f"{name:22} {m['feels']:5.0%} {m['fans']:5.0%} {m['readers']:7.0%} {m['author']:6.0%} {m['other']:5.0%} | "
              f"{stats(r['claims']['feels'])} | {stats(r['claims']['fans'])} | {stats(r['added'])} {r['added_missing']:3d} | "
              f"{r['top']:5.2f} {r['topshare']:5.0%} {r['maxtop']:3d}")

    for name, (shelves, policy, cap) in shown.items():
        print(f"\n-- {name}, top {a.depth}")
        for key, cards in shelves.items():
            changed = [policy(c, i, key) for i, c in enumerate(cards)]
            for i, (k, seed) in enumerate(balance(changed, cap)[:a.depth]):
                pick = changed[i]["pick"]
                cos = dict(changed[i]["near"]).get(seed) if seed else None
                label = {"feels": "Feels like", "fans": "Fans of"}.get(k, k)
                named = f" {titles.get(seed, seed)}" if seed else ""
                extra = f"  (cos {cos if cos is None else round(cos, 2)}, judged {judgements.get((seed, pick), '?')})" if seed else ""
                print(f"  {i + 1:2d}  {titles.get(pick, pick)}  |  {label}{named}{extra}")

    if a.queue:
        with open(a.queue, "w", encoding="utf-8") as f:
            f.write("seed_id\tcand_id\n")
            f.writelines(f"{s}\t{c}\n" for s, c in sorted(queue))
        print(f"\n{len(queue)} unjudged named pairs -> {a.queue}")
    else:
        print(f"\n{len(queue)} unjudged named pairs")


if __name__ == "__main__":
    main()
