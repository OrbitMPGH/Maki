#!/usr/bin/env node
// Guards against UI token, mobile modal, and main-thread performance drift in frontend/src/.
// Usage: node scripts/frontend/check-design-drift.mjs [src-dir]

import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { join, relative, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const ROOT = join(fileURLToPath(new URL('.', import.meta.url)), '..', '..')
const SRC = process.argv[2] ?? join(ROOT, 'frontend', 'src')
const ts = createRequire(join(ROOT, 'frontend', 'package.json'))('typescript')

function loadPhosphorIconNames() {
  const iconsFile = join(ROOT, 'frontend', 'src', 'lib', 'icons.tsx')
  const names = new Set()
  if (!existsSync(iconsFile)) return names
  const sf = ts.createSourceFile(iconsFile, readFileSync(iconsFile, 'utf8'), ts.ScriptTarget.Latest, false, ts.ScriptKind.TSX)
  for (const stmt of sf.statements) {
    if (!ts.isVariableStatement(stmt) || !stmt.modifiers?.some((m) => m.kind === ts.SyntaxKind.ExportKeyword)) continue
    for (const decl of stmt.declarationList.declarations) {
      if (ts.isIdentifier(decl.name) && /^Icon[A-Z]/.test(decl.name.text)) names.add(decl.name.text)
    }
  }
  return names
}

/** Strips CSS block comments while preserving quotes and newlines so line numbers stay accurate. */
const stripCssComments = (source) =>
  source.replace(/'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|\/\*[\s\S]*?\*\//g, (m) =>
    m.startsWith('/*') ? m.replace(/[^\n]/g, ' ') : m,
  )

const lineOfOffset = (src, idx) => src.slice(0, idx).split('\n').length
const lineOfNode = (sf, node) => sf.getLineAndCharacterOfPosition(node.getStart(sf)).line + 1
const unwrapParens = (expr) => { while (ts.isParenthesizedExpression(expr)) expr = expr.expression; return expr }
const propNameText = (n) => (ts.isIdentifier(n) || ts.isStringLiteral(n) || ts.isNoSubstitutionTemplateLiteral(n)) ? n.text : null
const jsxTagName = (n) => ts.isIdentifier(n) ? n.text : ts.isPropertyAccessExpression(n) ? `${jsxTagName(n.expression)}.${n.name.text}` : null

function isDocumentExpr(expr) {
  expr = unwrapParens(expr)
  if (ts.isIdentifier(expr)) return expr.text === 'document'
  return ts.isPropertyAccessExpression(expr) && expr.name.text === 'document' &&
    ts.isIdentifier(expr.expression) && (expr.expression.text === 'window' || expr.expression.text === 'globalThis')
}

function astSome(node, match, skip) {
  let found = false
  const visit = (n) => {
    if (found || !n || skip?.(n)) return
    if (match(n)) { found = true; return }
    ts.forEachChild(n, visit)
  }
  visit(node)
  return found
}

const exprHasString = (node, pred) => astSome(node, (n) =>
  ((ts.isStringLiteral(n) || ts.isNoSubstitutionTemplateLiteral(n)) && pred(n.text)) ||
  (ts.isTemplateExpression(n) && (pred(n.head.text) || n.templateSpans.some((s) => pred(s.literal.text)))),
)
const exprHasIconOffGridSize = (node) => astSome(
  node,
  (n) => (ts.isNumericLiteral(n) || ts.isStringLiteral(n) || ts.isNoSubstitutionTemplateLiteral(n)) && (n.text === '14' || n.text === '15'),
  (n) => ts.isJsxElement(n) || ts.isJsxSelfClosingElement(n) || ts.isJsxFragment(n),
)
const exprReferencesXwide = (node, xwideVars) => astSome(node, (n) =>
  (ts.isPropertyAccessExpression(n) && ts.isIdentifier(n.expression) && n.expression.text === 'MODAL_SIZE' && n.name.text === 'xwide') ||
  (ts.isIdentifier(n) && xwideVars.has(n.text)),
)
const isLiterallyFalse = (attr) =>
  Boolean(attr.initializer && ts.isJsxExpression(attr.initializer) && attr.initializer.expression && unwrapParens(attr.initializer.expression).kind === ts.SyntaxKind.FalseKeyword)

const phosphorIcons = loadPhosphorIconNames()
const files = []
const walk = (dir) => {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name)
    const rel = relative(SRC, full).split(sep).join('/')
    if (entry.isDirectory()) { if (rel !== 'sw') walk(full) }
    else if (/\.(ts|tsx|css)$/.test(entry.name) && !/\.stories\./.test(entry.name)) files.push({ full, rel })
  }
}
walk(SRC)

