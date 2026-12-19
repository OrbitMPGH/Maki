#!/usr/bin/env node
// Builds design-system/out/project/ (tokens.json, components/bundle.css, README.md, previews,
// assets) from frontend/src/theme.css, theme.ts, theme-context.tsx, and design-system/.
// Usage: node scripts/design-system/build.mjs [--mark-published]

import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const SRC = path.join(ROOT, 'frontend/src')
const DS = path.join(ROOT, 'design-system')
const OUT = path.join(DS, 'out/project')

const warnings = []
const warn = (msg) => warnings.push(msg)
const read = (p) => fs.readFileSync(p, 'utf8').replaceAll('\r\n', '\n')

const themeCss = read(path.join(SRC, 'theme.css'))
const themeTs = read(path.join(SRC, 'theme.ts'))
const themeContext = read(path.join(SRC, 'theme-context.tsx'))
const notes = JSON.parse(read(path.join(DS, 'tokens.notes.json')))

// --- CSS parsing ------------------------------------------------------------------------------

const stripComments = (s) => s.replace(/\/\*[\s\S]*?\*\//g, '')

function splitBalanced(str, sep) {
  const parts = []
  let depth = 0, cur = ''
  for (const ch of str) {
    if (ch === '(') depth++
    else if (ch === ')') depth--
    if (ch === sep && depth === 0) { parts.push(cur.trim()); cur = '' }
    else cur += ch
  }
  if (cur.trim()) parts.push(cur.trim())
  return parts
}

function blocks(css) {
  const out = []
  let depth = 0, start = 0, open = -1
  for (let i = 0; i < css.length; i++) {
    if (css[i] === '{') { if (depth++ === 0) open = i }
    else if (css[i] === '}' && --depth === 0) {
      out.push([css.slice(start, open).trim(), css.slice(open + 1, i)])
      start = i + 1
    }
  }
  return out
}

function customProps(body) {
  const out = new Map()
  for (const decl of splitBalanced(body, ';')) {
    const m = /^--([\w-]+)\s*:\s*([\s\S]+)$/.exec(decl)
    if (m) out.set(m[1], m[2].replace(/\s+/g, ' '))
  }
  return out
}

const top = blocks(stripComments(themeCss))
const propsOf = (selector) => {
  const merged = new Map()
  for (const [prelude, body] of top) if (prelude === selector) for (const [k, v] of customProps(body)) merged.set(k, v)
  return merged
}
const rootVars = propsOf(':root')
const lightVars = propsOf(":root[data-theme='light']")

// --- Themes (theme-context.tsx) ---------------------------------------------------------------

const accentEntries = [...themeContext.matchAll(/\{\s*id:\s*'(\w+)',\s*label:\s*msg`([^`]+)`,\s*swatch:/g)].map(([, id, label]) => ({ id, label }))
const backgrounds = [...themeContext.matchAll(/id:\s*'(\w+)',\s*label:\s*msg`([^`]+)`,\s*scheme:\s*'(dark|light|system)',\s*ground:\s*'(\w+)'/g)].map(([, id, name, scheme, ground]) => ({ id, name, scheme, ground }))
const defaultAccent = /const DEFAULT_ACCENT[^=]*=\s*'(\w+)'/.exec(themeContext)?.[1]
const defaultBackground = /const DEFAULT_BACKGROUND\s*=\s*'(\w+)'/.exec(themeContext)?.[1]
const background = backgrounds.find((b) => b.id === defaultBackground)
if (!background || !accentEntries.some((a) => a.id === defaultAccent)) throw new Error('Could not read the appearance defaults from theme-context.tsx')

const themes = [
  ...accentEntries.map((a) => ({ ...background, id: a.id === defaultAccent ? 'dark' : a.id, name: `${background.name} · ${a.label}`, accent: a.id })),
  ...backgrounds.filter((b) => b !== background && b.scheme !== 'system').map((b) => ({ ...b, accent: defaultAccent })),
].sort((a, b) => (a.id === 'dark' ? -1 : b.id === 'dark' ? 1 : a.id === 'light' ? -1 : b.id === 'light' ? 1 : 0))

const varsFor = (theme) => {
  const accent = `[data-accent='${theme.accent}']`, ground = `[data-ground='${theme.ground}']`, light = "[data-theme='light']"
  const props = (sel) => propsOf(`:root${sel}`)
  return new Map([
    ...rootVars, ...props(accent), ...props(ground),
    ...(theme.scheme === 'light' ? [...lightVars, ...props(light + accent), ...props(light + ground), ...props(light + ground + accent)] : []),
  ])
}
const themeVars = Object.fromEntries(themes.map((t) => [t.id, varsFor(t)]))

// --- theme.ts ---------------------------------------------------------------------------------

const palettes = Object.fromEntries(
  [...themeTs.matchAll(/const (\w+): MantineColorsTuple = \[([\s\S]*?)\]/g)].map(([, name, body]) => [
    name, [...body.matchAll(/'(#[0-9a-fA-F]{6})'/g)].map((m) => m[1].toLowerCase()),
  ]),
)
const accentPalette = Object.fromEntries(
  (/export const accents[^=]*=\s*\{([^}]*)\}/.exec(themeTs)?.[1] ?? '').split(',').map((s) => s.trim()).filter(Boolean).map((s) => {
    const [k, v] = s.split(':').map((x) => x.trim())
    return [k, v ?? k]
  }),
)
const baseShade = /primaryShade:\s*\{\s*light:\s*(\d+),\s*dark:\s*(\d+)\s*\}/.exec(themeTs)
const shadeOverrides = Object.fromEntries(
  [...themeTs.matchAll(/\[(\w+),\s*\{\s*light:\s*(\d+),\s*dark:\s*(\d+)\s*\}\]/g)].map(([, pal, light, dark]) => [pal, { light: +light, dark: +dark }]),
)
const autoContrast = /autoContrast:\s*true/.test(themeTs)
const luminanceThreshold = Number(/luminanceThreshold:\s*([\d.]+)/.exec(themeTs)?.[1] ?? 0.3)
const tsString = (key) => new RegExp(`${key}:\\s*'([^']+)'`).exec(themeTs)?.[1]
const tsPairs = (key) => Object.fromEntries([...(new RegExp(`${key}:\\s*\\{([^}]*)\\}`).exec(themeTs)?.[1] ?? '').matchAll(/(\w+):\s*'([^']+)'/g)].map((m) => [m[1], m[2]]))
const tsRadius = tsPairs('radius'), tsShadows = tsPairs('shadows')
const headingWeight = /headings:\s*\{\s*fontWeight:\s*'(\d+)'/.exec(themeTs)?.[1] ?? '700'
const headings = Object.fromEntries(
  [...themeTs.matchAll(/(h[1-6]):\s*\{\s*fontSize:\s*'([^']+)',\s*lineHeight:\s*'([^']+)'(?:,\s*fontWeight:\s*'(\d+)')?\s*\}/g)].map(
    ([, h, fontSize, lineHeight, fontWeight]) => [h, { fontSize, lineHeight: Number(lineHeight), fontWeight: Number(fontWeight ?? headingWeight) }],
  ),
)

// --- Colour helpers ---------------------------------------------------------------------------

const rgbOf = (hex) => {
  const h = hex.length === 4 ? [...hex.slice(1)].map((c) => c + c).join('') : hex.slice(1, 7)
  const n = parseInt(h, 16)
  return [(n >> 16) & 255, (n >> 8) & 255, n & 255]
}
const luminance = (hex) =>
  rgbOf(hex).map((c) => (c /= 255) <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4).reduce((a, c, i) => a + c * [0.2126, 0.7152, 0.0722][i], 0)
const isColourValue = (v) => /^(#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(|color-mix\(|var\(--)/.test(v)

function rgbIn(name, vars) {
  const value = vars.get(name)
  const alias = /^var\(--([\w-]+)\)$/.exec(value)
  if (alias) return rgbIn(alias[1], vars)
  return /^#(?:[\da-f]{3}|[\da-f]{6})$/i.test(value) ? rgbOf(value) : mixedRgb(value, vars)
}

function mixedRgb(value, vars) {
  const mix = /^color-mix\(in srgb, (#[\da-f]{6}) (\d+(?:\.\d+)?)%, var\(--([\w-]+)\)\)$/i.exec(value)
  const tint = mix && rgbIn(mix[3], vars)
  if (!tint) return null
  const r = Number(mix[2]) / 100
  return rgbOf(mix[1]).map((ch, i) => Number((ch * r + tint[i] * (1 - r)).toFixed(4)))
}

function colourIn(name, vars) {
  const v = vars.get(name)
  if (v == null) return null
  let m
  if ((m = /^var\(--([\w-]+)\)$/.exec(v))) return `{${m[1]}}`
  if ((m = /^color-mix\(in srgb, var\(--([\w-]+)\) (\d+(?:\.\d+)?)%, transparent\)$/.exec(v))) {
    const target = rgbIn(m[1], vars)
    return target ? `rgba(${target.join(', ')}, ${Number(m[2]) / 100})` : null
  }
  const mixed = mixedRgb(v, vars)
  if (mixed) return `rgb(${mixed.join(', ')})`
  if (/^#[0-9a-fA-F]{3,8}$/.test(v)) return v.toLowerCase()
  if (/^rgba?\([\d\s.,]+\)$/.test(v)) return v.replace(/\s*,\s*/g, ', ')
  return null
}

function perTheme(valueOf) {
  const vals = Object.fromEntries(themes.map((t) => [t.id, valueOf(t)]))
  const first = vals[themes[0].id]
  if (themes.every((t) => vals[t.id] === first)) return first
  return Object.fromEntries([[themes[0].id, first], ...themes.slice(1).filter((t) => vals[t.id] !== first).map((t) => [t.id, vals[t.id]])])
}

// --- Tokens -----------------------------------------------------------------------------------

const used = new Set()
const token = (name, value) => {
  used.add(name)
  const usage = notes.usage[name]
  if (!usage) warn(`no usage note for token "${name}" (add it to design-system/tokens.notes.json)`)
  return { name, value, usage: usage ?? '' }
}

const SKIP = /^(mantine-|reader-|font-|ease($|-)|dur-|z-)/
const FAMILY = [['fontSize', /^type-/], ['fontWeight', /^fw-/], ['radius', /^radius-/], ['shadow', /^shadow-/], ['layout', /^(content-|section-space$|control-height-)/]]
const families = { fontSize: [], fontWeight: [], radius: [], shadow: [], layout: [] }
const colours = []

for (const [name, value] of rootVars) {
  if (SKIP.test(name)) continue
  const fam = FAMILY.find(([, re]) => re.test(name))?.[0]
  if (fam === 'shadow') families.shadow.push(token(name, perTheme((t) => themeVars[t.id].get(name))))
  else if (fam) families[fam].push(token(name, value))
  else if (isColourValue(value)) {
    const v = perTheme((t) => colourIn(name, themeVars[t.id]))
    if (v == null || (typeof v === 'object' && Object.values(v).some((x) => x == null))) warn(`colour "--${name}: ${value}" has no form the design system reads; skipped`)
    else colours.push(token(name, v))
  } else warn(`"--${name}: ${value}" fits no token family; skipped`)
}

const primaryOf = (t, step = 0) => {
  const pal = accentPalette[t.accent]
  const s = shadeOverrides[pal] ?? { light: +baseShade[1], dark: +baseShade[2] }
  return palettes[pal][s[t.scheme === 'light' ? 'light' : 'dark'] + step]
}
colours.splice(
  colours.findIndex((c) => c.name === 'brand-glow') + 1, 0,
  token('primary', perTheme((t) => primaryOf(t))),
  token('primary-hover', perTheme((t) => primaryOf(t, 1))),
  token('primary-on', perTheme((t) => (autoContrast && luminance(primaryOf(t)) > luminanceThreshold ? '#000000' : '#ffffff'))),
)
for (const c of notes.extraColors) colours.push({ name: c.name, value: c.value, usage: c.usage })
for (const [accent, pal] of [...Object.entries(accentPalette), ['dark', 'dark']]) {
  palettes[pal].forEach((hex, i) => colours.push(token(`${accent}-${i}`, hex)))
}

const radiusPx = (v) => (/^\d+px$/.test(v) ? parseInt(v, 10) : Infinity)
families.radius.push(...Object.entries(tsRadius).map(([k, v]) => token(`radius-${k}`, v)))
families.radius.sort((a, b) => radiusPx(a.value) - radiusPx(b.value))
families.shadow.unshift(...Object.entries(tsShadows).map(([k, v]) => token(`shadow-${k}`, v)))

const lastArg = (v) => /^clamp\((.+)\)$/.exec(v)?.[1].split(',').pop().trim() ?? v
const typeGroups = notes.type.groups.map((g) => ({
  ...g,
  styles: g.styles.map(({ heading, fontSizeVar, ...s }) => {
    if (heading) {
      if (!headings[heading]) warn(`type style "${s.name}" names heading ${heading}, which theme.ts does not define`)
      return { name: s.name, ...headings[heading], ...s }
    }
    if (fontSizeVar) {
      const v = rootVars.get(fontSizeVar)
      if (!v) warn(`type style "${s.name}" reads --${fontSizeVar}, which theme.css does not define`)
      return { name: s.name, fontSize: lastArg(v ?? '1rem'), ...s }
    }
    return s
  }),
}))

for (const name of Object.keys(notes.usage)) if (!used.has(name)) warn(`usage note for "${name}" has no token any more`)

const git = (...args) => execFileSync('git', args, { cwd: ROOT, encoding: 'utf8' }).trim()
const dirty = Boolean(git('status', '--porcelain', '--', 'frontend/src', 'design-system', 'scripts/design-system'))
const commit = `${git('rev-parse', '--abbrev-ref', 'HEAD')}@${git('rev-parse', '--short=7', 'HEAD')}`
const ref = dirty ? `${commit} plus uncommitted changes` : commit

const tokens = {
  name: 'Maki', version: 1,
  meta: { ...notes.meta, ref, synced: new Date().toISOString().slice(0, 10) },
  color: { themes: themes.map(({ id, name }) => ({ id, name })), tokens: colours },
  type: {
    fonts: notes.type.fonts.map(({ source, ...f }) => f),
    families: { sans: tsString('fontFamily'), display: rootVars.get('font-display').replaceAll("'", '"'), mono: tsString('fontFamilyMonospace') },
    groups: typeGroups,
  },
  fontSize: { note: notes.familyNotes.fontSize, tokens: families.fontSize },
  spacing: { note: notes.familyNotes.spacing, tokens: notes.spacing },
  radius: { tokens: families.radius },
  shadow: { note: notes.familyNotes.shadow, tokens: families.shadow },
  layout: { note: notes.familyNotes.layout, tokens: families.layout },
  fontWeight: { note: notes.familyNotes.fontWeight, tokens: families.fontWeight },
}

const allNames = [...colours, ...notes.spacing, ...Object.values(families).flat()].map((t) => t.name)
for (const n of allNames) if (!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/.test(n)) warn(`token name "${n}" is not one the design system accepts`)
for (const n of new Set(allNames.filter((n, i) => allNames.indexOf(n) !== i))) warn(`token name "${n}" appears twice`)

// --- bundle.css -------------------------------------------------------------------------------

const CLASSES = new RegExp(
  String.raw`(^|[\s,>+~(])\.(` + [
    String.raw`brand-mark\b`, 'brand-wordmark', String.raw`panel\b`, 'section-header', 'panel-title', 'status-dot', 'empty-state', 'empty-shelf', 'empty-missing',
    'figure-strip', String.raw`tag-chips?\b`, 'tag-chip-body', 'tag-dot',
    String.raw`cover-(card|poster|placeholder|scrim|corners?|badge|ring|meta|title|progress-row|bar|count|check|state|row|new)`,
    'reading-card', 'rail-arrow', 'filter-bar', 'settings-summary', 'settings-drill',
    String.raw`tip\b`, String.raw`discover-(card|rating|corner|meta|reason|sub|rail|density)`,
    'engine-', 'series-row', 'series-title', String.raw`row-(check|cover|cover-placeholder|body|header|title|year|description|progress|bar)\b`,
    'surface-frame', 'disclosure', String.raw`drill-(row|back|panel-back|choices?|choice-check|choice-text|choice-label|choice-hint|field|group|box|search|range|sliders?|switch|footer)`, 'mono-value', 'meta-list', 'table-panel', 'panel-table', 'ops-table', 'utility-modal', String.raw`modal-(heading|footer|note)`, String.raw`tnum\b`, String.raw`figure\b`, 'score-inline', String.raw`thumb\b`, 'callout', String.raw`note(?![-\w])`, String.raw`note-(icon|body|action)\b`, 'step-strip',
  ].join('|') + ')',
)
const VAR_MAP = [
  [/var\(--mantine-radius-default\)/g, 'var(--radius-md)'],
  [/--mantine-radius-(xs|sm|md|lg|xl)\b/g, '--radius-$1'],
  [/--mantine-spacing-(xs|sm|md|lg|xl)\b/g, '--spacing-$1'],
  [/--mantine-shadow-(sm|md|lg)\b/g, '--shadow-$1'],
  [/--mantine-color-dimmed\b/g, '--ink-3'],
  [/--mantine-primary-color-filled\b/g, '--primary'],
  [/--mantine-primary-color-contrast\b/g, '--primary-on'],
  [/--mantine-color-brand-filled-hover\b/g, '--primary-hover'],
  [/--mantine-color-brand-filled\b/g, '--primary'],
  [/--mantine-font-family-monospace\b/g, '--font-mono'],
  [/--mantine-font-family(?![-\w])/g, '--font-sans'],
  [/var\(--mantine-color-white\)/g, '#ffffff'],
  [/var\(--mantine-color-black\)/g, '#000000'],
  [/var\(--mantine-color-gray-9\)/g, '#212529'],
  [/var\(--mantine-color-gray-2\)/g, '#e9ecef'],
]
const SCHEME_MAP = [
  [/\[data-mantine-color-scheme='dark'\]/g, "[data-theme]:not([data-theme='light'], [data-theme='paper'])"],
  [/\[(?:data-theme|data-mantine-color-scheme)='light'\]/g, ":is([data-theme='light'], [data-theme='paper'])"],
  [/\[data-mantine-color-scheme\]/g, '[data-theme]'],
]

function keepRule(prelude, body) {
  const parts = splitBalanced(prelude, ',')
    .filter((part) => CLASSES.test(' ' + part))
    .map((part) => SCHEME_MAP.reduce((sel, [re, to]) => sel.replace(re, to), part))
    .filter((part) => !/mantine/i.test(part))
  if (!parts.length) return null
  const decls = VAR_MAP.reduce((s, [re, to]) => s.replace(re, to), body)
    .split(/;(?![^(]*\))/)
    .filter((d) => {
      if (!/--mantine-/.test(d)) return true
      warn(`dropped a declaration theme.css only means for Mantine: "${prelude.slice(0, 50)} { ${d.trim()} }"`)
      return false
    })
    .join(';')
  return `${parts.join(',\n')} {${decls}}`
}

const kept = []
for (const [prelude, body] of top) {
  if (/^@(media|supports|container)\b/.test(prelude)) {
    const inner = blocks(body).map(([p, b]) => keepRule(p, b)).filter(Boolean)
    if (inner.length) kept.push(`${prelude} {\n${inner.join('\n')}\n}`)
  } else if (!prelude.startsWith('@')) {
    const rule = keepRule(prelude, body)
    if (rule) kept.push(rule)
  }
}
const animations = new Set(kept.flatMap((r) => [...r.matchAll(/animation(?:-name)?:\s*([\w-]+)/g)].map((m) => m[1])))
for (const [prelude, body] of top) {
  const m = /^@keyframes\s+([\w-]+)/.exec(prelude)
  if (m && animations.has(m[1])) kept.push(`${prelude} {${body}}`)
}

const motionVars = [...rootVars].filter(([k]) => k === 'ease' || k.startsWith('ease-') || k.startsWith('dur-'))
const bundle = [
  '/* Generated by scripts/design-system/build.mjs from design-system/preview.css and frontend/src/theme.css. Do not edit. */', '',
  read(path.join(DS, 'preview.css')).trim(),
  `:root[data-theme='paper'] { --paper-grain: ${propsOf(":root[data-theme='light'][data-ground='paper']").get('paper-grain')}; }`, '',
  '/* --- Motion (the design system has no motion token family) ----------------- */',
  `:root {\n${motionVars.map(([k, v]) => `  --${k}: ${v};`).join('\n')}\n}`, '',
  '/* --- From frontend/src/theme.css -------------------------------------------- */',
  kept.join('\n\n'), '',
].join('\n')

const previewsDir = path.join(DS, 'components')
const previews = fs.readdirSync(previewsDir, { withFileTypes: true })
  .filter((d) => d.isDirectory()).map((d) => path.join(previewsDir, d.name, 'preview.html')).filter(fs.existsSync).map(read).join('\n')
const everything = bundle + previews
const defined = new Set([
  ...allNames, ...motionVars.map(([k]) => k), ...Object.keys(tokens.type.families).map((k) => `font-${k}`),
  ...[...everything.matchAll(/--([\w-]+)\s*:/g)].map((m) => m[1]),
])
for (const n of new Set([...everything.matchAll(/var\(--([\w-]+)\s*(,)?/g)].filter(([, name, fb]) => !fb && !defined.has(name)).map((m) => m[1]))) {
  warn(`bundle or previews read --${n}, which nothing defines`)
}

// --- README & write ---------------------------------------------------------------------------

const durNotes = motionVars.filter(([k]) => k.startsWith('dur-'))
for (const [k] of motionVars) if (k !== 'ease' && !notes.motion[`--${k}`]) warn(`no motion note for --${k}`)
const motion = [
  `- One easing curve for everything that happens once, \`--ease\`: \`${rootVars.get('ease')}\` (${notes.motion['--ease']}).`,
  `- One for everything that loops, \`--ease-loop\`: \`${rootVars.get('ease-loop')}\` (${notes.motion['--ease-loop']}).`,
  `- ${['No', 'One', 'Two', 'Three', 'Four', 'Five', 'Six'][durNotes.length] ?? durNotes.length} durations: ${durNotes.map(([k, v]) => `\`--${k}\` ${v} (${notes.motion[`--${k}`] ?? ''})`).join(', ')}. Entrance animations keep their own choreographed timings.`,
].join('\n')
const readmeSrc = read(path.join(DS, 'README.md'))
const readme = readmeSrc.replace('{{REF}}', `\`${commit}\`${dirty ? ' plus uncommitted changes' : ''}`).replace('{{MOTION}}', motion)

const icons = new Map([...read(path.join(SRC, 'lib/icons.tsx')).matchAll(/make\('(Icon\w+)', '([^']+)'(?:, '([^']+)')?\)/g)].map(([, name, regular, bold]) => [name, { regular, bold }]))
const renderIcons = (html) => html.replace(/<svg data-icon="(Icon\w+)"(?: data-size="(\d+)")?([^>]*)><\/svg>/g, (tag, name, size = '16', attrs) => {
  const paths = icons.get(name)
  if (!paths) { warn(`unknown preview icon "${name}"`); return tag }
  return `<svg viewBox="0 0 256 256" width="${size}" height="${size}" fill="currentColor" aria-hidden="true"${attrs}><path d="${Number(size) < 14 ? paths.bold ?? paths.regular : paths.regular}"/></svg>`
})

fs.rmSync(path.join(DS, 'out'), { recursive: true, force: true })
const write = (rel, content) => {
  const p = path.join(OUT, rel)
  fs.mkdirSync(path.dirname(p), { recursive: true })
  fs.writeFileSync(p, content)
}
const copyTree = (from, to) => {
  for (const e of fs.readdirSync(from, { withFileTypes: true })) {
    const src = path.join(from, e.name), dst = path.join(to, e.name)
    if (e.isDirectory()) copyTree(src, dst)
    else write(dst, e.name === 'preview.html' ? renderIcons(read(src)) : /\.(md|ts)$/.test(e.name) ? read(src) : fs.readFileSync(src))
  }
}

write('README.md', readme)
write('tokens.json', JSON.stringify(tokens, null, 2) + '\n')
write('components/bundle.css', bundle)
copyTree(path.join(DS, 'components'), 'components')
copyTree(path.join(DS, 'assets'), 'assets')
for (const f of notes.type.fonts) write(f.file, fs.readFileSync(path.join(ROOT, f.source)))

const files = []
const walk = (d) => {
  for (const e of fs.readdirSync(d, { withFileTypes: true })) {
    const p = path.join(d, e.name)
    if (e.isDirectory()) walk(p)
    else files.push(path.relative(path.join(DS, 'out'), p).replaceAll('\\', '/'))
  }
}
walk(OUT)

// --- Diff since last publish ------------------------------------------------------------------

const hash = (data) => createHash('sha256').update(data).digest('hex').slice(0, 16)
const stableTokens = { ...tokens, meta: { ...tokens.meta, ref: undefined, synced: undefined } }
const stableReadme = readmeSrc.replace('{{REF}}', '').replace('{{MOTION}}', motion)
const snapshot = {
  ref, publishedAt: new Date().toISOString().slice(0, 10),
  files: Object.fromEntries(files.sort().map((f) => {
    const rel = f.replace(/^project\//, '')
    return [rel, hash(rel === 'tokens.json' ? JSON.stringify(stableTokens) : rel === 'README.md' ? stableReadme : fs.readFileSync(path.join(DS, 'out', f)))]
  })),
  tokens: Object.fromEntries([...colours, ...Object.values(families).flat(), ...notes.spacing].map((t) => [t.name, hash(JSON.stringify([t.value, t.usage]))])),
}

const PUBLISHED = path.join(DS, 'published.json')
const published = fs.existsSync(PUBLISHED) ? JSON.parse(read(PUBLISHED)) : null
const listed = (names) => (names.length > 8 ? `${names.slice(0, 8).join(', ')} and ${names.length - 8} more` : names.join(', '))
const changes = []
if (published) {
  const was = published.tokens, now = snapshot.tokens
  const changed = Object.keys(now).filter((n) => n in was && was[n] !== now[n])
  const added = Object.keys(now).filter((n) => !(n in was))
  const removed = Object.keys(was).filter((n) => !(n in now))
  const changedFiles = [...new Set([...Object.keys(published.files), ...Object.keys(snapshot.files)])].filter((f) => published.files[f] !== snapshot.files[f])
  if (changed.length) changes.push(`${changed.length} token${changed.length === 1 ? '' : 's'} changed: ${listed(changed)}`)
  if (added.length) changes.push(`${added.length} added: ${listed(added)}`)
  if (removed.length) changes.push(`${removed.length} removed: ${listed(removed)}`)
  if (changedFiles.length) changes.push(`${changedFiles.length} file${changedFiles.length === 1 ? '' : 's'} to publish: ${listed(changedFiles)}`)
}

console.log(`Design system built from ${ref}: ${colours.length} colours in ${themes.length} themes, ${allNames.length} tokens in all, ${kept.length} rules from theme.css.`)
console.log(`${files.length} files in design-system/out/project/.`)
if (!published) console.log('\nNo record of a publish yet. After publishing, run the build again with --mark-published.')
else if (!changes.length) console.log(`\nNothing the design system shows has changed since the last publish (${published.ref}, ${published.publishedAt}).`)
else { console.log(`\nSince the last publish (${published.ref}, ${published.publishedAt}):`); for (const c of changes) console.log(`  - ${c}`) }
if (process.argv.includes('--mark-published')) {
  fs.writeFileSync(PUBLISHED, JSON.stringify(snapshot, null, 2) + '\n')
  console.log('\nRecorded this build as published in design-system/published.json. Commit it.')
}
if (warnings.length) {
  console.log(`\n${warnings.length} warning${warnings.length === 1 ? '' : 's'}:`)
  for (const w of warnings) console.log(`  - ${w}`)
  process.exitCode = 1
}
