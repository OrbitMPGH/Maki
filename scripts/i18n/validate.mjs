#!/usr/bin/env node
// Structural acceptance gate for translation catalogues: valid ICU, matching placeholders
// (whole-message, per-plural-branch, and use-count), locale plural categories, style rules,
// and no clobbered non-fuzzy translations since HEAD.
// Usage: node scripts/i18n/validate.mjs [--locale sv] [--component client|server]

import { execFileSync } from 'node:child_process'
import { createRequire } from 'node:module'
import { join } from 'node:path'
import { COMPONENTS, ROOT, SOURCE_LOCALE, flagArg, locales, parseCatalogText, readCatalog, sourceTextFor } from './po.mjs'

const { parse: parseIcu } = createRequire(join(ROOT, 'frontend', 'package.json'))('@messageformat/parser')
const wantedLocale = flagArg('--locale')
const wantedComponent = flagArg('--component')

const problems = []
const report = (locale, component, key, message) => problems.push({ locale, component, key, message })

const isBranching = (t) => t === 'plural' || t === 'select' || t === 'selectordinal'

function walkIcu(ast, visit) {
  for (const token of ast) {
    visit(token)
    if (isBranching(token.type)) {
      for (const c of token.cases) walkIcu(c.tokens, visit)
    }
  }
}

function placeholders(ast) {
  const set = new Set()
  walkIcu(ast, (t) => {
    if (t.type === 'argument' || t.type === 'function' || isBranching(t.type)) set.add(t.arg)
  })
  return set
}

function pluralCases(ast) {
  const out = []
  walkIcu(ast, (t) => {
    if (t.type === 'plural' || t.type === 'selectordinal') out.push({ arg: t.arg, type: t.type, keys: t.cases.map((c) => c.key) })
  })
  return out
}

function pluralBranches(ast) {
  const out = []
  walkIcu(ast, (t) => {
    if (t.type === 'plural' || t.type === 'selectordinal') {
      for (const c of t.cases) out.push({ key: c.key, names: placeholders(c.tokens) })
    }
  })
  return out
}

function useCounts(ast) {
  const counts = new Map()
  walkIcu(ast, (t) => {
    if (t.type === 'argument' || t.type === 'function') counts.set(t.arg, (counts.get(t.arg) ?? 0) + 1)
  })
  return counts
}

function literalText(ast) {
  const out = []
  walkIcu(ast, (t) => { if (t.type === 'content') out.push(t.value) })
  return out.join(' ')
}

const requiredCategories = (locale, type) =>
  new Set(new Intl.PluralRules(locale, { type: type === 'selectordinal' ? 'ordinal' : 'cardinal' }).resolvedOptions().pluralCategories)

function clobberedEntries() {
  let changed = []
  try {
    changed = execFileSync('git', ['diff', '--name-only', 'HEAD', '--', 'locales'], { cwd: ROOT, encoding: 'utf8' })
      .split('\n').map((l) => l.trim()).filter(Boolean)
  } catch { return [] }

  const clobbered = []
  for (const file of changed) {
    const m = file.match(/locales\/([^/]+)\/(client|server)\.po$/)
    if (!m || m[1] === SOURCE_LOCALE) continue
    const [, locale, component] = m
    let before
    try { before = execFileSync('git', ['show', `HEAD:${file}`], { cwd: ROOT, encoding: 'utf8' }) } catch { continue }
    const after = readCatalog(locale, component)
    for (const [key, old] of parseCatalogText(before)) {
      if (!old.value || old.fuzzy) continue
      const now = after.get(key)
      if (!now) clobbered.push({ locale, component, key, what: 'deleted' })
      else if (now.value !== old.value) clobbered.push({ locale, component, key, what: 'overwritten' })
    }
  }
  return clobbered
}

const components = wantedComponent ? [wantedComponent] : COMPONENTS
const targets = (wantedLocale ? [wantedLocale] : locales()).filter((l) => l !== SOURCE_LOCALE)

