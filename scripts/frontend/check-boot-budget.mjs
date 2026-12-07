#!/usr/bin/env node
/**
 * Guards the eager frontend boot graph emitted into dist/index.html.
 *
 * Keeps cold boot lean by:
 * - Requiring a valid module entry and verifying every referenced asset exists on disk.
 * - Following static ES imports from eager JS chunks so un-preloaded dependencies are still checked.
 * - Tracking exact shipped wire bytes (.br sibling when present, else raw file size) for JS, CSS,
 *   preloaded fonts, and the English message catalogue from <meta name="maki-catalogs">.
 * - Ensuring heavy lazy routes and per-route locale slices remain split into their own chunks and
 *   never leak into the eager boot graph or unrelated <meta name="maki-routes"> preloads.
 *
 * Usage: node scripts/frontend/check-boot-budget.mjs [dist-dir]
 */
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join, posix } from 'node:path'
import { fileURLToPath } from 'node:url'

const HERE = dirname(fileURLToPath(import.meta.url))
const ROOT = join(HERE, '..', '..')
const DIST = process.argv[2] ?? join(ROOT, 'frontend', 'dist')
const require = createRequire(join(ROOT, 'frontend', 'package.json'))
const ts = require('typescript')

const KB = 1024
const BUDGET = {
  maxBootFiles: 28,
  maxTotalBytes: 660 * KB,
  maxJsBytes: 450 * KB,
  maxCssBytes: 90 * KB,
  maxFontBytes: 90 * KB,
  maxEnCatalogBytes: 65 * KB,
}

/** Lazy route and library chunks that must stay out of eager boot and stay split in dist/assets/. */
const REQUIRED_LAZY_SPLITS = [
  'StatsPage-',
  'SettingsPage-',
  'ReaderPage-',
  'HealthPage-',
  'DiscoverPage-',
  'SeriesDetailPage-',
  'ActivityPage-',
  'PageConversionWizardPage-',
  'vendor-signalr-',
  'locale-settings-en-',
  'locale-stats-en-',
  'locale-health-en-',
  'locale-discover-en-',
]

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

/** Per-route preloads in <meta name="maki-routes"> may load their own page and locale slice only. */
const ROUTE_ALLOWED_PREFIXES = {
  discover: ['DiscoverPage-', 'locale-discover-'],
  reader: ['ReaderPage-'],
  series: ['SeriesDetailPage-'],
}

const BANNED_EAGER_MARKERS = [
  { marker: 'recharts-wrapper', label: 'recharts' },
  { marker: 'recharts-surface', label: 'recharts' },
  { marker: 'Cannot start a HubConnection', label: '@microsoft/signalr' },
]

