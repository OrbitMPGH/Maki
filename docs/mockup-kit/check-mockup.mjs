// Checks a mockup against the mechanical parts of docs/mockup-baseline.md's checklist.
// node docs/mockup-kit/check-mockup.mjs <mockup.html> [more.html ...]
// Exit code 1 when anything is flagged.
import fs from 'node:fs'
import path from 'node:path'

const files = process.argv.slice(2)
if (files.length === 0) {
  console.error('Usage: node docs/mockup-kit/check-mockup.mjs <mockup.html> [...]')
  process.exit(1)
}
let failed = false
for (const file of files) {
  const html = fs.readFileSync(file, 'utf8')
  const bundled = html.includes('Maki mockup stylesheet')
  const problems = []
  // The mockup's own CSS: <style> blocks and style="" attributes, minus a bundled kit stylesheet.
  const own = [...html.matchAll(/<style\b[^>]*>([\s\S]*?)<\/style>/g)]
    .map((m) => m[1])
    .filter((css) => !css.includes('Maki mockup stylesheet'))
    .concat([...html.matchAll(/\sstyle="([^"]*)"/g)].map((m) => m[1]))
    .join('\n')
    .replace(/url\([^)]*\)/g, '')
  const hex = [...new Set(own.match(/#[0-9a-fA-F]{3,8}\b/g) ?? [])]
  if (hex.length) problems.push(`${hex.length} hex colour(s) in the mockup's own CSS (${hex.slice(0, 6).join(', ')}${hex.length > 6 ? ', ...' : ''}): use tokens`)
  const tokens = [...new Set(own.match(/--(?:surface|ink|brand|border|ok|warn|danger|info|app-bg)[\w-]*\s*:/g) ?? [])]
  if (tokens.length) problems.push(`redefines kit tokens (${tokens.slice(0, 6).join(' ')}): read them through var() instead`)
  if (/fonts\.googleapis|fonts\.gstatic/.test(html)) problems.push('links Google Fonts: the kit loads the real fonts')
  if (!bundled && !/maki-mockup\.css"[^>]*data-kit/.test(html)) problems.push('no kit stylesheet link (start from new-mockup.mjs)')
  if (/theme\.css/.test(html.replace(/<style\b[\s\S]*?<\/style>/g, ''))) problems.push('links theme.css directly: link the kit instead')
  const dir = path.dirname(file)
  const pngs = fs.readdirSync(dir).filter((f) => f.endsWith('.png'))
  const stem = path.basename(file, '.html')
  if (!bundled && !pngs.some((p) => p.startsWith(stem))) problems.push(`no ${stem}*.png beside it: render it and look at it`)
  if (problems.length) {
    failed = true
    console.log(`${file}\n${problems.map((p) => `  - ${p}`).join('\n')}`)
  } else console.log(`${file}: OK`)
}
process.exit(failed ? 1 : 0)
