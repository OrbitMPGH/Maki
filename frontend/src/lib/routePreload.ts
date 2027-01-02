import { createElement, lazy, type ComponentProps, type ComponentType } from 'react'

type IdlePriority = false | true | 'later'

interface RouteChunk {
  prefix: string
  load: () => Promise<unknown>
  idle: IdlePriority
  warmed: boolean
}

const routes: RouteChunk[] = []
let warming = 0

/**
 * `lazy`, and a place in the route preload. A route whose chunk is still on the network when it is
 * opened holds up the page transition (lib/pageTransition.ts) until it gives up, and the page then
 * lands without one. So a route's chunk is fetched when a pointer, focus or touch reaches a link to
 * `prefix`, and the `idle` ones (pages opened from everywhere, often by script) once the app settles.
 */
export function lazyRoute<C extends ComponentType<any>>(
  load: () => Promise<{ default: C }>,
  prefix: string,
  { idle = false }: { idle?: IdlePriority } = {},
): C {
  let resolved: C | null = null
  let pending: Promise<{ default: C }> | null = null
  const loadOnce = () => {
    if (!pending) {
      pending = load().then(
        (mod) => {
          resolved = mod.default
          return mod
        },
        (err) => {
          pending = null
          throw err
        },
      )
    }
    return pending
  }
  const Lazy = lazy(realLoad(loadOnce))
  routes.push({ prefix, load: loadOnce, idle, warmed: false })
  const RouteWrapper = ((props: ComponentProps<C>) =>
    resolved
      ? createElement(resolved as ComponentType<ComponentProps<C>>, props)
      : createElement(Lazy as ComponentType<ComponentProps<C>>, props)) as unknown as C
  return RouteWrapper
}

let skippedChunkErrors = 0

function reloadForNewDeploy(): boolean {
  const key = 'maki.chunk-reload'
  let last = 0
  try {
    last = Number(sessionStorage.getItem(key) ?? 0)
  } catch {
    // Storage can be unavailable in private windows; a missing guard only risks one extra reload.
  }
  if (Date.now() - last < 30_000) return false
  try {
    sessionStorage.setItem(key, String(Date.now()))
  } catch {
    // Same as above.
  }
  window.location.reload()
  return true
}

/**
 * main.tsx's `vite:preloadError` handler. Returns whether it reloads. The event does not say which
 * import failed, and a preload's failure (offline, say) is no stale deploy, so while one is fetching
 * the error is only counted and `realLoad` decides once its own import has failed too.
 */
export function reloadForChunkError(): boolean {
  if (warming > 0) {
    skippedChunkErrors++
    return false
  }
  return reloadForNewDeploy()
}

/**
 * Wraps the loader a `lazy` component imports with when it is used, so a stale-deploy failure that
 * reloadForChunkError skipped because a preload was fetching at the same time still reloads.
 */
export function realLoad<T>(load: () => Promise<T>): () => Promise<T> {
  return () => {
    const skipped = skippedChunkErrors
    return load().catch((error: unknown) => {
      if (skippedChunkErrors !== skipped && reloadForNewDeploy()) return new Promise<T>(() => {})
      throw error
    })
  }
}

/** Whether a speculative fetch should be skipped: the browser asks to save data, or is offline. */
export function skipSpeculativeFetch(): boolean {
  const connection = (navigator as Navigator & { connection?: { saveData?: boolean } }).connection
  return !!connection?.saveData || !navigator.onLine
}

// Safari has no requestIdleCallback. Its stand-in waits for a pause in scrolling and input, since what
// runs here often brings a stylesheet, and each one restyles the whole page.
const QUIET_MS = 500
let lastInput = 0
if (typeof window !== 'undefined' && typeof requestIdleCallback !== 'function') {
  const noteInput = () => {
    lastInput = performance.now()
  }
  for (const type of ['scroll', 'wheel', 'touchmove', 'pointerdown', 'keydown']) {
    document.addEventListener(type, noteInput, { capture: true, passive: true })
  }
}

