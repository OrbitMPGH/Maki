#!/usr/bin/env node
// Extracts the client catalogues and fails if they were out of date. CI diffs locales/ against the
// commit instead, which here would also fail finished work that is waiting to be committed.
// Usage: node scripts/i18n/check-extracted.mjs
import { spawnSync } from 'node:child_process'
import { readdirSync, readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const locales = path.join(root, 'locales')

function read() {
  const files = readdirSync(locales, { recursive: true }).filter((file) => file.endsWith('.po'))
  return new Map(files.map((file) => [file.replaceAll('\\', '/'), readFileSync(path.join(locales, file), 'utf8')]))
}

function uncommitted(...paths) {
  const r = spawnSync('git', ['status', '--porcelain', '--untracked-files=all', '--', ...paths], { cwd: root, encoding: 'utf8' })
  if (r.status !== 0) throw new Error(`git status failed: ${r.stderr}`)
  return r.stdout.trim() !== ''
}

const before = read()
const extract = spawnSync('npx lingui extract --clean', { cwd: path.join(root, 'frontend'), stdio: 'inherit', shell: true })
if (extract.status !== 0) process.exit(extract.status ?? 1)
const after = read()

const stale = [...new Set([...before.keys(), ...after.keys()])].filter((file) => before.get(file) !== after.get(file))
if (stale.length > 0) {
  console.error(`\nThese catalogues were out of date and are now updated. Commit them with the strings they belong to:`)
  for (const file of stale) console.error(`  locales/${file}`)
  process.exit(1)
}

if (uncommitted('locales')) {
  // With the source committed, only the catalogues were left out of the commit, and CI would fail it.
  if (!uncommitted('frontend/src', 'src')) {
    console.error('\nThe catalogues are up to date but not committed, while the source is. Commit locales/ too.')
    process.exit(1)
  }
  console.log('\nThe catalogues are up to date but not committed yet. Commit locales/ together with the source.')
}
