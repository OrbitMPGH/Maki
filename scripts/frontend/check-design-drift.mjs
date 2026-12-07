#!/usr/bin/env node
/**
 * Guards against UI token, mobile modal, and main-thread performance drift in frontend/src/.
 *
 * Enforces conventions already cleaned across the codebase:
 * - No frosted-glass backdrop-filter blur (banned by the design system).
 * - No raw Mantine c="dimmed" (use c="var(--ink-3)" for consistent contrast across themes).
 * - No raw color="gray" outside pages/reader/ (use color="var(--neutral)" in app chrome).
 * - No off-grid Phosphor icon sizes 14 or 15 (use 16 for standard UI icons, 13 bold inside chips/badges).
 * - Every MODAL_SIZE.xwide <Modal> must pass fullScreen so it adapts on narrow mobile viewports.
 * - No document.getAnimations({ subtree: true }) (scans the whole document and stalls route transitions).
 */
import { readdirSync, readFileSync } from 'node:fs'
import { join, relative, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = join(fileURLToPath(new URL('.', import.meta.url)), '..', '..', 'frontend', 'src')

const files = []
const walk = (dir) => {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const path = join(dir, entry.name)
    if (entry.isDirectory()) walk(path)
    else if (/\.(ts|tsx|css)$/.test(entry.name) && !/\.stories\./.test(entry.name)) files.push(path)
  }
}
walk(root)

/** Replaces comments with spaces while keeping newlines intact so line numbers stay accurate. */
function stripComments(source, isCss) {
  let out = ''
  let i = 0
  const n = source.length
  while (i < n) {
    const ch = source[i]
    const next = source[i + 1]
    if (ch === "'" || ch === '"' || (!isCss && ch === '`')) {
      const quote = ch
      out += ch
      i++
      while (i < n) {
        const c = source[i]
        out += c
        i++
        if (c === '\\' && i < n) {
          out += source[i]
          i++
        } else if (c === quote) {
          break
        }
      }
      continue
    }
    if (!isCss && ch === '/' && next === '/') {
      while (i < n && source[i] !== '\n') {
        out += ' '
        i++
      }
      continue
    }
    if (ch === '/' && next === '*') {
      out += '  '
      i += 2
      while (i < n && !(source[i] === '*' && source[i + 1] === '/')) {
        out += source[i] === '\n' ? '\n' : ' '
        i++
      }
      if (i < n) {
        out += '  '
        i += 2
      }
      continue
    }
    out += ch
    i++
  }
  return out
}

function lineOf(source, index) {
  let line = 1
  for (let i = 0; i < index; i++) {
    if (source.charCodeAt(i) === 10) line++
  }
  return line
}

/** Extracts each JSX opening tag matching `tagStartRe` up to its matching `>`, respecting braces/strings. */
function findJsxOpeningTags(source, tagStartRe) {
  const tags = []
  for (const match of source.matchAll(tagStartRe)) {
    const start = match.index
    let i = start + match[0].length
    let braceDepth = 0
    while (i < source.length) {
      const ch = source[i]
      if (ch === "'" || ch === '"' || ch === '`') {
        const q = ch
        i++
        while (i < source.length) {
          if (source[i] === '\\') i += 2
          else if (source[i] === q) {
            i++
            break
          } else i++
        }
        continue
      }
      if (ch === '{') braceDepth++
      else if (ch === '}') braceDepth = Math.max(0, braceDepth - 1)
      else if (ch === '>' && braceDepth === 0) {
        tags.push({ start, text: source.slice(start, i + 1) })
        break
      }
      i++
    }
  }
  return tags
}

const failures = []

for (const file of files) {
  const rel = relative(root, file).split(sep).join('/')
  if (rel.startsWith('sw/')) continue
  const isCss = rel.endsWith('.css')
  const raw = readFileSync(file, 'utf8')
  const clean = stripComments(raw, isCss)

  for (const m of clean.matchAll(/backdrop-filter\s*:\s*[^;}\n]*blur\(|backdropFilter\s*:\s*['"`][^'"`]*blur\(/gi)) {
    failures.push(`frontend/src/${rel}:${lineOf(clean, m.index)}: frosted-glass backdrop blur is banned by the design system. Use an opaque surface token instead.`)
  }

  if (isCss) continue

  for (const m of clean.matchAll(/\bc=['"]dimmed['"]/g)) {
    failures.push(`frontend/src/${rel}:${lineOf(clean, m.index)}: use c="var(--ink-3)" instead of c="dimmed".`)
  }

  if (!rel.startsWith('pages/reader/')) {
    for (const m of clean.matchAll(/\bcolor=['"]gray['"]/g)) {
      failures.push(`frontend/src/${rel}:${lineOf(clean, m.index)}: use color="var(--neutral)" instead of color="gray" outside the reader.`)
    }
  }

  for (const m of clean.matchAll(/document\.getAnimations\s*\(\s*\{[^}]*subtree\s*:\s*true/g)) {
    failures.push(`frontend/src/${rel}:${lineOf(clean, m.index)}: avoid document.getAnimations({ subtree: true }); scope animation checks to the transitioning element.`)
  }

  for (const tag of findJsxOpeningTags(clean, /<Icon[A-Z]\w*(?=[\s/>])/g)) {
    if (/\bsize=(?:\{\s*(?:14|15)\s*\}|['"](?:14|15)['"])/.test(tag.text)) {
      failures.push(`frontend/src/${rel}:${lineOf(clean, tag.start)}: off-grid Phosphor icon size (14 or 15). Use 16 for standard UI icons or 13 (bold) inside chips/badges.`)
    }
  }

  for (const tag of findJsxOpeningTags(clean, /<Modal(?=[\s/>])/g)) {
    if (tag.text.includes('MODAL_SIZE.xwide') && !/\bfullScreen\b/.test(tag.text)) {
      failures.push(`frontend/src/${rel}:${lineOf(clean, tag.start)}: MODAL_SIZE.xwide <Modal> must pass fullScreen (e.g. fullScreen={phone}) for narrow viewports.`)
    }
  }
}

if (failures.length > 0) {
  console.error('\nFrontend design/perf drift check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  process.exit(1)
}

console.log(`Design/perf drift check OK across ${files.length} source files.`)
