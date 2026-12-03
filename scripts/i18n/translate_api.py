#!/usr/bin/env python3
"""Machine-translates pending frontend catalogue entries with Claude Haiku through the Anthropic API.

The same job the translate skill gives to agents, as a repeatable script that does not spend a
Claude Code session. It follows the one write rule in scripts/i18n/TRANSLATING-AGENT.md: only an
entry whose translation is empty or flagged fuzzy is written, and everything written keeps
`#, fuzzy`, because a machine translation is exactly what that flag means.

Each language is one request per chunk of entries, with TRANSLATING-AGENT.md and glossary.md as the
instructions and a JSON schema for the answer. A translation that drops or invents a {placeholder},
carries an em dash, or adds whitespace the English lacks is left empty and reported, so the
validator never sees it. Run `node scripts/i18n/validate.mjs --locale <code>` afterwards anyway.

Usage, after `npx lingui extract --clean` in frontend/:
  python -I scripts/i18n/translate_api.py --locales de,fr --new-since "$(git merge-base HEAD origin/dev)" [--dry-run]
  python -I scripts/i18n/translate_api.py --locales de --ref src/lib/glossary

`--new-since` takes the commit a branch started from, not a moving `origin/dev`: once dev has moved
on, strings it reworded look new and someone else's work gets translated.

Credentials: `ant auth login` (or ANTHROPIC_API_KEY). Needs the `anthropic` package.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
LOCALES = ROOT / 'locales'
MODEL = 'claude-haiku-5-5'

LANGUAGE_NAMES = {
    'de': 'German', 'fr': 'French', 'es': 'Spanish', 'pt-BR': 'Brazilian Portuguese', 'pl': 'Polish',
    'ru': 'Russian', 'tr': 'Turkish', 'ja': 'Japanese', 'zh-Hans': 'Simplified Chinese', 'ko': 'Korean',
}

PLACEHOLDER = re.compile(r'\{([A-Za-z0-9_]+)')
EM_DASH = '\u2014'


@dataclass
class Entry:
    start: int
    end: int
    lines: list[str]
    msgid: str
    msgstr: str
    fuzzy: bool
    comments: list[str] = field(default_factory=list)
    references: list[str] = field(default_factory=list)


def unescape(s: str) -> str:
    out, i = [], 0
    while i < len(s):
        c = s[i]
        if c == '\\' and i + 1 < len(s):
            n = s[i + 1]
            out.append({'n': '\n', 't': '\t', '"': '"', '\\': '\\'}.get(n, n))
            i += 2
        else:
            out.append(c)
            i += 1
    return ''.join(out)


def escape(s: str) -> str:
    return s.replace('\\', '\\\\').replace('"', '\\"').replace('\n', '\\n').replace('\t', '\\t')


def field_value(lines: list[str], name: str) -> tuple[str | None, int, int]:
    """The value of `msgid`/`msgstr` across folded lines, and the line range it occupies."""
    for i, line in enumerate(lines):
        if line.startswith(name + ' '):
            first = line[len(name) + 1:].strip()
            value = unescape(first[1:-1]) if first.startswith('"') else ''
            j = i + 1
            while j < len(lines) and lines[j].strip().startswith('"'):
                value += unescape(lines[j].strip()[1:-1])
                j += 1
            return value, i, j
    return None, -1, -1


def read_entries(text: str) -> list[Entry]:
    """Live entries with their position in `text`, so they can be rewritten in place."""
    entries = []
    for m in re.finditer(r'(?:^|\n\n)((?:(?!\n\n)[\s\S])+)', text):
        block = m.group(1)
        lines = block.split('\n')
        if any(line.startswith('#~') for line in lines):
            continue
        msgid, _, _ = field_value(lines, 'msgid')
        if not msgid:
            continue
        msgstr, _, _ = field_value(lines, 'msgstr')
        entries.append(Entry(
            start=m.start(1), end=m.end(1), lines=lines, msgid=msgid, msgstr=msgstr or '',
            fuzzy=any(line.startswith('#,') and 'fuzzy' in line for line in lines),
            comments=[line[2:].strip() for line in lines if line.startswith('#.')],
            references=[line[2:].strip() for line in lines if line.startswith('#:')],
        ))
    return entries


def rewrite(entry: Entry, translation: str) -> str:
    lines = list(entry.lines)
    _, s, e = field_value(lines, 'msgstr')
    lines[s:e] = [f'msgstr "{escape(translation)}"']
    flags = next((i for i, line in enumerate(lines) if line.startswith('#,')), None)
    if flags is None:
        at = next(i for i, line in enumerate(lines) if line.startswith(('msgctxt ', 'msgid ')))
        lines.insert(at, '#, fuzzy')
    elif 'fuzzy' not in lines[flags]:
        lines[flags] = lines[flags] + ', fuzzy'
    return '\n'.join(lines)


def msgids_at(ref: str, locale: str = 'en') -> set[str]:
    text = subprocess.run(['git', 'show', f'{ref}:locales/{locale}/client.po'], cwd=ROOT, capture_output=True,
                          text=True, encoding='utf-8', check=True).stdout.replace('\r\n', '\n')
    return {e.msgid for e in read_entries(text)}


def problems(english: str, translated: str) -> list[str]:
    out = []
    if not translated.strip():
        out.append('empty')
    if sorted(set(PLACEHOLDER.findall(english))) != sorted(set(PLACEHOLDER.findall(translated))):
        out.append('placeholders differ')
    if EM_DASH in translated and EM_DASH not in english:
        out.append('em dash')
    if translated != translated.strip() and english == english.strip():
        out.append('extra whitespace')
    if '```' in translated:
        out.append('code fence')
    return out


STOPWORDS = {
    'de': {'der', 'die', 'das', 'und', 'ein', 'eine', 'nicht', 'mit', 'für', 'auf', 'ist', 'zu'},
    'fr': {'le', 'la', 'les', 'et', 'un', 'une', 'des', 'du', 'pour', 'avec', 'est', 'qui'},
    'es': {'el', 'la', 'los', 'las', 'y', 'un', 'una', 'del', 'para', 'con', 'es', 'que'},
    'pt-BR': {'o', 'os', 'as', 'e', 'um', 'uma', 'do', 'da', 'para', 'com', 'é', 'que', 'não'},
    'pl': {'i', 'w', 'na', 'z', 'się', 'nie', 'do', 'jest', 'który', 'która', 'oraz', 'jak'},
    'tr': {'bir', 've', 'bu', 'ile', 'için', 'olan', 'gibi', 'çok', 'ya', 'veya', 'olarak', 'daha'},
    'en': {'the', 'and', 'of', 'to', 'with', 'for', 'is', 'who', 'that', 'in', 'or', 'by'},
}


def wrong_language(translated: str, locale: str) -> str | None:
    """The language a Latin-script answer is clearly written in, when that is not the target."""
    if locale not in STOPWORDS:
        return None
    words = re.findall(r"[^\W\d_]+", translated.lower())
    if len(words) < 6:
        return None
    scores = {lang: sum(w in stop for w in words) for lang, stop in STOPWORDS.items()}
    best = max(scores, key=scores.get)
    if best != locale and scores[best] >= 3 and scores[best] > 2 * scores[locale]:
        return best
    return None


def instructions(language: str) -> str:
    full = (ROOT / 'scripts/i18n/TRANSLATING-AGENT.md').read_text(encoding='utf-8')
    # Only the rules for the text. The rest is an agent's file workflow, including a "German first"
    # instruction and German examples that pulled whole answers into German.
    brief = full[full.index('## Rules for the text itself'):full.index('## Reporting back')]
    glossary = (ROOT / 'scripts/i18n/glossary.md').read_text(encoding='utf-8')
    return f"""You translate the interface of Maki, a self-hosted manga library app, from English into {language}.
