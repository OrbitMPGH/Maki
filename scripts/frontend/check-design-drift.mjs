#!/usr/bin/env node
/**
 * Guards against UI token, mobile modal, and main-thread performance drift in frontend/src/.
 *
 * Uses the TypeScript compiler API for .ts/.tsx files (accurate JSX attribute, regex, template
 * literal, and comment handling) and a CSS-only block-comment stripper for .css files.
 *
 * Enforces conventions already cleaned across the codebase:
 * - No frosted-glass backdrop-filter / backdropFilter blur (banned by the design system).
 * - No raw Mantine c="dimmed" (use c="var(--ink-3)" for consistent contrast across themes).
 * - No raw color="gray" outside pages/reader/ (use color="var(--neutral)" in app chrome).
 * - No off-grid Phosphor icon sizes 14 or 15 (use 16 for standard UI icons, 13 bold in chips/badges).
 * - Every MODAL_SIZE.xwide <Modal> / <Modal.Root> must pass fullScreen (not literally false).
 * - No raw font size or corner: both come from the scales at the top of theme.css (--type-*,
 *   --radius-*) or Mantine's (theme.ts). SCALE_EXCEPTIONS lists the few that stay, each with its reason.
 * - Three text weights, 400, 600 and 700. 800 (--fw-heavy) only on titles in the display face.
 * - No @keyframes outside the shared movements (the mv-* set in theme.css). KEYFRAME_EXCEPTIONS lists
 *   the few that stay, each with its reason.
 * - No time typed by hand in a transition, an animation or an .animate() call: "Faster animations"
 *   would leave it slow. CSS takes var(--dur-*), script pacedMs(DUR.*). TIME_EXCEPTIONS lists what stays.
 * - No document.getAnimations({ subtree: true }) (scans the whole document and stalls transitions).
 *
 * Usage: node scripts/frontend/check-design-drift.mjs [src-dir]
 */