/** Runs `run` once the browser is idle. Returns a cancel. */
export function whenIdle(run: () => void): () => void {
  if (typeof requestIdleCallback === 'function') {
    const handle = requestIdleCallback(run, { timeout: 3000 })
    return () => cancelIdleCallback(handle)
  }
  let timer = setTimeout(function check() {
    const left = lastInput + QUIET_MS - performance.now()
    if (left > 0) timer = setTimeout(check, left)
    else run()
  }, QUIET_MS)
  return () => clearTimeout(timer)
}

/** Fetches a chunk ahead of use. Resolves to whether it loaded; a failure is left to the real import. */
export function warmChunk(load: () => Promise<unknown>): Promise<boolean> {
  warming++
  return load()
    .then(() => true, () => false)
    .finally(() => {
      warming--
    })
}

function warmRoute(route: RouteChunk): Promise<unknown> {
  if (route.warmed) return Promise.resolve()
  route.warmed = true
  return warmChunk(route.load).then((ok) => {
    if (!ok) route.warmed = false
  })
}

const routeFor = (pathname: string) => {
  let best: RouteChunk | undefined
  for (const route of routes) {
    const hit = pathname === route.prefix || pathname.startsWith(route.prefix.endsWith('/') ? route.prefix : `${route.prefix}/`)
    if (hit && (!best || route.prefix.length > best.prefix.length)) best = route
  }
  return best
}

/** Fetches the chunk of the route `pathname` opens, if it has one and it is not loaded yet. */
export function preloadRoute(pathname: string) {
  if (skipSpeculativeFetch()) return
  const route = routeFor(pathname)
  if (route) void warmRoute(route)
}

/**
 * Resolves the chunk for the initial pathname before React mounts, so direct-entry lazy routes
 * render synchronously without entering Suspense or triggering React's fallback reveal throttle.
 */
export function preloadRouteAsync(pathname: string): Promise<unknown> {
  const route = routeFor(pathname)
  return route ? warmRoute(route) : Promise.resolve()
}

/**
 * Preloads a link's route when a pointer, focus or touch reaches it, which comes before the click
 * by enough for the chunk to be in when the page transition asks for it. Returns a cancel.
 */
export function preloadRoutesOnIntent(): () => void {
  const onIntent = (event: Event) => {
    const link = event.target instanceof Element ? event.target.closest('a[href]') : null
    if (link instanceof HTMLAnchorElement && link.origin === window.location.origin) preloadRoute(link.pathname)
  }
  const types = ['pointerover', 'focusin', 'touchstart'] as const
  const options = { capture: true, passive: true }
  for (const type of types) document.addEventListener(type, onIntent, options)
  return () => {
    for (const type of types) document.removeEventListener(type, onIntent, options)
  }
}

const LATER_IDLE_DELAY_MS = 1600

/**
 * Fetches the `idle` route chunks one at a time while the browser is idle, followed by lower-priority
 * `'later'` routes after a brief settle pause so boot transfer stays untouched. Returns a cancel.
 * Skipped when the browser asks to save data or is offline.
 */
export function preloadRoutes(): () => void {
  if (skipSpeculativeFetch()) return () => {}
  const primary = routes.filter((route) => route.idle === true)
  const secondary = routes.filter((route) => route.idle === 'later')
  let cancelled = false
  let cancelIdle = () => {}
  let laterTimer: ReturnType<typeof setTimeout> | undefined
  const runQueue = (queue: RouteChunk[], i: number, onDone?: () => void) => {
    if (cancelled) return
    if (i >= queue.length) {
      onDone?.()
      return
    }
    cancelIdle = whenIdle(() => {
      if (!cancelled) void warmRoute(queue[i]).finally(() => runQueue(queue, i + 1, onDone))
    })
  }
  runQueue(primary, 0, () => {
    if (cancelled || secondary.length === 0) return
    laterTimer = setTimeout(() => {
      laterTimer = undefined
      runQueue(secondary, 0)
    }, LATER_IDLE_DELAY_MS)
  })
  return () => {
    cancelled = true
    cancelIdle()
    if (laterTimer !== undefined) clearTimeout(laterTimer)
  }
}
