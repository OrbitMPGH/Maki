"""Whole-page blind A/B judge with mandatory position swap, over public synthetic shelves.

    python distribution/judge-page.py estimate --shelves distribution/synthetic-shelves.tsv --a pages-base.tsv --b pages-var.tsv
    python distribution/judge-page.py show     --shelves distribution/synthetic-shelves.tsv --a pages-base.tsv --b pages-var.tsv --shelf rom-manga-rom-act-manhwa-mid
    python distribution/judge-page.py run      --shelves distribution/synthetic-shelves.tsv --a pages-base.tsv --b pages-var.tsv --sync --limit 4
    python distribution/judge-page.py run      --shelves distribution/synthetic-shelves.tsv --a pages-base.tsv --b pages-var.tsv
    python distribution/judge-page.py resume
    python distribution/judge-page.py report   --shelves distribution/synthetic-shelves.tsv --a pages-base.tsv --b pages-var.tsv

WHY THIS EXISTS
Pairwise judging (judge-pairs.py) compares one candidate against one seed, so it cannot tell
whether a whole Recommended page serves a reader's minority tastes, avoids near-duplicates, or
reads like a generic popularity chart. This tool shows Opus 5.5 a public multi-taste shelf and
two blind top-N pages (A and B, catalogue text only, no popularity, rating, rank, or card
reasons) and grades fit, multi-taste coverage, variety, and overall winner.

POSITION-SWAP PROTOCOL
Every comparison is sent in BOTH orders: (A=base, B=variant) and (A=variant, B=base). Only a
choice that agrees in both orders counts as a win; disagreement counts as swap-inconsistent
(tie), and the swap-consistency rate is always reported beside the paired intervals.

PRIVACY
Only public catalogue text from mangabaka.db and public synthetic shelves are sent. Never point
this at a real user's library or coread-graph.db.
"""
import argparse
import hashlib
import importlib.util
import json
import os
import random
import sqlite3
import sys
import time
from pathlib import Path

_spec = importlib.util.spec_from_file_location("judge_pairs", Path(__file__).with_name("judge-pairs.py"))
pairs = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(pairs)

RUBRIC_VERSION = "page-ab-v2"
DEFAULT_DEPTH = 30
DEFAULT_FORBID_FAMILY = "qwen"

RUBRIC = """You are comparing two candidate recommendation pages (Page A and Page B) for a manga, manhwa and manhua reading app.

You are given a reader's SHELF (their tastes by share, plus representative titles from each strand of the shelf) and two blind top-N recommendation pages (Page A and Page B) the reader has not read. Judge strictly from the text given. Do not reward fame or assume plot facts not in the text.

Score EACH page separately on three 0-to-3 scales:
- "fit" (next-read fit by feel):
  3: Most picks match the tone, premise, pacing and audience this reader enjoys.
  2: Solid overall match with a few stretches or off-tone picks.
  1: Weak or generic match; many picks only share a broad genre or feel off-audience.
  0: Poor match or serious audience/content mismatches.
- "coverage" (multi-taste balance):
  3: Serves both the main taste and the minority taste(s) on the shelf well, roughly in line with the shelf.
  2: Serves the main taste well and includes at least some real picks for minority taste(s).
  1: Almost entirely one taste; minority taste(s) are missing or token.
  0: Misses even the main taste.
- "variety" (distinctness and freshness):
  3: Picks are distinct, varied stories with no franchise spam, near-clones, or generic filler.
  2: Mostly distinct with minor overlap or a couple of generic picks.
  1: Repetitive, clustered around one narrow trope/franchise, or reads like a generic top chart.
  0: Heavily redundant or pure generic filler.

Then choose "winner": "A", "B", or "tie" for which page this reader would rather open as their Recommended tab ("what I most likely want to read next, by feel, keeping my minority tastes").
- Prefer "tie" only when the two pages are genuinely close in quality.
- Do not favour Page A over Page B for coming first.
- "reason" is one direct sentence of at most 30 words naming what decided the comparison."""

SCHEMA = {
    "type": "object",
    "properties": {
        "fit_a": {"type": "integer", "enum": [0, 1, 2, 3]},
        "fit_b": {"type": "integer", "enum": [0, 1, 2, 3]},
        "coverage_a": {"type": "integer", "enum": [0, 1, 2, 3]},
        "coverage_b": {"type": "integer", "enum": [0, 1, 2, 3]},
        "variety_a": {"type": "integer", "enum": [0, 1, 2, 3]},
        "variety_b": {"type": "integer", "enum": [0, 1, 2, 3]},
        "winner": {"type": "string", "enum": ["A", "B", "tie"]},
        "reason": {"type": "string"},
    },
    "required": ["fit_a", "fit_b", "coverage_a", "coverage_b", "variety_a", "variety_b", "winner", "reason"],
    "additionalProperties": False,
}


