"""Judges (seed, candidate) pairs for the recommendation panel and stores scores in .artifacts/judgements.db.

    python distribution/judge-pairs.py estimate|show|run|resume|stats|calibrate|import-labels|agreement|known|known-report ...
"""

import argparse
import html
import json
import random
import sqlite3
import sys
import time
from pathlib import Path

import judge_common as jc
from dist_common import connect_ro, parse_json_list
from judge_common import (
    BATCH_LIMIT, DEFAULT_EFFORT, DEFAULT_MODEL, PRICES,
    artifacts_dir, clean_synopsis, config_dir, load_cards, names, now, open_store, render_card, wait_for,
)

RUBRIC_VERSION = "v1"

RUBRIC = """You are grading recommendations for a manga, manhwa and manhua reading app.

You are given a SEED series a reader liked and one CANDIDATE that was recommended because of it. Score the candidate on two separate scales. Judge only from the information given for each series. Do not use how famous a series is, and do not assume facts about a plot that are not in the text you were given.

Scale "feel": is this a similar story, told in a similar way?
3: The same kind of story told in a similar way. A reader would describe the two in the same breath: the premise or central situation is alike, and so are tone, pacing and audience.
2: Clearly related. Shares the central genre and either the premise or the tone, but not both.
1: Loosely related. Shares only a broad genre or setting; the reading experience is different.
0: Unrelated, or a mismatch a reader would object to: a different audience or content type, for example explicit adult content for a general-audience seed, or a romance between men for a seed with none.

Scale "enjoy": would a reader who liked the seed enjoy this?
3: Very likely. An obvious suggestion to a fan of the seed. A work by the same creator or in the same franchise can score 3 here.
2: Likely for many fans of the seed.
1: Possible for some fans; a stretch.
0: Unlikely, or it would put off a fan of the seed.

Rules:
- The two scales are independent. A sequel or another work by the same creator can score 3 on "enjoy" and still be scored on "feel" for story and tone like anything else.
- Shared words in the titles, or a shared tag on its own, are not evidence of similarity. Two series with "witch" in the title are not alike for that reason.
- Type and format matter to readers: a full-colour vertical-scroll manhwa and a black-and-white manga can still be alike, so do not mark down for format alone, but do weigh audience and content rating.
- If either synopsis and tag list is too thin to judge the pair, set "insufficient" to true and give your best guess on both scales anyway.
- "same_franchise" is true when the candidate is a sequel, prequel, spin-off, side story, alternate version, art book or guide of the seed.
- "recognise_seed" and "recognise_candidate" say whether you know the series from outside the text given. They do not change the scores.
- "reason" is one sentence of at most 25 words naming what decided the scores."""

SCHEMA = {
    "type": "object",
    "properties": {
        "feel": {"type": "integer", "enum": [0, 1, 2, 3]},
        "enjoy": {"type": "integer", "enum": [0, 1, 2, 3]},
        **{k: {"type": "boolean"} for k in ("insufficient", "same_franchise", "recognise_seed", "recognise_candidate")},
        "reason": {"type": "string"},
    },
    "required": ["feel", "enjoy", "insufficient", "same_franchise", "recognise_seed", "recognise_candidate", "reason"],
    "additionalProperties": False,
}


def read_queue(path: Path) -> list[tuple[int, int]]:
    if not path.exists():
        return []
    pairs = []
    with path.open(encoding="utf-8") as fh:
        next(fh, None)
        for line in fh:
            cells = line.rstrip("\n").split("\t")
            if len(cells) >= 2 and cells[0].isdigit() and cells[1].isdigit():
                pairs.append((int(cells[0]), int(cells[1])))
    return pairs


def write_queue(path: Path, pairs: list[tuple[int, int]]) -> None:
    jc.write_tsv_atomic(path, "seed_id\tcand_id", sorted(set(pairs)))


def judged_pairs(conn: sqlite3.Connection, judge: str) -> set[tuple[int, int]]:
    return set(conn.execute("SELECT seed_id, cand_id FROM judgement WHERE judge = ? AND rubric = ?", (judge, RUBRIC_VERSION)))


def render_pair(seed: dict, cand: dict) -> str:
    return f"<seed>\n{render_card(seed)}\n</seed>\n\n<candidate>\n{render_card(cand)}\n</candidate>"


def request_params(model: str, effort: str, prompt: str) -> dict:
    return jc.request_params(model, effort, prompt, RUBRIC, SCHEMA)


