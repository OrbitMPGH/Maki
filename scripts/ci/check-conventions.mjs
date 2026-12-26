#!/usr/bin/env node
// Repo conventions that used to live as prose in AGENTS.md and its rule files.
// Usage: node scripts/ci/check-conventions.mjs [--base <ref>]
// Diff-based checks compare against --base (default: merge-base with origin/dev, then dev),
// including uncommitted and untracked files. Without a base they are skipped; a --base that
// does not resolve is an error. On a PR into main (GITHUB_BASE_REF=main) new settings carry
// their stamped release version, so the since: 'next' rule is skipped there.
import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const git = (...args) => execFileSync('git', ['-c', 'core.quotePath=false', ...args], { cwd: root, encoding: 'utf8', maxBuffer: 1 << 28 })
const read = (rel) => readFileSync(path.join(root, rel), 'utf8')
const EM_DASH = String.fromCharCode(0x2014)
const failures = []
const fail = (check, message) => failures.push(`[${check}] ${message}`)
const stripComments = (text) => text.replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '')

function resolveBase() {
  const i = process.argv.indexOf('--base')
  if (i > 0) {
    const ref = process.argv[i + 1]
    try {
      if (!ref || ref.startsWith('--')) throw new Error('missing value')
      return git('merge-base', 'HEAD', ref).trim()
    } catch (e) {
      console.error(`--base ${ref ?? ''} does not resolve (${e.message.split('\n')[0]}); fetch it or fix the ref.`)
      process.exit(2)
    }
  }
  for (const ref of [process.env.GITHUB_BASE_REF && `origin/${process.env.GITHUB_BASE_REF}`, 'origin/dev', 'dev'].filter(Boolean)) {
    try {
      return git('merge-base', 'HEAD', ref).trim()
    } catch { /* try the next */ }
  }
  return null
}

const tracked = git('ls-files').split('\n').filter(Boolean)
const untracked = git('ls-files', '--others', '--exclude-standard').split('\n').filter(Boolean)
const present = [...new Set([...tracked, ...untracked])].filter((f) => existsSync(path.join(root, f)))

// --- CLAUDE.md files are stubs; the text lives in AGENTS.md beside them.
for (const f of present.filter((f) => path.basename(f) === 'CLAUDE.md')) {
  if (read(f).trim() !== '@AGENTS.md') fail('claude-stub', `${f} must contain only "@AGENTS.md"; edit the AGENTS.md beside it`)
  if (!existsSync(path.join(root, path.dirname(f), 'AGENTS.md'))) fail('claude-stub', `${f} has no AGENTS.md beside it`)
}

// --- changes/ entries follow changes/README.md.
for (const f of present.filter((f) => /^changes\/[^/]+\.md$/.test(f) && f !== 'changes/README.md')) {
  const m = read(f).match(/^---\r?\n([\s\S]*?)\r?\n---\r?\n([\s\S]*)$/)
  const type = m && (m[1].match(/^type:[ \t]*(.*?)[ \t]*\r?$/m) || [])[1]
  if (!m) fail('changes', `${f} needs front matter (see changes/README.md)`)
  else if (!['feature', 'improvement', 'fix', 'security', 'breaking'].includes(type)) fail('changes', `${f}: type must be feature, improvement, fix, security or breaking`)
  else if (!m[2].trim()) fail('changes', `${f} has no body`)
  else if (m[2].includes(EM_DASH)) fail('changes', `${f}: no em dashes in release notes`)
}

// --- Settings registry: a control added inside an older card is findable and marked on the New tab.
const registryPath = 'frontend/src/pages/settings/registry.ts'
function registryEntries(text) {
  // Each entry runs from its `{ id:` to the next entry's, so a one-line entry is read like a long one.
  return [...stripComments(text).matchAll(/\{\s*id:\s*'([^']+)',([\s\S]*?)(?=\{\s*id:\s*'|$)/g)].map((m) => ({
    id: m[1],
    within: (m[2].match(/within:\s*'([^']+)'/) || [])[1],
    nested: /nested:\s*true/.test(m[2]),
    since: (m[2].match(/since:\s*'([^']+)'/) || [])[1],
  }))
}
const entries = registryEntries(read(registryPath))
const byId = new Map(entries.map((e) => [e.id, e]))
const frontendCode = present
  .filter((f) => f.startsWith('frontend/src/') && /\.tsx?$/.test(f) && !/\.stories\.tsx?$/.test(f) && f !== registryPath)
  .map((f) => stripComments(read(f)))
  .join('\n')
