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

  const visit = (node) => {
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

if (failures.length > 0) {
  console.error('\nFrontend design/perf drift check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  process.exit(1)
}

console.log(`Design/perf drift check OK across ${files.length} source files.`)
