#!/usr/bin/env node
// Asserts that no non-English catalogue is bundled into the eager frontend chunks.
// Usage: node scripts/i18n/check-bundle.mjs [dist-dir]

import { readFileSync, existsSync } from 'node:fs'
import { join, basename } from 'node:path'
import { LOCALES, ROOT, SOURCE_LOCALE, locales } from './po.mjs'

const DIST = process.argv[2] ?? join(ROOT, 'frontend', 'dist')
const indexPath = join(DIST, 'index.html')
if (!existsSync(indexPath)) {
  console.error(`No build at ${DIST}. Run npm run build first.`)
  process.exit(1)
}

const html = readFileSync(indexPath, 'utf8')
const eager = new Set([...html.matchAll(/(?:src|href)="\/assets\/([^"]+\.js)"/g)].map((m) => m[1]))
if (!eager.size) {
  console.error('Found no entry scripts in index.html. The build output shape has changed.')
  process.exit(1)
}

function fingerprint(locale) {
  const po = join(LOCALES, locale, 'client.po')
  if (!existsSync(po)) return null
  let best = '', inMsgstr = false, current = ''
  for (const raw of readFileSync(po, 'utf8').split('\n')) {
    const line = raw.trim()
    if (line.startsWith('#~')) continue
    if (line.startsWith('msgstr ')) { inMsgstr = true; current = line.slice(8, -1) }
    else if (inMsgstr && line.startsWith('"')) current += line.slice(1, -1)
    else { if (inMsgstr && current.length > best.length) best = current; inMsgstr = false; current = '' }
  }
  if (inMsgstr && current.length > best.length) best = current
  const plain = (best.split(/\{[^}]*\}|<\d+>|<\/\d+>/).sort((a, b) => b.length - a.length)[0] ?? '').trim()
  return plain.length >= 40 ? plain : null
}

const targets = locales().filter((l) => l !== SOURCE_LOCALE)
const eagerSource = [...eager].map((file) => ({ file, text: readFileSync(join(DIST, 'assets', file), 'utf8') }))
const problems = []
let checked = 0

for (const locale of targets) {
  const mark = fingerprint(locale)
  if (!mark) { console.log(`${locale}: no distinctive string long enough to fingerprint, skipped`); continue }
  checked++
  const hit = eagerSource.find(({ text }) => text.includes(mark))
  if (hit) {
    problems.push(
      `${locale} is bundled into ${basename(hit.file)}, which loads before the app renders.\n` +
      `    Something imports its catalogue statically instead of with a dynamic import().\n` +
      `    Matched on: ${mark.slice(0, 60)}...`,
    )
  }
}

if (problems.length) {
  console.error('\nNon-English catalogues are in the eager bundle:\n')
  for (const p of problems) console.error(`  ${p}\n`)
  process.exit(1)
}
console.log(`Only English loads eagerly. Checked ${checked} of ${targets.length} other languages against ${eager.size} eagerly-loaded chunk${eager.size === 1 ? '' : 's'}.`)
