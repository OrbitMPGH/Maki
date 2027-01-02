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
import { storyFiles } from './storyFiles.ts'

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

if (opts.workers !== undefined && !/^[1-9]\d*$/.test(opts.workers)) {
  console.error('--workers takes a whole number, 1 or more.')
  process.exit(1)
}

const TIMEOUT = 15_000
// check:all runs the stories beside the .NET tests, so it asks for CI's retries too.
const RETRIES = process.env.CI || process.env.MAKI_STORY_RETRY ? 2 : 0

// Every run builds into a folder of its own, so runs at the same time never read each other's half-written bundle.
// `complete` is written once a bundle is whole, and touched by each run that uses it.
const bundles = path.join(root, 'node_modules/.cache/maki-story-bundle')
const usedAt = (dir: string) => fs.statSync(path.join(dir, 'complete'), { throwIfNoEntry: false })?.mtimeMs ?? 0
const markUsed = (dir: string) => fs.writeFileSync(path.join(dir, 'complete'), '')
fs.mkdirSync(bundles, { recursive: true })
const earlier = fs.readdirSync(bundles).map((name) => path.join(bundles, name)).sort((a, b) => usedAt(b) - usedAt(a))
if (opts['no-build'] && !(earlier.length && usedAt(earlier[0]))) {
  console.error('There is no bundle to reuse yet. Run once without --no-build.')
  process.exit(1)
}
const outDir = opts['no-build'] ? earlier[0] : path.join(bundles, `${Date.now()}-${process.pid}`)

