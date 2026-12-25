// `npm run test-storybook`: bundles the stories once, then runs every one of them in a few Chromium pages.
import { spawn } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { parseArgs } from 'node:util'
import { chromium, type Browser, type Page } from 'playwright'
import { resolveMockImage } from '../mocks/imageSvg.ts'
import type { Progress, StoryResult } from './entry.ts'

const root = path.resolve(import.meta.dirname, '../..')
const { values: opts, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    shard: { type: 'string' },
    workers: { type: 'string' },
    grep: { type: 'string', short: 't' },
    verbose: { type: 'boolean' },
    'no-build': { type: 'boolean' },
  },
})

const TIMEOUT = 15_000
const RETRIES = process.env.CI ? 2 : 0
const outDir = path.join(root, 'node_modules/.cache/maki-story-bundle')

// Heaviest first, so the pages finish together.
const boost: Record<string, number> = JSON.parse(fs.readFileSync(path.join(root, '.storybook/heavyStoryWeights.json'), 'utf8'))
function weigh(rel: string): number {
  if (boost[rel] !== undefined) return boost[rel]
  const text = fs.readFileSync(path.join(root, rel), 'utf8')
  const count = (re: RegExp) => text.match(re)?.length ?? 0
  return (rel.startsWith('src/pages/') ? 2.5 : 1) * (count(/^export\s+const\s+/gm) + count(/\bplay\s*[:(]/g) * 3 + count(/\b(?:userEvent\.|waitFor\(|findBy)/g) * 1.5)
}

let files = fs
  .globSync('src/**/*.stories.tsx', { cwd: root })
  .map((f) => f.replaceAll('\\', '/'))
  .filter((f) => positionals.length === 0 || positionals.some((p) => f.toLowerCase().includes(p.toLowerCase().replaceAll('\\', '/').replace(/^(\.\/)?(frontend\/)?/, ''))))
  .map((rel) => ({ rel, weight: weigh(rel) }))
  .sort((a, b) => b.weight - a.weight || a.rel.localeCompare(b.rel))
if (opts.shard) {
  const [index, count] = opts.shard.split('/').map(Number)
  const load = Array.from({ length: count }, () => 0)
  files = files.filter((file) => {
    const lightest = load.indexOf(Math.min(...load))
    load[lightest] += file.weight
    return lightest === index - 1
  })
}
if (files.length === 0) {
  console.error('No story files match.')
  process.exit(1)
}

const startedAt = performance.now()
const launching = chromium.launch({
  args: [
    '--disable-background-timer-throttling',
    '--disable-backgrounding-occluded-windows',
    '--disable-renderer-backgrounding',
    '--disable-gpu-compositing',
    '--disable-gpu-rasterization',
    // The upscaler's shaders run without the GPU, which training runs share. SwiftShader keeps 16 threads spinning for
    // them; Windows' own software renderer does the same work in half the CPU time.
    ...(process.platform === 'win32' ? ['--use-angle=d3d11-warp'] : []),
  ],
})
if (!opts['no-build']) {
  const code = await new Promise<number>((resolve) =>
    spawn(process.execPath, [path.join(import.meta.dirname, 'build.ts'), outDir], {
      cwd: root,
      stdio: 'inherit',
      windowsHide: true,
      env: { ...process.env, NODE_ENV: 'production', RAYON_NUM_THREADS: '4', TOKIO_WORKER_THREADS: '4', ROLLDOWN_WORKER_THREADS: '4', ROLLDOWN_MAX_BLOCKING_THREADS: '4' },
    }).on('exit', (c) => resolve(c ?? 1)),
  )
  if (code !== 0) {
    await (await launching).close()
    process.exit(code)
  }
}
const builtAt = performance.now()

const TYPES: Record<string, string> = { '.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html', '.svg': 'image/svg+xml', '.woff2': 'font/woff2', '.json': 'application/json' }
const server = http.createServer((req, res) => {
  const pathname = decodeURIComponent(new URL(req.url!, 'http://x').pathname)
  const file = path.join(outDir, pathname === '/' ? '.storybook/runner/index.html' : pathname)
  if (file.startsWith(outDir) && fs.existsSync(file) && fs.statSync(file).isFile()) {
    res.writeHead(200, { 'Content-Type': TYPES[path.extname(file)] ?? 'application/octet-stream', 'Cache-Control': 'public, max-age=31536000, immutable' })
    fs.createReadStream(file).pipe(res)
    return
  }
  const image = resolveMockImage(req.url!, undefined, true)
  res.writeHead(image?.status ?? 404, { ...(image?.contentType ? { 'Content-Type': image.contentType } : {}), 'Cache-Control': 'public, max-age=31536000, immutable' })
  res.end(image?.body)
})
await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
const origin = `http://localhost:${(server.address() as { port: number }).port}/`

const cpus = os.availableParallelism()
const workers = Math.min(files.length, Number(opts.workers) || Math.min(10, Math.max(4, Math.floor(cpus / 3))))
const queue = [...files]
const failures: { file: string; name: string; error: string }[] = []
let passed = 0
let skipped = 0

const record = (file: string, result: StoryResult) => {
  if (result.error !== undefined) failures.push({ file, name: result.name, error: result.error })
  else passed++
  if (opts.verbose || result.error !== undefined) console.log(` ${result.error === undefined ? '✓' : '✗'} ${file} > ${result.name} ${result.ms}ms`)
}

async function openPage(browser: Browser, onProgress: (e: Progress) => void): Promise<Page> {
  const context = await browser.newContext({ reducedMotion: 'reduce', viewport: null })
  const page = await context.newPage()
  const session = await context.newCDPSession(page)
  // `scale` shrinks only the picture Chromium draws: layout, media queries and devicePixelRatio keep the full size,
  // and there are far fewer pixels to rasterise for a page nobody looks at.
  const setViewport = (width: number, height: number) =>
    session.send('Emulation.setDeviceMetricsOverride', { width, height, screenWidth: width, screenHeight: height, deviceScaleFactor: 1, mobile: false, scale: 0.1 }).then(() => {})
  await setViewport(1200, 900)
  await page.exposeFunction('__makiViewport', setViewport)
  await page.exposeFunction('__makiProgress', onProgress)
  if (opts.verbose) page.on('console', (m) => m.type() === 'error' && console.log('   [console]', m.text().slice(0, 300)))
  await page.goto(origin)
  await page.waitForFunction(() => typeof window.__makiRun === 'function')
  return page
}

async function worker(browser: Browser) {
  let last = { at: performance.now(), name: '' }
  let done: string[] = []
  const finish = (file: string, result: StoryResult | undefined) => {
    if (!result || done.includes(result.name)) return
    done.push(result.name)
    record(file, result)
  }
  const onProgress = (e: Progress) => {
    last = { at: performance.now(), name: e.name }
    finish(e.file, e.previous)
  }
  let page = await openPage(browser, onProgress)
  for (let next = queue.shift(); next; next = queue.shift()) {
    const file = next.rel
    done = []
    const timeouts: string[] = []
    for (;;) {
      last = { at: performance.now(), name: '' }
      const run = page.evaluate(([f, o]) => window.__makiRun(f, o), [file, { timeout: TIMEOUT, retries: RETRIES, grep: opts.grep, skip: done }] as const)
      run.catch(() => {})
      // A story that blocks its page's main thread never times out in there, so the page is replaced from out here.
      let watchdog: ReturnType<typeof setInterval> | undefined
      const wedged = new Promise<'wedged'>((resolve) => {
        watchdog = setInterval(() => performance.now() - last.at > TIMEOUT * (RETRIES + 1) + 10_000 && resolve('wedged'), 1000)
      })
      const outcome = await Promise.race([run, wedged]).catch((error: Error) => error)
      clearInterval(watchdog)
      const story = last.name
      if (outcome !== 'wedged' && !(outcome instanceof Error)) {
        for (const error of outcome.unhandled) failures.push({ file, name: 'unhandled error', error })
        if (!outcome.stuck) {
          finish(file, outcome.last)
          skipped += outcome.skipped
          break
        }
        timeouts.push(story)
        if (timeouts.filter((name) => name === story).length > RETRIES) finish(file, outcome.last)
      } else {
        const error = outcome === 'wedged' ? 'The page stopped responding.' : outcome.message
        finish(file, { name: story || '(loading the file)', ms: Math.round(performance.now() - last.at), error })
      }
      await page.context().close().catch(() => {})
      page = await openPage(browser, onProgress)
      if (!story) break
    }
  }
  await page.context().close()
}

const browser = await launching
await Promise.all(Array.from({ length: workers }, () => worker(browser)))
await browser.close()
server.close()
server.closeAllConnections()

for (const f of failures) console.error(`\n✗ ${f.file} > ${f.name}\n${f.error}`)
const seconds = (ms: number) => `${(ms / 1000).toFixed(1)}s`
console.log(
  `\n Story files  ${files.length}\n     Stories  ${passed} passed${failures.length ? `, ${failures.length} failed` : ''}${skipped ? `, ${skipped} filtered out` : ''}` +
    `\n    Duration  ${seconds(performance.now() - startedAt)} (bundle ${seconds(builtAt - startedAt)}, ${workers} pages)`,
)
process.exit(failures.length ? 1 : 0)