function unescapeHtml(str) {
  return str
    .replace(/&quot;/g, '"')
    .replace(/&#39;|&apos;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&')
}

function parseTagAttrs(tagText) {
  const attrs = {}
  for (const m of tagText.matchAll(/\b([a-zA-Z_:][\w:.-]*)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g)) {
    const name = m[1].toLowerCase()
    const val = m[2] ?? m[3] ?? m[4] ?? ''
    attrs[name] = unescapeHtml(val)
  }
  return attrs
}

function stripAssetsPrefix(href) {
  if (!href) return null
  const clean = href.split(/[?#]/)[0]
  if (!clean.startsWith('/assets/')) return null
  return clean.slice('/assets/'.length)
}

function wireBytes(assetsDir, file) {
  const full = join(assetsDir, file)
  if (existsSync(full + '.br')) return statSync(full + '.br').size
  return statSync(full).size
}

function staticImportsOf(assetsDir, file) {
  const full = join(assetsDir, file)
  const text = readFileSync(full, 'utf8')
  const sf = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, false, ts.ScriptKind.JS)
  const deps = []
  for (const stmt of sf.statements) {
    let spec = null
    if (ts.isImportDeclaration(stmt) && ts.isStringLiteral(stmt.moduleSpecifier)) {
      spec = stmt.moduleSpecifier.text
    } else if (ts.isExportDeclaration(stmt) && stmt.moduleSpecifier && ts.isStringLiteral(stmt.moduleSpecifier)) {
      spec = stmt.moduleSpecifier.text
    }
    if (!spec) continue
    if (spec.startsWith('./') || spec.startsWith('../')) {
      const resolved = posix.normalize(posix.join(posix.dirname(file), spec))
      if (!resolved.startsWith('..')) deps.push(resolved)
    } else if (spec.startsWith('/assets/')) {
      deps.push(spec.slice('/assets/'.length))
    }
  }
  return { text, deps }
}

const indexPath = join(DIST, 'index.html')
if (!existsSync(indexPath)) {
  console.error(`No build at ${DIST}. Run npm run build first.`)
  process.exit(1)
}

const assetsDir = join(DIST, 'assets')
if (!existsSync(assetsDir)) {
  console.error(`Missing assets directory at ${assetsDir}.`)
  process.exit(1)
}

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
  const rel = (attrs.rel ?? '').toLowerCase()
  if (rel !== 'modulepreload' && rel !== 'stylesheet' && rel !== 'preload') continue
  const file = stripAssetsPrefix(attrs.href)
  if (file) htmlAssets.add(file)
}

if (!hasModuleEntry) {
  failures.push('index.html has no <script type="module" src="/assets/..."> entry script.')
}

// Parse <meta name="maki-catalogs"> and <meta name="maki-routes">
let enCatalogFile = null
let routePreloads = null

for (const m of html.matchAll(/<meta\b[^>]*>/gi)) {
  const attrs = parseTagAttrs(m[0])
  if (attrs.name === 'maki-catalogs' && attrs.content) {
    try {
      const catalogs = JSON.parse(attrs.content)
      const enHref = catalogs.en
      enCatalogFile = stripAssetsPrefix(enHref)
      if (!enCatalogFile) {
        failures.push('<meta name="maki-catalogs"> is missing a valid "en" catalogue path.')
      } else if (!existsSync(join(assetsDir, enCatalogFile))) {
        failures.push(`Referenced English catalogue /assets/${enCatalogFile} is missing from dist/assets/.`)
      }
    } catch (e) {
      failures.push(`Failed to parse <meta name="maki-catalogs"> JSON: ${e.message}`)
    }
  }
  if (attrs.name === 'maki-routes' && attrs.content) {
    try {
      routePreloads = JSON.parse(attrs.content)
    } catch (e) {
      failures.push(`Failed to parse <meta name="maki-routes"> JSON: ${e.message}`)
    }
  }
}

if (!enCatalogFile) {
  failures.push('index.html is missing <meta name="maki-catalogs"> with an "en" entry.')
}

// Verify all assets referenced by index.html exist, then expand static ES imports from eager JS chunks.
const eagerAssets = new Set()
const eagerJsText = new Map()
const queue = []

for (const file of htmlAssets) {
  if (!existsSync(join(assetsDir, file))) {
    failures.push(`index.html references missing asset /assets/${file}.`)
    continue
  }
  eagerAssets.add(file)
  if (file.endsWith('.js')) queue.push(file)
}

while (queue.length > 0) {
  const file = queue.shift()
  if (eagerJsText.has(file)) continue
  const { text, deps } = staticImportsOf(assetsDir, file)
  eagerJsText.set(file, text)
  for (const dep of deps) {
    if (!existsSync(join(assetsDir, dep))) {
      failures.push(`Eager chunk ${file} statically imports missing asset /assets/${dep}.`)
      continue
    }
    eagerAssets.add(dep)
    if (dep.endsWith('.js') && !eagerJsText.has(dep)) queue.push(dep)
  }
}

if (eagerAssets.size === 0) {
  failures.push('Found no eager assets in index.html. The build output shape has changed.')
}

const entries = [...eagerAssets].map((file) => ({ file, bytes: wireBytes(assetsDir, file) }))
const sumBytes = (list) => list.reduce((sum, e) => sum + e.bytes, 0)
const fmtKB = (bytes) => `${Math.round(bytes / KB)} KB`

const jsEntries = entries.filter((e) => e.file.endsWith('.js'))
const cssEntries = entries.filter((e) => e.file.endsWith('.css'))
const fontEntries = entries.filter((e) => /\.(woff2?|ttf|otf)$/i.test(e.file))

const jsBytes = sumBytes(jsEntries)
const cssBytes = sumBytes(cssEntries)
const fontBytes = sumBytes(fontEntries)
const enCatalogBytes = enCatalogFile && existsSync(join(assetsDir, enCatalogFile)) ? wireBytes(assetsDir, enCatalogFile) : 0
const totalBytes = sumBytes(entries) + (enCatalogFile && !eagerAssets.has(enCatalogFile) ? enCatalogBytes : 0)

if (entries.length > BUDGET.maxBootFiles) {
  failures.push(`Eager boot file count is ${entries.length} (budget: ${BUDGET.maxBootFiles}).`)
}
if (totalBytes > BUDGET.maxTotalBytes) {
  failures.push(`Cold boot wire size (including en catalog) is ${fmtKB(totalBytes)} (${totalBytes} B; budget: ${fmtKB(BUDGET.maxTotalBytes)}).`)
}
if (jsBytes > BUDGET.maxJsBytes) {
  failures.push(`Eager JS wire size is ${fmtKB(jsBytes)} (${jsBytes} B; budget: ${fmtKB(BUDGET.maxJsBytes)}).`)
}
if (cssBytes > BUDGET.maxCssBytes) {
  failures.push(`Eager CSS wire size is ${fmtKB(cssBytes)} (${cssBytes} B; budget: ${fmtKB(BUDGET.maxCssBytes)}).`)
}
if (fontBytes > BUDGET.maxFontBytes) {
  failures.push(`Preloaded font wire size is ${fmtKB(fontBytes)} (${fontBytes} B; budget: ${fmtKB(BUDGET.maxFontBytes)}).`)
}
if (enCatalogBytes > BUDGET.maxEnCatalogBytes) {
  failures.push(`English catalog wire size is ${fmtKB(enCatalogBytes)} (${enCatalogBytes} B; budget: ${fmtKB(BUDGET.maxEnCatalogBytes)}).`)
}

// Ensure no banned lazy chunk enters the eager boot graph.
for (const { file } of entries) {
  const hit = BANNED_EAGER_PREFIXES.find((prefix) => file.startsWith(prefix))
  if (hit) {
    failures.push(`${file} is in the eager boot graph, but chunks starting with "${hit}" must stay lazy-loaded.`)
  }
}

// Ensure every required lazy split still exists as its own emitted JS chunk (catches static imports
// that cause Rolldown to inline a lazy route into index/app-core without emitting a named chunk).
const emittedJs = readdirSync(assetsDir).filter((f) => f.endsWith('.js'))
for (const prefix of REQUIRED_LAZY_SPLITS) {
  if (!emittedJs.some((f) => f.startsWith(prefix))) {
    failures.push(`Expected lazy chunk "${prefix}*.js" was not emitted in dist/assets/ (it may have been statically imported and inlined into an eager chunk).`)
  }
}

// Ensure lazy-only libraries do not leak into eager JS chunks.
for (const [file, text] of eagerJsText) {
  for (const { marker, label } of BANNED_EAGER_MARKERS) {
    if (text.includes(marker)) {
      failures.push(`${file} bundles lazy-only library ${label} (matched "${marker}") into the eager boot graph.`)
    }
  }
}

// Validate <meta name="maki-routes"> preloads do not pull unrelated banned chunks or libraries.
if (routePreloads && typeof routePreloads === 'object') {
  for (const [route, hrefs] of Object.entries(routePreloads)) {
    if (!Array.isArray(hrefs)) continue
    const allowed = ROUTE_ALLOWED_PREFIXES[route] ?? []
    for (const href of hrefs) {
      const file = stripAssetsPrefix(href)
      if (!file || !existsSync(join(assetsDir, file))) {
        failures.push(`maki-routes["${route}"] references missing asset ${href}.`)
        continue
      }
      const bannedPrefix = BANNED_EAGER_PREFIXES.find(
        (prefix) => file.startsWith(prefix) && !allowed.some((ok) => file.startsWith(ok)),
      )
      if (bannedPrefix) {
        failures.push(`maki-routes["${route}"] preloads ${file}, which starts with disallowed prefix "${bannedPrefix}".`)
      }
      if (file.endsWith('.js')) {
        const text = readFileSync(join(assetsDir, file), 'utf8')
        for (const { marker, label } of BANNED_EAGER_MARKERS) {
          if (text.includes(marker)) {
            failures.push(`maki-routes["${route}"] chunk ${file} bundles lazy-only library ${label} (matched "${marker}").`)
          }
        }
      }
    }
  }
}

if (failures.length > 0) {
  console.error('\nFrontend boot budget check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  const largest = [...entries].sort((a, b) => b.bytes - a.bytes).slice(0, 8)
  console.error('\nLargest eager boot assets (wire bytes):')
  for (const { file, bytes } of largest) {
    console.error(`  ${fmtKB(bytes).padStart(7)}  ${file}`)
  }
  process.exit(1)
}

console.log(
  `Boot budget OK: ${entries.length}/${BUDGET.maxBootFiles} eager files, ` +
  `${fmtKB(totalBytes)}/${fmtKB(BUDGET.maxTotalBytes)} total ` +
  `(JS ${fmtKB(jsBytes)}/${fmtKB(BUDGET.maxJsBytes)}, ` +
  `CSS ${fmtKB(cssBytes)}/${fmtKB(BUDGET.maxCssBytes)}, ` +
  `Fonts ${fmtKB(fontBytes)}/${fmtKB(BUDGET.maxFontBytes)}, ` +
  `en-catalog ${fmtKB(enCatalogBytes)}/${fmtKB(BUDGET.maxEnCatalogBytes)}).`,
)