// Heaviest first, so the pages finish together.
const boost: Record<string, number> = JSON.parse(fs.readFileSync(path.join(root, '.storybook/heavyStoryWeights.json'), 'utf8'))
function weigh(rel: string): number {
  if (boost[rel] !== undefined) return boost[rel]
  const text = fs.readFileSync(path.join(root, rel), 'utf8')
  const count = (re: RegExp) => text.match(re)?.length ?? 0
  return (rel.startsWith('src/pages/') ? 2.5 : 1) * (count(/^export\s+const\s+/gm) + count(/\bplay\s*[:(]/g) * 3 + count(/\b(?:userEvent\.|waitFor\(|findBy)/g) * 1.5)
}

let files = storyFiles(root)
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

const cpus = os.availableParallelism()
const buildThreads = String(Math.min(4, Math.max(2, Math.floor(cpus / 2))))
const startedAt = performance.now()
const launching = chromium.launch({
  args: [
    '--disable-background-timer-throttling',
    '--disable-backgrounding-occluded-windows',
    '--disable-renderer-backgrounding',
    '--disable-gpu-compositing',
    '--disable-gpu-rasterization',
    '--num-raster-threads=1',
    '--mute-audio',
    '--disable-extensions',
    '--disable-background-networking',
    // The upscaler's shaders run without the GPU on Windows, which training runs share. SwiftShader keeps 16 threads
    // spinning for them; Windows' own software renderer (WARP) and macOS Metal avoid that CPU burn.
    ...(process.platform === 'win32' ? ['--use-angle=d3d11-warp'] : process.platform === 'darwin' ? ['--use-angle=metal'] : []),
  ],
})
if (!opts['no-build']) {
  const code = await new Promise<number>((resolve) =>
    spawn(process.execPath, [path.join(import.meta.dirname, 'build.ts'), outDir], {
      cwd: root,
      stdio: 'inherit',
      windowsHide: true,
      env: { ...process.env, NODE_ENV: 'production', RAYON_NUM_THREADS: buildThreads, TOKIO_WORKER_THREADS: buildThreads, ROLLDOWN_WORKER_THREADS: buildThreads, ROLLDOWN_MAX_BLOCKING_THREADS: buildThreads },
    }).on('exit', (c) => resolve(c ?? 1)),
  )
  if (code !== 0) {
    await (await launching).close()
    process.exit(code)
  }
  // No run lasts twenty minutes, so nothing reads these any more.
  for (const dir of earlier) {
    const age = Date.now() - (usedAt(dir) || (fs.statSync(dir, { throwIfNoEntry: false })?.mtimeMs ?? 0))
    try {
      if (age > 20 * 60_000) fs.rmSync(dir, { recursive: true, force: true })
    } catch {
      // Another run is deleting it too.
    }
  }
}
markUsed(outDir)
const builtAt = performance.now()

const TYPES: Record<string, string> = { '.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html', '.svg': 'image/svg+xml', '.woff2': 'font/woff2', '.json': 'application/json', '.webmanifest': 'application/manifest+json', '.webp': 'image/webp', '.png': 'image/png', '.ico': 'image/x-icon' }
const served = [outDir, path.join(root, 'public')]
const server = http.createServer((req, res) => {
  const pathname = decodeURIComponent(new URL(req.url!, 'http://x').pathname)
  const file = served
    .map((dir) => path.join(dir, pathname === '/' ? '.storybook/runner/index.html' : pathname))
    .find((f, i) => f.startsWith(served[i] + path.sep) && fs.statSync(f, { throwIfNoEntry: false })?.isFile())
  if (file) {
    res.writeHead(200, { 'Content-Type': TYPES[path.extname(file)] ?? 'application/octet-stream', 'Cache-Control': 'public, max-age=31536000, immutable' })
    fs.createReadStream(file).pipe(res)
    return
  }
  const image = resolveMockImage(req.url!, undefined, true)
  res.writeHead(image?.status ?? 404, { ...(image?.contentType ? { 'Content-Type': image.contentType } : {}), 'Cache-Control': 'public, max-age=31536000, immutable' })
  res.end(image?.body)
})
await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
const origin = `http://127.0.0.1:${(server.address() as { port: number }).port}/`

const workers = Math.min(files.length, Number(opts.workers) || Math.min(6, Math.max(4, Math.floor(cpus / 4))))
const queue = [...files]
const failures: { file: string; name: string; error: string }[] = []
let passed = 0
let skipped = 0
let slowest = { ms: 0, name: '' }

const record = (file: string, result: StoryResult) => {
  if (result.passed) passed++
  else failures.push({ file, name: result.name, error: [...new Set(result.errors)].join('\n\n') })
  if (result.ms > slowest.ms) slowest = { ms: result.ms, name: `${file} > ${result.name}` }
  if (opts.verbose || !result.passed) console.log(` ${result.passed ? '✓' : '✗'} ${file} > ${result.name} ${result.ms}ms`)
  if (result.passed && result.errors.length) console.log(` ↻ ${file} > ${result.name} passed on attempt ${result.errors.length + 1}, after: ${result.errors[0].split('\n')[0]}`)
}

async function openPage(browser: Browser, onProgress: (e: Progress) => void, onUncaught: (e: Error) => void): Promise<Page> {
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
  // Not a story's failure but still the run's, as under Vitest. The ResizeObserver notice is not an error.
  page.on('pageerror', (error) => {
    if (!error.message.startsWith('ResizeObserver loop')) onUncaught(error)
  })
  await page.goto(origin)
  await page.waitForFunction(() => typeof window.__makiRun === 'function')
  return page
}

async function worker(browser: Browser) {
  let file = ''
  let before = ''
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
  const onUncaught = (error: Error) => {
    const during = last.name || (before ? `loading the file, or left over from ${before}` : 'loading the file')
    failures.push({ file, name: `uncaught error (${during})`, error: error.stack || error.message })
  }
  let page = await openPage(browser, onProgress, onUncaught)
  for (let next = queue.shift(); next; next = queue.shift()) {
    before = file
    file = next.rel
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
        if (!outcome.stuck) {
          finish(file, outcome.last)
          skipped += outcome.skipped
          if (outcome.stories === 0) failures.push({ file, name: '(no stories)', error: 'The file exports no stories.' })
          break
        }
        timeouts.push(story)
        if (timeouts.filter((name) => name === story).length > RETRIES) finish(file, outcome.last)
        else console.log(` ↻ ${file} > ${story} timed out, trying again on a new page`)
      } else {
        const error = outcome === 'wedged' ? 'The page stopped responding.' : outcome.message
        finish(file, { name: story || '(loading the file)', ms: Math.round(performance.now() - last.at), passed: false, errors: [error] })
      }
      page.removeAllListeners('pageerror')
      await page.context().close().catch(() => {})
      page = await openPage(browser, onProgress, onUncaught)
      if (!story) break
    }
  }
  // An error from the last story may still be on its way.
  await page.waitForTimeout(100)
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
    `\n     Slowest  ${seconds(slowest.ms)} ${slowest.name}` +
    `\n    Duration  ${seconds(performance.now() - startedAt)} (bundle ${seconds(builtAt - startedAt)}, ${workers} pages)`,
)
if (!passed && !failures.length) console.error('No story matches.')
process.exit(passed && !failures.length ? 0 : 1)
