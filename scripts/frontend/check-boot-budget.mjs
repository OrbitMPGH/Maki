#!/usr/bin/env node
// Guards the eager frontend boot graph emitted into dist/index.html: wire size budgets,
// required lazy route splits, banned eager chunks/markers, and maki-routes preloads.
// Usage: node scripts/frontend/check-boot-budget.mjs [dist-dir]

import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join, posix } from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..')
const DIST = process.argv[2] ?? join(ROOT, 'frontend', 'dist')
const ts = createRequire(join(ROOT, 'frontend', 'package.json'))('typescript')

const KB = 1024
const BUDGET = { maxBootFiles: 28, maxTotalBytes: 660 * KB, maxJsBytes: 450 * KB, maxCssBytes: 90 * KB, maxFontBytes: 90 * KB, maxEnCatalogBytes: 65 * KB }
const LAZY_CHUNKS = [
  'StatsPage-', 'SettingsPage-', 'ReaderPage-', 'HealthPage-', 'DiscoverPage-',
  'SeriesDetailPage-', 'ActivityPage-', 'PageConversionWizardPage-', 'vendor-signalr-',
]
const REQUIRED_LAZY_SPLITS = [...LAZY_CHUNKS, 'locale-settings-en-', 'locale-stats-en-', 'locale-health-en-', 'locale-discover-en-']
const BANNED_EAGER_PREFIXES = [...LAZY_CHUNKS, 'locale-']
const ROUTE_ALLOWED_PREFIXES = { discover: ['DiscoverPage-', 'locale-discover-'], reader: ['ReaderPage-'], series: ['SeriesDetailPage-'] }
const BANNED_EAGER_MARKERS = [
  { marker: 'recharts-wrapper', label: 'recharts' },
  { marker: 'recharts-surface', label: 'recharts' },
  { marker: 'Cannot start a HubConnection', label: '@microsoft/signalr' },
]