def store_message(conn: sqlite3.Connection, seed: int, cand: int, judge: str, message) -> str:
    kind, payload, usage = jc.extract_message_json(message)
    if kind == "refused":
        conn.execute(
            "INSERT OR REPLACE INTO judgement VALUES (?,?,?,?,NULL,NULL,1,NULL,NULL,NULL,?,?,?,?,?)",
            (seed, cand, judge, RUBRIC_VERSION, f"refused: {payload}", "refused", *usage, now()),
        )
        return "refused"
    if kind != "ok" or not isinstance(payload, dict):
        return "retry"
    try:
        feel, enjoy = int(payload["feel"]), int(payload["enjoy"])
    except (KeyError, TypeError, ValueError):
        return "retry"
    if not (0 <= feel <= 3 and 0 <= enjoy <= 3):
        return "retry"
    conn.execute(
        "INSERT OR REPLACE INTO judgement VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        (
            seed, cand, judge, RUBRIC_VERSION, feel, enjoy, int(bool(payload.get("insufficient"))),
            int(bool(payload.get("same_franchise"))), int(bool(payload.get("recognise_seed"))),
            int(bool(payload.get("recognise_candidate"))), str(payload.get("reason", ""))[:400], "ok", *usage, now(),
        ),
    )
    return "ok"


def _default_queue(arg: str | None) -> Path:
    return Path(arg) if arg else artifacts_dir() / "eval" / "judge-queue.tsv"


def pending(conn: sqlite3.Connection, judge: str, queue_path: Path, limit: int | None):
    done = judged_pairs(conn, judge)
    pairs = [pair for pair in dict.fromkeys(read_queue(queue_path)) if pair not in done]
    if limit:
        pairs = pairs[:limit]
    cards = load_cards({sid for pair in pairs for sid in pair})
    usable = [pair for pair in pairs if pair[0] in cards and pair[1] in cards]
    if len(usable) < len(pairs):
        print(f"  {len(pairs) - len(usable)} pairs skipped: a series is missing from the dump")
    return usable, cards


def ingest_batch(client, conn: sqlite3.Connection, batch_id: str, judge: str) -> dict[str, int]:
    counts: dict[str, int] = {}
    for entry in client.messages.batches.results(batch_id):
        seed, cand = (int(part) for part in entry.custom_id.split("-"))
        status = store_message(conn, seed, cand, judge, entry.result.message) if entry.result.type == "succeeded" else entry.result.type
        counts[status] = counts.get(status, 0) + 1
    conn.execute("UPDATE batch SET ingested_at = ? WHERE id = ?", (now(), batch_id))
    conn.commit()
    return counts


def cmd_run(args) -> int:
    import anthropic

    judge = f"{args.model}/{args.effort}" + (f"+{args.tag}" if args.tag else "")
    conn, queue_path = open_store(), _default_queue(args.queue)
    if args.tag and not args.queue:
        scored = sorted(judged_pairs(conn, f"{args.model}/{args.effort}") - judged_pairs(conn, judge))
        pairs = random.Random(20261115).sample(scored, min(args.limit or 150, len(scored)))
        cards = load_cards({sid for p in pairs for sid in p})
        pairs = [p for p in pairs if p[0] in cards and p[1] in cards]
    else:
        pairs, cards = pending(conn, judge, queue_path, args.limit)
    if not pairs:
        print(f"nothing to judge for {judge} at rubric {RUBRIC_VERSION}")
        return 0

    print(f"judge  : {judge}, rubric {RUBRIC_VERSION}")
    print(f"pairs  : {len(pairs)} ({'one request each' if args.sync else 'Message Batches, half price'})")
    client = anthropic.Anthropic()

    if args.sync:
        counts: dict[str, int] = {}
        for number, (seed, cand) in enumerate(pairs, 1):
            params = request_params(args.model, args.effort, render_pair(cards[seed], cards[cand]))
            try:
                try:
                    message = client.messages.create(**params)
                except anthropic.RateLimitError as error:
                    try:
                        delay = int(float(error.response.headers.get("retry-after", "60")))
                    except ValueError:
                        delay = 60
                    print(f"  rate limited, waiting {delay}s")
                    time.sleep(delay)
                    message = client.messages.create(**params)
            except anthropic.AuthenticationError:
                print("error: no valid credentials. Set ANTHROPIC_API_KEY or run `ant auth login`.")
                return 1
            except anthropic.BadRequestError as error:
                print(f"error: the request was rejected, nothing more was sent: {error.message}")
                return 1
            except (anthropic.APIStatusError, anthropic.APIConnectionError) as error:
                kind = f"API error {error.status_code}" if isinstance(error, anthropic.APIStatusError) else "network error"
                print(f"  {seed}-{cand}: {kind}, left in the queue")
                continue
            status = store_message(conn, seed, cand, judge, message)
            conn.commit()
            counts[status] = counts.get(status, 0) + 1
            if number == 1:
                u = message.usage
                print(f"  first request: {u.input_tokens} input, {u.output_tokens} output, {u.cache_creation_input_tokens or 0} cache write")
            if number % 10 == 0 or number == len(pairs):
                print(f"  {number}/{len(pairs)} {counts}")
    else:
        for start in range(0, len(pairs), BATCH_LIMIT):
            chunk = pairs[start:start + BATCH_LIMIT]
            try:
                batch = jc.create_anthropic_batch(
                    client, [(f"{s}-{c}", render_pair(cards[s], cards[c])) for s, c in chunk],
                    model=args.model, effort=args.effort, rubric=RUBRIC, schema=SCHEMA,
                )
            except anthropic.AuthenticationError:
                print("error: no valid credentials. Set ANTHROPIC_API_KEY or run `ant auth login`.")
                return 1
            except anthropic.BadRequestError as error:
                print(f"error: the batch was rejected: {error.message}")
                return 1
            conn.execute("INSERT INTO batch VALUES (?,?,?,?,?,NULL)", (batch.id, judge, RUBRIC_VERSION, len(chunk), now()))
            conn.commit()
            print(f"  submitted {batch.id} with {len(chunk)} requests")
        print("  waiting for the batches. Safe to stop: `resume` picks them up later.")
        return cmd_resume(args)

    report_cost(conn, judge, batch_price=False)
    if not args.tag:
        prune_queue(conn, queue_path)
    return 0


