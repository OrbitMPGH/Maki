import { OFFLINE_CODE, OFFLINE_HEADER } from '../pwa/contract'

export function isUnreachable(res: Response): boolean {
  if (res.status !== 502 && res.status !== 504) return false
  return !(res.headers.get('Content-Type') ?? '').includes('application/json')
}

export async function tryFetch(request: Request): Promise<Response | null> { try { return await fetch(request) } catch { return null } }

export function offlineResponse(): Response {
  return new Response(JSON.stringify({ code: OFFLINE_CODE }), { status: 503, headers: { 'Content-Type': 'application/json', [OFFLINE_HEADER]: '1' } })
}

export function markOffline(res: Response): Response {
  const headers = new Headers(res.headers)
  headers.set(OFFLINE_HEADER, '1')
  return new Response(res.body, { status: res.status, statusText: res.statusText, headers })
}

export function isJson(res: Response): boolean { return (res.headers.get('Content-Type') ?? '').includes('application/json') }

export function isImage(res: Response): boolean { return (res.headers.get('Content-Type') ?? '').startsWith('image/') }

export async function matchIn(cacheName: string, url: string): Promise<Response | undefined> {
  const cache = await caches.open(cacheName)
  return cache.match(url, { ignoreVary: true })
}
const TRIM_EVERY = 25
const sinceTrim = new Map<string, number>()

export async function store(cacheName: string, url: string, res: Response, cap?: number): Promise<void> {
  try {
    const cache = await caches.open(cacheName)
    try { await cache.put(url, res) } catch (err) {
      if (cap !== undefined && err instanceof DOMException && err.name === 'QuotaExceededError') { sinceTrim.set(cacheName, 0); await trimTo(cache, cap) }
      return
    }
    if (cap === undefined) return
    const count = (sinceTrim.get(cacheName) ?? TRIM_EVERY - 1) + 1
    if (count < TRIM_EVERY) { sinceTrim.set(cacheName, count); return }
    sinceTrim.set(cacheName, 0)
    await trimTo(cache, cap)
  } catch {
  }
}

async function trimTo(cache: Cache, cap: number): Promise<void> {
  const keys = await cache.keys()
  for (const key of keys.slice(0, Math.max(0, keys.length - cap))) await cache.delete(key)
}