import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { join, relative, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = join(fileURLToPath(new URL('.', import.meta.url)), '..', '..')
const SRC = process.argv[2] ?? join(ROOT, 'frontend', 'src')
const require = createRequire(join(ROOT, 'frontend', 'package.json'))
const ts = require('typescript')

function loadPhosphorIconNames() {
  const iconsFile = join(ROOT, 'frontend', 'src', 'lib', 'icons.tsx')
  const names = new Set()
  if (!existsSync(iconsFile)) return names
  const sf = ts.createSourceFile(iconsFile, readFileSync(iconsFile, 'utf8'), ts.ScriptTarget.Latest, false, ts.ScriptKind.TSX)
  for (const stmt of sf.statements) {
    if (!ts.isVariableStatement(stmt)) continue
    if (!stmt.modifiers?.some((m) => m.kind === ts.SyntaxKind.ExportKeyword)) continue
    for (const decl of stmt.declarationList.declarations) {
      if (ts.isIdentifier(decl.name) && /^Icon[A-Z]/.test(decl.name.text)) {
        names.add(decl.name.text)
      }
    }
  }
  return names
}

/** Strips CSS block comments while preserving quotes and newlines so line numbers stay accurate. */
function stripCssComments(source) {
  let out = ''
  let i = 0
  const n = source.length
  while (i < n) {
    const ch = source[i]
    if (ch === "'" || ch === '"') {
      const q = ch
      out += ch
      i++
      while (i < n) {
        const c = source[i]
        out += c
        i++
        if (c === '\\' && i < n) {
          out += source[i]
          i++
        } else if (c === q) {
          break
        }
      }
      continue
    }
    if (ch === '/' && source[i + 1] === '*') {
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

function lineOfOffset(source, index) {
  let line = 1
  for (let i = 0; i < index; i++) {
    if (source.charCodeAt(i) === 10) line++
  }
  return line
}

function lineOfNode(sf, node) {
  return sf.getLineAndCharacterOfPosition(node.getStart(sf)).line + 1
}

function propNameText(name) {
  if (ts.isIdentifier(name) || ts.isStringLiteral(name) || ts.isNoSubstitutionTemplateLiteral(name)) {
    return name.text
  }
  return null
}

function jsxTagName(tagName) {
  if (ts.isIdentifier(tagName)) return tagName.text
  if (ts.isPropertyAccessExpression(tagName)) {
    const left = jsxTagName(tagName.expression)
    return left ? `${left}.${tagName.name.text}` : null
  }
  return null
}

function isDocumentExpr(expr) {
  if (ts.isParenthesizedExpression(expr)) return isDocumentExpr(expr.expression)
  if (ts.isIdentifier(expr)) return expr.text === 'document'
  if (ts.isPropertyAccessExpression(expr) && expr.name.text === 'document') {
    return ts.isIdentifier(expr.expression) && (expr.expression.text === 'window' || expr.expression.text === 'globalThis')
  }
  return false
}

function exprHasString(node, predicate) {
  let found = false
  const visit = (n) => {
    if (found || !n) return
    if (ts.isStringLiteral(n) || ts.isNoSubstitutionTemplateLiteral(n)) {
      if (predicate(n.text)) found = true
      return
    }
    if (ts.isTemplateExpression(n)) {
      if (predicate(n.head.text)) {
        found = true
        return
      }
      for (const span of n.templateSpans) {
        if (predicate(span.literal.text)) {
          found = true
          return
        }
        visit(span.expression)
      }
      return
    }
    ts.forEachChild(n, visit)
  }
  visit(node)
  return found
}

function exprHasIconOffGridSize(node) {
  let found = false
  const visit = (n) => {
    if (found || !n) return
    if (ts.isNumericLiteral(n) && (n.text === '14' || n.text === '15')) {
      found = true
      return
    }
    if ((ts.isStringLiteral(n) || ts.isNoSubstitutionTemplateLiteral(n)) && (n.text === '14' || n.text === '15')) {
      found = true
      return
    }
    if (ts.isJsxElement(n) || ts.isJsxSelfClosingElement(n) || ts.isJsxFragment(n)) return
    ts.forEachChild(n, visit)
  }
  visit(node)
  return found
}

function exprReferencesXwide(node, xwideVars) {
  let found = false
  const visit = (n) => {
    if (found || !n) return
    if (
      ts.isPropertyAccessExpression(n) &&
      ts.isIdentifier(n.expression) &&
      n.expression.text === 'MODAL_SIZE' &&
      n.name.text === 'xwide'
    ) {
      found = true
      return
    }
    if (ts.isIdentifier(n) && xwideVars.has(n.text)) {
      found = true
      return
    }
    ts.forEachChild(n, visit)
  }
  visit(node)
  return found
}

function isLiterallyFalse(attr) {
  if (!attr.initializer) return false
  if (ts.isJsxExpression(attr.initializer) && attr.initializer.expression) {
    let expr = attr.initializer.expression
    while (ts.isParenthesizedExpression(expr)) expr = expr.expression
    return expr.kind === ts.SyntaxKind.FalseKeyword
  }
  return false
}

/**
 * Sizes and corners that may stay raw: [file, selector (.css) or property (.ts, .tsx), reason].
 * An entry nothing uses any more fails the check, so the list can only shrink by itself.
 */
const FITS_TITLE = 'a hero title is fitted to its own column, not to the page'
const IOS_ZOOM = 'iOS zooms into a field set below 16px, whatever the scale says'
const SCALE_EXCEPTIONS = [
  ['theme.css', 'html', 'the root size every rem in the scale is counted from'],
  ['theme.css', ":root :where(input:not([type='checkbox'], [type='radio'], [type='range']), textarea, select)", IOS_ZOOM],
  ['theme.css', ':root .mantine-Input-input', IOS_ZOOM],
  ['theme.css', '.page-size-select', IOS_ZOOM],
  ['theme.css', '.series-hero:not([data-compact]) .series-hero-title', FITS_TITLE],
  ['theme.css', '.series-hero[data-compact] .series-hero-title', FITS_TITLE],
  ['theme.css', ".discover-modal-root .series-hero[data-compact] .series-hero-title[data-length='medium']", FITS_TITLE],
  ['theme.css', ".discover-modal-root .series-hero[data-compact] .series-hero-title[data-length='long']", FITS_TITLE],
  ['theme.css', ".auth-frame[data-art='shapes'] .auth-brand-mark", 'the app icon keeps its shape at any size'],
  ['styles/home.css', '.continue-hero-title', FITS_TITLE],
  ['styles/home.css', '.continue-hero[data-empty] .continue-hero-title', FITS_TITLE],
  ['styles/taste.css', '.taste-headline', 'the owner kept it larger than a page title'],
  ['styles/reader.css', '.reader-card-title', 'the card grows with the screen, counted in --rc'],
  ['components/MetadataSiteIcon.tsx', 'fontSize', 'letters of a drawn icon, in viewBox units'],
  ['sourceIcons.ts', 'fontSize', 'initials that stand in for a favicon, a share of the tile'],
]
const usedExceptions = new Set()

function scaleException(rel, where) {
  const index = SCALE_EXCEPTIONS.findIndex(([file, key]) => file === rel && key === where)
  if (index >= 0) usedExceptions.add(index)
  return index >= 0
}

const SCALE_VAR = /var\(\s*--(?:(?:type|rewind-type|radius|mantine-(?:font-size|radius))-|mantine-h[1-6]-font-size\b)/

/** Splits on spaces and slashes outside brackets, or on another separator: `calc(a + b) 0` is two parts. */
function valueParts(value, separator = /[\s/]/) {
  const parts = []
  let depth = 0
  let part = ''
  for (const ch of value) {
    if (ch === '(') depth++
    if (ch === ')') depth--
    if (depth === 0 && separator.test(ch)) {
      if (part) parts.push(part)
      part = ''
    } else part += ch
  }
  if (part) parts.push(part)
  return parts
}

/**
 * A length typed by hand. Zero, 50% and 100%, keywords, var() and maths on a scale value are fine. The
 * fallback of a var() counts, and so does a plain length beside a scale value in min(), max() or clamp().
 */
function isRawLength(value) {
  return valueParts(value.replace(/!important/, '')).some((part) => {
    const [, call, inner] = part.match(/^(calc|min|max|clamp|var)\((.*)\)$/s) ?? []
    if (call === 'calc') return !SCALE_VAR.test(inner)
    if (call === 'var') return valueParts(inner, /,/).slice(1).some(isRawLength)
    if (call) return !SCALE_VAR.test(inner) || valueParts(inner, /,/).some((side) => !/var\(/.test(side) && isRawLength(side.trim()))
    return /^[\d.]/.test(part) && !/^(?:0(?:[a-z]+|%)?|50%|100%)$/.test(part)
  })
}

const SIZE_HINT =
  'Pick a step of the type scale by what the text is, var(--type-*), listed at the top of theme.css. Nothing readable goes under --type-badge.'
const CORNER_HINT =
  'Pick a step of the radius scale by what the box is, var(--radius-*), listed at the top of theme.css (--mantine-radius-xs for small plates).'

function checkCssScales(rel, clean) {
  const rules = /([^{};]*)\{|(?<![\w-])(font-size|font|(?:border-(?:[a-z]+-)*radius)|--[\w-]*(?:radius|font-size)[\w-]*|--(?:type|rewind-type)-[\w-]+)\s*:\s*([^;{}]+)/g
  let selector = ''
  for (const m of clean.matchAll(rules)) {
    if (m[1] !== undefined) {
      selector = m[1].trim().replace(/\s+/g, ' ')
      continue
    }
    const [prop, value] = [m[2], m[3].trim()]
    // The scales themselves, and Rewind's own tier for its full-screen slides.
    if (rel === 'theme.css' && selector === ':root' && /^--(?:type|radius)-/.test(prop)) continue
    if (prop.startsWith('--rewind-type-')) continue
    if (prop === 'font' ? !/(?<![\w.-])[\d.]+(?:px|rem|em)\b/.test(value.replace(/var\([^)]*\)/g, '')) : !isRawLength(value)) continue
    if (scaleException(rel, selector)) continue
    const corner = prop.includes('radius')
    failures.push(
      `frontend/src/${rel}:${lineOfOffset(clean, m.index)}: raw ${corner ? 'corner' : 'font size'} "${prop}: ${value}". ${corner ? CORNER_HINT : SIZE_HINT}`,
    )
  }
}

const WEIGHT_HINT = 'Text is 400, names and buttons 600, titles 700 (--fw-regular, --fw-semibold, --fw-bold).'
/** Heavy titles whose display face is set in another rule: [file, selector]. */
const HEAVY_TITLES = [
  ['theme.css', '.series-hero-title, .page-header .mantine-Title-root'],
  ['styles/discover-weekly.css', '.weekly-title'],
  ['styles/home.css', '.continue-hero-title'],
]
const isTextWeight = (value) => /^(?:400|600|700|normal|bold|inherit|var\(--fw-(?:regular|semibold|bold)\))$/.test(value)
/** The weight in a `font` shorthand, which stands before the size. */
const shorthandWeight = (value) =>
  valueParts(value).find((part) => /^(?:[1-9]\d{0,3}|bold|bolder|lighter|var\(--fw-[\w-]+\)|calc\(.*--fw-.*\))$/.test(part))

function checkCssWeights(rel, clean) {
  for (const m of clean.matchAll(/([^{};]*)\{([^{}]*)\}/g)) {
    const selector = m[1].trim().replace(/\s+/g, ' ')
    if (selector === '@font-face') continue
    for (const d of m[2].matchAll(/(?<![\w-])(font-weight|font)\s*:\s*([^;]+)/g)) {
      const written = d[2].replace(/!important/, '').trim()
      const value = d[1] === 'font' ? shorthandWeight(written) : written
      if (value === undefined) continue
      const at = `frontend/src/${rel}:${lineOfOffset(clean, m.index + m[1].length + 1 + d.index)}`
      if (value === 'var(--fw-heavy)') {
        if (/var\(--font-display\)/.test(m[2]) || HEAVY_TITLES.some(([file, key]) => file === rel && key === selector)) continue
        failures.push(`${at}: --fw-heavy is for large titles in the display face. ${WEIGHT_HINT}`)
      } else if (!isTextWeight(value)) {
        failures.push(`${at}: weight ${value} is not on the scale. ${WEIGHT_HINT}`)
      }
    }
  }
}

const TS_SCALE_PROP = /^(?:fz|fontSize|radius|border(?:Top|Bottom|Start|End)?(?:Left|Right|Start|End)?Radius)$/

/** The raw length an expression can end up as, or null. `a ? 4 : x` answers 4; a plain variable passes. */
function rawLengthIn(expr) {
  if (ts.isParenthesizedExpression(expr) || ts.isAsExpression(expr) || ts.isSatisfiesExpression(expr)) return rawLengthIn(expr.expression)
  if (ts.isJsxExpression(expr)) return expr.expression ? rawLengthIn(expr.expression) : null
  if (ts.isConditionalExpression(expr)) return rawLengthIn(expr.whenTrue) ?? rawLengthIn(expr.whenFalse)
  if (ts.isNumericLiteral(expr)) return Number(expr.text) === 0 ? null : expr.text
  if (ts.isStringLiteral(expr) || ts.isNoSubstitutionTemplateLiteral(expr)) return isRawLength(expr.text) ? expr.text : null
  if (ts.isTemplateExpression(expr)) {
    const text = expr.head.text + expr.templateSpans.map((s) => `1${s.literal.text}`).join('')
    return isRawLength(text) ? expr.getText() : null
  }
  if (ts.isBinaryExpression(expr)) {
    const op = expr.operatorToken.kind
    if (op === ts.SyntaxKind.QuestionQuestionToken || op === ts.SyntaxKind.BarBarToken) return rawLengthIn(expr.left) ?? rawLengthIn(expr.right)
    if (op === ts.SyntaxKind.AmpersandAmpersandToken) return rawLengthIn(expr.right)
    return expr.getText()
  }
  // Math.round(size * 0.38) and the like: a size worked out by hand.
  if (ts.isCallExpression(expr) && /^Math\./.test(expr.expression.getText())) return expr.getText()
  return null
}

/** The movements (theme.css, "Movements"). `mv-fade-again` is mv-fade under the name that restarts it. */
const MOVEMENTS = new Set(['mv-fade', 'mv-fade-again', 'mv-fade-out', 'mv-rise', 'mv-open', 'mv-step', 'mv-pop', 'mv-tint'])

/**
 * Keyframes that are not one of the movements: [name, reason]. An entry nothing uses any more fails.
 */
const WAITS = 'loops while something is waiting or running'
const KEYFRAME_EXCEPTIONS = [
  ['pending-dots', WAITS],
  ['progress-stripes', WAITS],
  ['progress-indeterminate', WAITS],
  ['progress-indeterminate-rtl', WAITS],
  ['status-dot-pulse', WAITS],
  ['preview-chapter-sweep', WAITS],
  ['catalogue-search-slide', WAITS],
  ['reader-page-pulse', WAITS],
  ['reader-page-pulse-light', WAITS],
  ['reader-scrub-upscaling', WAITS],
  ['reader-enhance-sweep', WAITS],
  ['reader-enhance-line-sweep', WAITS],
  ['reader-enhance-spin', WAITS],
  ['shortcut-recording', 'loops while a key press is awaited'],
  ['busy-fade', 'shows a wait only once it has lasted a moment'],
  ['reflow-back-card', 'a Tint drawn as a ring, because a card has a surface of its own'],
  ['reflow-back-pinned', "a Tint for the library table's pinned title cell, which paints its own ground"],
  ['rating-quick-open', 'Grow between the pill and the buttons, each measured in place'],
  ['rating-quick-close', 'Grow between the pill and the buttons, each measured in place'],
  ['settings-flash', 'a Tint drawn as a ring, because a card has a surface of its own'],
  ['hero-tint-in', "eases a registered number the band's colours are mixed with"],
  ['sdn-land', 'one scene played once, when a source finds a series'],
  ['sdn-sweep', 'one scene played once, when a source finds a series'],
  ['rewind-progress-fill', "Rewind's own clock: how long a slide stays"],
]
/**
 * Times that may stay raw: [file, selector (.css) or 'script' (.ts, .tsx), reason].
 */
const TIME_EXCEPTIONS = [
  ['theme.css', '.delayed-fallback', 'a wait before a loading state shows, not a movement'],
  ['theme.css', '.layout-frame.is-dropping', 'the layout editor sets --drop from how far the card falls'],
  ['components/layout/LayoutEditSurface.tsx', 'script', 'the layout editor times a move by its distance'],
  ['components/series/RatingPill.tsx', 'script', 'the hover delay made visible, as long as the delay is'],
  ['pages/rewind/RewindIntro.tsx', 'script', 'the art drifts for as long as its slide stays'],
]
const usedKeyframes = new Set()
const usedTimes = new Set()

const TIME_HINT =
  'Use a --dur-* token (script: pacedMs(DUR.*) from lib/motion.ts), or calc() on one, so "Faster animations" reaches it.'

const rawTimeIn = (value) =>
  [...value.matchAll(/(?<![\w.#-])(\d*\.?\d+)(ms|s)\b/g)].find(([text, n]) => Number(n) !== 0 && text !== '1ms' && text !== '0.001ms')?.[0]

function timeException(rel, where) {
  const index = TIME_EXCEPTIONS.findIndex(([file, key]) => file === rel && key === where)
  if (index >= 0) usedTimes.add(index)
  return index >= 0
}

function checkCssMotion(rel, clean) {
  for (const m of clean.matchAll(/@(?:-webkit-)?keyframes\s+([\w-]+)/g)) {
    const name = m[1]
    if (MOVEMENTS.has(name) && rel === 'theme.css') continue
    const exception = KEYFRAME_EXCEPTIONS.findIndex(([key]) => key === name)
    if (exception >= 0) {
      usedKeyframes.add(exception)
      continue
    }
    failures.push(
      `frontend/src/${rel}:${lineOfOffset(clean, m.index)}: new @keyframes ${name}. Point the rule at the shared movement for this event (mv-* in theme.css), or add it to KEYFRAME_EXCEPTIONS with a reason.`,
    )
  }
  const rules = /([^{};]*)\{|(?<![\w-])((?:transition|animation)(?:-duration|-delay)?|--[\w-]+)\s*:\s*([^;{}]+)/g
  let selector = ''
  for (const m of clean.matchAll(rules)) {
    if (m[1] !== undefined) {
      selector = m[1].trim().replace(/\s+/g, ' ')
      continue
    }
    const [prop, value] = [m[2], m[3].trim()]
    if (rel === 'theme.css' && prop.startsWith('--dur-')) continue
    const time = rawTimeIn(value)
    if (!time || timeException(rel, selector)) continue
    failures.push(`frontend/src/${rel}:${lineOfOffset(clean, m.index)}: raw time ${time} in "${prop}". ${TIME_HINT}`)
  }
}

/** Whether a time already runs at the reader's pace, through same-file constants. */
function isPaced(expr, consts, depth = 0) {
  if (!expr || depth > 6) return false
  if (ts.isIdentifier(expr)) return (consts.get(expr.text) ?? []).some((value) => isPaced(value, consts, depth + 1))
  if (ts.isCallExpression(expr) && /^paced(?:Ms)?$/.test(expr.expression.getText())) return true
  let paced = false
  ts.forEachChild(expr, (child) => {
    paced ||= isPaced(child, consts, depth + 1)
  })
  return paced
}

/** The raw time an expression can end up as, or null. Same-file constants are followed; a parameter passes. */
function rawTimeOf(expr, consts, depth = 0) {
  if (!expr || depth > 6) return null
  const follow = (n) => rawTimeOf(n, consts, depth + 1)
  if (ts.isParenthesizedExpression(expr) || ts.isAsExpression(expr) || ts.isSatisfiesExpression(expr)) return follow(expr.expression)
  if (ts.isNumericLiteral(expr)) return Number(expr.text) === 0 ? null : expr.text
  if (ts.isIdentifier(expr)) return (consts.get(expr.text) ?? []).map(follow).find(Boolean) ?? null
  if (ts.isConditionalExpression(expr)) return follow(expr.whenTrue) ?? follow(expr.whenFalse)
  if (ts.isCallExpression(expr)) {
    const name = expr.expression.getText()
    if (name === 'pacedMs' || name === 'paced') return ts.isNumericLiteral(expr.arguments[0]) ? follow(expr.arguments[0]) : null
    return /^Math\./.test(name) ? (expr.arguments.map(follow).find(Boolean) ?? null) : null
  }
  if (ts.isBinaryExpression(expr)) {
    if (isPaced(expr, consts)) return null
    const sides = [follow(expr.left), follow(expr.right)]
    return sides.some(Boolean) ? expr.getText() : null
  }
  return null
}

const phosphorIcons = loadPhosphorIconNames()

const files = []
const walk = (dir) => {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name)
    const rel = relative(SRC, full).split(sep).join('/')
    if (entry.isDirectory()) {
      if (rel === 'sw') continue
      walk(full)
    } else if (/\.(ts|tsx|css)$/.test(entry.name) && !/\.stories\./.test(entry.name)) {
      files.push({ full, rel })
    }
  }
}
walk(SRC)

const failures = []

for (const { full, rel } of files) {
  const raw = readFileSync(full, 'utf8')

  if (rel.endsWith('.css')) {
    const clean = stripCssComments(raw)
    for (const m of clean.matchAll(/\b(?:-webkit-)?backdrop-filter\s*:\s*[^;{}]*\bblur\s*\(/gi)) {
      failures.push(
        `frontend/src/${rel}:${lineOfOffset(clean, m.index)}: frosted-glass backdrop blur is banned by the design system. Use an opaque surface token instead.`,
      )
    }
    checkCssScales(rel, clean)
    checkCssWeights(rel, clean)
    checkCssMotion(rel, clean)
    continue
  }

  const sf = ts.createSourceFile(
    full,
    raw,
    ts.ScriptTarget.Latest,
    true,
    rel.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS,
  )

  const xwideVars = new Set()
  const collectXwideVars = (node) => {
    if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.initializer) {
      if (exprReferencesXwide(node.initializer, xwideVars)) xwideVars.add(node.name.text)
    }
    ts.forEachChild(node, collectXwideVars)
  }
  collectXwideVars(sf)

  const consts = new Map()
  const collectConsts = (node) => {
    if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.initializer) {
      consts.set(node.name.text, [...(consts.get(node.name.text) ?? []), node.initializer])
    }
    ts.forEachChild(node, collectConsts)
  }
  collectConsts(sf)

  const rawTime = (node, where, time) => {
    if (time === null || time === undefined || timeException(rel, 'script')) return
    failures.push(`frontend/src/${rel}:${lineOfNode(sf, node)}: raw time ${time} in ${where}. ${TIME_HINT}`)
  }
  /** `duration`, `delay` and `endDelay` in an options object, written in place or in a const of this file. */
  const checkTiming = (options, where) => {
    let target = options
    if (target && ts.isIdentifier(target)) target = consts.get(target.text)?.[0]
    while (target && (ts.isParenthesizedExpression(target) || ts.isAsExpression(target))) target = target.expression
    if (!target) return
    if (!ts.isObjectLiteralExpression(target)) return rawTime(target, where, rawTimeOf(target, consts))
    for (const prop of target.properties) {
      if (!prop.name || !/^(?:duration|delay|endDelay|exitDuration)$/.test(propNameText(prop.name) ?? '')) continue
      const value = ts.isShorthandPropertyAssignment(prop) ? prop.name : prop.initializer
      rawTime(prop, where, rawTimeOf(value, consts))
    }
  }
  const checkMotionValue = (node, name, value) => {
    if (!value || !/^(?:transition|animation)(?:Duration|Delay)?$/.test(name ?? '')) return
    exprHasString(value, (text) => {
      rawTime(node, name, rawTimeIn(text))
      return false
    })
    const expr = ts.isJsxExpression(value) ? value.expression : value
    if (/(?:Duration|Delay)$/.test(name) && expr && ts.isNumericLiteral(expr)) rawTime(node, name, rawTimeOf(expr, consts))
  }

  const inReader = rel.startsWith('pages/reader/')

  const checkScale = (node, name, value) => {
    // theme.ts is where Mantine's own scale is written down.
    if (rel === 'theme.ts' || !name || !value || !TS_SCALE_PROP.test(name)) return
    const rawLength = rawLengthIn(value)
    if (rawLength === null || scaleException(rel, name)) return
    const corner = /radius$/i.test(name)
    failures.push(
      `frontend/src/${rel}:${lineOfNode(sf, node)}: raw ${corner ? 'corner' : 'font size'} ${name} ${rawLength}. ${corner ? CORNER_HINT : SIZE_HINT}`,
    )
  }

  const checkWeight = (node, name, value) => {
    if (rel === 'theme.ts' || !value || (name !== 'fw' && name !== 'fontWeight')) return
    const weigh = (n) => {
      if ((ts.isNumericLiteral(n) || ts.isStringLiteral(n)) && !isTextWeight(n.text)) {
        failures.push(`frontend/src/${rel}:${lineOfNode(sf, n)}: weight ${name} ${n.text} is not on the scale. ${WEIGHT_HINT}`)
      }
      if (ts.isConditionalExpression(n)) [n.whenTrue, n.whenFalse].forEach(weigh)
      else if (ts.isJsxExpression(n) && n.expression) weigh(n.expression)
    }
    weigh(value)
  }

  const visit = (node) => {
    if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression) && node.expression.name.text === 'animate') {
      checkTiming(node.arguments[1], '.animate()')
    }
    if (ts.isPropertyAssignment(node)) {
      checkMotionValue(node, propNameText(node.name), node.initializer)
      checkScale(node, propNameText(node.name), node.initializer)
      checkWeight(node, propNameText(node.name), node.initializer)
    }
    if (ts.isJsxAttribute(node) && ts.isIdentifier(node.name)) {
      if (node.name.text === 'transitionProps' && node.initializer && ts.isJsxExpression(node.initializer)) {
        checkTiming(node.initializer.expression, 'transitionProps')
      }
      checkMotionValue(node, node.name.text, node.initializer)
      checkScale(node, node.name.text, node.initializer)
      checkWeight(node, node.name.text, node.initializer)
    }
    if (
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.EqualsToken &&
      ts.isPropertyAccessExpression(node.left)
    ) {
      checkScale(node, node.left.name.text, node.right)
    }

    if (ts.isPropertyAssignment(node)) {
      const name = propNameText(node.name)
      if ((name === 'backdropFilter' || name === 'WebkitBackdropFilter') && exprHasString(node.initializer, (s) => /\bblur\s*\(/i.test(s))) {
        failures.push(
          `frontend/src/${rel}:${lineOfNode(sf, node)}: frosted-glass backdrop blur is banned by the design system. Use an opaque surface token instead.`,
        )
      }
    }

    if (
      ts.isCallExpression(node) &&
      ts.isPropertyAccessExpression(node.expression) &&
      node.expression.name.text === 'getAnimations' &&
      isDocumentExpr(node.expression.expression)
    ) {
      for (const arg of node.arguments) {
        if (!ts.isObjectLiteralExpression(arg)) continue
        for (const prop of arg.properties) {
          if (!ts.isPropertyAssignment(prop)) continue
          let init = prop.initializer
          while (ts.isParenthesizedExpression(init)) init = init.expression
          if (propNameText(prop.name) === 'subtree' && init.kind === ts.SyntaxKind.TrueKeyword) {
            failures.push(
              `frontend/src/${rel}:${lineOfNode(sf, node)}: avoid document.getAnimations({ subtree: true }); scope animation checks to the transitioning element.`,
            )
          }
        }
      }
    }

    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const tag = jsxTagName(node.tagName)
      const ownAttrs = new Map()
      for (const prop of node.attributes.properties) {
        if (ts.isJsxAttribute(prop) && ts.isIdentifier(prop.name)) {
          ownAttrs.set(prop.name.text, prop)
        }
      }

      const cAttr = ownAttrs.get('c')
      if (cAttr?.initializer && exprHasString(cAttr.initializer, (s) => s === 'dimmed')) {
        failures.push(`frontend/src/${rel}:${lineOfNode(sf, cAttr)}: use c="var(--ink-3)" instead of c="dimmed".`)
      }

      if (!inReader) {
        const colorAttr = ownAttrs.get('color')
        if (colorAttr?.initializer && exprHasString(colorAttr.initializer, (s) => s === 'gray')) {
          failures.push(
            `frontend/src/${rel}:${lineOfNode(sf, colorAttr)}: use color="var(--neutral)" instead of color="gray" outside the reader.`,
          )
        }
      }

      if (tag && phosphorIcons.has(tag)) {
        const sizeAttr = ownAttrs.get('size')
        if (sizeAttr?.initializer && exprHasIconOffGridSize(sizeAttr.initializer)) {
          failures.push(
            `frontend/src/${rel}:${lineOfNode(sf, sizeAttr)}: off-grid Phosphor icon size (14 or 15). Use 16 for standard UI icons or 13 (bold) inside chips/badges.`,
          )
        }
      }

      if (tag === 'Modal' || tag === 'Modal.Root') {
        const sizeAttr = ownAttrs.get('size')
        if (sizeAttr?.initializer && exprReferencesXwide(sizeAttr.initializer, xwideVars)) {
          const fsAttr = ownAttrs.get('fullScreen')
          if (!fsAttr || isLiterallyFalse(fsAttr)) {
            failures.push(
              `frontend/src/${rel}:${lineOfNode(sf, node)}: MODAL_SIZE.xwide <${tag}> must pass fullScreen (e.g. fullScreen={phone}) for narrow viewports.`,
            )
          }
        }
      }
    }

    ts.forEachChild(node, visit)
  }

  visit(sf)
}

// Only the app's own tree has them all; another folder passed in is a test of the rules.
if (!process.argv[2]) {
  SCALE_EXCEPTIONS.forEach(([file, key], i) => {
    if (!usedExceptions.has(i)) failures.push(`check-design-drift.mjs: the exception for ${file} "${key}" is no longer needed. Remove it.`)
  })
  KEYFRAME_EXCEPTIONS.forEach(([name], i) => {
    if (!usedKeyframes.has(i)) failures.push(`check-design-drift.mjs: the exception for @keyframes ${name} is no longer needed. Remove it.`)
  })
  TIME_EXCEPTIONS.forEach(([file, key], i) => {
    if (!usedTimes.has(i)) failures.push(`check-design-drift.mjs: the time exception for ${file} "${key}" is no longer needed. Remove it.`)
  })
}

if (failures.length > 0) {
  console.error('\nFrontend design/perf drift check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  process.exit(1)
}

console.log(`Design/perf drift check OK across ${files.length} source files.`)