def cmd_resume(args) -> int:
    import anthropic

    conn = open_store()
    waiting = conn.execute("SELECT id, judge FROM batch WHERE ingested_at IS NULL ORDER BY submitted_at").fetchall()
    if not waiting:
        print("no batch is waiting")
        return 0
    client = anthropic.Anthropic()
    for batch_id, judge in waiting:
        wait_for(client, batch_id)
        print(f"  {batch_id}: {ingest_batch(client, conn, batch_id, judge)}")
        report_cost(conn, judge, batch_price=True)
    if not all("+" in judge for _, judge in waiting):
        prune_queue(conn, _default_queue(args.queue))
    return 0


def prune_queue(conn: sqlite3.Connection, queue_path: Path) -> None:
    if not queue_path.exists():
        return
    done = set(conn.execute("SELECT DISTINCT seed_id, cand_id FROM judgement WHERE rubric = ?", (RUBRIC_VERSION,)))
    left = [pair for pair in read_queue(queue_path) if pair not in done]
    write_queue(queue_path, left)
    print(f"  {len(left)} pairs left in {queue_path}")


def report_cost(conn: sqlite3.Connection, judge: str, batch_price: bool) -> None:
    rows, tin, tout = conn.execute(
        "SELECT COUNT(*), COALESCE(SUM(input_tokens), 0), COALESCE(SUM(output_tokens), 0) "
        "FROM judgement WHERE judge = ? AND rubric = ?",
        (judge, RUBRIC_VERSION),
    ).fetchone()
    cost = jc.calc_cost(judge, tin, tout, batch_price=batch_price) if rows else None
    if cost is not None:
        print(f"  {judge}: {rows} judgements stored, {tin / rows:.0f} input and {tout / rows:.0f} output tokens each, about ${cost:.2f} at {'batch' if batch_price else 'list'} prices")


def cmd_estimate(args) -> int:
    conn = open_store()
    pairs, cards = pending(conn, f"{args.model}/{args.effort}", _default_queue(args.queue), None)
    if not pairs:
        print("the queue is empty")
        return 0
    sample = random.Random(1).sample(pairs, min(300, len(pairs)))
    chars = sum(len(render_pair(cards[s], cards[c])) for s, c in sample) / len(sample)
    tokens_in, tokens_out = (chars + len(RUBRIC)) / 4, 350
    print(f"pairs waiting : {len(pairs)}")
    print(f"per pair      : about {tokens_in:.0f} input tokens, {tokens_out} output assumed at effort {args.effort}")
    jc.print_price_estimates(len(pairs), tokens_in, tokens_out, decimals=0)
    print("An estimate from character counts. Run `run --sync --limit 20` first for measured usage.")
    return 0


def cmd_show(args) -> int:
    cards = load_cards({args.seed, args.candidate})
    if args.seed not in cards or args.candidate not in cards:
        print("error: one of those ids is not in the dump")
        return 1
    print(RUBRIC + "\n\n" + render_pair(cards[args.seed], cards[args.candidate]))
    return 0


def cmd_stats(args) -> int:
    conn = open_store()
    rows = conn.execute(
        "SELECT judge, rubric, status, COUNT(*), AVG(feel), AVG(enjoy), AVG(insufficient), "
        "AVG(recognise_seed AND recognise_cand) FROM judgement GROUP BY 1, 2, 3 ORDER BY 1, 2, 3"
    ).fetchall()
    if not rows:
        print("no judgements stored")
        return 0
    print(f"{'judge':34}{'rubric':8}{'status':10}{'n':>7}{'feel':>7}{'enjoy':>7}{'thin':>7}{'known':>7}")
    cell = lambda v, pct=False: "-" if v is None else (f"{v:.0%}" if pct else f"{v:.2f}")
    for judge, rubric, status, count, feel, enjoy, thin, known in rows:
        print(f"{judge:34}{rubric:8}{status:10}{count:>7}{cell(feel):>7}{cell(enjoy):>7}{cell(thin, True):>7}{cell(known, True):>7}")
    for judge, rubric in sorted({(r[0], r[1]) for r in rows}):
        spread = conn.execute(
            "SELECT enjoy, COUNT(*) FROM judgement WHERE judge = ? AND rubric = ? AND status = 'ok' GROUP BY 1",
            (judge, rubric),
        ).fetchall()
        print(f"  {judge} enjoy scores: " + ", ".join(f"{score}: {count}" for score, count in spread))
    owner = conn.execute("SELECT COUNT(*) FROM owner_label WHERE rubric = ?", (RUBRIC_VERSION,)).fetchone()[0]
    print(f"owner labels at rubric {RUBRIC_VERSION}: {owner}")
    return 0


