#!/usr/bin/env node
// Mirrors the key set and context comments of locales/en/server.po into every other language.
// Usage: node scripts/i18n/sync-server-keys.mjs [--check]

import { readFileSync, writeFileSync, existsSync } from 'node:fs'
import { SOURCE_LOCALE, catalogPath, escapePo, locales, readPoField, unescapePo } from './po.mjs'

function parseBlocks(text) {
  const blocks = text.split(/\n\s*\n/).filter((b) => b.trim().length > 0)
  const header = blocks.shift() ?? ''
  const entries = []
  for (const block of blocks) {
    const match = block.match(/^msgid\s+"((?:[^"\\]|\\.)*)"/m)
    if (!match || /^#~/m.test(block)) continue
    entries.push({ key: unescapePo(match[1]), block: block.trimEnd() })
  }
  return { header, entries }
}

const check = process.argv.includes('--check')
const sourcePath = catalogPath(SOURCE_LOCALE, 'server')
if (!existsSync(sourcePath)) {
  console.error(`No source catalogue at ${sourcePath}`)
  process.exit(1)
}

const source = parseBlocks(readFileSync(sourcePath, 'utf8'))
const sourceOrder = source.entries.map((e) => e.key)
const sourceText = new Map(source.entries.map((e) => [e.key, readPoField(e.block.split('\n'), 'msgstr') ?? '']))
const sourceComments = new Map(source.entries.map((e) => [e.key, e.block.split('\n')]))

let drifted = false
for (const locale of locales().filter((l) => l !== SOURCE_LOCALE)) {
  const path = catalogPath(locale, 'server')
  if (!existsSync(path)) {
    console.error(`${locale}: no server.po. Create it before syncing.`)
    drifted = true
    continue
  }

  const raw = readFileSync(path, 'utf8')
  const existing = parseBlocks(raw)
  const byKey = new Map(existing.entries.map((e) => [e.key, e.block]))
  const added = sourceOrder.filter((k) => !byKey.has(k))
  const removed = [...byKey.keys()].filter((k) => !sourceText.has(k))

  // Keep gettext/Weblate comment order: #. notes, #. English, #: references, then translation lines.
  const blocks = sourceOrder.map((key) => {
    const english = (sourceText.get(key) ?? '').replace(/\n/g, ' ')
    const lines = sourceComments.get(key) ?? []
    const notes = lines.filter((l) => l.startsWith('#. ') && !l.startsWith('#. English: '))
    const refs = lines.filter((l) => l.startsWith('#: '))
    const body = byKey.has(key)
      ? byKey.get(key).split('\n').filter((l) => !l.startsWith('#. ') && !l.startsWith('#: '))
      : [`msgid "${escapePo(key)}"`, 'msgstr ""']
    return [...notes, `#. English: ${english}`, ...refs, ...body].join('\n')
  })

  const next = `${existing.header.trimEnd()}\n\n${blocks.join('\n\n')}\n`
  if (next === raw) continue

  drifted = true
  const detail = [added.length && `+${added.length}`, removed.length && `-${removed.length}`].filter(Boolean).join(' ') || 'context refreshed'
  console.log(`${locale}: ${detail}`)
  if (!check) writeFileSync(path, next, 'utf8')
}

if (check && drifted) {
  console.error('\nServer catalogues have drifted from English. Run: npm run i18n:sync')
  process.exit(1)
}
if (!drifted) console.log('Server catalogues are in step with English.')
