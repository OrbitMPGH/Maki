// Shared gettext PO reader and CLI helpers for scripts/i18n/.
import { readFileSync, readdirSync, existsSync } from 'node:fs'
import { join, dirname } from 'node:path'
import { fileURLToPath } from 'node:url'

export const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..')
export const LOCALES = join(ROOT, 'locales')
export const SOURCE_LOCALE = 'en'
export const COMPONENTS = ['client', 'server']

export const unescapePo = (s) =>
  s.replace(/\\n/g, '\n').replace(/\\t/g, '\t').replace(/\\"/g, '"').replace(/\\\\/g, '\\')

export const escapePo = (s) =>
  s.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\n/g, '\\n')

export function flagArg(name, args = process.argv.slice(2)) {
  const i = args.indexOf(name)
  return i === -1 ? null : args[i + 1]
}

/** Every locale directory, source first. */
export function locales() {
  const all = readdirSync(LOCALES, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name).sort()
  return [SOURCE_LOCALE, ...all.filter((l) => l !== SOURCE_LOCALE)]
}

export const catalogPath = (locale, component) => join(LOCALES, locale, `${component}.po`)

/** Joins a PO field (msgid, msgstr, msgctxt) across folded continuation lines. */
export function readPoField(lines, field) {
  const start = lines.findIndex((l) => l.startsWith(`${field} `))
  if (start === -1) return null
  const first = lines[start].slice(field.length + 1).trim()
  let out = first.startsWith('"') ? unescapePo(first.slice(1, -1)) : ''
  for (let i = start + 1; i < lines.length; i++) {
    const line = lines[i].trim()
    if (!line.startsWith('"')) break
    out += unescapePo(line.slice(1, -1))
  }
  return out
}

/** Parses PO catalogue text into a Map of key -> entry (skipping headers and obsolete `#~` blocks). */
export function parseCatalogText(text, { includeContext = false } = {}) {
  const entries = new Map()
  for (const block of text.split(/\n\s*\n/)) {
    if (!block.trim() || /^#~/m.test(block)) continue
    const lines = block.split('\n')
    const msgid = readPoField(lines, 'msgid')
    if (msgid === null || msgid === '') continue
    const ctx = includeContext ? readPoField(lines, 'msgctxt') : null
    const key = ctx === null ? msgid : `${ctx} ${msgid}`
    const comments = lines.filter((l) => l.startsWith('#.')).map((l) => l.slice(2).trim())
    const english = comments.find((c) => c.startsWith('English: '))
    entries.set(key, {
      key,
      msgid,
      value: readPoField(lines, 'msgstr') ?? '',
      fuzzy: lines.some((l) => /^#,.*\bfuzzy\b/.test(l)),
      comments,
      references: lines.filter((l) => l.startsWith('#:')).map((l) => l.slice(2).trim()),
      sourceText: english ? english.slice('English: '.length) : null,
    })
  }
  return entries
}

export function readCatalog(locale, component, opts) {
  const path = catalogPath(locale, component)
  return existsSync(path) ? parseCatalogText(readFileSync(path, 'utf8'), opts) : new Map()
}

export function sourceTextFor(key, entry, sourceCatalog, component) {
  if (component === 'client') return key
  return sourceCatalog.get(key)?.value || entry?.sourceText || key
}
