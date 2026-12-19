import { http, HttpResponse, type HttpHandler } from 'msw'
import type { BookmarkDto, ReaderCredits, ResolvedReaderPrefs } from '../../src/api/reader'
import type { ReaderPrefs } from '../../src/pages/reader/prefs'
import type { DiscoverPreset, DiscoverSearchResponse, HiddenContent, RecommendationFilters, SearchDefaults, TagOption } from '../../src/api/hooks'
import type { SeriesDto } from '../../src/api/types'
import { adminMe, api, emptyApi, failApi, failWith, getRoutes, hoursAgo, okRoutes, postJson, putJson } from './api'
import { catalogue } from './shared'
import {
  catalogueDetail, catalogueItems, chapters, librarySeries, librarySeriesList, librarySettings,
  readerSettings, readingProfiles, rootFolders, seriesRequest, upgradeProfiles,
} from './entry/fixtures'

const readerHandlers: HttpHandler[] = [
  ...getRoutes({
    '/reader/chapter/:id/recap': { page: null, offset: null },
    '/reader/chapter/:id/credits': { headPages: 0, headOffset: 0, tailPages: 0, tailOffset: 0, pageVersion: 'v1' } satisfies ReaderCredits,
    '/series/:id/rating-checkpoint': { checkpoint: null, provisionalRating: null },
    '/reader/used': { used: true, kavita: false },
    '/readingprofiles': readingProfiles,
    '/settings/reader': readerSettings,
  }),
  ...okRoutes('put', ['/reader/chapter/:id/progress', '/reader/series/:id/page-width']),
  ...okRoutes('post', ['/series/:id/rate-hint/dismiss', '/reader/chapter/:id/credits/warm', '/series/:id/rating-checkpoint/dismiss', '/reader/chapter/:id/read', '/reader/chapter/:id/unread']),
  emptyApi('delete', '/reader/enhance'),
  failApi('get', '/reader/chapter/:id/ending', 404, 'This chapter has no readable file.', 'error.reader.noFile'),
  putJson('/reader/chapter/:id/bookmark/:page', { bookmarked: true }),
  http.get(api('/reader/chapter/:id'), ({ params }) => {
    const manifest = chapters[Number(params.id)]
    return manifest ? HttpResponse.json(manifest) : failWith(404, 'This chapter has no readable file.', 'error.reader.noFile')
  }),
  http.post(api('/reader/chapters/versions'), async ({ request }) =>
    HttpResponse.json(((await request.json()) as { ids: number[] }).ids.map((id) => ({ id, pageVersion: 'v1' }))),
  ),
  http.put(api('/series/:id/rating/provisional'), async ({ request }) =>
    HttpResponse.json({ rating: null, provisionalRating: ((await request.json()) as { rating: number | null }).rating }),
  ),
  http.get(api('/reader/chapter/:id/bookmarks'), ({ params }) =>
    HttpResponse.json([
      { id: 1, chapterId: Number(params.id), pageIndex: 3, createdAt: hoursAgo(5) },
      { id: 2, chapterId: Number(params.id), pageIndex: 9, createdAt: hoursAgo(5) },
    ] satisfies BookmarkDto[]),
  ),
  http.post(api('/reader/chapter/:id/enhance'), async ({ request }) =>
    HttpResponse.json({ pages: ((await request.json()) as { pages: number[] }).pages.map((page) => ({ page, state: 'queued' })) }),
  ),
  http.put(api('/readingprofiles/:id'), async ({ request, params }) =>
    HttpResponse.json({ id: Number(params.id), ...((await request.json()) as { name: string; prefs: ReaderPrefs; seriesTypes: string[] }) }),
  ),
  http.put(api('/reader/series/:id/prefs'), async ({ request }) =>
    HttpResponse.json({ prefs: ((await request.json()) as { prefs: ReaderPrefs }).prefs, source: 'Series', profileId: null, pinnedProfileId: null, autoProfileId: 1 } satisfies ResolvedReaderPrefs),
  ),
  http.put(api('/reader/series/:id/profile'), async ({ request }) => {
    const { profileId } = (await request.json()) as { profileId: number | null }
    const profile = readingProfiles.find((p) => p.id === profileId) ?? readingProfiles[0]
    return HttpResponse.json({ prefs: profile.prefs, source: 'Profile', profileId: profile.id, pinnedProfileId: profileId, autoProfileId: 1 } satisfies ResolvedReaderPrefs)
  }),
  http.put(api('/settings/reader'), async ({ request }) => HttpResponse.json({ ...readerSettings, ...((await request.json()) as object) })),
]