for (const component of components) {
  const source = readCatalog(SOURCE_LOCALE, component)
  for (const locale of targets) {
    const catalog = readCatalog(locale, component)
    for (const key of catalog.keys()) if (!source.has(key)) report(locale, component, key, 'key is not in the English catalogue')
    for (const key of source.keys()) if (!catalog.has(key)) report(locale, component, key, 'key is missing (it may be empty, but it must be present)')

    for (const [key, entry] of catalog) {
      const translation = entry.value
      if (!translation.trim()) continue
      const english = sourceTextFor(key, entry, source, component)

      let sourceAst, targetAst
      try { sourceAst = parseIcu(english) } catch { report(locale, component, key, 'the ENGLISH source does not parse as ICU, fix that first'); continue }
      try { targetAst = parseIcu(translation) } catch (err) { report(locale, component, key, `does not parse as ICU: ${err.message}`); continue }

      const want = placeholders(sourceAst), got = placeholders(targetAst)
      const missing = [...want].filter((p) => !got.has(p))
      const invented = [...got].filter((p) => !want.has(p))
      if (missing.length || invented.length) {
        const bits = [missing.length && `dropped {${missing.join('}, {')}}`, invented.length && `invented {${invented.join('}, {')}}`].filter(Boolean)
        report(locale, component, key, `placeholders differ from English: ${bits.join('; ')}`)
      }

      // Placeholders present in every English plural branch must appear in every target branch.
      const sourceBranches = pluralBranches(sourceAst), targetBranches = pluralBranches(targetAst)
      if (sourceBranches.length && targetBranches.length) {
        const everywhere = sourceBranches.reduce((acc, b) => (acc === null ? new Set(b.names) : new Set([...acc].filter((p) => b.names.has(p)))), null)
        for (const b of targetBranches) {
          const lost = [...everywhere].filter((p) => !b.names.has(p))
          if (lost.length) {
            report(locale, component, key, `the ${b.key} form drops {${lost.join('}, {')}}, which the English uses in every form. The other forms still carry it, so the message as a whole looks complete.`)
          }
        }
      }

      // Under-used placeholder whose bare name appears as literal text (dropped braces).
      const targetUses = useCounts(targetAst), targetText = literalText(targetAst)
      for (const [name, count] of useCounts(sourceAst)) {
        const used = targetUses.get(name) ?? 0
        if (used < count && new RegExp(`(?<![A-Za-z0-9_])${name}(?![A-Za-z0-9_])`).test(targetText)) {
          report(locale, component, key, `{${name}} is used ${count} times in English but ${used} here, and the bare word "${name}" appears in the text. A placeholder has most likely lost its braces.`)
        }
      }

      for (const block of pluralCases(targetAst)) {
        const required = requiredCategories(locale, block.type)
        const supplied = new Set(block.keys.filter((k) => !String(k).startsWith('=')))
        const uncovered = [...required].filter((c) => !supplied.has(c))
        if (uncovered.length) {
          report(locale, component, key, `plural on {${block.arg}} is missing the ${uncovered.join(', ')} form${uncovered.length > 1 ? 's' : ''}, which ${locale} requires (needs ${[...required].join(', ')})`)
        }
        const unknown = [...supplied].filter((c) => !required.has(c) && c !== 'other')
        if (unknown.length) report(locale, component, key, `plural on {${block.arg}} has forms ${locale} does not use: ${unknown.join(', ')}`)
      }

      if (translation.includes('\u2014')) report(locale, component, key, 'contains an em dash, which the house style forbids')
      if (/```/.test(translation)) report(locale, component, key, 'contains a markdown code fence, which is model output leaking in')
      if (english.trim() === english && translation.trim() !== translation) report(locale, component, key, 'has leading or trailing whitespace the English does not')
    }
  }
}

for (const c of clobberedEntries()) {
  report(c.locale, c.component, c.key, `a reviewed (non-fuzzy) translation was ${c.what}. Only empty or fuzzy entries may be written.`)
}

if (!problems.length) {
  console.log(`Catalogues are structurally sound (${wantedLocale ?? 'all languages'}).`)
  process.exit(0)
}

const byLocale = new Map()
for (const p of problems) {
  const k = `${p.locale}/${p.component}`
  ;(byLocale.get(k) ?? byLocale.set(k, []).get(k)).push(p)
}
for (const [where, list] of [...byLocale].sort()) {
  console.error(`\n${where}.po`)
  for (const p of list) console.error(`  ${p.key}\n    ${p.message}`)
}
console.error(`\n${problems.length} problem${problems.length > 1 ? 's' : ''}.`)
process.exit(1)
