// Renders a mockup to a full-page PNG.
// node docs/mockup-kit/render.mjs <in.html[?shell=1&bg=paper]> <out.png> [width=1600] [scale=1]
import { openMockup } from './browser.mjs'

const [input, out, width = '1600', scale = '1'] = process.argv.slice(2)
if (!input || !out) {
  console.error('Usage: node docs/mockup-kit/render.mjs <in.html[?query]> <out.png> [width] [scale]')
  process.exit(1)
}
const { browser, page } = await openMockup(input, width, scale)
await page.screenshot({ path: out, fullPage: true })
await browser.close()
console.log('wrote', out)