def open_store() -> sqlite3.Connection:
    conn = pairs.open_store()
    conn.executescript(
        """
        CREATE TABLE IF NOT EXISTS page_comparison (
            shelf_id      TEXT    NOT NULL,
            page_a_hash   TEXT    NOT NULL,
            page_b_hash   TEXT    NOT NULL,
            judge         TEXT    NOT NULL,
            rubric        TEXT    NOT NULL,
            depth         INTEGER NOT NULL,
            fit_a         INTEGER,
            fit_b         INTEGER,
            coverage_a    INTEGER,
            coverage_b    INTEGER,
            variety_a     INTEGER,
            variety_b     INTEGER,
            winner        TEXT,
            reason        TEXT,
            status        TEXT    NOT NULL,
            input_tokens  INTEGER,
            output_tokens INTEGER,
            created_at    TEXT    NOT NULL,
            PRIMARY KEY (shelf_id, page_a_hash, page_b_hash, judge, rubric, depth)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS page_batch (
            id           TEXT PRIMARY KEY,
            judge        TEXT NOT NULL,
            rubric       TEXT NOT NULL,
            depth        INTEGER NOT NULL,
            requests     INTEGER NOT NULL,
            meta_json    TEXT NOT NULL,
            submitted_at TEXT NOT NULL,
            ingested_at  TEXT
        );
        """
    )
    return conn


def load_shelves(path: Path) -> list[dict]:
    shelves = []
    with path.open(encoding="utf-8") as fh:
        header = next(fh).rstrip("\n").split("\t")
        for line in fh:
            if not line.strip():
                continue
            row = dict(zip(header, line.rstrip("\n").split("\t")))
            shelves.append({
                "id": row["shelf_id"],
                "lanes_visible": row["lanes_visible"] == "1",
                "label": row["label"],
                "strands": json.loads(row["strands_json"]),
                "seeds": [int(x) for x in row["seed_ids"].split(",") if x],
            })
    return shelves


def load_pages(path: Path) -> dict[str, list[int]]:
    pages = {}
    with path.open(encoding="utf-8") as fh:
        header = next(fh, None)
        for line in fh:
            if not line.strip():
                continue
            cells = line.rstrip("\n").split("\t")
            if len(cells) >= 2:
                pages[cells[0]] = [int(x) for x in cells[1].split(",") if x]
    return pages


def page_provenance(path: Path, shelves: Path) -> tuple[str, str]:
    """What ranked these pages, from the sidecar `eval-reco-labels.cs --synthetic` writes beside them.

    Wave 3 paid for a comparison whose ranker arm had silently run the linear blend, so pages that do
    not say what ranked them are refused. Pages are joined to shelves by id alone, so pages built from
    another version of the shelves file are refused too. Returns the description and the pages' hash.
    """
    sidecar = path.with_suffix(".json")
    if not sidecar.exists():
        raise ValueError(f"{path} has no {sidecar.name} beside it; rebuild the pages, or pass --unchecked-pages")
    about = json.loads(sidecar.read_text(encoding="utf-8"))
    if about.get("pagesTsvSha256") != hashlib.sha256(path.read_bytes()).hexdigest():
        raise ValueError(f"{path} does not match the hash in {sidecar.name}")
    if about.get("shelvesSha256") != hashlib.sha256(shelves.read_bytes()).hexdigest():
        raise ValueError(f"{path} was built from another version of {shelves}")
    if about.get("ranker") == "on":
        if about.get("rankedPages") != about.get("shelves") or not about.get("rankerPayloadSha256"):
            raise ValueError(f"{path}: the ranker ordered {about.get('rankedPages')} of {about.get('shelves')} pages")
        text = f"{about['variant']}, ranker {about['rankerPayloadSha256'][:12]}"
        if about.get("rankerOnLanes") and about.get("rankerFallbacks"):
            text += f" ({about['rankerFallbacks']} side tastes fell back to the blend)"
    else:
        text = f"{about['variant']}, no ranker"
    return text, about["pagesTsvSha256"]


def check_pages(args) -> None:
    if args.unchecked_pages:
        print("note: page provenance not checked")
        return
    try:
        hashes = []
        for side in ("a", "b"):
            text, digest = page_provenance(Path(getattr(args, side)), Path(args.shelves))
            print(f"pages {side}         : {text}")
            hashes.append(digest)
        if hashes[0] == hashes[1]:
            raise ValueError("both arms have the same pages, so there is nothing to compare")
    except ValueError as exc:
        sys.exit(f"error: {exc}")


def page_hash(ids: list[int]) -> str:
    return hashlib.sha256(",".join(str(i) for i in ids).encode()).hexdigest()[:16]


def check_cross_family(model: str, forbid_family: str | None, allow_same_family: bool = False) -> None:
    """Prevent self-judging when the judge belongs to the same model family that wrote the feel profiles."""
    if allow_same_family or not forbid_family:
        return
    needle = forbid_family.strip().lower()
    if needle and needle in (model or "").lower():
        raise ValueError(
            f"refusing judge model '{model}': matches forbidden profile-writer family '{forbid_family}'. "
            "Use a cross-family judge (e.g. Gemma 4 or Claude Opus) or pass --allow-same-family explicitly."
        )


