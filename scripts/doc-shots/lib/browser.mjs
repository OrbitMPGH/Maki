import { loadTool } from '../../readme-images/chrome.mjs'

const { KnownDevices } = await loadTool('puppeteer-core')
const sleep = (ms) => new Promise((r) => setTimeout(r, ms))
const READ_ONLY_POST = /^\/api\/v1\/(recommendations(\/(discover\/(feed|search|count|cohort)|creator))?|pageconversion\/(scope|samples\/row|estimate)|settings\/naming\/preview)$/
const BINARY = /\/(mediacover|covers?|pages?|thumbnails?|image)(\/|$)|\.(jpe?g|png|webp|avif|jxl|gif)$/i
const MAX_CSS_HEIGHT = 7800

const BUNDLES = [
  {
    match: /^\/api\/v1\/bootstrap$/,
    parts: () => ({
      setup: '/api/v1/settings/setup', systemStatus: '/api/v1/system/status', updateStatus: '/api/v1/system/update',
      announcements: '/api/v1/settings/announcements', metadata: '/api/v1/settings/metadata',
      dumpProgress: '/api/v1/settings/metadata/dump-progress', readerUsed: '/api/v1/reader/used',
      queueSummary: '/api/v1/queue/summary', unreadCount: '/api/v1/inbox/unread-count',
    }),
  },
  {
    match: /^\/api\/v1\/series\/(\d+)\/page$/,
    parts: ([, id]) => ({
      series: `/api/v1/series/${id}`, queue: `/api/v1/queue?page=1&pageSize=200&seriesId=${id}`,
      sourceMappings: `/api/v1/sourcemapping?seriesId=${id}`, sourceQuality: `/api/v1/sourcemapping/quality?seriesId=${id}`,
      nearMisses: `/api/v1/sourcemapping/nearmisses?seriesId=${id}`, conversionHistory: `/api/v1/series/${id}/pageconversion/history`,
      shortlistIds: '/api/v1/shortlist/ids',
    }),
  },
  { match: /^\/api\/v1\/(home\/bundle|recommendations\/discover\/browse)$/, parts: () => ({ shortlistIds: '/api/v1/shortlist/ids' }) },
]

const HIDE_NOISE = `
  .mantine-Notifications-root, [data-sonner-toaster], .star-nudge { display: none !important; }
  *, *::before, *::after { caret-color: transparent !important; }
  :focus, :focus-visible { outline: none !important; }
`

