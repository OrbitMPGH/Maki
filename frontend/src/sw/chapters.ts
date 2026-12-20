import { cacheNames } from '../pwa/contract'
import { isJson, isUnreachable, markOffline, matchIn, offlineResponse, store, tryFetch } from './net'
import { apiPath, noteStatus, passThrough } from './data'
import { currentUser, userGeneration } from './user'

const MANIFEST = /^reader\/chapter\/\d+$/
const PAGE = /^reader\/chapter\/\d+\/page\/\d+$/
const THUMB = /^reader\/chapter\/\d+\/thumb\/\d+$/

async function refreshSaved(cacheName: string, url: string, live: Response): Promise<void> {
  const saved = await matchIn(cacheName, url)
  if (!saved) return
  try {
    const [before, now] = (await Promise.all([saved.json(), live.clone().json()])) as { pageVersion?: unknown }[]
    if (before.pageVersion === now.pageVersion) await store(cacheName, url, live)
  } catch {
  }
}

async function manifest(event: FetchEvent): Promise<Response> {
  const { request } = event
  const before = await currentUser()
  const since = userGeneration()
  const res = await tryFetch(request)
  if (res && !isUnreachable(res)) {
    noteStatus(res, since)
    const userId = await currentUser()
    if (userId !== null && userId === before && res.status === 200 && isJson(res)) {
      event.waitUntil(store(cacheNames.data(userId), request.url, res.clone()))
      event.waitUntil(refreshSaved(cacheNames.chapters(userId), request.url, res.clone()))
    }
    return res
  }
  const userId = await currentUser()
  if (userId !== null) {
    const saved = await matchIn(cacheNames.chapters(userId), request.url)
    if (saved) return markOffline(saved)
  }
  return offlineResponse()
}

function pageVariants(url: string): string[] {
  const parsed = new URL(url)
  const join = parsed.search ? '&' : '?'
  if (!parsed.searchParams.has('avif')) return [url, `${url}${join}avif=nogrid`, `${url}${join}avif=none`]
  parsed.searchParams.delete('avif')
  return [url, parsed.toString()]
}

async function savedPage(cacheName: string, url: string): Promise<Response | undefined> {
  for (const variant of pageVariants(url)) {
    const saved = await matchIn(cacheName, variant)
    if (saved) return saved
  }
  return undefined
}

async function page(event: FetchEvent): Promise<Response> {
  const userId = await currentUser()
  if (userId !== null) {
    const saved = await savedPage(cacheNames.chapters(userId), event.request.url)
    if (saved) return saved
  }
  return passThrough(event.request)
}

async function thumb(event: FetchEvent, url: URL): Promise<Response> {
  const since = userGeneration()
  const res = await tryFetch(event.request)
  if (res && !isUnreachable(res)) { noteStatus(res, since); return res }
  const userId = await currentUser()
  if (userId !== null) {
    const full = `${url.origin}${url.pathname.replace('/thumb/', '/page/')}${url.search}`
    const saved = await savedPage(cacheNames.chapters(userId), full)
    if (saved) return markOffline(saved)
  }
  return offlineResponse()
}

export function chapterRoute(event: FetchEvent, url: URL): Promise<Response> | undefined {
  const path = apiPath(url)
  if (path === null) return undefined
  if (MANIFEST.test(path)) return manifest(event)
  if (PAGE.test(path)) return page(event)
  if (THUMB.test(path)) return thumb(event, url)
  return undefined
}