def compact_card(rank: int, card: dict, concise: bool = False) -> str:
    meta = [card["type"]]
    if card["origin"]:
        meta[0] += f" ({card['origin']})"
    if card["year"]:
        meta.append(str(card["year"]))
    if card["rating"] and card["rating"] != "safe":
        meta.append(card["rating"])
    genres = ", ".join(card["genres"][: (4 if concise else 5)]) or "none"
    tags = ", ".join(card["central"][: (5 if concise else 8)])
    syn_limit = 80 if concise else 190
    syn = pairs.clean_synopsis(card["synopsis"], limit=syn_limit) if card["synopsis"] else ""
    parts = [f"{rank}. {card['title']} [{', '.join(meta)}] | Genres: {genres}"]
    if tags:
        parts.append(f"Tags: {tags}")
    if syn:
        parts.append(f"Plot: {syn}")
    return " | ".join(parts)


def render_shelf(shelf: dict, cards: dict[int, dict], show_label: bool = False) -> str:
    if show_label:
        lines = [f"Shelf summary: {shelf['label']} ({len(shelf['seeds'])} series)"]
    else:
        lines = [f"Reader shelf ({len(shelf['seeds'])} series)"]
    for idx, st in enumerate(shelf["strands"], 1):
        pct = round(st["share"] * 100)
        if show_label:
            lines.append(f"\nStrand: {st['name']} ({st['count']} series, {pct}% of shelf)")
        else:
            lines.append(f"\nTaste group {idx} ({st['count']} series, {pct}% of shelf)")
        # Show up to 6 representative titles per strand (all of them for small minority strands)
        shown = [cards[sid] for sid in st["seed_ids"][:6] if sid in cards]
        for c in shown:
            g = ", ".join(c["genres"][:4])
            t = ", ".join(c["central"][:5])
            yr = f", {c['year']}" if c["year"] else ""
            line = f"  - {c['title']} ({c['type']}{yr}): {g}"
            if t:
                line += f" | {t}"
            lines.append(line)
    return "\n".join(lines)


def render_prompt(
    shelf: dict,
    page_a: list[int],
    page_b: list[int],
    cards: dict[int, dict],
    show_label: bool = False,
) -> str:
    a_lines = "\n".join(compact_card(i, cards[cid], concise=i > 15) for i, cid in enumerate(page_a, 1) if cid in cards)
    b_lines = "\n".join(compact_card(i, cards[cid], concise=i > 15) for i, cid in enumerate(page_b, 1) if cid in cards)
    return (
        f"<shelf>\n{render_shelf(shelf, cards, show_label=show_label)}\n</shelf>\n\n"
        f"<page_a>\n{a_lines}\n</page_a>\n\n"
        f"<page_b>\n{b_lines}\n</page_b>"
    )


def request_params(model: str, effort: str, prompt: str) -> dict:
    return {
        "model": model,
        "max_tokens": 4000,
        "system": [{"type": "text", "text": RUBRIC, "cache_control": {"type": "ephemeral"}}],
        "output_config": {"effort": effort, "format": {"type": "json_schema", "schema": SCHEMA}},
        "messages": [{"role": "user", "content": prompt}],
    }


def build_tasks(shelves: list[dict], pages_a: dict[str, list[int]], pages_b: dict[str, list[int]], depth: int):
    tasks = []
    for sh in shelves:
        sid = sh["id"]
        if sid not in pages_a or sid not in pages_b:
            continue
        pa = pages_a[sid][:depth]
        pb = pages_b[sid][:depth]
        ha, hb = page_hash(pa), page_hash(pb)
        if ha == hb:
            continue
        # Both orders for mandatory position swap
        tasks.append((sh, pa, pb, ha, hb))
        tasks.append((sh, pb, pa, hb, ha))
    return tasks


def load_needed_cards(tasks):
    ids = set()
    for sh, pa, pb, _, _ in tasks:
        ids.update(sh["seeds"])
        ids.update(pa)
        ids.update(pb)
    return pairs.load_cards(ids)


def rubric_id(show_label: bool) -> str:
    return f"{RUBRIC_VERSION}+label" if show_label else RUBRIC_VERSION


def resolve_openai_compat_auth(base_url: str, api_key_env: str | None = None) -> str | None:
    """Resolve an optional Bearer token for an OpenAI-compatible endpoint without leaking OPENAI_API_KEY.

    - Never reads OPENAI_API_KEY automatically.
    - Loopback endpoints default to unauthenticated (None) unless --openai-api-key-env is set
      (or JUDGE_OPENAI_API_KEY is present in the environment).
    - Non-loopback endpoints require an explicit --openai-api-key-env to send credentials, and
      refuse to transmit credentials over plaintext HTTP.
    """
    from urllib.parse import urlparse

    parsed = urlparse(base_url)
    host = (parsed.hostname or "").lower()
    is_loopback = host in ("localhost", "127.0.0.1", "::1")

    if api_key_env is not None:
        key = os.environ.get(api_key_env, "").strip()
        if not key:
            raise ValueError(f"--openai-api-key-env '{api_key_env}' is not set or empty")
        if not is_loopback and parsed.scheme.lower() != "https":
            raise ValueError(
                f"refusing to send credentials from '{api_key_env}' over non-HTTPS remote URL '{base_url}'"
            )
        return key

    if is_loopback:
        local_key = os.environ.get("JUDGE_OPENAI_API_KEY", "").strip()
        return local_key or None

    return None


