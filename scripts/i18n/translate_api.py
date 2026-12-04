#!/usr/bin/env python3
"""Machine-translates pending frontend catalogue entries with Claude Haiku through the Anthropic API.

The same job the translate skill gives to agents, as a repeatable script that does not spend a
Claude Code session. It follows the one write rule in scripts/i18n/TRANSLATING-AGENT.md: only an
entry whose translation is empty or flagged fuzzy is written, and everything written keeps
`#, fuzzy`, because a machine translation is exactly what that flag means.

Each language is one request per chunk of entries, with the brief's rules for the text and
glossary.md as the instructions and a JSON schema for the answer. A translation that drops or
invents a {placeholder}, carries an em dash or a control character, adds whitespace the English
lacks, or is in the wrong language is left empty and reported, so the validator never sees it. Run
`node scripts/i18n/validate.mjs --locale <code>` afterwards anyway.

The catalogue is re-read and replaced after every chunk, writing only entries that are still
eligible at that moment, so a translation somebody reviewed during the run is never overwritten and
a failure late in a run keeps what earlier chunks wrote. Exits 1 when any entry was left empty.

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
import os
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
CONTROL = re.compile(r'[\x00-\x08\x0b-\x1f\x7f]')


@dataclass
class Entry:
    start: int
    end: int
    lines: list[str]
    msgid: str
    msgctxt: str | None
    msgstr: str
    flags: set[str]
    plural: bool
    comments: list[str] = field(default_factory=list)
    references: list[str] = field(default_factory=list)

    @property
    def key(self) -> tuple[str | None, str]:
        return self.msgctxt, self.msgid

    @property
    def fuzzy(self) -> bool:
        return 'fuzzy' in self.flags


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
    """The value of `msgid`/`msgstr`/`msgctxt` across folded lines, and the line range it occupies."""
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
        msgctxt, _, _ = field_value(lines, 'msgctxt')
        flags = {f.strip() for line in lines if line.startswith('#,') for f in line[2:].split(',') if f.strip()}
        entries.append(Entry(
            start=m.start(1), end=m.end(1), lines=lines, msgid=msgid, msgctxt=msgctxt, msgstr=msgstr or '',
            flags=flags,
            plural=any(line.startswith(('msgid_plural', 'msgstr[')) for line in lines) or msgstr is None,
            comments=[line[2:].strip() for line in lines if line.startswith('#.')],
            references=[line[2:].strip() for line in lines if line.startswith('#:')],
        ))
    return entries


def rewrite(entry: Entry, translation: str) -> str:
    lines = list(entry.lines)
    _, s, e = field_value(lines, 'msgstr')
    if s < 0:
        raise ValueError(f'no msgstr line in entry {entry.msgid!r}')
    lines[s:e] = [f'msgstr "{escape(translation)}"']
    flags = next((i for i, line in enumerate(lines) if line.startswith('#,')), None)
    if flags is None:
        at = next(i for i, line in enumerate(lines) if line.startswith(('msgctxt ', 'msgid ')))
        lines.insert(at, '#, fuzzy')
    elif not entry.fuzzy:
        lines[flags] = lines[flags] + ', fuzzy'
    return '\n'.join(lines)


def msgids_at(ref: str, locale: str = 'en') -> set[tuple[str | None, str]]:
    """Every (msgctxt, msgid) in a catalogue at a git ref; none when the file did not exist there yet."""
    done = subprocess.run(['git', 'show', f'{ref}:locales/{locale}/client.po'], cwd=ROOT, capture_output=True,
                          text=True, encoding='utf-8')
    if done.returncode != 0:
        if locale == 'en':
            raise SystemExit(f'Cannot read locales/en/client.po at {ref}: {done.stderr.strip()}')
        return set()
    return {e.key for e in read_entries(done.stdout.replace('\r\n', '\n'))}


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
    if CONTROL.search(translated) and not CONTROL.search(english):
        out.append('control character')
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

# Languages written in their own script: an answer is in the right language only when that script
# carries it. Romanized terms (uke, senpai) and names stay Latin, so a few Latin letters are fine.
SCRIPTS = {
    'ru': re.compile(r'[\u0400-\u04ff]'),
    'ja': re.compile(r'[\u3040-\u30ff\u4e00-\u9fff]'),
    'ko': re.compile(r'[\uac00-\ud7af\u1100-\u11ff]'),
    'zh-Hans': re.compile(r'[\u4e00-\u9fff]'),
}


def wrong_language(translated: str, locale: str) -> str | None:
    """Why an answer is clearly not in the target language, or None."""
    script = SCRIPTS.get(locale)
    if script is not None:
        native = len(script.findall(translated))
        latin = len(re.findall(r'[A-Za-z]', translated))
        if latin >= 4 and native * 2 < latin:
            return 'Latin script'
        return None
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
        | ({'context': e.msgctxt} if e.msgctxt else {})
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
        details = getattr(response, 'stop_details', None)
        return {}, f'refused ({getattr(details, "category", None)})'
    if response.stop_reason == 'max_tokens':
        return {}, 'answer cut off at max_tokens'
    text = next((b.text for b in response.content if b.type == 'text'), None)
    if text is None:
        return {}, 'no text in the answer'
    return {t['id']: t['text'] for t in json.loads(text)['translations']}, None


def eligible(entry: Entry, retranslate: bool) -> bool:
    """The write rule: an empty entry, or a fuzzy one when asked to redo machine translations."""
    if entry.plural:
        return False
    return not entry.msgstr or (retranslate and entry.fuzzy)


def apply(path: Path, translations: dict[tuple[str | None, str], str], retranslate: bool) -> int:
    """Writes translations into the catalogue as it is now, replacing the file atomically."""
    raw = path.read_bytes().decode('utf-8')
    crlf = '\r\n' in raw
    text = raw.replace('\r\n', '\n')
    out, last, written = [], 0, 0
    for entry in read_entries(text):
        translation = translations.get(entry.key)
        if translation is None or not eligible(entry, retranslate):
            continue
        out.append(text[last:entry.start])
        out.append(rewrite(entry, translation))
        last = entry.end
        written += 1
    if not written:
        return 0
    out.append(text[last:])
    result = ''.join(out)
    tmp = path.with_suffix('.po.tmp')
    tmp.write_bytes((result.replace('\n', '\r\n') if crlf else result).encode('utf-8'))
    os.replace(tmp, path)
    return written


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

    locales = [l.strip() for l in args.locales.split(',') if l.strip()]
    unknown = [l for l in locales if l not in LANGUAGE_NAMES]
    if unknown:
        # English is the source and is never machine-written.
        parser.error(f'not a target language: {", ".join(unknown)}')

    source_known = msgids_at(args.new_since) if args.new_since else None
    client = None
    if not args.dry_run:
        import anthropic
        client = anthropic.Anthropic()

    failed = 0
    for locale in locales:
        path = LOCALES / locale / 'client.po'
        # New means new to this language too: a string the catalogue already carried at that ref
        # (an English entry that was dropped and has come back) keeps the translation it had.
        known = (source_known | msgids_at(args.new_since, locale)) if source_known is not None else None
        text = path.read_bytes().decode('utf-8').replace('\r\n', '\n')

        pending = [
            e for e in read_entries(text)
            if eligible(e, args.retranslate)
            and (known is None or e.key not in known)
            and (not args.ref or any(r.startswith(p) for r in e.references for p in args.ref))
        ]
        print(f'{locale}: {len(pending)} to translate')
        if args.dry_run or not pending:
            continue

        written = 0
        for at in range(0, len(pending), args.chunk):
            chunk = pending[at:at + args.chunk]
            try:
                result, error = translate_chunk(client, locale, chunk)
            except Exception as e:  # noqa: BLE001 - one failed request must not lose the others
                result, error = {}, f'{type(e).__name__}: {e}'
            if error:
                failed += len(chunk)
                print(f'  entries {at + 1}-{at + len(chunk)}: {error}, left empty')
                continue
            good: dict[tuple[str | None, str], str] = {}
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
                good[entry.key] = translated
            written += apply(path, good, args.retranslate)
        print(f'  wrote {written}')

    if failed:
        print(f'{failed} entries left empty; they fall back to English.')
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