def cmd_calibrate(args) -> int:
    conn = open_store()
    pool = set(read_queue(_default_queue(args.queue))) | set(conn.execute("SELECT DISTINCT seed_id, cand_id FROM judgement"))
    pool -= set(conn.execute("SELECT seed_id, cand_id FROM owner_label"))
    if not pool:
        print("error: no pairs to sample. Run the eval with --panel first so it writes a queue.")
        return 1

    bands: dict[int, str] = {}
    panel = Path(args.panel)
    if panel.exists():
        with panel.open(encoding="utf-8") as fh:
            header = next(fh).rstrip("\n").split("\t")
            for line in fh:
                cells = dict(zip(header, line.rstrip("\n").split("\t")))
                bands[int(cells["id"])] = cells.get("band", "")
    by_band: dict[str, list] = {}
    for pair in sorted(pool):
        by_band.setdefault(bands.get(pair[0], ""), []).append(pair)
    rng = random.Random(args.seed)
    for vals in by_band.values():
        rng.shuffle(vals)
    picked: list[tuple[int, int]] = []
    while len(picked) < args.n and any(by_band.values()):
        for band in sorted(by_band):
            if by_band[band] and len(picked) < args.n:
                picked.append(by_band[band].pop())
    rng.shuffle(picked)

    cards = load_cards({sid for pair in picked for sid in pair})
    items = [{"seed": s, "cand": c, "s": cards[s], "c": cards[c]} for s, c in picked if s in cards and c in cards]
    out = Path(args.out) if args.out else artifacts_dir() / "eval" / "calibration.html"
    out.write_text(
        PAGE.replace("__RUBRIC__", html.escape(RUBRIC)).replace("__VERSION__", RUBRIC_VERSION)
        .replace("__ITEMS__", json.dumps(items, ensure_ascii=False).replace("</", "<\\/")),
        encoding="utf-8",
    )
    print(f"{len(items)} pairs written to {out}\nOpen it in a browser, score the pairs, press Download, then:\n  python distribution/judge-pairs.py import-labels <downloaded file>")
    return 0


def cmd_import(args) -> int:
    conn = open_store()
    data = json.loads(Path(args.file).read_text(encoding="utf-8"))
    if data.get("rubric") != RUBRIC_VERSION:
        print(f"error: these labels are for rubric {data.get('rubric')}, the tool is at {RUBRIC_VERSION}")
        return 1
    count = 0
    for label in data.get("labels", []):
        thin = bool(label.get("insufficient"))
        if not thin and (label.get("feel") is None or label.get("enjoy") is None):
            continue
        conn.execute(
            "INSERT OR REPLACE INTO owner_label VALUES (?,?,?,?,?,?,?)",
            (label["seed"], label["cand"], RUBRIC_VERSION, label.get("feel"), label.get("enjoy"), int(thin), now()),
        )
        count += 1
    conn.commit()
    print(f"{count} owner labels stored")
    return 0


def weighted_kappa(pairs: list[tuple[int, int]], levels: int = 4) -> float:
    n = len(pairs)
    obs = [[0.0] * levels for _ in range(levels)]
    for a, b in pairs:
        obs[a][b] += 1 / n
    row = [sum(obs[i]) for i in range(levels)]
    col = [sum(obs[i][j] for i in range(levels)) for j in range(levels)]
    disagree = sum(((i - j) ** 2 / (levels - 1) ** 2) * obs[i][j] for i in range(levels) for j in range(levels))
    expected = sum(((i - j) ** 2 / (levels - 1) ** 2) * row[i] * col[j] for i in range(levels) for j in range(levels))
    return 1 - disagree / expected if expected else float("nan")


def spearman(pairs: list[tuple[int, int]]) -> float:
    def ranks(values):
        order = sorted(range(len(values)), key=values.__getitem__)
        out = [0.0] * len(values)
        i = 0
        while i < len(order):
            j = i
            while j + 1 < len(order) and values[order[j + 1]] == values[order[i]]:
                j += 1
            r = (i + j) / 2 + 1
            for k in range(i, j + 1):
                out[order[k]] = r
            i = j + 1
        return out

    a, b = ranks([p[0] for p in pairs]), ranks([p[1] for p in pairs])
    ma, mb = sum(a) / len(a), sum(b) / len(b)
    cov = sum((x - ma) * (y - mb) for x, y in zip(a, b))
    var = (sum((x - ma) ** 2 for x in a) * sum((y - mb) ** 2 for y in b)) ** 0.5
    return cov / var if var else float("nan")