export async function openPage(browser, ctx, shot) {
  const page = await browser.newPage()
  const signedIn = !shot.signedOut
  const useCookie = signedIn && ctx.cookies?.length > 0
  if (useCookie) await page.setCookie(...ctx.cookies)
  else if (signedIn) await page.setExtraHTTPHeaders({ 'X-Api-Key': ctx.key })
  await page.setBypassServiceWorker(true)
  await page.emulateMediaFeatures([{ name: 'prefers-reduced-motion', value: 'reduce' }])

  const rewrites = [...(shot.rewrites ?? []), ...ctx.rewrites]
  const fakedWrites = rewrites.filter((r) => (r.method ?? 'GET') !== 'GET').map((r) => [r.method, r.match.source, r.match.flags])

  await page.evaluateOnNewDocument(
    (local, session, faked, readOnlySource) => {
      const readOnly = new RegExp(readOnlySource)
      for (const [k, v] of Object.entries(local)) localStorage.setItem(k, v)
      for (const [k, v] of Object.entries(session)) sessionStorage.setItem(k, v)
      const RealSocket = window.WebSocket
      window.__shotSockets = []
      window.WebSocket = class extends RealSocket {
        constructor(...args) { super(...args); window.__shotSockets.push(this) }
      }
      const realFetch = window.fetch.bind(window)
      window.fetch = (input, init) => {
        const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase()
        const url = new URL(input instanceof Request ? input.url : String(input), location.href)
        const write = method !== 'GET' && method !== 'HEAD' && url.pathname.startsWith('/api/') && !(method === 'POST' && readOnly.test(url.pathname))
        const fakedHere = faked.some(([m, src, flags]) => m === method && new RegExp(src, flags).test(url.pathname + url.search))
        return write && !fakedHere ? Promise.resolve(new Response(null, { status: 204 })) : realFetch(input, init)
      }
    },
    { ...ctx.localStorage, 'maki-background': shot.background ?? ctx.background, 'maki-accent': shot.accent ?? ctx.accent, ...(shot.localStorage ?? {}) },
    shot.sessionStorage ?? {},
    fakedWrites,
    READ_ONLY_POST.source,
  )

  const upstreamHeaders = useCookie
    ? { Cookie: ctx.cookies.map((c) => `${c.name}=${c.value}`).join('; ') }
    : signedIn ? { 'X-Api-Key': ctx.key } : {}

  async function rewriteBundle(body, [bundle, params], url) {
    for (const [key, path] of Object.entries(bundle.parts(params))) {
      if (!(key in body)) continue
      const part = new URL(path, url)
      const rewrite = rewrites.find((r) => (r.method ?? 'GET') === 'GET' && r.match.test(part.pathname + part.search))
      if (rewrite) body[key] = rewrite.respond ? await rewrite.respond({ url: part, method: 'GET', ...ctx.data }) : await rewrite.apply(body[key], { url: part, ...ctx.data })
    }
    return body
  }

  await page.setRequestInterception(true)
  page.on('request', async (req) => {
    const url = new URL(req.url())
    const method = req.method()
    const isApi = url.pathname.startsWith('/api/')
    const rewrite = rewrites.find((r) => (r.method ?? 'GET') === method && r.match.test(url.pathname + url.search))
    if (rewrite?.respond) {
      try {
        let sent
        try { sent = req.postData() ? JSON.parse(req.postData()) : undefined } catch { sent = req.postData() }
        const body = await rewrite.respond({ url, method, body: sent, ...ctx.data })
        return req.respond({ status: rewrite.status ?? 200, contentType: 'application/json', body: JSON.stringify(body ?? null) })
      } catch (err) {
        console.warn(`  faked ${method} ${url.pathname} failed: ${err.message}`)
        return req.respond({ status: 500, body: '' })
      }
    }
    if (isApi && method !== 'GET' && method !== 'HEAD' && !(method === 'POST' && READ_ONLY_POST.test(url.pathname))) {
      return req.respond({ status: 204, body: '' })
    }
    if (method !== 'GET' || (!isApi && !rewrite) || (BINARY.test(url.pathname) && !BUNDLES.some((b) => b.match.test(url.pathname)))) {
      return req.continue()
    }
    try {
      const res = await fetch(req.url(), { headers: upstreamHeaders })
      if (!(res.headers.get('content-type') ?? '').includes('json')) {
        return req.respond({ status: res.status, contentType: res.headers.get('content-type') ?? undefined, body: Buffer.from(await res.arrayBuffer()) })
      }
      let text = await res.text()
      for (const [from, to] of ctx.scrub) text = text.split(from).join(to)
      const bundle = !rewrite && res.ok ? BUNDLES.map((b) => [b, url.pathname.match(b.match)]).find(([, m]) => m) : null
      if (bundle) return req.respond({ status: 200, contentType: 'application/json', body: JSON.stringify(await rewriteBundle(JSON.parse(text), bundle, url)) })
      if (!rewrite || !res.ok) return req.respond({ status: res.status, contentType: 'application/json', body: text })
      const body = await rewrite.apply(JSON.parse(text), { url, ...ctx.data })
      await req.respond({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
    } catch (err) {
      console.warn(`  rewrite of ${url.pathname} failed: ${err.message}`)
      req.continue()
    }
  })

  if (shot.device === 'phone') await page.emulate(KnownDevices['iPhone 13'])
  else if (shot.device === 'tablet') await page.emulate(KnownDevices['iPad Pro 11'])
  else await page.setViewport({ width: 1600, height: 1000, ...(shot.viewport ?? {}), deviceScaleFactor: ctx.scale })
  return page
}

const settle = async (page, ms = 800) => {
  await page.waitForNetworkIdle({ idleTime: 600, timeout: 20000 }).catch(() => {})
  await sleep(ms)
}

function locateInPage(spec) {
  const visible = (e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 }
  const text = (e) => (e.textContent ?? '').replace(/\s+/g, ' ').trim()
  const byHeading = (label, scope) => {
    const all = [...scope.querySelectorAll('h1,h2,h3,h4,h5,h6,[role=heading]')].filter(visible)
    return all.find((h) => text(h) === label) ?? all.find((h) => text(h).startsWith(label))
  }
  const within = spec.within ? document.querySelector(spec.within) ?? document : document

  let els = []
  if (spec.css) {
    els = [...within.querySelectorAll(spec.css)].filter(visible)
    els = spec.last ? els.slice(-1) : spec.nth !== undefined ? els.slice(spec.nth, spec.nth + 1) : spec.all ? els : els.slice(0, 1)
  } else if (spec.panel) {
    const card = byHeading(spec.panel, within)?.closest(spec.closest ?? '.panel, [data-with-border], .mantine-Paper-root, .mantine-Card-root')
    if (card) els = [card]
  } else if (spec.rail) {
    const head = byHeading(spec.rail, within)?.closest('.section-header')
    if (head) {
      els = [head]
      for (let i = 0, next = head.nextElementSibling; next && i < (spec.blocks ?? 8) && !next.classList.contains('section-header') && !next.querySelector(':scope > .section-header'); i++, next = next.nextElementSibling) {
        els.push(next)
      }
    }
  } else if (spec.heading) {
    const h = byHeading(spec.heading, within)
    if (h) {
      els = [h]
      for (let next = h.nextElementSibling; next && next.tagName !== h.tagName && !next.querySelector?.(h.tagName); next = next.nextElementSibling) els.push(next)
    }
  } else if (spec.rows) {
    const table = within.querySelector(spec.rows.table ?? 'table')
    const label = (n) => new RegExp(`${n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![\\d.])`)
    const rows = table ? [...table.querySelectorAll('tbody tr')].filter(visible) : []
    const from = rows.findIndex((r) => label(spec.rows.from).test(text(r)))
    const to = rows.findIndex((r) => label(spec.rows.to).test(text(r)))
    if (from >= 0 && to >= from) {
      rows.forEach((r, i) => { if (i < from || i > to) r.style.display = 'none' })
      const head = table.querySelector('thead')
      els = [...(head ? [head] : []), ...rows.slice(from, to + 1)]
    }
  } else if (spec.text) {
    const all = [...within.querySelectorAll(spec.tag ?? '*')].filter((e) => visible(e) && text(e).startsWith(spec.text))
    const hit = all.find((e) => !all.some((o) => o !== e && e.contains(o)))
    const box = hit && spec.closest ? hit.closest(spec.closest) : hit
    if (box) els = [box]
  }
  els = els.filter(Boolean)
  if (!els.length) return null
  const rects = els.map((e) => e.getBoundingClientRect())
  const x = Math.min(...rects.map((r) => r.left)), y = Math.min(...rects.map((r) => r.top))
  return { x: x + scrollX, y: y + scrollY, width: Math.max(...rects.map((r) => r.right)) - x, height: Math.max(...rects.map((r) => r.bottom)) - y }
}

export const locate = (page, spec) => page.evaluate(locateInPage, spec)

async function clickTarget(page, target) {
  const spec = typeof target === 'string' ? { text: target, tag: 'button, a, [role=tab], [role=button], [role=menuitem], label' } : target
  const ok = await page.evaluate((s) => {
    const visible = (e) => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 }
    const norm = (e) => (e.textContent ?? '').replace(/\s+/g, ' ').trim()
    const el = s.css
      ? [...document.querySelectorAll(s.css)].filter((e) => visible(e) && (!s.text || norm(e).startsWith(s.text)))[s.nth ?? 0]
      : s.label
        ? [...document.querySelectorAll(`[aria-label="${s.label}"], [title="${s.label}"]`)].filter(visible)[s.nth ?? 0]
        : [...document.querySelectorAll(s.tag ?? '*')].filter((e) => visible(e) && norm(e).startsWith(s.text))[s.nth ?? 0]
    if (!el) return false
    el.scrollIntoView({ block: 'center' })
    if (s.real) { const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 } }
    el.click()
    return true
  }, spec)
  if (!ok) throw new Error(`nothing to click for ${JSON.stringify(spec)}`)
  if (typeof ok === 'object') await page.mouse.click(ok.x, ok.y)
}

