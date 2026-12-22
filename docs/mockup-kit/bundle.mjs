// Makes one self-contained HTML file from a mockup, for an artifact, html_preview or sending on.
// node docs/mockup-kit/bundle.mjs <in.html[?shell=1]> <out.html>
//
// It opens the mockup in headless Chrome and keeps the page as it stands after its scripts ran
// (icons filled, covers placed, shell wrapped). Then: the kit stylesheet and everything it imports
// becomes one <style>, fonts (Latin subsets) and local images become data: URLs, and every script
// is dropped except ones marked data-keep (the starter's theme switch). Mark your own script
// data-keep only if it is safe to run on the finished DOM, such as click handlers.
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { openMockup } from './browser.mjs'

const here = path.dirname(fileURLToPath(import.meta.url))
const [input, out] = process.argv.slice(2)
if (!input || !out) {
  console.error('Usage: node docs/mockup-kit/bundle.mjs <in.html[?query]> <out.html>')
  process.exit(1)
}

const MIME = { '.woff2': 'font/woff2', '.woff': 'font/woff', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.png': 'image/png', '.webp': 'image/webp', '.svg': 'image/svg+xml', '.gif': 'image/gif' }
const dataUrl = (file) => `data:${MIME[path.extname(file).toLowerCase()] ?? 'application/octet-stream'};base64,${fs.readFileSync(file).toString('base64')}`

// The kit stylesheet with its @imports pulled in and url()s made data: URLs. Fonts keep only the
// Latin and Latin Extended subsets; the others would add about 300 KB nobody's mockup uses.
function inlineCss(file) {
  const dir = path.dirname(file)
  let css = fs.readFileSync(file, 'utf8')
  css = css.replace(/@import url\('([^']+)'\);?/g, (_, rel) => inlineCss(path.resolve(dir, rel)))
  css = css.replace(/@font-face\s*\{[^}]*\}/g, (block) => {
    const src = block.match(/url\(([^)]+)\)/)?.[1] ?? ''
    if (/files\//.test(src) && !/-latin-(ext-)?[a-z]+-normal\.woff2/.test(src)) return ''
    return block
  })
  return css.replace(/url\((['"]?)(?!data:|#|https?:)([^'")]+)\1\)/g, (m, q, rel) => {
    const abs = path.resolve(dir, rel.split(/[?#]/)[0])
    return fs.existsSync(abs) ? `url("${dataUrl(abs)}")` : m
  })
}

const { browser, page, url } = await openMockup(input)
const html = await page.evaluate(() => {
  for (const s of document.querySelectorAll('script:not([data-keep])')) s.remove()
  const link = document.querySelector('link[rel="stylesheet"][data-kit]')
  if (link) link.replaceWith(Object.assign(document.createElement('meta'), { name: 'mk-kit-css' }))
  return '<!doctype html>\n' + document.documentElement.outerHTML
})
await browser.close()

const base = new URL(url)
let missing = 0
const local = (ref) => {
  if (/^(data:|https?:|#|%23)/.test(ref)) return null
  const u = new URL(ref.replace(/&amp;/g, '&'), base)
  if (u.protocol !== 'file:') return null
  const file = fileURLToPath(u)
  if (fs.existsSync(file)) return dataUrl(file)
  missing++
  console.warn('missing file:', file)
  return null
}
let result = html
  .replace('<meta name="mk-kit-css">', () => `<style>\n${inlineCss(path.join(here, 'maki-mockup.css'))}\n</style>`)
  .replace(/(<img\b[^>]*?\ssrc=")([^"]+)(")/g, (m, a, ref, b) => {
    const d = local(ref)
    return d ? a + d + b : m
  })
  .replace(/\ssrcset="[^"]*"/g, '')
  .replace(/url\((&quot;|['"]?)([^'")&]+)\1\)/g, (m, q, ref) => {
    const d = local(ref)
    return d ? `url(${q}${d}${q})` : m
  })
if (/<link[^>]+rel="stylesheet"/.test(result)) console.warn('A stylesheet link is left; it will not load once the file moves.')
fs.writeFileSync(out, result)
console.log(`wrote ${out} (${(fs.statSync(out).size / 1024 / 1024).toFixed(1)} MB${missing ? `, ${missing} missing files` : ''})`)
