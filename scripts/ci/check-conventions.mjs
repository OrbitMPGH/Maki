#!/usr/bin/env node
// Repo conventions that used to live as prose in AGENTS.md and .claude/rules.
// Usage: node scripts/ci/check-conventions.mjs [--base <ref>]
// Diff-based checks compare against --base (default: merge-base with origin/dev, then dev),
// including uncommitted and untracked files. Without a base they are skipped.
import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', maxBuffer: 1 << 28 })
const read = (rel) => readFileSync(path.join(root, rel), 'utf8')
const EM_DASH = String.fromCharCode(0x2014)
const failures = []
const fail = (check, message) => failures.push(`[${check}] ${message}`)

function resolveBase() {
  const i = process.argv.indexOf('--base')
  const candidates = i > 0 ? [process.argv[i + 1]] : [
    process.env.GITHUB_BASE_REF && `origin/${process.env.GITHUB_BASE_REF}`, 'origin/dev', 'dev',
  ].filter(Boolean)
  for (const ref of candidates) {
    try {
      return git('merge-base', 'HEAD', ref).trim()
    } catch { /* try the next */ }
  }
  return null
}

const tracked = git('ls-files').split('\n').filter(Boolean)

// --- CLAUDE.md files are stubs; the text lives in AGENTS.md beside them.
for (const f of tracked.filter((f) => path.basename(f) === 'CLAUDE.md')) {
  if (read(f).trim() !== '@AGENTS.md') fail('claude-stub', `${f} must contain only "@AGENTS.md"; edit the AGENTS.md beside it`)
  if (!existsSync(path.join(root, path.dirname(f), 'AGENTS.md'))) fail('claude-stub', `${f} has no AGENTS.md beside it`)
}

// --- changes/ entries follow changes/README.md.
for (const f of tracked.filter((f) => /^changes\/[^/]+\.md$/.test(f) && f !== 'changes/README.md')) {
  const m = read(f).match(/^---\r?\n([\s\S]*?)\r?\n---\r?\n([\s\S]*)$/)
  const type = m && (m[1].match(/^type:\s*(\S+)/m) || [])[1]
  if (!m) fail('changes', `${f} needs front matter (see changes/README.md)`)
  else if (!['feature', 'improvement', 'fix', 'security', 'breaking'].includes(type)) fail('changes', `${f}: type must be feature, improvement, fix, security or breaking`)
  else if (!m[2].trim()) fail('changes', `${f} has no body`)
  else if (m[2].includes(EM_DASH)) fail('changes', `${f}: no em dashes in release notes`)
}

// --- Every rule file's paths glob still matches a tracked file.
for (const f of tracked.filter((f) => /^\.claude\/rules\/[^/]+\.md$/.test(f))) {
  const front = read(f).match(/^---\r?\n([\s\S]*?)\r?\n---/)
  const globs = front ? [...front[1].matchAll(/^\s*-\s*"([^"]+)"/gm)].map((m) => m[1]) : []
  if (globs.length === 0) fail('rule-globs', `${f} has no paths frontmatter`)
  for (const g of globs) {
    if (!tracked.some((t) => path.matchesGlob(t, g))) fail('rule-globs', `${f}: "${g}" matches no tracked file`)
  }
}

// --- Settings registry: a control added inside an older card is findable and marked on the New tab.
const registryPath = 'frontend/src/pages/settings/registry.ts'
function registryEntries(text) {
  return [...text.matchAll(/\{\s*\n\s*id: '([^']+)',([\s\S]*?)\n  \}/g)].map((m) => ({
    id: m[1],
    within: (m[2].match(/within: '([^']+)'/) || [])[1],
    nested: /nested: true/.test(m[2]),
    since: (m[2].match(/since: '([^']+)'/) || [])[1],
  }))
}
const entries = registryEntries(read(registryPath))
const byId = new Map(entries.map((e) => [e.id, e]))
const frontendSources = tracked
  .filter((f) => f.startsWith('frontend/src/') && /\.tsx?$/.test(f) && !/\.stories\.tsx$/.test(f) && f !== registryPath)
  .map((f) => ({ f, text: read(f) }))