def validate_judge_payload(d: dict) -> tuple[list[int], str, str] | None:
    """Validate structured page A/B judgement JSON across Anthropic and OpenAI-compatible paths."""
    if not isinstance(d, dict):
        return None
    try:
        vals = []
        for k in ("fit_a", "fit_b", "coverage_a", "coverage_b", "variety_a", "variety_b"):
            raw = d[k]
            if isinstance(raw, bool) or not isinstance(raw, int):
                return None
            if not (0 <= raw <= 3):
                return None
            vals.append(raw)
        winner = d["winner"]
        if not isinstance(winner, str) or winner not in ("A", "B", "tie"):
            return None
        reason = str(d.get("reason", ""))[:400]
        return vals, winner, reason
    except (KeyError, TypeError, ValueError):
        return None


def store_message(
    conn, shelf_id: str, ha: str, hb: str, judge: str, depth: int, message, rubric: str = RUBRIC_VERSION
) -> str:
    usage = (message.usage.input_tokens, message.usage.output_tokens)
    if message.stop_reason == "refusal":
        conn.execute(
            "INSERT OR REPLACE INTO page_comparison VALUES (?,?,?,?,?,?,NULL,NULL,NULL,NULL,NULL,NULL,NULL,?,?,?,?,?)",
            (shelf_id, ha, hb, judge, rubric, depth, "refused", "refused", *usage, pairs.now()),
        )
        return "refused"
    if message.stop_reason != "end_turn":
        return "retry"
    text = next((block.text for block in message.content if block.type == "text"), None)
    try:
        d = json.loads(text or "")
    except json.JSONDecodeError:
        return "retry"
    validated = validate_judge_payload(d)
    if validated is None:
        return "retry"
    vals, winner, reason = validated
    conn.execute(
        "INSERT OR REPLACE INTO page_comparison VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        (
            shelf_id, ha, hb, judge, rubric, depth,
            *vals, winner, reason, "ok", *usage, pairs.now(),
        ),
    )
    return "ok"


def pending_tasks(conn, tasks, judge: str, depth: int, rubric: str = RUBRIC_VERSION):
    done = {
        (r[0], r[1], r[2])
        for r in conn.execute(
            "SELECT shelf_id, page_a_hash, page_b_hash FROM page_comparison WHERE judge = ? AND rubric = ? AND depth = ? AND status = 'ok'",
            (judge, rubric, depth),
        )
    }
    return [t for t in tasks if (t[0]["id"], t[3], t[4]) not in done]


def cmd_estimate(args) -> int:
    check_pages(args)
    conn = open_store()
    shelves = load_shelves(Path(args.shelves))
    pa, pb = load_pages(Path(args.a)), load_pages(Path(args.b))
    show_label = getattr(args, "show_label", False)
    rubric = rubric_id(show_label)
    judge = f"{args.model}/{args.effort}"
    all_tasks = build_tasks(shelves, pa, pb, args.depth)
    todo = pending_tasks(conn, all_tasks, judge, args.depth, rubric)
    if not todo:
        print(f"all {len(all_tasks)} swapped page comparisons are already cached for {judge} ({rubric})")
        return 0
    cards = load_needed_cards(todo)
    chars = sum(len(render_prompt(sh, a, b, cards, show_label=show_label)) for sh, a, b, _, _ in todo) / len(todo)
    # Measured on Opus 5.5: compact catalogue cards tokenize near ~2.6 chars/token, output ~125 tokens.
    tokens_in = chars / 2.6 + len(RUBRIC) / 3.5
    tokens_out = 150
    print(f"rubric          : {rubric} (depth {args.depth})")
    print(f"total swapped   : {len(all_tasks)} ({len(all_tasks) // 2} non-identical shelves x 2 orders)")
    print(f"waiting to send : {len(todo)}")
    print(f"per request     : about {tokens_in:.0f} input tokens, {tokens_out} output assumed")
    for model, (pi, po) in pairs.PRICES.items():
        cost_batch = len(todo) * (tokens_in * pi + tokens_out * po) / 1e6 / 2
        cost_sync = cost_batch * 2
        print(f"  {model:20} about ${cost_batch:,.2f} batch / ${cost_sync:,.2f} sync")
    print("Nothing was sent.")
    return 0


