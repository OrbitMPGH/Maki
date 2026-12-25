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
    if (ts.isPropertyAssignment(node)) {
      checkScale(node, propNameText(node.name), node.initializer)
      checkWeight(node, propNameText(node.name), node.initializer)
    }
    if (ts.isJsxAttribute(node) && ts.isIdentifier(node.name)) {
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
}

if (failures.length > 0) {
  console.error('\nFrontend design/perf drift check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  process.exit(1)
}

console.log(`Design/perf drift check OK across ${files.length} source files.`)