async function runStep(page, step) {
  if (step.click) await clickTarget(page, step.click)
  else if (step.hover) await (await page.waitForSelector(step.hover, { visible: true, timeout: 10000 })).hover()
  else if (step.key) await page.keyboard.press(step.key)
  else if (step.upload) await (await page.waitForSelector(step.into, { timeout: 10000 })).uploadFile(step.upload)
  else if (step.type) {
    await (await page.waitForSelector(step.into, { visible: true, timeout: 10000 })).click()
    await page.keyboard.type(step.type, { delay: 20 })
  } else if (step.tap) {
    const { width, height } = page.viewport()
    await page.mouse.click(width * step.tap[0], height * step.tap[1])
  } else if (step.hub) {
    const frames = step.hub.map((e) => JSON.stringify({ type: 1, target: e.target, arguments: e.arguments }) + '\x1e').join('')
    const sent = await page.evaluate((data) => {
      const open = (window.__shotSockets ?? []).filter((s) => s.url.includes('/signalr/') && s.readyState === 1)
      for (const s of open) s.dispatchEvent(new MessageEvent('message', { data }))
      return open.length
    }, frames)
    if (!sent) throw new Error('the SignalR hub is not connected, so hub events cannot be injected')
  } else if (step.waitFor) await page.waitForSelector(step.waitFor, { visible: true, timeout: step.timeout ?? 15000 })
  else if (step.wait) await sleep(step.wait)
  else if (step.scroll) await page.evaluate((y) => window.scrollTo(0, y), step.scroll)
  else if (step.scrollHeading) await page.evaluate((p) => { const h = [...document.querySelectorAll('h2, h3')].find((e) => e.textContent.trim().startsWith(p)); if (h) window.scrollTo(0, h.getBoundingClientRect().top + scrollY - 90) }, step.scrollHeading)
  else if (step.eval) await page.evaluate(step.eval)
  await settle(page, step.settle ?? 500)
}