def cmd_show(args) -> int:
    shelves = load_shelves(Path(args.shelves))
    sh = next((s for s in shelves if s["id"] == args.shelf), None)
    if sh is None:
        sys.exit(f"shelf {args.shelf} not found")
    pa = load_pages(Path(args.a))[args.shelf][:args.depth]
    pb = load_pages(Path(args.b))[args.shelf][:args.depth]
    cards = pairs.load_cards(set(sh["seeds"]) | set(pa) | set(pb))
    print(RUBRIC)
    print()
    print(render_prompt(sh, pa, pb, cards, show_label=getattr(args, "show_label", False)))
    return 0


def _openai_compat_opener():
    """Return an opener that refuses all HTTP redirects so Authorization headers never follow a redirect."""
    import urllib.request

    class _NoRedirectHandler(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, req, fp, code, msg, headers, newurl):
            raise ValueError(
                f"refusing HTTP {code} redirect to '{newurl}' on OpenAI-compatible judge endpoint"
            )

    return urllib.request.build_opener(_NoRedirectHandler())


def _call_openai_compat(base_url: str, model: str, prompt: str, api_key: str | None) -> tuple[dict, int, int]:
    import urllib.request

    url = base_url.rstrip("/") + "/chat/completions"
    payload = {
        "model": model,
        "temperature": 0.0,
        "response_format": {"type": "json_schema", "json_schema": {"name": "page_ab", "schema": SCHEMA, "strict": True}},
        "messages": [
            {"role": "system", "content": RUBRIC},
            {"role": "user", "content": prompt},
        ],
    }
    headers = {"Content-Type": "application/json"}
    if api_key:
        headers["Authorization"] = f"Bearer {api_key}"
    req = urllib.request.Request(
        url,
        data=json.dumps(payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )
    opener = _openai_compat_opener()
    with opener.open(req, timeout=180) as resp:
        data = json.loads(resp.read().decode("utf-8"))
    content = data["choices"][0]["message"]["content"]
    usage = data.get("usage") or {}
    return json.loads(content), int(usage.get("prompt_tokens") or 0), int(usage.get("completion_tokens") or 0)


def cmd_run(args) -> int:
    try:
        check_cross_family(args.model, args.forbid_family, args.allow_same_family)
    except ValueError as exc:
        sys.exit(f"error: {exc}")

    check_pages(args)
    conn = open_store()
    shelves = load_shelves(Path(args.shelves))
    pa, pb = load_pages(Path(args.a)), load_pages(Path(args.b))
    show_label = getattr(args, "show_label", False)
    rubric = rubric_id(show_label)
    judge = f"{args.model}/{args.effort}"
    all_tasks = build_tasks(shelves, pa, pb, args.depth)
    todo = pending_tasks(conn, all_tasks, judge, args.depth, rubric)
    if args.limit:
        todo = todo[:args.limit]
    if not todo:
        print(f"nothing to judge for {judge} ({rubric})")
        return 0
    cards = load_needed_cards(todo)

    if args.openai_base_url:
        try:
            api_key = resolve_openai_compat_auth(args.openai_base_url, getattr(args, "openai_api_key_env", None))
        except ValueError as exc:
            sys.exit(f"error: {exc}")
        print(f"judge : {judge} via {args.openai_base_url}, rubric {rubric}, depth {args.depth}")
        print(f"tasks : {len(todo)} (OpenAI-compatible sync, auth={'bearer' if api_key else 'none'})")
        for i, (sh, a, b, ha, hb) in enumerate(todo, 1):
            prompt = render_prompt(sh, a, b, cards, show_label=show_label)
            parsed, tin, tout = _call_openai_compat(args.openai_base_url, args.model, prompt, api_key)
            validated = validate_judge_payload(parsed)
            if validated is None:
                print(f"  [{i}/{len(todo)}] {sh['id']} -> INVALID payload (not cached as ok): {parsed!r}")
                continue
            vals, winner, reason = validated
            conn.execute(
                "INSERT OR REPLACE INTO page_comparison VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                (
                    sh["id"], ha, hb, judge, rubric, args.depth,
                    *vals, winner, reason,
                    "ok", tin, tout, pairs.now(),
                ),
            )
            conn.commit()
            print(f"  [{i}/{len(todo)}] {sh['id']} -> {winner}")
        return 0

    import anthropic
    from anthropic.types.message_create_params import MessageCreateParamsNonStreaming
    from anthropic.types.messages.batch_create_params import Request

    client = anthropic.Anthropic()
    print(f"judge : {judge}, rubric {rubric}, depth {args.depth}")
    print(f"tasks : {len(todo)} ({'sync' if args.sync else 'Message Batches, half price'})")

    if args.sync:
        tot_in = tot_out = tot_cache_r = tot_cache_w = 0
        counts: dict[str, int] = {}
        for i, (sh, a, b, ha, hb) in enumerate(todo, 1):
            prompt = render_prompt(sh, a, b, cards, show_label=show_label)
            msg = client.messages.create(**request_params(args.model, args.effort, prompt))
            status = store_message(conn, sh["id"], ha, hb, judge, args.depth, msg, rubric=rubric)
            conn.commit()
            counts[status] = counts.get(status, 0) + 1
            u = msg.usage
            tot_in += u.input_tokens
            tot_out += u.output_tokens
            tot_cache_r += getattr(u, "cache_read_input_tokens", 0) or 0
            tot_cache_w += getattr(u, "cache_creation_input_tokens", 0) or 0
            print(f"  {i}/{len(todo)} {sh['id']} ({ha} vs {hb}): {status} (in={u.input_tokens} out={u.output_tokens} cr={getattr(u,'cache_read_input_tokens',0) or 0})")
        pi, po = pairs.PRICES[args.model]
        cost = (tot_in * pi + tot_cache_w * pi * 1.25 + tot_cache_r * pi * 0.10 + tot_out * po) / 1e6
        print(f"sync done: {counts}, tokens in={tot_in} out={tot_out} cache_w={tot_cache_w} cache_r={tot_cache_r}, actual ~${cost:.4f}")
        return 0

    meta = {}
    reqs = []
    for idx, (sh, a, b, ha, hb) in enumerate(todo):
        cid = f"p{idx}"
        meta[cid] = [sh["id"], ha, hb]
        reqs.append(
            Request(
                custom_id=cid,
                params=MessageCreateParamsNonStreaming(
                    **request_params(args.model, args.effort, render_prompt(sh, a, b, cards, show_label=show_label))
                ),
            )
        )
    batch = client.messages.batches.create(requests=reqs)
    conn.execute(
        "INSERT INTO page_batch VALUES (?,?,?,?,?,?,?,NULL)",
        (batch.id, judge, rubric, args.depth, len(reqs), json.dumps(meta), pairs.now()),
    )
    conn.commit()
    print(f"  submitted {batch.id} with {len(reqs)} requests")
    return cmd_resume(args)