def cmd_agreement(args) -> int:
    conn = open_store()
    judges = [args.judge] if args.judge else [
        r[0] for r in conn.execute("SELECT judge FROM judgement WHERE rubric = ? GROUP BY judge ORDER BY COUNT(*) DESC", (RUBRIC_VERSION,))
    ]
    if not judges:
        print("no judgements stored")
        return 0
    if args.against:
        rows = conn.execute(
            "SELECT a.feel, b.feel, a.enjoy, b.enjoy FROM judgement a JOIN judgement b "
            "ON b.seed_id = a.seed_id AND b.cand_id = a.cand_id AND b.rubric = a.rubric "
            "WHERE a.rubric = ? AND a.judge = ? AND b.judge = ? AND a.status = 'ok' AND b.status = 'ok' "
            "AND NOT a.insufficient AND NOT b.insufficient",
            (RUBRIC_VERSION, judges[0], args.against),
        ).fetchall()
        print(f"{judges[0]} against {args.against}: {len(rows)} pairs scored by both")
        if len(rows) < 20:
            print("  too few to report agreement")
            return 0
        for name, a, b in (("feel", 0, 1), ("enjoy", 2, 3)):
            ps = [(r[a], r[b]) for r in rows]
            print(
                f"  {name:6} weighted kappa {weighted_kappa(ps):.2f}, "
                f"same score {sum(x == y for x, y in ps) / len(ps):.0%}, "
                f"within one {sum(abs(x - y) <= 1 for x, y in ps) / len(ps):.0%}, "
                f"same side of the 1|2 line {sum((x >= 2) == (y >= 2) for x, y in ps) / len(ps):.0%}"
            )
        return 0
    for judge in judges:
        rows = conn.execute(
            "SELECT o.feel, j.feel, o.enjoy, j.enjoy, o.insufficient, j.insufficient "
            "FROM owner_label o JOIN judgement j ON j.seed_id = o.seed_id AND j.cand_id = o.cand_id "
            "AND j.rubric = o.rubric WHERE o.rubric = ? AND j.judge = ? AND j.status = 'ok'",
            (RUBRIC_VERSION, judge),
        ).fetchall()
        usable = [r for r in rows if not r[4] and not r[5]]
        print(f"{judge}: {len(rows)} pairs judged by both, {len(usable)} with a score from both")
        if len(usable) < 20:
            print("  too few to report agreement")
            continue
        for name, a, b in (("feel", 0, 1), ("enjoy", 2, 3)):
            ps = [(r[a], r[b]) for r in usable]
            print(
                f"  {name:6} weighted kappa {weighted_kappa(ps):.2f}, Spearman {spearman(ps):.2f}, "
                f"same side of the 1|2 line {sum((x >= 2) == (y >= 2) for x, y in ps) / len(ps):.0%}, "
                f"judge minus owner {sum(y - x for x, y in ps) / len(ps):+.2f}"
            )
        print(f"  could not judge: owner {sum(bool(r[4]) for r in rows)}, judge {sum(bool(r[5]) for r in rows)}")
    print("Target before judging the whole pool: weighted kappa of 0.5 or more on enjoy.")
    return 0


BANDS = [("top1k", 1_000), ("1k-5k", 5_000), ("5k-20k", 20_000), ("20k-60k", 60_000)]
KINDS = ("human", "near", "far")


def load_judgeable() -> dict[int, dict]:
    dump = connect_ro(config_dir() / "mangabaka.db")
    series: dict[int, dict] = {}
    try:
        rows = dump.execute(
            "SELECT id, type, popularity_global_current, content_rating, description, tags_v2, genres, authors, artists "
            "FROM series WHERE state = 'active' AND merged_with IS NULL "
            "AND type IN ('manga', 'manhwa', 'manhua', 'oel') AND popularity_global_current BETWEEN 1 AND 60000"
        )
        for sid, kind, rank, rating, text, tags, genres, authors, artists in rows:
            if rating == "pornographic" or len(clean_synopsis(text, limit=10**6)) < 200:
                continue
            if sum(1 for t in parse_json_list(tags) if not t.get("is_spoiler")) < 3:
                continue
            series[sid] = {
                "type": kind if kind in ("manga", "manhwa") else "manhua",
                "band": next(name for name, upper in BANDS if rank <= upper),
                "genres": set(names(genres)),
                "creators": set(names(authors) + names(artists)),
            }
    finally:
        dump.close()
    return series


