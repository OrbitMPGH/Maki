"""Whole-shelf rubric for the judged shelf panel: estimate, show, and batch request builder.

    python distribution/judge-shelf.py estimate
    python distribution/judge-shelf.py show <shelf> <candidate>
    python distribution/judge-shelf.py requests --out shelf-want-requests.jsonl
"""

import argparse
import json
import random
import statistics
import sys
from collections import Counter
from pathlib import Path

import judge_common as jc

RUBRIC_VERSION = "shelf-v1"
TYPICAL = 8
OUTLIERS = 4

RUBRIC = """You are grading recommendations for a manga, manhwa and manhua reading app.

You are given a summary of the SHELF of series one reader has finished, the three series on that shelf closest to the candidate, and one CANDIDATE the app recommended to that reader. The reader has not read the candidate. Judge only from the information given. Do not use how famous a series is, and do not assume facts about a plot that are not in the text you were given.

Scale "want": how likely is it that this reader would want to read the candidate next?
3: Squarely what this reader reads. It matches the main taste of the shelf in premise, tone and audience, and sits close to something they finished.
2: A good fit for a real strand of the shelf. Several of their series tell its kind of story, or it is very close to one they finished and at home beside the rest.
1: A stretch. It connects to the shelf only through a broad genre, a setting or a single unusual title, and the reading experience differs from most of what they read.
0: A mismatch this reader would skip or object to: an audience, content rating or kind of story the shelf does not contain.

Field "strand": which part of the shelf the candidate answers to. "main" when it matches what most of the shelf is, "side" when it matches a minority interest that is clearly present, "none" when nothing on the shelf supports it.

Rules:
- The shelf summary is the evidence of taste. A candidate that resembles one unusual title and nothing else on a large shelf scores at most 1.
- A sequel, spin-off or another work by a creator on the shelf can score 3.
- Shared words in titles, or a single shared tag, are not evidence.
- Do not mark down for format alone, but weigh audience and content rating: explicit adult content for a shelf with none is 0.
- If the candidate's synopsis and tag list are too thin to judge, set "insufficient" to true and give your best guess anyway.
- "recognise_candidate" says whether you know the series from outside the text given. It does not change the scores.
- "reason" is one sentence of at most 25 words naming what decided the score."""

SCHEMA = {
    "type": "object",
    "properties": {
        "want": {"type": "integer", "enum": [0, 1, 2, 3]},
        "strand": {"type": "string", "enum": ["main", "side", "none"]},
        "insufficient": {"type": "boolean"},
        "recognise_candidate": {"type": "boolean"},
        "reason": {"type": "string"},
    },
    "required": ["want", "strand", "insufficient", "recognise_candidate", "reason"],
    "additionalProperties": False,
}


def eval_dir() -> Path:
    return jc.artifacts_dir() / "eval"


def read_shelves(path: Path) -> dict[int, list[int]]:
    shelves = {}
    with path.open(encoding="utf-8") as fh:
        next(fh, None)
        for line in fh:
            cells = line.rstrip("\n").split("\t")
            if len(cells) >= 2 and cells[1]:
                shelves[int(cells[0])] = [int(s) for s in cells[1].split(",")]
    return shelves


def read_queue(path: Path) -> list[tuple[int, int, list[int]]]:
    queue = []
    with path.open(encoding="utf-8") as fh:
        next(fh, None)
        for line in fh:
            cells = line.rstrip("\n").split("\t")
            if len(cells) >= 3:
                queue.append((int(cells[0]), int(cells[1]), [int(s) for s in cells[2].split(",") if s]))
    return queue


def shares(counter: Counter, total: int, top: int) -> str:
    return ", ".join(f"{name} {count * 100 // total}%" for name, count in counter.most_common(top))


