import { http, HttpResponse, type HttpHandler } from 'msw'
import type { RecommendationItem } from '../../src/api/hooks'
import type { RemovedShortlistEntry, ShortlistEntry, ShortlistIdsResponse, ShortlistList } from '../../src/api/shortlist'
import { api, daysAgo, emptyApi, getRoutes, okRoutes } from './api'
import { catalogueItem } from './discover/fixtures'

const BASE_ID = 30000
const noContent = () => new HttpResponse(null, { status: 204 })
const itemFor = (id: number) => catalogueItem(((id - BASE_ID) % 1000 + 1000) % 1000)

export const shortlistEntry = (item: RecommendationItem, overrides: Partial<Omit<ShortlistEntry, 'item'>> = {}): ShortlistEntry => ({
  mangaBakaId: Number(item.providerId), title: item.title, item, type: 'manga', hasAnime: false, note: null,
  savedFrom: 'other', savedFromDetail: null, createdAtUtc: daysAgo(10), statusChange: null, newChapters: null, library: null, ...overrides,
})

const entry = (n: number, overrides: Partial<Omit<ShortlistEntry, 'item'>> = {}, item: Partial<RecommendationItem> = {}) =>
  shortlistEntry({ ...catalogueItem(n), ...item }, overrides)

export const changedEntry = entry(6, { note: 'Wait for the ending before starting.', savedFrom: 'rail:trending', createdAtUtc: daysAgo(70), statusChange: { from: 'Ongoing', to: 'Completed' }, newChapters: 12, hasAnime: true }, { status: 'Completed' })
export const hiatusEntry = entry(7, { savedFrom: 'importlist', savedFromDetail: 'AniList', createdAtUtc: daysAgo(400), statusChange: { from: 'Ongoing', to: 'Hiatus' }, type: 'manhwa' })
export const ongoingEntry = entry(3, { savedFrom: 'search', createdAtUtc: daysAgo(20), newChapters: 14 })
export const oldCompletedEntry = entry(10, { note: 'Recommended by a friend.', savedFrom: 'creator', savedFromDetail: 'Haruka Ono', createdAtUtc: daysAgo(200), hasAnime: true })
export const inLibraryEntry = entry(0, { savedFrom: 'rail:recent', createdAtUtc: daysAgo(5), library: { seriesId: 3, archived: false } })
export const hiddenLibraryEntry = entry(12, { savedFrom: 'catalogue', createdAtUtc: daysAgo(3), library: { seriesId: null, archived: false } })
export const removedEntry: ShortlistEntry = {
  mangaBakaId: 99999, title: 'Vanished Title', item: null, type: null, hasAnime: false, note: null,
  savedFrom: 'other', savedFromDetail: null, createdAtUtc: daysAgo(30), statusChange: null, newChapters: null, library: null,
}
export const recentEntry = entry(14, { savedFrom: 'rail:popular', createdAtUtc: daysAgo(2), hasAnime: true })

export const shortlistEntries: ShortlistEntry[] = [changedEntry, hiatusEntry, ongoingEntry, oldCompletedEntry, inLibraryEntry, hiddenLibraryEntry, removedEntry, recentEntry]

const idsOf = (list: ShortlistEntry[]): ShortlistIdsResponse => ({
  ids: [...new Set(list.flatMap((e) => [e.mangaBakaId, ...(e.item ? [Number(e.item.providerId)] : [])]))],
  count: list.length,
})

export const shortlistHandlers: HttpHandler[] = [
  ...getRoutes({ '/shortlist/ids': { ids: [], count: 0 } satisfies ShortlistIdsResponse, '/shortlist': { catalogueAvailable: true, entries: [] } satisfies ShortlistList }),
  emptyApi('put', '/shortlist/:id'), emptyApi('patch', '/shortlist/:id'), emptyApi('delete', '/shortlist/:id'),
  ...okRoutes('post', ['/shortlist/:id/acknowledge', '/shortlist/:id/restore']),
]

export const shortlistNoDumpHandlers: HttpHandler[] = getRoutes({
  '/shortlist/ids': { ids: [], count: 0 } satisfies ShortlistIdsResponse,
  '/shortlist': { catalogueAvailable: false, entries: [] } satisfies ShortlistList,
})

export function shortlistMock(initial: ShortlistEntry[]) {
  let list = initial.map((e) => ({ ...e }))
  const find = (id: number) => list.find((e) => e.mangaBakaId === id || e.item?.providerId === String(id))
  const add = (id: number, fields: Pick<ShortlistEntry, 'note' | 'savedFrom' | 'savedFromDetail' | 'createdAtUtc'>) => {
    if (!find(id)) list = [...list, shortlistEntry(itemFor(id), { mangaBakaId: id, ...fields })]
  }
  const handlers: HttpHandler[] = [
    http.get(api('/shortlist/ids'), () => HttpResponse.json(idsOf(list))),
    http.get(api('/shortlist'), () => HttpResponse.json({ catalogueAvailable: true, entries: list } satisfies ShortlistList)),
    http.put(api('/shortlist/:id'), async ({ params, request }) => {
      const body = (await request.json()) as { savedFrom: string; savedFromDetail?: string; note?: string }
      add(Number(params.id), { note: body.note ?? null, savedFrom: body.savedFrom, savedFromDetail: body.savedFromDetail ?? null, createdAtUtc: new Date().toISOString() })
      return noContent()
    }),
    http.patch(api('/shortlist/:id'), async ({ params, request }) => {
      const target = find(Number(params.id))
      if (target) target.note = ((await request.json()) as { note: string }).note.trim() || null
      return noContent()
    }),
    http.post(api('/shortlist/:id/acknowledge'), ({ params }) => {
      const target = find(Number(params.id))
      if (target) { target.statusChange = null; target.newChapters = null }
      return noContent()
    }),
    http.delete(api('/shortlist/:id'), ({ params }) => {
      const target = find(Number(params.id))
      if (!target) return noContent()
      list = list.filter((e) => e !== target)
      return HttpResponse.json({
        mangaBakaId: target.mangaBakaId, title: target.title, note: target.note, savedFrom: target.savedFrom,
        savedFromDetail: target.savedFromDetail, savedStatus: target.item?.status ?? null,
        savedTotalChapters: target.item?.totalChapters ?? null, createdAtUtc: target.createdAtUtc,
      } satisfies RemovedShortlistEntry)
    }),
    http.post(api('/shortlist/:id/restore'), async ({ params, request }) => {
      const body = (await request.json()) as RemovedShortlistEntry
      add(Number(params.id), { note: body.note, savedFrom: body.savedFrom, savedFromDetail: body.savedFromDetail, createdAtUtc: body.createdAtUtc })
      return noContent()
    }),
  ]
  return { handlers, reset: () => { list = initial.map((e) => ({ ...e })) }, snapshot: () => list }
}
