#!/usr/bin/env node
// Post-run check: every catalogue entry modified since HEAD must carry #, fuzzy,
// and no file outside locales/ may be changed.
// Usage: node scripts/i18n/check-written-fuzzy.mjs

import { execFileSync } from 'node:child_process'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { ROOT, parseCatalogText } from './po.mjs'

const git = (...a) => execFileSync('git', a, { cwd: ROOT, encoding: 'utf8' })
const changed = git('diff', '--name-only', 'HEAD').split('\n').filter(Boolean)
const outside = changed.filter((f) => !f.startsWith('locales/'))
const catalogs = changed.filter((f) => /^locales\/[^/]+\/(client|server)\.po$/.test(f))

let problems = 0
for (const file of catalogs) {
  if (file.startsWith('locales/en/')) continue
  let before = new Map()
  try { before = parseCatalogText(git('show', `HEAD:${file}`), { includeContext: true }) } catch {}
  const after = parseCatalogText(readFileSync(join(ROOT, file), 'utf8'), { includeContext: true })
  for (const [key, entry] of after) {
    const old = before.get(key)
    if ((old && old.value === entry.value) || !entry.value.trim() || entry.fuzzy) continue
    problems++
    console.log(`${file}\n  ${entry.msgid}\n    written this run but carries no fuzzy flag`)
  }
}

for (const f of outside) {
  problems++
  console.log(`${f}\n    changed outside locales/`)
}

console.log(problems ? `${problems} problem${problems === 1 ? '' : 's'}.` : 'OK: every written entry is fuzzy, nothing outside locales/ changed.')
process.exit(problems ? 1 : 0)
