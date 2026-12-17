import { cacheNames, SHELL_CACHE_PREFIX } from '../pwa/contract'
import { isJson, isUnreachable, matchIn, store, tryFetch } from './net'

const SHELL = cacheNames.shell(__BUILD_ID__)
const PRECACHED = new Set(__PRECACHE__)
const ALL_ASSETS = new Set(__ASSETS__)
const NAVIGATION_TIMEOUT_MS = 5000
const SOURCE_ICON_CAP = 500

/**
 * Populates the new shell cache, reusing unchanged content-hashed `/assets/*` entries from
 * earlier shell caches so upgrades only fetch files that actually changed. Any unchanged
 * current-build asset that moved out of precache is copied into `assets` before `activateShell`
 * removes the old shell cache.
 */
export async function installShell(): Promise<void> {
  const cache = await caches.open(SHELL)
  const prevShellNames = (await caches.keys()).filter((name) => name.startsWith(SHELL_CACHE_PREFIX) && name !== SHELL)
  const prevShells = await Promise.all(prevShellNames.map((name) => caches.open(name)))
  const assetsCache = await caches.open(cacheNames.assets)
  const lookupCaches = [...prevShells, assetsCache]

  // Preserve unchanged current-build assets that used to live in an older shell cache (for
  // example lazy reader enhancement chunks) so upgrading never drops them offline.
  for (const prev of prevShells) {
    for (const req of await prev.keys()) {
      const pathname = new URL(req.url).pathname
      if (!ALL_ASSETS.has(pathname) || PRECACHED.has(pathname)) continue
      if (await assetsCache.match(pathname)) continue
      const hit = await prev.match(req)
      if (hit && hit.status === 200) await assetsCache.put(req, hit)
    }
  }

  const toFetch: string[] = []
  for (const url of PRECACHED) {
    if (url.startsWith('/assets/') && lookupCaches.length > 0) {
      let reused = false
      for (const prev of lookupCaches) {
        const hit = await prev.match(url)
        if (hit && hit.status === 200) {
          await cache.put(url, hit)
          reused = true
          break
        }
      }
      if (reused) continue
    }
    toFetch.push(url)
  }

  // Safari fails a whole `addAll` on one bad entry, so missing entries go in small batches.
  for (let i = 0; i < toFetch.length; i += 20) {
    const batch = toFetch.slice(i, i + 20).map((url) => new Request(url, { cache: 'no-cache' }))
    try {
      await cache.addAll(batch)
    } catch {
      await Promise.allSettled(batch.map((request) => cache.add(request)))
    }
  }

  // Activating deletes the previous shell, so an incomplete one must not install: a missing
  // `/index.html` or entry chunk would break every offline launch until the next build. Failing here
  // keeps the old worker and its shell, and the browser tries the update again later.
  for (const url of toFetch) {
    if (!(await cache.match(url))) throw new Error(`Precache incomplete: ${url}`)
  }
}

export async function activateShell(): Promise<void> {
  for (const name of await caches.keys()) {
    if (name.startsWith(SHELL_CACHE_PREFIX) && name !== SHELL) await caches.delete(name)
  }
  const assets = await caches.open(cacheNames.assets)
  for (const request of await assets.keys()) {
    if (!ALL_ASSETS.has(new URL(request.url).pathname)) await assets.delete(request)
  }
}

function isPrecached(url: URL): boolean {
  return url.search === '' && PRECACHED.has(url.pathname)
}

export function isAppNavigation(request: Request, url: URL): boolean {
  if (request.mode !== 'navigate') return false
  return !/^\/(?:api\/|signalr|swagger)/.test(url.pathname)
}

/**
 * Network first, raced against a timeout, so a reachable server always hands out the current
 * index.html and an unreachable one falls back to the precached copy.
 */
export async function navigation(request: Request): Promise<Response> {
  const network = tryFetch(request)
  const timeout = new Promise<null>((resolve) => setTimeout(() => resolve(null), NAVIGATION_TIMEOUT_MS))
  const res = await Promise.race([network, timeout])
  if (res && !isUnreachable(res)) return res
  const cached = await matchIn(SHELL, '/index.html')
  if (cached) return cached
  return (await network) ?? Response.error()
}

async function cacheFirst(event: FetchEvent, cacheName: string, keep: boolean, cap?: number): Promise<Response> {
  const { request } = event
  const cached = await matchIn(cacheName, request.url)
  if (cached) return cached
  const res = await fetch(request)
  if (keep && res.status === 200 && res.type === 'basic') event.waitUntil(store(cacheName, request.url, res.clone(), cap))
  return res
}

/** Static files the shell owns. Undefined when the request is not one of them. */
export function shellRoute(event: FetchEvent, url: URL): Promise<Response> | undefined {
  // A precache entry missing from the shell is stored on its first miss.
  if (isPrecached(url)) return cacheFirst(event, SHELL, true)
  if (url.pathname.startsWith('/assets/')) return cacheFirst(event, cacheNames.assets, true)
  if (url.pathname.startsWith('/source-icons/') || url.pathname.startsWith('/site-icons/')) {
    return cacheFirst(event, cacheNames.meta, true, SOURCE_ICON_CAP)
  }
  if (url.pathname === '/initialize.json') return initialize(event)
  return undefined
}

async function initialize(event: FetchEvent): Promise<Response> {
  const { request } = event
  const res = await tryFetch(request)
  if (res && !isUnreachable(res)) {
    if (res.status === 200 && isJson(res)) event.waitUntil(store(cacheNames.meta, request.url, res.clone()))
    return res
  }
  const cached = await matchIn(cacheNames.meta, request.url)
  if (cached) return cached
  return res ?? Response.error()
}
