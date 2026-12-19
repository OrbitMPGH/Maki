"""Shared store, catalogue card rendering, and Anthropic batch helpers for judge-*.py."""

from __future__ import annotations

import json
import os
import re
import sqlite3
import time
from pathlib import Path

from dist_common import artifacts_dir, chunked, config_dir, connect_ro, now_utc as now, parse_json_list

DEFAULT_MODEL = "claude-opus-5-5"
DEFAULT_EFFORT = "low"
BATCH_LIMIT = 10_000

# List prices per million tokens (input, output), cached 2026-11-03. Batches are half price.
PRICES = {
    "claude-opus-5-5": (4.00, 20.00),
    "claude-sonnet-5-5": (2.00, 10.00),
    "claude-haiku-5-5": (0.10, 0.50),
}

LINK = re.compile(r"\[([^\]]*)\]\([^)]*\)")
URL = re.compile(r"https?://\S+")
TAG = re.compile(r"<[^>]+>")
BOILERPLATE = re.compile(
    r"^\s*(\*+\s*)?(note|source|original (web)?(toon|novel|comic)|published in|pairing|"
    r"official (english|translation)|links?|alternative|read (it )?(on|at))\b.*$",
    re.IGNORECASE | re.MULTILINE,
)
LANGUAGES = {"ja": "Japan", "ko": "Korea", "zh": "China", "zh-hk": "Hong Kong", "zh-tw": "Taiwan", "en": "English"}
CENTRAL = {"core": 0, "defining": 1}
MINOR = {"recurrent": 0, "unweighted": 1}

BASE_SCHEMA = """
CREATE TABLE IF NOT EXISTS judgement (
    seed_id INTEGER NOT NULL, cand_id INTEGER NOT NULL, judge TEXT NOT NULL, rubric TEXT NOT NULL,
    feel INTEGER, enjoy INTEGER, insufficient INTEGER NOT NULL DEFAULT 0,
    same_franchise INTEGER, recognise_seed INTEGER, recognise_cand INTEGER,
    reason TEXT, status TEXT NOT NULL, input_tokens INTEGER, output_tokens INTEGER, created_at TEXT NOT NULL,
    PRIMARY KEY (seed_id, cand_id, judge, rubric)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS batch (
    id TEXT PRIMARY KEY, judge TEXT NOT NULL, rubric TEXT NOT NULL,
    requests INTEGER NOT NULL, submitted_at TEXT NOT NULL, ingested_at TEXT
);
CREATE TABLE IF NOT EXISTS owner_label (
    seed_id INTEGER NOT NULL, cand_id INTEGER NOT NULL, rubric TEXT NOT NULL,
    feel INTEGER, enjoy INTEGER, insufficient INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL,
    PRIMARY KEY (seed_id, cand_id, rubric)
) WITHOUT ROWID;
"""


def open_store(extra_ddl: str = "") -> sqlite3.Connection:
    path = artifacts_dir() / "judgements.db"
    path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(path)
    conn.executescript(BASE_SCHEMA + extra_ddl)
    return conn


def clean_synopsis(text: str | None, limit: int = 700) -> str:
    text = TAG.sub(" ", text or "")
    text = URL.sub("", LINK.sub(lambda m: m.group(1), text))
    text = re.sub(r"\(\s*source\s*:[^)]*\)", "", text, flags=re.IGNORECASE)
    text = re.split(r"(?im)^\s*[*_]*\s*notes?\s*:?\s*[*_]*\s*$", text)[0]
    text = BOILERPLATE.sub("", text)
    text = re.sub(r"\\([-*_.!#\[\]()])", r"\1", text)
    text = re.sub(r"\s+", " ", re.sub(r"[*_#>`]+", "", text)).strip()
    return (text[:limit].rsplit(" ", 1)[0] + " ...") if len(text) > limit else text


def names(raw: str | None) -> list[str]:
    return [str(n) for n in parse_json_list(raw) if n]


def load_cards(ids: set[int]) -> dict[int, dict]:
    dump = connect_ro(config_dir() / "mangabaka.db")
    cards: dict[int, dict] = {}
    try:
        for chunk in chunked(sorted(ids), 500):
            rows = dump.execute(
                "SELECT id, title, type, year, status, total_chapters, content_rating, original_language, "
                "authors, artists, genres, tags_v2, description FROM series WHERE id IN (%s)"
                % ",".join("?" * len(chunk)),
                chunk,
            )
            for sid, title, kind, year, status, chapters, rating, lang, authors, artists, genres, tags, text in rows:
                central, minor = [], []
                for tag in parse_json_list(tags):
                    if tag.get("is_spoiler"):
                        continue
                    w = tag.get("weight")
                    if w in CENTRAL:
                        central.append((CENTRAL[w], tag["name"]))
                    elif w in MINOR:
                        minor.append((MINOR[w], tag["name"]))
                cards[sid] = {
                    "title": title or "", "type": kind or "", "origin": LANGUAGES.get((lang or "").lower(), ""),
                    "year": year, "status": status or "", "chapters": chapters, "rating": rating or "",
                    "creators": list(dict.fromkeys(names(authors) + names(artists)))[:4],
                    "genres": names(genres),
                    "central": [n for _, n in sorted(central)][:20],
                    "minor": [n for _, n in sorted(minor)][:12],
                    "synopsis": clean_synopsis(text),
                }
    finally:
        dump.close()
    return cards


