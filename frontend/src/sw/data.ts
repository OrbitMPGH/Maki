import { cacheNames } from '../pwa/contract'
import { isImage, isJson, isUnreachable, markOffline, matchIn, offlineResponse, store, tryFetch } from './net'
import { currentUser, setUser, userGeneration } from './user'

const API = '/api/v1/'
const DATA_CAP = 2000
const COVER_CAP = 3000
const READ_ALLOWLIST: RegExp[] = [
  /^auth\/me$/, /^bootstrap$/, /^library\/bundle$/, /^series$/, /^series\/lookup$/, /^series\/\d+$/, /^series\/\d+\/page$/, /^series\/\d+\/chapter-summary$/,
  /^series\/\d+\/files\/summary$/, /^chapter$/, /^reader\/used$/, /^reader\/series\/\d+\/(?:progress|continue)$/, /^reader\/chapter\/\d+\/bookmarks$/, /^home(?:\/[\w-]+)*$/,
  /^rails$/, /^rails\/\d+\/items$/, /^rootfolder$/, /^tags$/, /^library\/filters$/, /^settings\/(?:ui|reader|setup)$/, /^readingprofiles$/, /^inbox\/unread-count$/,
]

export function apiPath(url: URL): string | null { return url.pathname.startsWith(API) ? url.pathname.slice(API.length) : null }

export function noteStatus(res: Response, since: number): void { if (res.status === 401 && since === userGeneration()) void setUser(null) }

export async function networkFirst(
  event: FetchEvent,
  cacheName: ((userId: number) => string) | null,
  accept: (res: Response) => boolean = isJson,
  onLive?: (res: Response, since: number) => Promise<boolean>,
): Promise<Response> {
  const { request } = event
  const before = await currentUser()
  const since = userGeneration()
  const res = await tryFetch(request)
  if (res && !isUnreachable(res)) {
    noteStatus(res, since)
    if (onLive) {
      const accepted = await onLive(res, since)
      const userId = await currentUser()
      if (cacheName && userId !== null && (userId === before || accepted) && res.status === 200 && accept(res)) {
        event.waitUntil(store(cacheName(userId), request.url, res.clone(), DATA_CAP))
      }
      return res
    }
    const userId = await currentUser()
    const sameUser = userId === before
    if (cacheName && userId !== null && sameUser && res.status === 200 && accept(res)) { event.waitUntil(store(cacheName(userId), request.url, res.clone(), DATA_CAP)) }
    return res
  }
  const userId = await currentUser()
  if (cacheName && userId !== null) {
    const cached = await matchIn(cacheName(userId), request.url)
    if (cached) return markOffline(cached)
  }
  return offlineResponse()
}

async function learnUser(res: Response, since: number): Promise<boolean> {
  if (res.status !== 200 || !isJson(res) || since !== userGeneration()) return false
  try {
    const body = (await res.clone().json()) as { id?: unknown; me?: { id?: unknown } | null }
    if (since !== userGeneration()) return false
    const id = typeof body.id === 'number' ? body.id : typeof body.me?.id === 'number' ? body.me.id : null
    if (id !== null) { await setUser(id); return true }
  } catch {
  }
  return false
}

async function cover(event: FetchEvent): Promise<Response> {
  const { request } = event
  const userId = await currentUser()
  if (userId === null) return passThrough(request)
  const cached = await matchIn(cacheNames.covers(userId), request.url)
  if (cached) return cached
  const since = userGeneration()
  const res = await tryFetch(request)
  if (!res || isUnreachable(res)) {
    const full = request.url.replace('/cover-sm.jpg', '/cover.jpg')
    const fallback = full !== request.url ? await matchIn(cacheNames.covers(userId), full) : undefined
    return fallback ?? offlineResponse()
  }
  noteStatus(res, since)
  if (res.status === 200 && isImage(res)) { event.waitUntil(store(cacheNames.covers(userId), request.url, res.clone(), COVER_CAP)) }
  return res
}

export async function passThrough(request: Request): Promise<Response> {
  const since = userGeneration()
  const res = await tryFetch(request)
  if (!res || isUnreachable(res)) return offlineResponse()
  noteStatus(res, since)
  return res
}

export function dataRoute(event: FetchEvent, url: URL): Promise<Response> | undefined {
  const path = apiPath(url)
  if (path === null) return undefined
  if (path === 'auth/me' || path === 'bootstrap') return networkFirst(event, cacheNames.data, isJson, learnUser)
  if (path.startsWith('mediacover/')) return cover(event)
  if (READ_ALLOWLIST.some((re) => re.test(path))) return networkFirst(event, cacheNames.data)
  return passThrough(event.request)
}