const failures = []
for (const { full, rel } of files) {
  const raw = readFileSync(full, 'utf8')
  if (rel.endsWith('.css')) {
    const clean = stripCssComments(raw)
    for (const m of clean.matchAll(/\b(?:-webkit-)?backdrop-filter\s*:\s*[^;{}]*\bblur\s*\(/gi)) {
      failures.push(`frontend/src/${rel}:${lineOfOffset(clean, m.index)}: frosted-glass backdrop blur is banned by the design system. Use an opaque surface token instead.`)
    }
    continue
  }

  const sf = ts.createSourceFile(full, raw, ts.ScriptTarget.Latest, true, rel.endsWith('.tsx') ? ts.ScriptKind.TSX : ts.ScriptKind.TS)
  const xwideVars = new Set()
  const collectXwide = (n) => {
    if (ts.isVariableDeclaration(n) && ts.isIdentifier(n.name) && n.initializer && exprReferencesXwide(n.initializer, xwideVars)) xwideVars.add(n.name.text)
    ts.forEachChild(n, collectXwide)
  }
  collectXwide(sf)

  const inReader = rel.startsWith('pages/reader/')
  const visit = (node) => {
    if (ts.isPropertyAssignment(node)) {
      const name = propNameText(node.name)
      if ((name === 'backdropFilter' || name === 'WebkitBackdropFilter') && exprHasString(node.initializer, (s) => /\bblur\s*\(/i.test(s))) {
        failures.push(`frontend/src/${rel}:${lineOfNode(sf, node)}: frosted-glass backdrop blur is banned by the design system. Use an opaque surface token instead.`)
      }
    }

    if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression) && node.expression.name.text === 'getAnimations' && isDocumentExpr(node.expression.expression)) {
      for (const arg of node.arguments) {
        if (!ts.isObjectLiteralExpression(arg)) continue
        for (const prop of arg.properties) {
          if (ts.isPropertyAssignment(prop) && propNameText(prop.name) === 'subtree' && unwrapParens(prop.initializer).kind === ts.SyntaxKind.TrueKeyword) {
            failures.push(`frontend/src/${rel}:${lineOfNode(sf, node)}: avoid document.getAnimations({ subtree: true }); scope animation checks to the transitioning element.`)
          }
        }
      }
    }

    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const tag = jsxTagName(node.tagName)
      const attrs = new Map(node.attributes.properties.filter((p) => ts.isJsxAttribute(p) && ts.isIdentifier(p.name)).map((p) => [p.name.text, p]))

      const cAttr = attrs.get('c')
      if (cAttr?.initializer && exprHasString(cAttr.initializer, (s) => s === 'dimmed')) {
        failures.push(`frontend/src/${rel}:${lineOfNode(sf, cAttr)}: use c="var(--ink-3)" instead of c="dimmed".`)
      }
      if (!inReader) {
        const colorAttr = attrs.get('color')
        if (colorAttr?.initializer && exprHasString(colorAttr.initializer, (s) => s === 'gray')) {
          failures.push(`frontend/src/${rel}:${lineOfNode(sf, colorAttr)}: use color="var(--neutral)" instead of color="gray" outside the reader.`)
        }
      }
      if (tag && phosphorIcons.has(tag)) {
        const sizeAttr = attrs.get('size')
        if (sizeAttr?.initializer && exprHasIconOffGridSize(sizeAttr.initializer)) {
          failures.push(`frontend/src/${rel}:${lineOfNode(sf, sizeAttr)}: off-grid Phosphor icon size (14 or 15). Use 16 for standard UI icons or 13 (bold) inside chips/badges.`)
        }
      }
      if (tag === 'Modal' || tag === 'Modal.Root') {
        const sizeAttr = attrs.get('size'), fsAttr = attrs.get('fullScreen')
        if (sizeAttr?.initializer && exprReferencesXwide(sizeAttr.initializer, xwideVars) && (!fsAttr || isLiterallyFalse(fsAttr))) {
          failures.push(`frontend/src/${rel}:${lineOfNode(sf, node)}: MODAL_SIZE.xwide <${tag}> must pass fullScreen (e.g. fullScreen={phone}) for narrow viewports.`)
        }
      }
    }
    ts.forEachChild(node, visit)
  }
  visit(sf)
}

if (failures.length) {
  console.error('\nFrontend design/perf drift check failed:\n')
  for (const msg of failures) console.error(`  - ${msg}`)
  process.exit(1)
}
console.log(`Design/perf drift check OK across ${files.length} source files.`)
