#!/usr/bin/env node
/**
 * Guards the eager frontend boot graph emitted into dist/index.html.
 *
 * Keeps cold boot lean by capping the number and brotli-compressed size of eagerly fetched assets
 * and ensuring heavy lazy routes (Stats, Settings, Reader, Discover, Health, Activity, SignalR,
 * per-route locale slices, recharts) stay out of the initial preload graph.
 *
 * Usage: node scripts/frontend/check-boot-budget.mjs [dist-dir]
 */
import { existsSync, readFileSync, statSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { brotliCompressSync } from 'node:zlib'

const HERE = dirname(fileURLToPath(import.meta.url))
const ROOT = join(HERE, '..', '..')
const DIST = process.argv[2] ?? join(ROOT, 'frontend', 'dist')

const BUDGET = {
  maxFiles: 28,
  maxTotalBrKB: 610,
  maxJsBrKB: 450,
  maxCssBrKB: 90,
}

const BANNED_EAGER_PREFIXES = [
  'StatsPage-',
  'SettingsPage-',
  'ReaderPage-',
  'HealthPage-',
  'DiscoverPage-',
  'SeriesDetailPage-',
  'ActivityPage-',
  'PageConversionWizardPage-',
  'vendor-signalr-',
  'locale-',
]

const BANNED_EAGER_MARKERS = [
  { marker: 'recharts-wrapper', label: 'recharts' },
  { marker: 'Cannot start a HubConnection', label: '@microsoft/signalr' },
]

const indexPath = join(DIST, 'index.html')
if (!existsSync(indexPath)) {
  console.error(`No build at ${DIST}. Run npm run build first.`)
  process.exit(1)
}

const assetsDir = join(DIST, 'assets')
const html = readFileSync(indexPath, 'utf8')
const bootFiles = [...new Set([...html.matchAll(/(?:src|href)="\/assets\/([^"]+)"/g)].map((m) => m[1]))]
  .filter((f) => existsSync(join(assetsDir, f)))

if (bootFiles.length === 0) {
  console.error('Found no eager assets in index.html. The build output shape has changed.')
  process.exit(1)
}

function brotliBytes(file) {
  const full = join(assetsDir, file)
  if (existsSync(full + '.br')) return statSync(full + '.br').size
  return brotliCompressSync(readFileSync(full)).length
}

const entries = bootFiles.map((file) => ({ file, brBytes: brotliBytes(file) }))
const toKB = (bytes) => Math.round(bytes / 1024)

const totalBrKB = toKB(entries.reduce((sum, e) => sum + e.brBytes, 0))
const jsEntries = entries.filter((e) => e.file.endsWith('.js'))
const cssEntries = entries.filter((e) => e.file.endsWith('.css'))
const jsBrKB = toKB(jsEntries.reduce((sum, e) => sum + e.brBytes, 0))
const cssBrKB = toKB(cssEntries.reduce((sum, e) => sum + e.brBytes, 0))

const failures = []

if (entries.length > BUDGET.maxFiles) {
  failures.push(`Eager boot file count is ${entries.length} (budget: ${BUDGET.maxFiles}).`)
}
if (totalBrKB > BUDGET.maxTotalBrKB) {
  failures.push(`Eager boot brotli size is ${totalBrKB} KB (budget: ${BUDGET.maxTotalBrKB} KB).`)
}
if (jsBrKB > BUDGET.maxJsBrKB) {
  failures.push(`Eager JS brotli size is ${jsBrKB} KB (budget: ${BUDGET.maxJsBrKB} KB).`)
}
if (cssBrKB > BUDGET.maxCssBrKB) {
  failures.push(`Eager CSS brotli size is ${cssBrKB} KB (budget: ${BUDGET.maxCssBrKB} KB).`)
}

for (const { file } of entries) {
  const hit = BANNED_EAGER_PREFIXES.find((prefix) => file.startsWith(prefix))
  if (hit) {
    failures.push(`${file} is in the eager boot graph, but chunks starting with "${hit}" must stay lazy-loaded.`)
  }
}

for (const { file } of jsEntries) {
  const text = readFileSync(join(assetsDir, file), 'utf8')
  for (const { marker, label } of BANNED_EAGER_MARKERS) {
    if (text.includes(marker)) {
      failures.push(`${file} bundles lazy-only library ${label} (matched "${marker}") into the eager boot graph.`)
    }
  }
}

if (failures.length > 0) {
  console.error('\nFrontend boot budget check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  const largest = [...entries].sort((a, b) => b.brBytes - a.brBytes).slice(0, 8)
  console.error('\nLargest eager boot assets (brotli):')
  for (const { file, brBytes } of largest) {
    console.error(`  ${String(toKB(brBytes)).padStart(4)} KB  ${file}`)
  }
  process.exit(1)
}

console.log(
  `Boot budget OK: ${entries.length}/${BUDGET.maxFiles} files, ` +
  `${totalBrKB}/${BUDGET.maxTotalBrKB} KB brotli ` +
  `(JS ${jsBrKB}/${BUDGET.maxJsBrKB} KB, CSS ${cssBrKB}/${BUDGET.maxCssBrKB} KB).`,
)
