// Starts a mockup: copies starter.html to <out.html>, points its data-kit links at this folder, and
// makes icons.js and the covers if they are missing.
// Run from anywhere in the repo: node docs/mockup-kit/new-mockup.mjs research/design-feedback/<run>/<agent>/mockup.html
import fs from 'node:fs'
import path from 'node:path'
import { execFileSync } from 'node:child_process'
import { fileURLToPath } from 'node:url'

const here = path.dirname(fileURLToPath(import.meta.url))
const target = process.argv[2]
if (!target) {
  console.error('Usage: node docs/mockup-kit/new-mockup.mjs <out.html> [--force]')
  process.exit(1)
}
const out = path.resolve(target)
if (fs.existsSync(out) && !process.argv.includes('--force')) {
  console.error(`${target} exists; pass --force to overwrite it.`)
  process.exit(1)
}

const run = (script) => execFileSync(process.execPath, ['--no-warnings', path.join(here, script)], { stdio: 'inherit' })
if (!fs.existsSync(path.join(here, '../../frontend/node_modules/@fontsource-variable/onest'))) {
  console.warn('frontend/node_modules is missing: run `npm ci` in frontend/ or the fonts will not load.')
}
if (!fs.existsSync(path.join(here, 'icons.js'))) run('make-icons.mjs')
if (!fs.existsSync(path.join(here, 'covers.js'))) {
  try {
    run('make-covers.mjs')
  } catch {
    console.warn('No covers made (see above). Cover grids will stay empty until make-covers.mjs runs.')
  }
}

let rel = path.relative(path.dirname(out), here).split(path.sep).join('/')
if (rel === '') rel = '.'
const html = fs
  .readFileSync(path.join(here, 'starter.html'), 'utf8')
  .replace(/(href|src)="([^"]+)" data-kit/g, (_, attr, file) => `${attr}="${rel}/${file}" data-kit`)
fs.mkdirSync(path.dirname(out), { recursive: true })
fs.writeFileSync(out, html)
console.log(`wrote ${path.relative(process.cwd(), out)} (kit at ${rel}/)`)
console.log(`render: node docs/mockup-kit/render.mjs "${target}?shell=1" ${target.replace(/\.html$/, '.png')}`)