const quote = `["'\`]`
const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
for (const e of entries) {
  if (!e.within || e.nested || !e.since) continue
  if (byId.get(e.within)?.since === e.since) continue // the whole card is new; SettingsSection carries the pill
  const id = escape(e.id)
  if (new RegExp(`\\bsettingId="${id}"`).test(frontendCode)) continue // SettingRow draws the anchor, the mark and the pill
  if (!new RegExp(`${quote}setting-${id}${quote}`).test(frontendCode)) fail('settings-registry', `'${e.id}' needs an element with id="setting-${e.id}"`)
  if (!new RegExp(`useNewControlMark\\([^)]*'${id}'`).test(frontendCode)) fail('settings-registry', `'${e.id}' needs useNewControlMark('${e.id}') on the element that holds it`)
  if (!new RegExp(`<NewSettingPill\\s+id="${id}"`).test(frontendCode)) fail('settings-registry', `'${e.id}' needs <NewSettingPill id="${e.id}" /> beside its label`)
}

// --- Twins that must move together.
const constant = (rel, re) => (read(rel).match(re) || [])[1]
const twins = [
  ['enhance cache generation', [
    constant('frontend/src/api/reader.ts', /const ENHANCE_GENERATION = '([^']+)'/),
    constant('src/Maki.Api/Services/Upscaling/UpscaleCache.cs', /const string Generation = "([^"]+)"/),
  ]],
  ['enhance pending page cap', [
    constant('frontend/src/pages/reader/useServerEnhance.ts', /const MAX_PAGES = (\d+)/),
    constant('frontend/src/pages/reader/ContinuousView.tsx', /const ENHANCE_MAX_PAGES = (\d+)/),
    constant('src/Maki.Api/Services/Upscaling/UpscaleQueue.cs', /const int MaxPendingPerUser = (\d+)/),
  ]],
  ['webtoon tall ratio', [
    constant('frontend/src/pages/reader/pageShape.ts', /const TALL_RATIO = ([\d.]+)/),
    constant('src/Maki.Api/Services/ReadingTrailService.cs', /const double TallRatio = ([\d.]+)/),
  ]],
]
for (const [name, values] of twins) {
  if (values.some((v) => v === undefined) || new Set(values).size !== 1) fail('twins', `${name} differs or was not found: ${values.join(' / ')}`)
}
const errorLabels = (stripComments(read('frontend/src/api/queue.ts')).match(/const ERROR_LABELS\b[^=]*=\s*\{([\s\S]*?)\n\}/) || [])[1]
if (!errorLabels) fail('twins', 'ERROR_LABELS not found in frontend/src/api/queue.ts')
const clientErrorKeys = new Set([...(errorLabels || '').matchAll(/'(error\.download\.[\w.-]+)'/g)].map((m) => m[1]))
for (const f of present.filter((f) => f.startsWith('src/') && f.endsWith('.cs'))) {
  for (const m of read(f).matchAll(/"(error\.download\.[\w.-]+)"/g)) {
    if (!clientErrorKeys.has(m[1])) fail('twins', `${m[1]} (${f}) has no label in ERROR_LABELS in frontend/src/api/queue.ts`)
  }
}

