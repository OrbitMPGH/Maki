// Headless Chrome for render.mjs and bundle.mjs, through the puppeteer-core that
// scripts/readme-images installs (run `npm ci` there once).
import fs from 'node:fs'
import { createRequire } from 'node:module'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const here = path.dirname(fileURLToPath(import.meta.url))
const tools = path.join(here, '../../scripts/readme-images')

export async function openMockup(input, width = 1600, scale = 1) {
  if (!fs.existsSync(path.join(tools, 'node_modules/puppeteer-core'))) {
    console.error('Run `npm ci` in scripts/readme-images once; it holds puppeteer-core.')
    process.exit(1)
  }
  const require = createRequire(path.join(tools, 'package.json'))
  const { default: puppeteer } = await import(pathToFileURL(require.resolve('puppeteer-core')).href)
  const { findChrome } = await import(pathToFileURL(path.join(tools, 'chrome.mjs')).href)
  const [file, query = ''] = input.split('?')
  const url = pathToFileURL(path.resolve(file)).href + (query ? `?${query}` : '')
  const browser = await puppeteer.launch({ executablePath: await findChrome(), args: ['--allow-file-access-from-files'] })
  const page = await browser.newPage()
  const missing = []
  page.on('requestfailed', (r) => missing.push(r.url()))
  page.on('console', (m) => m.type() === 'warn' && console.warn('page:', m.text()))
  await page.setViewport({ width: Number(width), height: 900, deviceScaleFactor: Number(scale) })
  await page.goto(url, { waitUntil: 'networkidle0' })
  await page.evaluate(() => document.fonts.ready)
  for (const m of missing) console.warn('failed to load:', decodeURI(m))
  return { browser, page, file: path.resolve(file), url }
}