def cmd_resume(args) -> int:
    import anthropic

    conn = open_store()
    waiting = conn.execute(
        "SELECT id, judge, rubric, depth, meta_json FROM page_batch WHERE ingested_at IS NULL ORDER BY submitted_at"
    ).fetchall()
    if not waiting:
        print("no page batch is waiting")
        return 0
    client = anthropic.Anthropic()
    for batch_id, judge, rubric, depth, meta_json in waiting:
        pairs.wait_for(client, batch_id)
        meta = json.loads(meta_json)
        counts: dict[str, int] = {}
        tot_in = tot_out = tot_cr = tot_cw = 0
        for entry in client.messages.batches.results(batch_id):
            sid, ha, hb = meta[entry.custom_id]
            if entry.result.type == "succeeded":
                msg = entry.result.message
                status = store_message(conn, sid, ha, hb, judge, depth, msg, rubric=rubric)
                u = msg.usage
                tot_in += u.input_tokens
                tot_out += u.output_tokens
                tot_cr += getattr(u, "cache_read_input_tokens", 0) or 0
                tot_cw += getattr(u, "cache_creation_input_tokens", 0) or 0
            else:
                status = entry.result.type
            counts[status] = counts.get(status, 0) + 1
        conn.execute("UPDATE page_batch SET ingested_at = ? WHERE id = ?", (pairs.now(), batch_id))
        conn.commit()
        model = judge.split("/")[0]
        pi, po = pairs.PRICES.get(model, (4.0, 20.0))
        cost = 0.5 * (tot_in * pi + tot_cw * pi * 1.25 + tot_cr * pi * 0.10 + tot_out * po) / 1e6
        print(f"  {batch_id}: {counts}, tokens in={tot_in} out={tot_out} cw={tot_cw} cr={tot_cr}, actual batch ~${cost:.4f}")
    return 0


def boot(diffs: list[float], reps: int = 10000):
    if not diffs:
        return float("nan"), float("nan"), float("nan")
    rng = random.Random(20261129)
    n = len(diffs)
    m = sum(diffs) / n
    means = sorted(sum(rng.choice(diffs) for _ in range(n)) / n for _ in range(reps))
    return m, means[int(0.025 * reps)], means[int(0.975 * reps)]


def objective_strand_coverage(shelf: dict, page: list[int], cards: dict[int, dict]) -> dict[str, float]:
    """Fraction of the page matching each strand's exact public type + required/forbidden genres."""
    out = {}
    for st in shelf["strands"]:
        req = set(st["req"])
        forb = set(st["forbid"])
        hits = 0
        for cid in page:
            c = cards.get(cid)
            if c and c["type"] == st["type"] and req.issubset(set(c["genres"])) and not (forb & set(c["genres"])):
                hits += 1
        out[st["name"]] = hits / max(len(page), 1)
    return out


