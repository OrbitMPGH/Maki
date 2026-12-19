#!/usr/bin/env python3
"""Machine-translates pending frontend catalogue entries with Claude Haiku through the Anthropic API.

Only writes empty entries (or fuzzy entries with --retranslate), always keeping `#, fuzzy`.
Rewrites the catalogue atomically after each chunk and exits 1 if any entry was left empty.

Usage:
  python -I scripts/i18n/translate_api.py --locales de,fr --new-since "$(git merge-base HEAD origin/dev)" [--dry-run]
  python -I scripts/i18n/translate_api.py --locales de --ref src/lib/glossary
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
STOPWORDS = {
    'de': {'der', 'die', 'das', 'und', 'ein', 'eine', 'nicht', 'mit', 'für', 'auf', 'ist', 'zu'},
    'fr': {'le', 'la', 'les', 'et', 'un', 'une', 'des', 'du', 'pour', 'avec', 'est', 'qui'},
    'es': {'el', 'la', 'los', 'las', 'y', 'un', 'una', 'del', 'para', 'con', 'es', 'que'},
    'pt-BR': {'o', 'os', 'as', 'e', 'um', 'uma', 'do', 'da', 'para', 'com', 'é', 'que', 'não'},
    'pl': {'i', 'w', 'na', 'z', 'się', 'nie', 'do', 'jest', 'który', 'która', 'oraz', 'jak'},
    'tr': {'bir', 've', 'bu', 'ile', 'için', 'olan', 'gibi', 'çok', 'ya', 'veya', 'olarak', 'daha'},
    'en': {'the', 'and', 'of', 'to', 'with', 'for', 'is', 'who', 'that', 'in', 'or', 'by'},
}
SCRIPTS = {
    'ru': re.compile(r'[\u0400-\u04ff]'),
    'ja': re.compile(r'[\u3040-\u30ff\u4e00-\u9fff]'),
    'ko': re.compile(r'[\uac00-\ud7af\u1100-\u11ff]'),
    'zh-Hans': re.compile(r'[\u4e00-\u9fff]'),
}
PLACEHOLDER = re.compile(r'\{([A-Za-z0-9_]+)')
EM_DASH = '\u2014'
CONTROL = re.compile(r'[\x00-\x08\x0b-\x1f\x7f]')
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
    return re.sub(r'\\(.)', lambda m: {'n': '\n', 't': '\t', '"': '"', '\\': '\\'}.get(m.group(1), m.group(1)), s)


def escape(s: str) -> str:
    return s.replace('\\', '\\\\').replace('"', '\\"').replace('\n', '\\n').replace('\t', '\\t')


def field_value(lines: list[str], name: str) -> tuple[str | None, int, int]:
    prefix = name + ' '
    for i, line in enumerate(lines):
        if line.startswith(prefix):
            first = line[len(prefix):].strip()
            value = unescape(first[1:-1]) if first.startswith('"') else ''
            j = i + 1
            while j < len(lines) and lines[j].strip().startswith('"'):
                value += unescape(lines[j].strip()[1:-1])
                j += 1
            return value, i, j
    return None, -1, -1


def read_entries(text: str) -> list[Entry]:
    entries = []
    for m in re.finditer(r'(?:^|\n\n)((?:(?!\n\n)[\s\S])+)', text):
        lines = m.group(1).split('\n')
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
        lines.insert(next(i for i, line in enumerate(lines) if line.startswith(('msgctxt ', 'msgid '))), '#, fuzzy')
    elif not entry.fuzzy:
        lines[flags] += ', fuzzy'
    return '\n'.join(lines)


def msgids_at(ref: str, locale: str = 'en') -> set[tuple[str | None, str]]:
    done = subprocess.run(['git', 'show', f'{ref}:locales/{locale}/client.po'], cwd=ROOT, capture_output=True, text=True, encoding='utf-8')
    if done.returncode != 0:
        if locale == 'en':
            raise SystemExit(f'Cannot read locales/en/client.po at {ref}: {done.stderr.strip()}')
        return set()
    return {e.key for e in read_entries(done.stdout.replace('\r\n', '\n'))}


def problems(english: str, translated: str) -> list[str]:
    checks = [
        (not translated.strip(), 'empty'),
        (sorted(set(PLACEHOLDER.findall(english))) != sorted(set(PLACEHOLDER.findall(translated))), 'placeholders differ'),
        (EM_DASH in translated and EM_DASH not in english, 'em dash'),
        (translated != translated.strip() and english == english.strip(), 'extra whitespace'),
        (bool(CONTROL.search(translated)) and not CONTROL.search(english), 'control character'),
        ('```' in translated, 'code fence'),
    ]
    return [msg for bad, msg in checks if bad]


def wrong_language(translated: str, locale: str) -> str | None:
    if (script := SCRIPTS.get(locale)) is not None:
        native, latin = len(script.findall(translated)), len(re.findall(r'[A-Za-z]', translated))
        return 'Latin script' if latin >= 4 and native * 2 < latin else None
    if locale not in STOPWORDS:
        return None
    words = re.findall(r'[^\W\d_]+', translated.lower())
    if len(words) < 6:
        return None
    scores = {lang: sum(w in stop for w in words) for lang, stop in STOPWORDS.items()}
    best = max(scores, key=scores.get)
    return best if best != locale and scores[best] >= 3 and scores[best] > 2 * scores[locale] else None


def instructions(language: str) -> str:
    full = (ROOT / 'scripts/i18n/TRANSLATING-AGENT.md').read_text(encoding='utf-8')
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


def translate_chunk(client, locale: str, chunk: list[Entry]) -> tuple[dict[int, str], str | None]:
    lang = LANGUAGE_NAMES.get(locale, locale)
    payload = [
        {'id': i, 'english': e.msgid, 'notes': [c for c in e.comments if c], 'used_in': e.references[:3]}
        | ({'context': e.msgctxt} if e.msgctxt else {})
        for i, e in enumerate(chunk)
    ]
    with client.messages.stream(
        model=MODEL, max_tokens=32000, system=instructions(lang),
        messages=[{'role': 'user', 'content': f'Translate each entry into {lang}.\n\n' + json.dumps(payload, ensure_ascii=False, indent=1)}],
        output_config={'format': {'type': 'json_schema', 'schema': SCHEMA}},
    ) as stream:
        response = stream.get_final_message()
    if response.stop_reason == 'refusal':
        return {}, f'refused ({getattr(getattr(response, "stop_details", None), "category", None)})'
    if response.stop_reason == 'max_tokens':
        return {}, 'answer cut off at max_tokens'
    text = next((b.text for b in response.content if b.type == 'text'), None)
    return ({t['id']: t['text'] for t in json.loads(text)['translations']}, None) if text is not None else ({}, 'no text in the answer')


def eligible(entry: Entry, retranslate: bool) -> bool:
    return not entry.plural and (not entry.msgstr or (retranslate and entry.fuzzy))


def apply(path: Path, translations: dict[tuple[str | None, str], str], retranslate: bool) -> int:
    raw = path.read_bytes().decode('utf-8')
    crlf = '\r\n' in raw
    text = raw.replace('\r\n', '\n')
    out, last, written = [], 0, 0
    for entry in read_entries(text):
        translation = translations.get(entry.key)
        if translation is None or not eligible(entry, retranslate):
            continue
        out.extend((text[last:entry.start], rewrite(entry, translation)))
        last = entry.end
        written += 1
    if not written:
        return 0
    result = ''.join([*out, text[last:]])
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
    parser.add_argument('--retranslate', action='store_true', help='also redo selected entries that hold a fuzzy (machine) translation')
    parser.add_argument('--dry-run', action='store_true')
    args = parser.parse_args()

    locales = [l.strip() for l in args.locales.split(',') if l.strip()]
    if unknown := [l for l in locales if l not in LANGUAGE_NAMES]:
        parser.error(f'not a target language: {", ".join(unknown)}')

    source_known = msgids_at(args.new_since) if args.new_since else None
    client = None
    if not args.dry_run:
        import anthropic
        client = anthropic.Anthropic()

    failed = 0
    for locale in locales:
        path = LOCALES / locale / 'client.po'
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
            except Exception as e:  # noqa: BLE001
                result, error = {}, f'{type(e).__name__}: {e}'
            if error:
                failed += len(chunk)
                print(f'  entries {at + 1}-{at + len(chunk)}: {error}, left empty')
                continue
            good: dict[tuple[str | None, str], str] = {}
            for i, entry in enumerate(chunk):
                translated = result.get(i, '')
                issues = problems(entry.msgid, translated)
                if other := wrong_language(translated, locale):
                    issues.append(f'answered in {other}')
                if issues:
                    failed += 1
                    print(f'  left empty ({", ".join(issues)}): {entry.msgid[:80]}')
                else:
                    good[entry.key] = translated
            written += apply(path, good, args.retranslate)
        print(f'  wrote {written}')

    if failed:
        print(f'{failed} entries left empty; they fall back to English.')
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