Every translation you return is in {language}, whatever language the examples below are in.

The project's translation brief and glossary follow. Their rules on tone, terms never to translate,
placeholders, plurals and em dashes apply to every string. Ignore the parts about editing files,
running scripts and committing: you only return translations.

Some entries are glossary definitions shown when a reader hovers a Japanese, Korean or Chinese
loanword in a tag or synopsis (their comment starts with "Glossary:"). For those: keep every
romanized Japanese, Korean or Chinese word exactly as it is (uke, senpai, murim, netorare, gyaru),
translate the explanation around it, and keep it as short and plain as the English. A quoted
literal meaning ("black belly", "other world") is translated.

Return one translation per entry id. If an entry cannot be translated well without seeing the
screen, return an empty string for it rather than a guess.

<brief>
{brief}
</brief>

<glossary>
{glossary}
</glossary>"""


SCHEMA = {
    'type': 'object',
    'properties': {
        'translations': {
            'type': 'array',
            'items': {
                'type': 'object',
                'properties': {'id': {'type': 'integer'}, 'text': {'type': 'string'}},
                'required': ['id', 'text'],
                'additionalProperties': False,
            },
        },
    },
    'required': ['translations'],
    'additionalProperties': False,
}


def translate_chunk(client, locale: str, chunk: list[Entry]) -> tuple[dict[int, str], str | None]:
    payload = [
        {'id': i, 'english': e.msgid, 'notes': [c for c in e.comments if c], 'used_in': e.references[:3]}
        for i, e in enumerate(chunk)
    ]
    with client.messages.stream(
        model=MODEL,
        max_tokens=32000,
        system=instructions(LANGUAGE_NAMES.get(locale, locale)),
        messages=[{
            'role': 'user',
            'content': f'Translate each entry into {LANGUAGE_NAMES.get(locale, locale)}.\n\n'
            + json.dumps(payload, ensure_ascii=False, indent=1),
        }],
        output_config={'format': {'type': 'json_schema', 'schema': SCHEMA}},
    ) as stream:
        response = stream.get_final_message()
    if response.stop_reason == 'refusal':
        category = getattr(response.stop_details, 'category', None) if response.stop_details else None
        return {}, f'refused ({category})'
    if response.stop_reason == 'max_tokens':
        return {}, 'answer cut off at max_tokens'
    text = next(b.text for b in response.content if b.type == 'text')
    return {t['id']: t['text'] for t in json.loads(text)['translations']}, None


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--locales', required=True, help='comma-separated, e.g. de,fr,es')
    parser.add_argument('--new-since', help='only entries that neither locales/en nor the target catalogue had at this git ref')
    parser.add_argument('--ref', action='append', default=[], help='only entries used in a path starting with this')
    parser.add_argument('--chunk', type=int, default=60)
    parser.add_argument('--retranslate', action='store_true',
                        help='also redo selected entries that hold a fuzzy (machine) translation')
    parser.add_argument('--dry-run', action='store_true')
    args = parser.parse_args()

    source_known = msgids_at(args.new_since) if args.new_since else None
    client = None
    if not args.dry_run:
        import anthropic
        client = anthropic.Anthropic()

    failed = 0
    for locale in [l.strip() for l in args.locales.split(',') if l.strip()]:
        path = LOCALES / locale / 'client.po'
        # New means new to this language too: a string the catalogue already carried at that ref
        # (an English entry that was dropped and has come back) keeps the translation it had.
        known = source_known | msgids_at(args.new_since, locale) if source_known is not None else None
        raw = path.read_bytes().decode('utf-8')
        crlf = '\r\n' in raw
        text = raw.replace('\r\n', '\n')

        pending = [
            e for e in read_entries(text)
            if (not e.msgstr or e.fuzzy)
            and (known is None or e.msgid not in known)
            and (not args.ref or any(r.startswith(p) for r in e.references for p in args.ref))
        ]
        # A fuzzy entry already holds a machine translation; only redo it when asked to.
        if not args.retranslate:
            pending = [e for e in pending if not e.msgstr]
        print(f'{locale}: {len(pending)} to translate')
        if args.dry_run or not pending:
            continue

        written: dict[int, str] = {}
        for at in range(0, len(pending), args.chunk):
            chunk = pending[at:at + args.chunk]
            result, error = translate_chunk(client, locale, chunk)
            if error:
                failed += len(chunk)
                print(f'  entries {at + 1}-{at + len(chunk)}: {error}, left empty')
                continue
            for i, entry in enumerate(chunk):
                translated = result.get(i, '')
                issues = problems(entry.msgid, translated)
                other = wrong_language(translated, locale)
                if other:
                    issues.append(f'answered in {other}')
                if issues:
                    failed += 1
                    print(f'  left empty ({", ".join(issues)}): {entry.msgid[:80]}')
                    continue
                written[entry.start] = rewrite(entry, translated)

        if written:
            out, last = [], 0
            for entry in sorted(pending, key=lambda e: e.start):
                if entry.start in written:
                    out.append(text[last:entry.start])
                    out.append(written[entry.start])
                    last = entry.end
            out.append(text[last:])
            result_text = ''.join(out)
            path.write_bytes((result_text.replace('\n', '\r\n') if crlf else result_text).encode('utf-8'))
        print(f'  wrote {len(written)}')

    if failed:
        print(f'{failed} entries left empty; they fall back to English.')
    return 0


if __name__ == '__main__':
    sys.exit(main())