def cmd_known(args) -> int:
    series = load_judgeable()
    rng = random.Random(args.seed)
    mu = connect_ro(artifacts_dir() / "mu-edges.db")
    candidates = [
        r for r in mu.execute("SELECT a_id, b_id, human_weight FROM pair WHERE human_weight > 0 ORDER BY 1, 2")
        if r[0] in series and r[1] in series and not (series[r[0]]["creators"] & series[r[1]]["creators"])
    ]
    mu.close()
    rng.shuffle(candidates)
    quota = {name: args.n // len(BANDS) for name, _ in BANDS}
    positives, seeds = [], set()
    for a, b, weight in candidates:
        seed, cand = (a, b) if rng.random() < 0.5 else (b, a)
        band = series[seed]["band"]
        if seed in seeds or not quota[band]:
            continue
        quota[band] -= 1
        seeds.add(seed)
        positives.append((seed, cand, weight))

    linked: dict[int, set[int]] = {seed: set() for seed in seeds}
    for path in (artifacts_dir() / "mu-edges.db", config_dir() / "reco-edges.db", config_dir() / "coread-edges.db"):
        if not path.exists():
            continue
        con = connect_ro(path)
        for a, b in con.execute("SELECT a_id, b_id FROM pair"):
            if a in linked:
                linked[a].add(b)
            if b in linked:
                linked[b].add(a)
        con.close()

    pools: dict[tuple, list[int]] = {}
    for sid in sorted(series):
        pools.setdefault((series[sid]["type"], series[sid]["band"]), []).append(sid)

    rows = []
    for group, (seed, cand, weight) in enumerate(positives):
        info = series[seed]
        pool = [
            sid for sid in pools[(series[cand]["type"], series[cand]["band"])]
            if sid not in (seed, cand) and sid not in linked[seed] and not (series[sid]["creators"] & info["creators"])
        ]
        near = [sid for sid in pool if len(series[sid]["genres"] & info["genres"]) >= min(2, len(info["genres"]))]
        if pool and near:
            rows.extend(((seed, cand, "human", weight, group), (seed, rng.choice(near), "near", 0, group), (seed, rng.choice(pool), "far", 0, group)))

    out = artifacts_dir() / "eval" / "known-pairs.tsv"
    jc.write_tsv_atomic(out, "seed_id\tcand_id\tkind\tweight\tgroup", rows)
    queue = artifacts_dir() / "eval" / "known-queue.tsv"
    write_queue(queue, [(r[0], r[1]) for r in rows])
    print(f"{len(rows) // 3} human pairs, each with a near and a far control, written to {out}")
    print(f"Judge them with: python distribution/judge-pairs.py run --queue {queue}")
    return 0


def auc(high: list[int], low: list[int]) -> float:
    return sum((h > l) + 0.5 * (h == l) for h in high for l in low) / (len(high) * len(low)) if high and low else float("nan")


def cmd_known_report(args) -> int:
    conn = open_store()
    judge = args.judge or f"{DEFAULT_MODEL}/{DEFAULT_EFFORT}"
    path = artifacts_dir() / "eval" / "known-pairs.tsv"
    if not path.exists():
        print("error: no known-pairs.tsv. Run `known` first.")
        return 1
    stored = {
        (r[0], r[1]): r[2:]
        for r in conn.execute(
            "SELECT seed_id, cand_id, feel, enjoy, insufficient, same_franchise, recognise_seed, recognise_cand "
            "FROM judgement WHERE judge = ? AND rubric = ? AND status = 'ok'",
            (judge, RUBRIC_VERSION),
        )
    }
    by_kind: dict[str, list] = {k: [] for k in KINDS}
    groups: dict[int, dict] = {}
    total = 0
    with path.open(encoding="utf-8") as fh:
        next(fh)
        for line in fh:
            seed, cand, kind, weight, group = line.rstrip("\n").split("\t")
            total += 1
            row = stored.get((int(seed), int(cand)))
            if row is not None and not row[2]:
                by_kind[kind].append((*row, int(weight)))
                groups.setdefault(int(group), {})[kind] = row

    judged = sum(len(v) for v in by_kind.values())
    print(f"{judge}, rubric {RUBRIC_VERSION}: {judged} of {total} pairs have a usable score")
    if judged < 60:
        print("  too few to report")
        return 0
    print(f"  {'kind':8}{'n':>5}{'feel':>7}{'enjoy':>7}{'enjoy>=2':>10}{'franchise':>11}")
    for kind in KINDS:
        rs = by_kind[kind]
        if rs:
            print(f"  {kind:8}{len(rs):>5}{sum(r[0] for r in rs) / len(rs):>7.2f}{sum(r[1] for r in rs) / len(rs):>7.2f}{sum(r[1] >= 2 for r in rs) / len(rs):>10.0%}{sum(bool(r[3]) for r in rs) / len(rs):>11.0%}")

    print("Separation, as the chance the first kind outscores the second (0.5 is a coin flip):")
    for label, keep in (("all pairs", lambda r: True), ("candidate not recognised", lambda r: not r[5]), ("neither title recognised", lambda r: not r[4] and not r[5])):
        kept = {k: [r for r in by_kind[k] if keep(r)] for k in KINDS}
        sizes = "/".join(str(len(kept[k])) for k in KINDS)
        for name, col in (("enjoy", 1), ("feel", 0)):
            vals = {k: [r[col] for r in kept[k]] for k in KINDS}
            print(f"  {label:26}{name:6} human over far {auc(vals['human'], vals['far']):.2f}, human over near {auc(vals['human'], vals['near']):.2f}, near over far {auc(vals['near'], vals['far']):.2f}  (n {sizes})")

    for other in ("near", "far"):
        full = [g for g in groups.values() if "human" in g and other in g]
        if full:
            above = sum(g["human"][1] > g[other][1] for g in full)
            level = sum(g["human"][1] == g[other][1] for g in full)
            print(f"  same seed, enjoy: human above {other} in {above / len(full):.0%}, level in {level / len(full):.0%}, below in {(len(full) - above - level) / len(full):.0%} of {len(full)}")
    print(f"  enjoy against the number of people who made the recommendation: Spearman {spearman([(r[6], r[1]) for r in by_kind['human']]):.2f}")
    return 0


PAGE = r"""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Recommendation calibration</title><style>
:root{--bg:#f6f5f2;--card:#fff;--ink:#1c1b19;--dim:#6b675f;--line:#dcd8cf;--accent:#b5476a}
@media(prefers-color-scheme:dark){:root{--bg:#161513;--card:#211f1c;--ink:#ece9e2;--dim:#a39e93;--line:#36322c;--accent:#e07a9c}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:15px/1.5 system-ui,sans-serif}
main{max-width:1100px;margin:0 auto;padding:16px}
header,nav,.scale{display:flex;flex-wrap:wrap;gap:8px;align-items:center}header{justify-content:space-between;gap:12px}
h1{font-size:18px;margin:0}details{margin:12px 0}pre{white-space:pre-wrap;font:inherit;color:var(--dim);margin:8px 0 0}
.pair{display:grid;grid-template-columns:1fr 1fr;gap:12px;margin-top:12px}@media(max-width:760px){.pair{grid-template-columns:1fr}}
.card,.scales{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px}.scales,nav{margin-top:12px}
.role{font-size:12px;letter-spacing:.06em;text-transform:uppercase;color:var(--accent)}.card h2{font-size:17px;margin:2px 0 6px}
.facts,.tags{color:var(--dim);font-size:13px;margin:4px 0}.scale{margin:6px 0}.scale b{width:220px}.grow{flex:1}
button{font:inherit;color:var(--ink);background:transparent;border:1px solid var(--line);border-radius:8px;padding:6px 14px;cursor:pointer}
button.on{background:var(--accent);border-color:var(--accent);color:#fff}button:focus-visible{outline:2px solid var(--accent);outline-offset:2px}
</style></head><body><main>
<header><h1>Recommendation calibration <span id="progress"></span></h1><button id="download">Download labels</button></header>
<details><summary>Rubric</summary><pre>__RUBRIC__</pre></details>
<div class="pair"><div class="card" id="seed"></div><div class="card" id="cand"></div></div>
<div class="scales">
  <div class="scale"><b>Similar story, tone and feel</b><span id="feel"></span></div>
  <div class="scale"><b>A fan of the seed would enjoy it</b><span id="enjoy"></span></div>
  <div class="scale"><b></b><button id="thin">Cannot tell from this text</button></div>
</div>
<nav><button id="prev">Previous</button><button id="next">Next</button><span class="grow"></span>
<span id="hint">Keys: 1 to 4 score feel, Q W E R score enjoy, arrows move.</span></nav>
</main><script>
const ITEMS=__ITEMS__, RUBRIC="__VERSION__", KEY="maki-calibration-"+RUBRIC;
let labels={}, at=0;
try{labels=JSON.parse(localStorage.getItem(KEY)||"{}")}catch(e){}
const id=i=>ITEMS[i].seed+"-"+ITEMS[i].cand, esc=s=>String(s).replace(/[&<>"]/g,c=>({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]));
const $=x=>document.getElementById(x);
function card(role,c){
  const facts=[c.type+(c.origin?" ("+c.origin+")":""),c.year,c.status,c.chapters?c.chapters+" chapters":"",c.rating].filter(Boolean).join(" · ");
  return `<div class="role">${role}</div><h2>${esc(c.title)}</h2><div class="facts">${esc(facts)}</div><div class="facts">${esc(c.creators.join(", "))}</div><div class="tags">${esc(c.genres.join(", "))}</div><div class="tags">${esc(c.central.join(", "))}</div><p>${esc(c.synopsis||"No synopsis.")}</p>`;
}
function save(){try{localStorage.setItem(KEY,JSON.stringify(labels))}catch(e){}}
function set(field,val){
  const l=labels[id(at)]||{};
  if(field==="insufficient") l.insufficient=!l.insufficient; else{l[field]=val;l.insufficient=false}
  labels[id(at)]=l; save(); draw();
  if(!l.insufficient&&l.feel!=null&&l.enjoy!=null&&at<ITEMS.length-1){at++;draw()}
}
function draw(){
  const item=ITEMS[at], l=labels[id(at)]||{};
  $("seed").innerHTML=card("Seed",item.s); $("cand").innerHTML=card("Candidate",item.c);
  for(const f of["feel","enjoy"]){
    const h=$(f); h.innerHTML="";
    for(let s=0;s<=3;s++){const b=document.createElement("button");b.textContent=s;if(l[f]===s&&!l.insufficient)b.className="on";b.onclick=()=>set(f,s);h.appendChild(b)}
  }
  $("thin").className=l.insufficient?"on":"";
  const done=ITEMS.filter((_,i)=>{const x=labels[id(i)];return x&&(x.insufficient||(x.feel!=null&&x.enjoy!=null))}).length;
  $("progress").textContent=`· pair ${at+1} of ${ITEMS.length} · ${done} scored`;
}
$("thin").onclick=()=>set("insufficient");
$("prev").onclick=()=>{if(at>0){at--;draw()}};
$("next").onclick=()=>{if(at<ITEMS.length-1){at++;draw()}};
$("download").onclick=()=>{
  const rows=ITEMS.map((item,i)=>Object.assign({seed:item.seed,cand:item.cand},labels[id(i)]||{})).filter(r=>r.insufficient||(r.feel!=null&&r.enjoy!=null));
  const a=document.createElement("a"); a.href=URL.createObjectURL(new Blob([JSON.stringify({rubric:RUBRIC,labels:rows},null,1)],{type:"application/json"}));
  a.download="calibration-labels.json"; a.click();
};
document.addEventListener("keydown",e=>{
  const feel="1234".indexOf(e.key), enjoy="qwer".indexOf(e.key.toLowerCase());
  if(feel>=0)set("feel",feel); else if(enjoy>=0)set("enjoy",enjoy);
  else if(e.key==="ArrowLeft")$("prev").click(); else if(e.key==="ArrowRight")$("next").click();
});
draw();
</script></body></html>
"""


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    def common(p):
        p.add_argument("--model", default=DEFAULT_MODEL)
        p.add_argument("--effort", default=DEFAULT_EFFORT, choices=["low", "medium", "high", "xhigh", "max"])
        p.add_argument("--queue", help="pairs to judge; defaults to <artifacts>/eval/judge-queue.tsv")

    run = sub.add_parser("run", help="judge the queue")
    common(run)
    run.add_argument("--limit", type=int, help="judge only the first N pairs")
    run.add_argument("--sync", action="store_true", help="one request at a time at list price, for a small check")
    run.add_argument("--tag", help="store this pass as its own judge and repeat pairs already judged")
    run.set_defaults(handler=cmd_run)

    for name, hlp, fn in (("resume", "collect batches that were submitted earlier", cmd_resume),
                          ("estimate", "size and rough cost of the queue, no API call", cmd_estimate)):
        sp = sub.add_parser(name, help=hlp)
        common(sp)
        sp.set_defaults(handler=fn)

    show = sub.add_parser("show", help="print the exact prompt for one pair, no API call")
    show.add_argument("seed", type=int)
    show.add_argument("candidate", type=int)
    show.set_defaults(handler=cmd_show)

    sub.add_parser("stats", help="what is stored").set_defaults(handler=cmd_stats)

    cal = sub.add_parser("calibrate", help="write a page of pairs for the owner to score")
    cal.add_argument("--n", type=int, default=150)
    cal.add_argument("--seed", type=int, default=20261115)
    cal.add_argument("--panel", default=str(Path(__file__).with_name("eval-panel.tsv")))
    cal.add_argument("--queue")
    cal.add_argument("--out")
    cal.set_defaults(handler=cmd_calibrate)

    imp = sub.add_parser("import-labels", help="store the owner's scores")
    imp.add_argument("file")
    imp.set_defaults(handler=cmd_import)

    agr = sub.add_parser("agreement", help="owner against judge")
    agr.add_argument("--judge")
    agr.add_argument("--against", help="a second judge to compare with, instead of the owner")
    agr.set_defaults(handler=cmd_agreement)

    kn = sub.add_parser("known", help="write pairs with a known answer: human picks and controls")
    kn.add_argument("--n", type=int, default=160)
    kn.add_argument("--seed", type=int, default=20261115)
    kn.set_defaults(handler=cmd_known)

    kr = sub.add_parser("known-report", help="does the judge tell human picks from controls")
    kr.add_argument("--judge")
    kr.set_defaults(handler=cmd_known_report)

    args = parser.parse_args()
    return args.handler(args)


if __name__ == "__main__":
    sys.exit(main())