const unescapeHtml = (s) => s.replace(/&quot;/g, '"').replace(/&#39;|&apos;/g, "'").replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&')
const stripAssetsPrefix = (href) => {
  const clean = href?.split(/[?#]/)[0]
  return clean?.startsWith('/assets/') ? clean.slice('/assets/'.length) : null
}
const parseTagAttrs = (tag) => Object.fromEntries(
  [...tag.matchAll(/\b([a-zA-Z_:][\w:.-]*)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g)]
    .map((m) => [m[1].toLowerCase(), unescapeHtml(m[2] ?? m[3] ?? m[4] ?? '')]),
)
const wireBytes = (dir, file) => statSync(existsSync(join(dir, file + '.br')) ? join(dir, file + '.br') : join(dir, file)).size

function staticImportsOf(assetsDir, file) {
  const text = readFileSync(join(assetsDir, file), 'utf8')
  const sf = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, false, ts.ScriptKind.JS)
  const deps = []
  for (const stmt of sf.statements) {
    const spec = ((ts.isImportDeclaration(stmt) || ts.isExportDeclaration(stmt)) && stmt.moduleSpecifier && ts.isStringLiteral(stmt.moduleSpecifier))
      ? stmt.moduleSpecifier.text : null
    if (!spec) continue
    if (spec.startsWith('./') || spec.startsWith('../')) {
      const resolved = posix.normalize(posix.join(posix.dirname(file), spec))
      if (!resolved.startsWith('..')) deps.push(resolved)
    } else if (spec.startsWith('/assets/')) deps.push(spec.slice('/assets/'.length))
  }
  return { text, deps }
}

const indexPath = join(DIST, 'index.html')
if (!existsSync(indexPath)) { console.error(`No build at ${DIST}. Run npm run build first.`); process.exit(1) }
const assetsDir = join(DIST, 'assets')
if (!existsSync(assetsDir)) { console.error(`Missing assets directory at ${assetsDir}.`); process.exit(1) }

const html = readFileSync(indexPath, 'utf8')
const failures = []
const htmlAssets = new Set()
let hasModuleEntry = false

for (const m of html.matchAll(/<script\b[^>]*>/gi)) {
  const attrs = parseTagAttrs(m[0])
  const file = stripAssetsPrefix(attrs.src)
  if (!file) continue
  htmlAssets.add(file)
  if (attrs.type === 'module') hasModuleEntry = true
}
for (const m of html.matchAll(/<link\b[^>]*>/gi)) {
  const attrs = parseTagAttrs(m[0])
  const file = ['modulepreload', 'stylesheet', 'preload'].includes((attrs.rel ?? '').toLowerCase()) ? stripAssetsPrefix(attrs.href) : null
  if (file) htmlAssets.add(file)
}
if (!hasModuleEntry) failures.push('index.html has no <script type="module" src="/assets/..."> entry script.')

let enCatalogFile = null, routePreloads = null
for (const m of html.matchAll(/<meta\b[^>]*>/gi)) {
  const { name, content } = parseTagAttrs(m[0])
  if (!content) continue
  if (name === 'maki-catalogs') {
    try {
      enCatalogFile = stripAssetsPrefix(JSON.parse(content).en)
      if (!enCatalogFile) failures.push('<meta name="maki-catalogs"> is missing a valid "en" catalogue path.')
      else if (!existsSync(join(assetsDir, enCatalogFile))) failures.push(`Referenced English catalogue /assets/${enCatalogFile} is missing from dist/assets/.`)
    } catch (e) { failures.push(`Failed to parse <meta name="maki-catalogs"> JSON: ${e.message}`) }
  } else if (name === 'maki-routes') {
    try { routePreloads = JSON.parse(content) } catch (e) { failures.push(`Failed to parse <meta name="maki-routes"> JSON: ${e.message}`) }
  }
}
if (!enCatalogFile) failures.push('index.html is missing <meta name="maki-catalogs"> with an "en" entry.')

const eagerAssets = new Set(), eagerJsText = new Map(), queue = []
for (const file of htmlAssets) {
  if (!existsSync(join(assetsDir, file))) { failures.push(`index.html references missing asset /assets/${file}.`); continue }
  eagerAssets.add(file)
  if (file.endsWith('.js')) queue.push(file)
}
while (queue.length) {
  const file = queue.shift()
  if (eagerJsText.has(file)) continue
  const { text, deps } = staticImportsOf(assetsDir, file)
  eagerJsText.set(file, text)
  for (const dep of deps) {
    if (!existsSync(join(assetsDir, dep))) { failures.push(`Eager chunk ${file} statically imports missing asset /assets/${dep}.`); continue }
    eagerAssets.add(dep)
    if (dep.endsWith('.js') && !eagerJsText.has(dep)) queue.push(dep)
  }
}
if (!eagerAssets.size) failures.push('Found no eager assets in index.html. The build output shape has changed.')

const entries = [...eagerAssets].map((file) => ({ file, bytes: wireBytes(assetsDir, file) }))
const sumBytes = (list) => list.reduce((sum, e) => sum + e.bytes, 0)
const fmtKB = (bytes) => `${Math.round(bytes / KB)} KB`

const jsBytes = sumBytes(entries.filter((e) => e.file.endsWith('.js')))
const cssBytes = sumBytes(entries.filter((e) => e.file.endsWith('.css')))
const fontBytes = sumBytes(entries.filter((e) => /\.(woff2?|ttf|otf)$/i.test(e.file)))
const enCatalogBytes = enCatalogFile && existsSync(join(assetsDir, enCatalogFile)) ? wireBytes(assetsDir, enCatalogFile) : 0
const totalBytes = sumBytes(entries) + (enCatalogFile && !eagerAssets.has(enCatalogFile) ? enCatalogBytes : 0)

if (entries.length > BUDGET.maxBootFiles) failures.push(`Eager boot file count is ${entries.length} (budget: ${BUDGET.maxBootFiles}).`)
for (const [label, val, max] of [
  ['Cold boot wire size (including en catalog)', totalBytes, BUDGET.maxTotalBytes],
  ['Eager JS wire size', jsBytes, BUDGET.maxJsBytes],
  ['Eager CSS wire size', cssBytes, BUDGET.maxCssBytes],
  ['Preloaded font wire size', fontBytes, BUDGET.maxFontBytes],
  ['English catalog wire size', enCatalogBytes, BUDGET.maxEnCatalogBytes],
]) {
  if (val > max) failures.push(`${label} is ${fmtKB(val)} (${val} B; budget: ${fmtKB(max)}).`)
}

for (const { file } of entries) {
  const hit = BANNED_EAGER_PREFIXES.find((p) => file.startsWith(p))
  if (hit) failures.push(`${file} is in the eager boot graph, but chunks starting with "${hit}" must stay lazy-loaded.`)
}

const emittedJs = readdirSync(assetsDir).filter((f) => f.endsWith('.js'))
for (const prefix of REQUIRED_LAZY_SPLITS) {
  if (!emittedJs.some((f) => f.startsWith(prefix))) {
    failures.push(`Expected lazy chunk "${prefix}*.js" was not emitted in dist/assets/ (it may have been statically imported and inlined into an eager chunk).`)
  }
}

for (const [file, text] of eagerJsText) {
  for (const { marker, label } of BANNED_EAGER_MARKERS) {
    if (text.includes(marker)) failures.push(`${file} bundles lazy-only library ${label} (matched "${marker}") into the eager boot graph.`)
  }
}

if (routePreloads && typeof routePreloads === 'object') {
  for (const [route, hrefs] of Object.entries(routePreloads)) {
    if (!Array.isArray(hrefs)) continue
    const allowed = ROUTE_ALLOWED_PREFIXES[route] ?? []
    for (const href of hrefs) {
      const file = stripAssetsPrefix(href)
      if (!file || !existsSync(join(assetsDir, file))) { failures.push(`maki-routes["${route}"] references missing asset ${href}.`); continue }
      const banned = BANNED_EAGER_PREFIXES.find((p) => file.startsWith(p) && !allowed.some((ok) => file.startsWith(ok)))
      if (banned) failures.push(`maki-routes["${route}"] preloads ${file}, which starts with disallowed prefix "${banned}".`)
      if (file.endsWith('.js')) {
        const text = readFileSync(join(assetsDir, file), 'utf8')
        for (const { marker, label } of BANNED_EAGER_MARKERS) {
          if (text.includes(marker)) failures.push(`maki-routes["${route}"] chunk ${file} bundles lazy-only library ${label} (matched "${marker}").`)
        }
      }
    }
  }
}

if (failures.length) {
  console.error('\nFrontend boot budget check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  console.error('\nLargest eager boot assets (wire bytes):')
  for (const { file, bytes } of [...entries].sort((a, b) => b.bytes - a.bytes).slice(0, 8)) console.error(`  ${fmtKB(bytes).padStart(7)}  ${file}`)
  process.exit(1)
}

console.log(
  `Boot budget OK: ${entries.length}/${BUDGET.maxBootFiles} eager files, ${fmtKB(totalBytes)}/${fmtKB(BUDGET.maxTotalBytes)} total ` +
  `(JS ${fmtKB(jsBytes)}/${fmtKB(BUDGET.maxJsBytes)}, CSS ${fmtKB(cssBytes)}/${fmtKB(BUDGET.maxCssBytes)}, ` +
  `Fonts ${fmtKB(fontBytes)}/${fmtKB(BUDGET.maxFontBytes)}, en-catalog ${fmtKB(enCatalogBytes)}/${fmtKB(BUDGET.maxEnCatalogBytes)}).`,
)