// --- List state grammar (design-system/components/ListState/README.md): a list that waits for a
// query also handles its failure, so a failed or pending load never reads as an empty list.
// A `list-state: <why>` comment on the line above a query, or a `list-state-file: <why>` comment
// anywhere in a file for the file-wide rule, records a deliberate exception (rows from props, a
// query whose failure a parent shows). Both are heuristics over destructures, not a proof.
for (const f of present.filter((f) => /^frontend\/src\/.*\.tsx$/.test(f) && !/\.(stories|test)\.tsx$/.test(f))) {
  const raw = read(f)
  if (!/<EmptyState\b/.test(raw)) continue
  const lines = raw.split('\n')
  for (const m of raw.matchAll(/const\s*\{([^}]*\bdata\b[^}]*)\}\s*=\s*(use[A-Z]\w*)\(/g)) {
    if (!/\b(isLoading|isPending)\b/.test(m[1]) || /\b(isError|error|status)\b/.test(m[1])) continue
    const line = raw.slice(0, m.index).split('\n').length
    if (/list-state(-file)?:/.test(lines[line - 2] ?? '')) continue
    fail('list-state', `${f}:${line}: ${m[2]}() handles pending but not failure; read isError and show ListError (or use ListState)`)
  }
  if (/list-state-file:/.test(raw)) continue
  const code = stripComments(raw)
  if (!/<EmptyState\b(?:(?!\/>)[\s\S])*?\bmood=/.test(code) || !/const\s*\{[^}]*\bdata\b[^}]*\}\s*=\s*use[A-Z]\w*\(/.test(code)) continue
  const failure = /\b(isError|listState|ListState|SettingsRowsState)\b|\berror\s*[:,}]|\.error\b/.test(code)
  const pending = /\b(isPending|isLoading|listState|ListState|SettingsRowsState)\b|===\s*undefined/.test(code)
  if (!failure || !pending) fail('list-state', `${f}: renders an empty state but never reads the query's ${!failure ? 'failure' : 'pending state'}; use ListState or listState()`)
}

// --- Every @property stands in theme.css, which loads first. One in a stylesheet that loads later
// restyles the whole page when it arrives, and nothing shows that.
for (const f of present.filter((f) => /^frontend\/src\/.*\.css$/.test(f) && f !== 'frontend/src/theme.css')) {
  if (/@property\b/.test(stripComments(read(f)))) fail('late-property', `${f}: move @property to frontend/src/theme.css`)
}

// --- Diff-based: what this branch adds.
const base = resolveBase()
if (base) {
  const textFile = (f) => !/(^|\/)(package-lock\.json|.*\.(png|jpe?g|webp|avif|gif|ico|onnx|zip|woff2?|ttf|db|bin|svg))$/i.test(f)
  const added = new Map()
  let current = null
  let inHeader = false
  for (const line of git('diff', '--unified=0', '--no-color', '--no-renames', base, '--').split('\n')) {
    if (line.startsWith('diff --git ')) {
      inHeader = true
      current = null
    } else if (inHeader && line.startsWith('+++ ')) {
      current = line.startsWith('+++ b/') ? line.slice(6) : null
    } else if (line.startsWith('@@')) {
      inHeader = false
    } else if (!inHeader && current && line.startsWith('+')) {
      if (!added.has(current)) added.set(current, [])
      added.get(current).push(line.slice(1))
    }
  }
  for (const f of untracked) {
    if (textFile(f) && existsSync(path.join(root, f))) added.set(f, read(f).split('\n'))
  }

  const userText = (f) => /^(changes\/|docs\/(?!agent-notes\/)|site\/src\/|README\.md$)/.test(f) || /^locales\/en\//.test(f)
  const filler = /\b(leverag(e|es|ing)|seamless(ly)?|robust|delve|it'?s worth (mentioning|noting))\b/i
  for (const [f, lines] of added) {
    if (!textFile(f) || /^locales\/(?!en\/)/.test(f)) continue
    lines.forEach((l) => {
      if (l.includes(EM_DASH)) fail('text-style', `${f}: em dash in an added line: ${l.trim().slice(0, 100)}`)
      if (userText(f) && filler.test(l)) fail('text-style', `${f}: filler word in user-facing text: ${l.trim().slice(0, 100)}`)
    })
  }

  if (process.env.GITHUB_BASE_REF !== 'main') {
    let before = []
    try {
      before = registryEntries(git('show', `${base}:${registryPath}`)).map((e) => e.id)
    } catch { /* registry is new */ }
    for (const e of entries) {
      if (!before.includes(e.id) && !e.since) fail('settings-registry', `new setting '${e.id}' needs since: 'next' (or, when only the entry is new, the release the control first shipped in)`)
    }
  }
}

if (failures.length) {
  console.error(failures.join('\n'))
  console.error(`\n${failures.length} convention problem(s).`)
  process.exit(1)
}
console.log(`Conventions OK${base ? '' : ' (no base ref: diff checks skipped)'}.`)