def cmd_report(args) -> int:
    check_pages(args)
    conn = open_store()
    shelves = load_shelves(Path(args.shelves))
    pa_map, pb_map = load_pages(Path(args.a)), load_pages(Path(args.b))
    rubric = rubric_id(getattr(args, "show_label", False))
    judge = f"{args.model}/{args.effort}"
    cards = pairs.load_cards(
        {i for sh in shelves for i in sh["seeds"]}
        | {i for p in pa_map.values() for i in p[:args.depth]}
        | {i for p in pb_map.values() for i in p[:args.depth]}
    )

    rows = []
    for sh in shelves:
        sid = sh["id"]
        if sid not in pa_map or sid not in pb_map:
            continue
        pa, pb = pa_map[sid][:args.depth], pb_map[sid][:args.depth]
        ha, hb = page_hash(pa), page_hash(pb)

        cov_a = objective_strand_coverage(sh, pa, cards)
        cov_b = objective_strand_coverage(sh, pb, cards)
        side_strands = sh["strands"][1:]
        side_a = sum(cov_a[s["name"]] for s in side_strands)
        side_b = sum(cov_b[s["name"]] for s in side_strands)
        side_target = sum(s["share"] for s in side_strands)

        if ha == hb:
            rows.append({
                "shelf": sh, "identical": True, "judged": True, "consistent": True,
                "verdict": "tie", "net": 0.0,
                "fit_a": None, "fit_b": None, "dfit": 0.0,
                "cov_a": None, "cov_b": None, "dcov": 0.0,
                "var_a": None, "var_b": None, "dvar": 0.0,
                "side_a": side_a, "side_b": side_b, "side_target": side_target,
            })
            continue

        r1 = conn.execute(
            "SELECT fit_a, fit_b, coverage_a, coverage_b, variety_a, variety_b, winner, reason "
            "FROM page_comparison WHERE shelf_id=? AND page_a_hash=? AND page_b_hash=? AND judge=? AND rubric=? AND depth=? AND status='ok'",
            (sid, ha, hb, judge, rubric, args.depth),
        ).fetchone()
        r2 = conn.execute(
            "SELECT fit_a, fit_b, coverage_a, coverage_b, variety_a, variety_b, winner, reason "
            "FROM page_comparison WHERE shelf_id=? AND page_a_hash=? AND page_b_hash=? AND judge=? AND rubric=? AND depth=? AND status='ok'",
            (sid, hb, ha, judge, rubric, args.depth),
        ).fetchone()
        if not r1 or not r2:
            rows.append({"shelf": sh, "identical": False, "judged": False, "side_a": side_a, "side_b": side_b, "side_target": side_target})
            continue

        # In r1: A=base, B=variant. In r2: A=variant, B=base.
        fit_a = (r1[0] + r2[1]) / 2.0
        fit_b = (r1[1] + r2[0]) / 2.0
        cov_ja = (r1[2] + r2[3]) / 2.0
        cov_jb = (r1[3] + r2[2]) / 2.0
        var_a = (r1[4] + r2[5]) / 2.0
        var_b = (r1[5] + r2[4]) / 2.0
        w1 = "B" if r1[6] == "B" else "A" if r1[6] == "A" else "tie"
        w2 = "B" if r2[6] == "A" else "A" if r2[6] == "B" else "tie"
        consistent = (w1 == w2)
        verdict = w1 if consistent else "inconsistent"
        net = 1.0 if verdict == "B" else -1.0 if verdict == "A" else 0.0
        rows.append({
            "shelf": sh, "identical": False, "judged": True, "consistent": consistent,
            "verdict": verdict, "net": net,
            "fit_a": fit_a, "fit_b": fit_b, "dfit": fit_b - fit_a,
            "cov_a": cov_ja, "cov_b": cov_jb, "dcov": cov_jb - cov_ja,
            "var_a": var_a, "var_b": var_b, "dvar": var_b - var_a,
            "side_a": side_a, "side_b": side_b, "side_target": side_target,
            "r1": r1[7], "r2": r2[7],
        })

    judged = [r for r in rows if r["judged"]]
    non_id = [r for r in judged if not r["identical"]]
    print(f"Page A/B report ({judge}, {rubric}, depth {args.depth}): A={args.a} vs B={args.b}")
    print(f"shelves: {len(rows)} total, {len(judged)} judged ({len(rows) - len(judged)} missing), {len(non_id)} non-identical")

    def summarize(label: str, subset: list[dict]):
        if not subset:
            return
        sub_ni = [r for r in subset if not r["identical"]]
        wb = sum(r["verdict"] == "B" for r in subset)
        wa = sum(r["verdict"] == "A" for r in subset)
        wt = sum(r["verdict"] == "tie" for r in subset)
        wi = sum(r["verdict"] == "inconsistent" for r in subset)
        cons = sum(r["consistent"] for r in sub_ni) / len(sub_ni) if sub_ni else 1.0
        print(f"\n[{label}] n={len(subset)} (non-identical={len(sub_ni)}) | B wins={wb}, A wins={wa}, tie={wt}, swap-inconsistent={wi} | swap consistency={cons:.1%}")
        m_net, lo_net, hi_net = boot([r["net"] for r in subset])
        print(f"  net win rate (B-A)  : {m_net:+.3f} [{lo_net:+.3f}, {hi_net:+.3f}]")
        for key, name in (("dfit", "fit (0-3)"), ("dcov", "coverage (0-3)"), ("dvar", "variety (0-3)")):
            vals_a = [r[key.replace("d", "") + "_a"] for r in sub_ni if r[key.replace("d", "") + "_a"] is not None]
            vals_b = [r[key.replace("d", "") + "_b"] for r in sub_ni if r[key.replace("d", "") + "_b"] is not None]
            m, lo, hi = boot([r[key] for r in subset])
            ma = sum(vals_a) / len(vals_a) if vals_a else float("nan")
            mb = sum(vals_b) / len(vals_b) if vals_b else float("nan")
            print(f"  {name:20}: {ma:.2f} -> {mb:.2f}  diff {m:+.3f} [{lo:+.3f}, {hi:+.3f}]")
        sa = sum(r["side_a"] for r in subset) / len(subset)
        sb = sum(r["side_b"] for r in subset) / len(subset)
        st = sum(r["side_target"] for r in subset) / len(subset)
        ms, los, his = boot([r["side_b"] - r["side_a"] for r in subset])
        print(f"  objective side share: {sa:.1%} -> {sb:.1%} (shelf {st:.1%})  diff {ms*100:+.1f} [{los*100:+.1f}, {his*100:+.1f}] pts")

    summarize("ALL", judged)
    summarize("lanes_visible=1", [r for r in judged if r["shelf"]["lanes_visible"]])
    summarize("lanes_visible=0 (ShelfLanes blind spot)", [r for r in judged if not r["shelf"]["lanes_visible"]])

    if args.verbose:
        print("\nPer-shelf detail:")
        for r in judged:
            sh = r["shelf"]
            tag = "VIS" if sh["lanes_visible"] else "BLIND"
            print(f"  {sh['id']:30} [{tag:5}] verdict={r['verdict']:12} side={r['side_a']:.0%}->{r['side_b']:.0%} (target {r['side_target']:.0%}) "
                  f"dfit={r['dfit']:+.1f} dcov={r['dcov']:+.1f} dvar={r['dvar']:+.1f}")
    return 0


