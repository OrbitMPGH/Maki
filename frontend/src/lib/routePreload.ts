import { lazy, type ComponentType } from 'react'

const loaders: (() => Promise<unknown>)[] = []
let preloading = false
let warming = 0

/**
 * `lazy`, and a place in the idle preload. A route whose chunk is still on the network when it is
 * opened holds up the page transition (lib/pageTransition.ts) until it gives up, and the page then
 * lands without one, so every route's chunk is fetched once the app has settled.
 */
export function lazyRoute<C extends ComponentType>(load: () => Promise<{ default: C }>) {
  loaders.push(load)
  return lazy(load)
}

/**
 * True while the idle preload is fetching. A chunk it fails to fetch (offline, say) is no stale
 * deploy, so main.tsx's reload-on-missing-chunk handler leaves it to the real navigation.
 */
export const preloadingRoutes = () => preloading || warming > 0

/** Whether a speculative fetch should be skipped: the browser asks to save data, or is offline. */
export function skipSpeculativeFetch(): boolean {
  const connection = (navigator as Navigator & { connection?: { saveData?: boolean } }).connection
  return !!connection?.saveData || !navigator.onLine
}

/** Runs `run` once the browser is idle. Returns a cancel. Safari has no requestIdleCallback. */
export function whenIdle(run: () => void): () => void {
  if (typeof requestIdleCallback === 'function') {
    const handle = requestIdleCallback(run, { timeout: 3000 })
    return () => cancelIdleCallback(handle)
  }
  const timer = setTimeout(run, 500)
  return () => clearTimeout(timer)
}

/** Fetches a chunk ahead of use. A failure is left to the real import, like the idle preload's. */
export function warmChunk(load: () => Promise<unknown>): Promise<void> {
  warming++
  return load()
    .then(() => {}, () => {})
    .finally(() => {
      warming--
    })
}

/**
 * Fetches the route chunks one at a time while the browser is idle. Returns a cancel. Skipped when
 * the browser asks to save data: those pages then open without their transition.
 */
export function preloadRoutes(): () => void {
  const connection = (navigator as Navigator & { connection?: { saveData?: boolean } }).connection
  if (connection?.saveData) return () => {}
  let cancelled = false
  const next = (i: number) => {
    if (cancelled || i >= loaders.length) {
      preloading = false
      return
    }
    whenIdle(() => {
      if (cancelled) return
      preloading = true
      loaders[i]()
        .catch(() => {})
        .finally(() => next(i + 1))
    })
  }
  next(0)
  return () => {
    cancelled = true
    preloading = false
  }
}
