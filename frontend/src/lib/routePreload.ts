import { createElement, lazy, type ComponentProps, type ComponentType } from 'react'

type IdlePriority = false | true | 'later'
interface RouteChunk { prefix: string; load: () => Promise<unknown>; idle: IdlePriority; warmed: boolean }
const routes: RouteChunk[] = []
let warming = 0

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
        (mod) => { resolved = mod.default; return mod },
        (err) => { pending = null; throw err },
      )
    }
    return pending
  }
  const Lazy = lazy(realLoad(loadOnce))
  routes.push({ prefix, load: loadOnce, idle, warmed: false })
  const RouteWrapper = ((props: ComponentProps<C>) =>
    resolved ? createElement(resolved as ComponentType<ComponentProps<C>>, props) : createElement(Lazy as ComponentType<ComponentProps<C>>, props)) as unknown as C
  return RouteWrapper
}
let skippedChunkErrors = 0

function reloadForNewDeploy(): boolean {
  const key = 'maki.chunk-reload'
  let last = 0
  try { last = Number(sessionStorage.getItem(key) ?? 0) } catch {
  }
  if (Date.now() - last < 30_000) return false
  try { sessionStorage.setItem(key, String(Date.now())) } catch {
  }
  window.location.reload()
  return true
}

export function reloadForChunkError(): boolean {
  if (warming > 0) { skippedChunkErrors++; return false }
  return reloadForNewDeploy()
}

export function realLoad<T>(load: () => Promise<T>): () => Promise<T> {
  return () => {
    const skipped = skippedChunkErrors
    return load().catch((error: unknown) => {
      if (skippedChunkErrors !== skipped && reloadForNewDeploy()) return new Promise<T>(() => {})
      throw error
    })
  }
}

export function skipSpeculativeFetch(): boolean {
  const connection = (navigator as Navigator & { connection?: { saveData?: boolean } }).connection
  return !!connection?.saveData || !navigator.onLine
}

export function whenIdle(run: () => void): () => void {
  if (typeof requestIdleCallback === 'function') { const handle = requestIdleCallback(run, { timeout: 3000 }); return () => cancelIdleCallback(handle) }
  const timer = setTimeout(run, 500)
  return () => clearTimeout(timer)
}

export function warmChunk(load: () => Promise<unknown>): Promise<boolean> { warming++; return load() .then(() => true, () => false) .finally(() => { warming-- }) }

function warmRoute(route: RouteChunk): Promise<unknown> {
  if (route.warmed) return Promise.resolve()
  route.warmed = true
  return warmChunk(route.load).then((ok) => { if (!ok) route.warmed = false })
}
const routeFor = (pathname: string) => {
  let best: RouteChunk | undefined
  for (const route of routes) {
    const hit = pathname === route.prefix || pathname.startsWith(route.prefix.endsWith('/') ? route.prefix : `${route.prefix}/`)
    if (hit && (!best || route.prefix.length > best.prefix.length)) best = route
  }
  return best
}

export function preloadRoute(pathname: string) {
  if (skipSpeculativeFetch()) return
  const route = routeFor(pathname)
  if (route) void warmRoute(route)
}

export function preloadRouteAsync(pathname: string): Promise<unknown> { const route = routeFor(pathname); return route ? warmRoute(route) : Promise.resolve() }

export function preloadRoutesOnIntent(): () => void {
  const onIntent = (event: Event) => {
    const link = event.target instanceof Element ? event.target.closest('a[href]') : null
    if (link instanceof HTMLAnchorElement && link.origin === window.location.origin) preloadRoute(link.pathname)
  }
  const types = ['pointerover', 'focusin', 'touchstart'] as const
  const options = { capture: true, passive: true }
  for (const type of types) document.addEventListener(type, onIntent, options)
  return () => { for (const type of types) document.removeEventListener(type, onIntent, options) }
}
const LATER_IDLE_DELAY_MS = 1600

export function preloadRoutes(): () => void {
  if (skipSpeculativeFetch()) return () => {}
  const primary = routes.filter((route) => route.idle === true)
  const secondary = routes.filter((route) => route.idle === 'later')
  let cancelled = false
  let cancelIdle = () => {}
  let laterTimer: ReturnType<typeof setTimeout> | undefined
  const runQueue = (queue: RouteChunk[], i: number, onDone?: () => void) => {
    if (cancelled) return
    if (i >= queue.length) { onDone?.(); return }
    cancelIdle = whenIdle(() => { if (!cancelled) void warmRoute(queue[i]).finally(() => runQueue(queue, i + 1, onDone)) })
  }
  runQueue(primary, 0, () => {
    if (cancelled || secondary.length === 0) return
    laterTimer = setTimeout(() => { laterTimer = undefined; runQueue(secondary, 0) }, LATER_IDLE_DELAY_MS)
  })
  return () => {
    cancelled = true
    cancelIdle()
    if (laterTimer !== undefined) clearTimeout(laterTimer)
  }
}
