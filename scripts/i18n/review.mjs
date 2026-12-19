#!/usr/bin/env node
// Builds a standalone side-by-side HTML review page for one language.
// Usage: node scripts/i18n/review.mjs --locale sv [--component client|server] [--out review.html]

import { writeFileSync, readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { COMPONENTS, SOURCE_LOCALE, flagArg, locales, readCatalog, sourceTextFor } from './po.mjs'

const HERE = dirname(fileURLToPath(import.meta.url))
const locale = flagArg('--locale')
const wantedComponent = flagArg('--component')
const out = flagArg('--out') ?? `review-${locale}.html`

if (!locale || locale === SOURCE_LOCALE || !locales().includes(locale)) {
  console.error('Usage: node scripts/i18n/review.mjs --locale <code> [--component client|server] [--out FILE]')
  console.error(`Languages: ${locales().filter((l) => l !== SOURCE_LOCALE).join(', ')}`)
  process.exit(1)
}

const entries = []
for (const component of wantedComponent ? [wantedComponent] : COMPONENTS) {
  const source = readCatalog(SOURCE_LOCALE, component)
  for (const [key, entry] of readCatalog(locale, component)) {
    if (!entry.value.trim()) continue
    const english = sourceTextFor(key, entry, source, component)
    entries.push({
      component, key, english, translation: entry.value,
      pending: entry.fuzzy,
      kept: entry.value.trim() === english.trim(),
      file: entry.references[0] ?? '(no source reference)',
      notes: entry.comments.filter((c) => !c.startsWith('English: ')),
    })
  }
}

entries.sort((a, b) => a.file.localeCompare(b.file) || a.english.localeCompare(b.english))
const template = readFileSync(join(HERE, 'review-template.html'), 'utf8')
writeFileSync(out, template.replace('"__REVIEW_DATA__"', JSON.stringify({ locale, entries }).replace(/</g, '\\u003c')), 'utf8')
console.log(`${entries.length} translated entries for ${locale} (${entries.filter((e) => e.pending).length} awaiting review) -> ${out}`)