def render_card(card: dict) -> str:
    facts = [card["type"] + (f" ({card['origin']})" if card["origin"] else "")]
    if card["year"]:
        facts.append(f"first published {card['year']}")
    if card["status"]:
        facts.append(card["status"])
    if card["chapters"]:
        facts.append(f"{card['chapters']} chapters")
    if card["rating"]:
        facts.append(f"content rating: {card['rating']}")
    lines = [
        f"Title: {card['title']}",
        "Format: " + ", ".join(facts),
        "Creators: " + (", ".join(card["creators"]) or "unknown"),
        "Genres: " + (", ".join(card["genres"]) or "none listed"),
        "Central tags: " + (", ".join(card["central"]) or "none listed"),
    ]
    if card["minor"]:
        lines.append("Other tags: " + ", ".join(card["minor"]))
    lines.append("Synopsis: " + (card["synopsis"] or "none"))
    return "\n".join(lines)


def request_params(model: str, effort: str, prompt: str, rubric: str, schema: dict, max_tokens: int = 4000) -> dict:
    return {
        "model": model,
        "max_tokens": max_tokens,
        "system": [{"type": "text", "text": rubric, "cache_control": {"type": "ephemeral"}}],
        "output_config": {"effort": effort, "format": {"type": "json_schema", "schema": schema}},
        "messages": [{"role": "user", "content": prompt}],
    }


def extract_message_json(message) -> tuple[str, object, tuple[int, int]]:
    """Parse an Anthropic message into ('ok', dict, usage), ('refused', category, usage), or ('retry', None, usage)."""
    usage = (message.usage.input_tokens, message.usage.output_tokens)
    if message.stop_reason == "refusal":
        cat = message.stop_details.category if getattr(message, "stop_details", None) else None
        return "refused", cat, usage
    if message.stop_reason != "end_turn":
        return "retry", None, usage
    text = next((b.text for b in message.content if b.type == "text"), None)
    try:
        return "ok", json.loads(text or ""), usage
    except json.JSONDecodeError:
        return "retry", None, usage


def wait_for(client, batch_id: str):
    while True:
        batch = client.messages.batches.retrieve(batch_id)
        if batch.processing_status == "ended":
            return batch
        c = batch.request_counts
        print(f"  {batch_id}: {c.succeeded} done, {c.processing} processing, {c.errored} errored")
        time.sleep(60)


def print_price_estimates(count: int, tokens_in: float, tokens_out: float, *, show_sync: bool = False, decimals: int = 2) -> None:
    fmt = f",.{decimals}f"
    for model, (pi, po) in PRICES.items():
        batch = count * (tokens_in * pi + tokens_out * po) / 1e6 / 2
        if show_sync:
            print(f"  {model:20} about ${batch:{fmt}} batch / ${batch * 2:{fmt}} sync")
        else:
            print(f"  {model:20} about ${batch:{fmt}} as a batch")


def create_anthropic_batch(client, pairs_id_prompt, *, model: str, effort: str, rubric: str, schema: dict):
    from anthropic.types.message_create_params import MessageCreateParamsNonStreaming
    from anthropic.types.messages.batch_create_params import Request

    reqs = [
        Request(custom_id=cid, params=MessageCreateParamsNonStreaming(**request_params(model, effort, prompt, rubric, schema)))
        for cid, prompt in pairs_id_prompt
    ]
    return client.messages.batches.create(requests=reqs)


def calc_cost(model: str, tin: int, tout: int, *, batch_price: bool = False, cache_w: int = 0, cache_r: int = 0) -> float | None:
    price = PRICES.get(model.split("/")[0])
    if not price:
        return None
    pi, po = price
    return (tin * pi + cache_w * pi * 1.25 + cache_r * pi * 0.10 + tout * po) / 1e6 * (0.5 if batch_price else 1.0)


def write_tsv_atomic(path: Path, header: str, rows) -> None:
    tmp = path.with_name(path.name + ".tmp")
    with tmp.open("w", encoding="utf-8", newline="\n") as fh:
        fh.write(header + "\n")
        for row in rows:
            fh.write("\t".join(str(x) for x in row) + "\n")
    os.replace(tmp, path)