const markCalls = frontendSources.flatMap(({ text }) => [...text.matchAll(/useNewControlMark\(([^)]*)\)/g)].map((m) => m[1]))
for (const e of entries) {
  if (!e.within || e.nested || !e.since) continue
  if (byId.get(e.within)?.since === e.since) continue // the whole card is new; SettingsSection carries the pill
  const all = frontendSources.map((s) => s.text).join('\n')
  if (!all.includes(`setting-${e.id}`)) fail('settings-registry', `'${e.id}' needs an element with id="setting-${e.id}"`)
  if (!markCalls.some((args) => args.includes(`'${e.id}'`))) fail('settings-registry', `'${e.id}' needs useNewControlMark('${e.id}') on the element that holds it`)
  if (!new RegExp(`<NewSettingPill\\s+id="${e.id}"`).test(all)) fail('settings-registry', `'${e.id}' needs <NewSettingPill id="${e.id}" /> beside its label`)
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
]
for (const [name, values] of twins) {
  if (values.some((v) => v === undefined) || new Set(values).size !== 1) fail('twins', `${name} differs or was not found: ${values.join(' / ')}`)
}
const clientErrorKeys = new Set([...read('frontend/src/api/queue.ts').matchAll(/'(error\.download\.[A-Za-z]+)'/g)].map((m) => m[1]))
for (const f of tracked.filter((f) => f.startsWith('src/') && f.endsWith('.cs'))) {
  for (const m of read(f).matchAll(/"(error\.download\.[A-Za-z]+)"/g)) {
    if (!clientErrorKeys.has(m[1])) fail('twins', `${m[1]} (${f}) has no label in ERROR_LABELS in frontend/src/api/queue.ts`)
  }
}

// --- Diff-based: what this branch adds.
const base = resolveBase()
if (base) {
  const textFile = (f) => !/(^|\/)(package-lock\.json|.*\.(png|jpe?g|webp|avif|gif|ico|onnx|zip|woff2?|ttf|db|bin|svg))$/i.test(f)
  const added = new Map()
  const diff = git('diff', '--unified=0', '--no-color', '--no-renames', base, '--')
  let current = null
  for (const line of diff.split('\n')) {
    if (line.startsWith('+++ ')) current = line.startsWith('+++ b/') ? line.slice(6) : null
    else if (current && line.startsWith('+') && !line.startsWith('+++')) {
      if (!added.has(current)) added.set(current, [])
      added.get(current).push(line.slice(1))
    }
  }
  for (const f of git('ls-files', '--others', '--exclude-standard').split('\n').filter(Boolean)) {
    if (textFile(f) && existsSync(path.join(root, f))) added.set(f, read(f).split('\n'))
  }

  const userText = (f) => /^(changes\/|docs\/|site\/src\/|README\.md$)/.test(f) || /^locales\/en\//.test(f)
  const filler = /\b(leverag(e|es|ing)|seamless(ly)?|robust|delve|it'?s worth (mentioning|noting))\b/i
  for (const [f, lines] of added) {
    if (!textFile(f) || /^locales\/(?!en\/)/.test(f)) continue
    lines.forEach((l) => {
      if (l.includes(EM_DASH)) fail('text-style', `${f}: em dash in an added line: ${l.trim().slice(0, 100)}`)
      if (userText(f) && filler.test(l)) fail('text-style', `${f}: filler word in user-facing text: ${l.trim().slice(0, 100)}`)
    })
  }

  let before = []
  try {
    before = registryEntries(git('show', `${base}:${registryPath}`)).map((e) => e.id)
  } catch { /* registry is new */ }
  for (const e of entries) {
    if (!before.includes(e.id) && e.since !== 'next') fail('settings-registry', `new setting '${e.id}' needs since: 'next'`)
  }
}

if (failures.length) {
  console.error(failures.join('\n'))
  console.error(`\n${failures.length} convention problem(s).`)
  process.exit(1)
}
console.log(`Conventions OK${base ? '' : ' (no base ref: diff checks skipped)'}.`)