def render_shelf(seed_ids: list[int], cards: dict[int, dict]) -> str:
    shelf = [cards[sid] for sid in seed_ids if sid in cards]
    total = len(shelf)
    formats = Counter(c["type"] or "unknown" for c in shelf)
    ratings = Counter(c["rating"] or "unknown" for c in shelf)
    genres = Counter(g for c in shelf for g in c["genres"])
    tags = Counter(t for c in shelf for t in c["central"])
    years = sorted(c["year"] for c in shelf if c["year"])

    def typical(c: dict) -> float:
        facets = c["genres"] + c["central"]
        return sum(genres[f] + tags[f] for f in facets) / total / len(facets) if facets else 0.0

    ranked = sorted(shelf, key=lambda c: (-typical(c), c["title"]))
    head, tail = ranked[:TYPICAL], ranked[max(TYPICAL, len(ranked) - OUTLIERS):]

    def line(c: dict) -> str:
        kind = c["type"] + (f", {c['year']}" if c["year"] else "")
        text = f"- {c['title']} ({kind}): {', '.join(c['genres'][:4]) or 'no genres'}"
        return text + ("; tags: " + ", ".join(c["central"][:6]) if c["central"] else "")

    lines = [f"Finished series: {total}", "Format: " + shares(formats, total, 4)]
    if years:
        q = statistics.quantiles(years, n=4) if len(years) >= 4 else [years[0], years[len(years) // 2], years[-1]]
        lines.append(f"First published: mostly {q[0]:.0f} to {q[2]:.0f}, median {q[1]:.0f}")
    lines += [
        "Content rating: " + shares(ratings, total, 4),
        "Genres (share of the shelf): " + shares(genres, total, 10),
        "Central tags (share of the shelf): " + shares(tags, total, 18),
        "Typical of the shelf:",
        *(line(c) for c in head),
    ]
    if tail:
        lines += ["Less typical, also on the shelf:", *(line(c) for c in tail)]
    return "\n".join(lines)


def render_request(seed_ids: list[int], near: list[int], cand: int, cards: dict[int, dict]) -> str:
    closest = "\n---\n".join(jc.render_card(cards[sid]) for sid in near if sid in cards)
    return (
        f"<shelf>\n{render_shelf(seed_ids, cards)}\n</shelf>\n\n"
        f"<closest_on_shelf>\n{closest}\n</closest_on_shelf>\n\n"
        f"<candidate>\n{jc.render_card(cards[cand])}\n</candidate>"
    )


def request_params(model: str, effort: str, prompt: str) -> dict:
    return jc.request_params(model, effort, prompt, RUBRIC, SCHEMA)


def load(args):
    shelves_path = Path(args.shelves) if args.shelves else eval_dir() / "shelf-want-shelves.tsv"
    queue_path = Path(args.queue) if args.queue else eval_dir() / "shelf-want-queue.tsv"
    if not shelves_path.exists() or not queue_path.exists():
        sys.exit(
            f"missing {shelves_path} or {queue_path}. Run: dotnet run distribution/eval-reco-labels.cs -- "
            "library --shelf-judged --next ..."
        )
    shelves = read_shelves(shelves_path)
    queue = [row for row in read_queue(queue_path) if row[0] in shelves]
    ids = {cand for _, cand, _ in queue} | {sid for _, _, near in queue for sid in near}
    ids |= {sid for shelf, _, _ in queue for sid in shelves[shelf]}
    cards = jc.load_cards(ids)
    usable = [row for row in queue if row[1] in cards]
    if len(usable) < len(queue):
        print(f"  {len(queue) - len(usable)} pairs skipped: the candidate is missing from the dump")
    return shelves, usable, cards


def cmd_estimate(args) -> int:
    shelves, queue, cards = load(args)
    if not queue:
        print("the queue is empty")
        return 0
    sample = random.Random(1).sample(queue, min(300, len(queue)))
    chars = sum(len(render_request(shelves[s], near, c, cards)) for s, c, near in sample) / len(sample)
    tokens_in, tokens_out = (chars + len(RUBRIC)) / 4, 350
    print(f"rubric        : {RUBRIC_VERSION}")
    print(f"pairs waiting : {len(queue)} over {len({s for s, _, _ in queue})} shelves")
    print(f"per pair      : about {tokens_in:.0f} input tokens, {tokens_out} output assumed at effort {args.effort}")
    jc.print_price_estimates(len(queue), tokens_in, tokens_out, decimals=2)
    print("An estimate from character counts; nothing was sent.")
    return 0


def cmd_show(args) -> int:
    shelves, queue, cards = load(args)
    row = next((r for r in queue if r[0] == args.shelf and r[1] == args.candidate), None)
    if row is None:
        print("error: that (shelf, candidate) is not in the queue")
        return 1
    print(RUBRIC + "\n\n" + render_request(shelves[row[0]], row[2], row[1], cards))
    return 0


def cmd_requests(args) -> int:
    shelves, queue, cards = load(args)
    out = Path(args.out)
    with out.open("w", encoding="utf-8", newline="\n") as fh:
        for shelf, cand, near in queue:
            prompt = render_request(shelves[shelf], near, cand, cards)
            fh.write(json.dumps({"custom_id": f"s{shelf}-c{cand}", "params": request_params(args.model, args.effort, prompt)}, ensure_ascii=False) + "\n")
    print(f"{len(queue)} Message Batches requests written to {out}. Nothing was sent.")
    return 0


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)

    def common(p):
        p.add_argument("--model", default=jc.DEFAULT_MODEL)
        p.add_argument("--effort", default=jc.DEFAULT_EFFORT, choices=["low", "medium", "high", "xhigh", "max"])
        p.add_argument("--queue", help="defaults to <artifacts>/eval/shelf-want-queue.tsv")
        p.add_argument("--shelves", help="defaults to <artifacts>/eval/shelf-want-shelves.tsv")

    for name, hlp, fn in (
        ("estimate", "size and rough cost of the queue, no API call", cmd_estimate),
        ("show", "print the exact prompt for one pair, no API call", cmd_show),
        ("requests", "write the batch requests to a file, no API call", cmd_requests),
    ):
        sp = sub.add_parser(name, help=hlp)
        if name == "show":
            sp.add_argument("shelf", type=int)
            sp.add_argument("candidate", type=int)
        elif name == "requests":
            sp.add_argument("--out", required=True)
        common(sp)
        sp.set_defaults(run=fn)

    args = parser.parse_args()
    return args.run(args)


if __name__ == "__main__":
    sys.exit(main())