export async function capture(page, ctx, shot, file) {
  await page.goto(ctx.base + shot.path, { waitUntil: 'networkidle2', timeout: 60000 })
  if (!shot.signedOut && /^\/(login|setup)/.test(new URL(page.url()).pathname)) {
    throw new Error(`landed on ${page.url()}. Is the API key valid and Full scope?`)
  }
  await page.addStyleTag({ content: HIDE_NOISE + (shot.css ?? '') })
  if (shot.warm !== false && !shot.device) {
    await page.evaluate(async () => {
      for (let y = 0; y < document.documentElement.scrollHeight; y += 700) { window.scrollTo(0, y); await new Promise((r) => setTimeout(r, 90)) }
      window.scrollTo(0, 0)
    })
  }
  await settle(page, 600)
  for (const step of shot.steps ?? []) await runStep(page, step)
  await settle(page, shot.settleMs ?? 900)

  const what = shot.capture ?? 'viewport'
  if (what === 'viewport') return page.screenshot({ path: file })
  const viewport = page.viewport()
  if (what === 'full') {
    for (let i = 0; i < 3; i++) {
      const height = Math.min(await page.evaluate(() => document.documentElement.scrollHeight), MAX_CSS_HEIGHT)
      if (height === page.viewport().height) break
      await page.setViewport({ ...viewport, height })
      await settle(page, 900)
    }
    await page.evaluate(() => window.scrollTo(0, 0))
    return page.screenshot({ path: file })
  }

  const pad = shot.pad ?? 16
  let rect = await locate(page, what)
  if (!rect) throw new Error(`could not find ${JSON.stringify(what)}`)
  const top = await page.evaluate(() => {
    const inOverlay = [...document.querySelectorAll('.mantine-Modal-content, .mantine-Popover-dropdown, .mantine-Menu-dropdown, .reader-settings')].some((e) => {
      const r = e.getBoundingClientRect(), st = getComputedStyle(e)
      return r.width > 0 && r.height > 0 && st.display !== 'none' && st.visibility !== 'hidden' && Number(st.opacity) > 0
    })
    if (inOverlay) return 0
    const h = document.querySelector('.mantine-AppShell-header')
    const s = h && getComputedStyle(h)
    return s && (s.position === 'fixed' || s.position === 'sticky') && s.display !== 'none' ? h.getBoundingClientRect().bottom : 0
  })
  const needed = Math.min(Math.ceil(rect.height + 2 * pad + top), MAX_CSS_HEIGHT)
  if (needed > viewport.height) { await page.setViewport({ ...viewport, height: needed }); await settle(page, 600) }
  rect = await locate(page, what)
  const inView = await page.evaluate((r, p, t) => r.y - p >= scrollY + t && r.y + r.height + p <= scrollY + innerHeight, rect, pad, top)
  if (!inView) {
    await page.evaluate((y) => window.scrollTo(0, Math.max(0, y)), rect.y - pad - top)
    await settle(page, 400)
    rect = await locate(page, what)
  }
  if (!rect) throw new Error(`lost ${JSON.stringify(what)} after scrolling`)
  const x = Math.max(0, rect.x - pad)
  const clip = { x, y: Math.max(0, rect.y - pad), width: Math.min(page.viewport().width, rect.x + rect.width + pad) - x, height: Math.min(rect.height + 2 * pad, page.viewport().height) }
  return page.screenshot({ path: file, clip, captureBeyondViewport: false })
}
