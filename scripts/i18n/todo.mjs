#!/usr/bin/env node
// Prints empty or fuzzy entries still needing translation/review for one language.
// Usage: node scripts/i18n/todo.mjs --locale sv [--limit 200] [--component client|server] [--count]

import { COMPONENTS, SOURCE_LOCALE, flagArg, locales, readCatalog, sourceTextFor } from './po.mjs'

const args = process.argv.slice(2)
const locale = flagArg('--locale', args)
const limit = Number(flagArg('--limit', args) ?? 0) || Infinity
const wantedComponent = flagArg('--component', args)
const countOnly = args.includes('--count')

if (!locale) {
  console.error('Usage: node scripts/i18n/todo.mjs --locale <code> [--limit N] [--component client|server]')
  console.error(`Languages: ${locales().filter((l) => l !== SOURCE_LOCALE).join(', ')}`)
  process.exit(1)
}
if (locale === SOURCE_LOCALE) {
  console.error(`${SOURCE_LOCALE} is the source language; there is nothing to translate into it.`)
  process.exit(1)
}
if (!locales().includes(locale)) {
  console.error(`Unknown language "${locale}". Known: ${locales().join(', ')}`)
  process.exit(1)
}

const pending = []
for (const component of wantedComponent ? [wantedComponent] : COMPONENTS) {
  const source = readCatalog(SOURCE_LOCALE, component)
  for (const [key, entry] of readCatalog(locale, component)) {
    if (entry.value.trim() && !entry.fuzzy) continue
    pending.push({
      component, key,
      english: sourceTextFor(key, entry, source, component),
      current: entry.value,
      fuzzy: entry.fuzzy,
      notes: entry.comments.filter((c) => !c.startsWith('English: ')),
      references: entry.references,
    })
  }
}

const total = pending.length
const untranslated = pending.filter((e) => !e.current.trim()).length
const awaitingReview = total - untranslated
if (countOnly || !total) {
  console.log(`${total} entr${total === 1 ? 'y' : 'ies'} pending in ${locale} (${untranslated} untranslated, ${awaitingReview} awaiting review).`)
  process.exit(0)
}

pending.sort((a, b) => (a.references[0] ?? '').localeCompare(b.references[0] ?? '') || a.key.localeCompare(b.key))
const shown = pending.slice(0, limit === Infinity ? total : limit)

console.log(`# ${shown.length} of ${total} pending entries for ${locale}
# ${untranslated} untranslated, ${awaitingReview} awaiting review
#
# Fill each msgstr. Keep the fuzzy flag on everything you write.
# Read scripts/i18n/TRANSLATING-AGENT.md before starting.`)

let lastFile = null
for (const entry of shown) {
  const file = entry.references[0] ?? '(no source reference)'
  if (file !== lastFile) { console.log(`\n\n## ${file}`); lastFile = file }
  console.log(`\nkey:     ${entry.key}\nfile:    ${entry.component}.po\nenglish: ${entry.english}`)
  if (entry.notes.length) console.log(`note:    ${entry.notes.join(' ')}`)
  if (entry.fuzzy && entry.current) console.log(`current: ${entry.current}   <- needs review, replace or confirm`)
}
if (shown.length < total) console.log(`\n\n# ${total - shown.length} more not shown. Commit these, then run again.`)