def cmd_stats(args) -> int:
    conn = open_store()
    rows = conn.execute(
        "SELECT judge, rubric, depth, status, COUNT(*), COALESCE(SUM(input_tokens),0), COALESCE(SUM(output_tokens),0) "
        "FROM page_comparison GROUP BY 1,2,3,4 ORDER BY 1,2,3,4"
    ).fetchall()
    if not rows:
        print("no page comparisons stored")
        return 0
    print(f"{'judge':26}{'rubric':12}{'depth':>6}{'status':>8}{'n':>6}{'in_tok':>10}{'out_tok':>9}")
    for judge, rubric, depth, status, count, tin, tout in rows:
        print(f"{judge:26}{rubric:12}{depth:6}{status:>8}{count:6}{tin:10,}{tout:9,}")
    return 0


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="command", required=True)

    def common(sp):
        sp.add_argument("--shelves", default="distribution/synthetic-shelves.tsv")
        sp.add_argument("--a", required=True, help="baseline pages TSV (shelf_id<TAB>id,id,...)")
        sp.add_argument("--b", required=True, help="variant pages TSV")
        sp.add_argument("--depth", type=int, default=DEFAULT_DEPTH)
        sp.add_argument("--unchecked-pages", action="store_true",
                        help="judge pages that carry no record of what ranked them")
        sp.add_argument("--model", default=pairs.DEFAULT_MODEL)
        sp.add_argument("--effort", default=pairs.DEFAULT_EFFORT, choices=["low", "medium", "high"])
        sp.add_argument("--show-label", action="store_true", help="include synthetic archetype label header (default hidden)")
        sp.add_argument("--forbid-family", default=DEFAULT_FORBID_FAMILY,
                        help="refuse judge models matching this substring (default: qwen, which wrote feel profiles)")
        sp.add_argument("--allow-same-family", action="store_true", help="override --forbid-family guard")

    est = sub.add_parser("estimate")
    common(est)
    est.set_defaults(run=cmd_estimate)

    sh = sub.add_parser("show")
    common(sh)
    sh.add_argument("--shelf", required=True)
    sh.set_defaults(run=cmd_show)

    rn = sub.add_parser("run")
    common(rn)
    rn.add_argument("--sync", action="store_true")
    rn.add_argument("--limit", type=int)
    rn.add_argument("--openai-base-url", default=None,
                    help="local OpenAI-compatible base URL (e.g. http://localhost:11434/v1) for cross-family open-model judging")
    rn.add_argument("--openai-api-key-env", default=None,
                    help="explicit env var holding Bearer token for --openai-base-url (never auto-forwards OPENAI_API_KEY)")
    rn.set_defaults(run=cmd_run)

    rs = sub.add_parser("resume")
    rs.set_defaults(run=cmd_resume)

    rp = sub.add_parser("report")
    common(rp)
    rp.add_argument("--verbose", action="store_true")
    rp.set_defaults(run=cmd_report)

    st = sub.add_parser("stats")
    st.set_defaults(run=cmd_stats)

    args = p.parse_args()
    return args.run(args)


if __name__ == "__main__":
    sys.exit(main())