export const entryHandlers: HttpHandler[] = [...readerHandlers, postJson('/auth/setup', adminMe)]

const tagOptions: TagOption[] = [
  { name: 'Found Family', path: '', count: 812, hasSubtags: false },
  { name: 'Workplace', path: 'Setting', count: 640, hasSubtags: false },
  { name: 'School', path: 'Setting', count: 2210, hasSubtags: true },
]

const filtered = (filters: RecommendationFilters | undefined) => {
  const genres = filters?.genres ?? []
  return catalogueItems.filter((item) => {
    const entry = catalogue.find((c) => String(c.mangaBakaId) === item.providerId)
    return entry != null && genres.every((g) => entry.genres.includes(g))
  })
}

export const addSeriesHandlers: HttpHandler[] = [
  ...getRoutes({
    '/series': librarySeriesList, '/recommendations/discover/searchdefaults': {} satisfies SearchDefaults,
    '/recommendations/discover/hidden': { terms: [] } satisfies HiddenContent, '/discover/filters': [] satisfies DiscoverPreset[],
    '/recommendations/tags': tagOptions, '/recommendations/tags/levels': { counts: { any: 2210, defining: 1180, core: 420 } },
    '/rootfolder': rootFolders, '/settings/library': librarySettings, '/upgrade-profiles': upgradeProfiles, '/requests': [],
  }),
  putJson('/recommendations/discover/searchdefaults'),
  failApi('get', '/recommendations/feedback/:id', 404, 'No feedback', 'error.feedback.none'),
  http.post(api('/recommendations/discover/feed'), async ({ request }) => {
    const body = (await request.json()) as { filters?: RecommendationFilters; limit?: number }
    return HttpResponse.json(filtered(body.filters).slice(0, body.limit ?? 60))
  }),
  http.post(api('/recommendations/discover/search'), async ({ request }) => {
    const body = (await request.json()) as { query: string; filters?: RecommendationFilters }
    const needle = body.query.trim().toLowerCase()
    const items = filtered(body.filters).filter((item) => item.title.toLowerCase().includes(needle) || (item.description ?? '').toLowerCase().includes(needle))
    return HttpResponse.json({ mode: 'title', items, fallback: null } satisfies DiscoverSearchResponse)
  }),
  http.post(api('/recommendations/discover/count'), async ({ request }) =>
    HttpResponse.json({ count: filtered(((await request.json()) as { filters?: RecommendationFilters }).filters).length }),
  ),
  http.get(api('/recommendations/detail/:id'), ({ params }) => {
    const entry = catalogue.find((c) => String(c.mangaBakaId) === params.id)
    return entry ? HttpResponse.json(catalogueDetail(entry)) : failWith(404, 'Not found')
  }),
  http.post(api('/requests'), async ({ request }) => {
    const body = (await request.json()) as { metadataProviderId: string; chapterStart: number | null; chapterEnd: number | null; note: string | null }
    const entry = catalogue.find((c) => String(c.mangaBakaId) === body.metadataProviderId) ?? catalogue[0]
    return HttpResponse.json(seriesRequest(entry, { chapterStart: body.chapterStart, chapterEnd: body.chapterEnd, note: body.note }))
  }),
  http.post(api('/series'), async ({ request }) => {
    const body = (await request.json()) as { metadataProviderId: string }
    const entry = catalogue.find((c) => String(c.mangaBakaId) === body.metadataProviderId) ?? catalogue[2]
    return HttpResponse.json({ ...librarySeries(entry), warnings: [] } satisfies SeriesDto)
  }),
]

export const requestOnlyHandlers: HttpHandler[] = [
  http.get(api('/requests'), () =>
    HttpResponse.json([
      seriesRequest(catalogue[8], { id: 40, status: 'Pending' }),
      seriesRequest(catalogue[10], { id: 41, status: 'Rejected', resolutionNote: 'Already coming through another title.' }),
    ]),
  ),
]
