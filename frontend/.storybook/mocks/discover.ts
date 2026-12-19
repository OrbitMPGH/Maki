import { http, HttpResponse, type HttpHandler } from 'msw'
import type {
  CreatorProfile, CreatorRequest, DiscoverFeedRequest, DiscoverPreset, DiscoverSearchRequest,
  DiscoverSearchResponse, LibrarySettings, SearchDefaults,
} from '../../src/api/hooks'
import type { FeedbackMutation, FeedbackState } from '../../src/api/recommendationFeedback'
import type { FollowedCreators } from '../../src/api/following'
import type { CreateSeriesRequestBody, SeriesRequest } from '../../src/api/requests'
import type { MetadataSearchResult, RootFolder, SeriesDto } from '../../src/api/types'
import { DEFAULT_PREFS } from '../../src/pages/reader/prefs'
import { api, cover, emptyApi, failWith, getPutRoutes, getRoutes, hoursAgo, okRoutes, postJson, putJson } from './api'
import { librarySeries } from './home/fixtures'
import {
  animeSignals, catalogueItem, catalogueRails, cohortRail, creatorWorks, detailFor, discoverRails,
  emptyRecommendationDefaults, feedbackLab, feedbackStates, followedCreators, followingItems, genreRails,
  hiddenContent, indexStatusReady, presets, previewReady, rabbitHoleFor, readingBehaviour, recentRail,
  recommendationsPage, scoreShares, searchDefaults, seedTitles, seriesReviews, sideInterestRails,
  signalOverrides, tagLevels, tagOptions, tasteInsights, tasteProfile,
} from './discover/fixtures'

export * from './discover/fixtures'

const everyRail = [...discoverRails, ...genreRails]

function feedItems(body: DiscoverFeedRequest) {
  if (body.filters?.credits?.length) return followingItems
  const match = everyRail.find((r) => r.feed === body.feed && (r.genre ?? null) === (body.genre ?? null))
  const pool = match?.items ?? catalogueRails[0].items
  const sorted = body.sort === 'newest' ? [...pool].sort((a, b) => (b.year ?? 0) - (a.year ?? 0)) : pool
  const start = body.offset ?? 0
  return sorted.slice(start, start + (body.limit ?? 40))
}

function searchItems(body: DiscoverSearchRequest): DiscoverSearchResponse {
  const words = body.query.toLowerCase().split(/\s+/).filter(Boolean)
  const hits = seedTitles
    .map((s, n) => ({ s, n }))
    .filter(({ s }) => words.some((w) => `${s.title} ${s.blurb} ${s.author}`.toLowerCase().includes(w)))
    .map(({ n }) => catalogueItem(n))
  const author = seedTitles.find((s) => body.query.toLowerCase().includes(s.author.toLowerCase().split(' ')[0]))
  return {
    mode: body.engine === 'title' ? 'title' : 'semantic', items: hits,
    credits: author ? [{ name: author.author, roles: ['author'], workCount: seedTitles.filter((s) => s.author === author.author).length }] : null,
  }
}

const feedbackEffect: Record<string, string> = {
  like: 'positive-title', dislike: 'negative-taste', hide: 'negative-title', dismiss: 'temporary', 'mark-exposed': 'neutral-exposure',
}

export function feedbackMutation(id: number, action: string, medium?: string): FeedbackMutation {
  const state: FeedbackState = {
    mangaBakaId: id,
    suppression: action === 'hide' || action === 'dislike' ? 'hidden' : action === 'dismiss' ? 'dismissed' : 'none',
    exposure: action === 'mark-exposed' ? [medium ?? 'manga'] : [], dismissedUntilUtc: null, revision: 2,
    title: null, sentiment: action === 'like' ? 'liked' : action === 'dislike' ? 'disliked' : 'none',
    coverUrl: null, genres: null, updatedAtUtc: hoursAgo(0),
  }
  return {
    changed: true, eventId: 900 + id, state, feedbackRevision: 8, signalRevision: 3,
    queueEffect: state.suppression === 'none' ? 'unchanged' : 'suppressed',
    tasteEffect: 'unchanged', feedbackEffect: feedbackEffect[action] ?? 'neutral', shortlistRemoved: false,
  }
}

let currentFollowedCreators: FollowedCreators = followedCreators
export function resetDiscoverMockState() {
  currentFollowedCreators = followedCreators
}

export const discoverHandlers: HttpHandler[] = [
  ...getRoutes({
    '/recommendations/discover': discoverRails, '/recommendations/score-shares': scoreShares,
    '/recommendations/discover/recent': recentRail, '/recommendations/discover/side-interests': sideInterestRails,
    '/recommendations/discover/genres': genreRails, '/recommendations/discover/following': () => currentFollowedCreators,
    '/recommendations/tags': tagOptions, '/recommendations/reviews': seriesReviews, '/recommendations/reviews/:id': seriesReviews,
    '/recommendations/taste-profile': tasteProfile, '/recommendations/taste-insights': tasteInsights,
    '/recommendations/reading-behaviour': readingBehaviour, '/recommendations/feedback-lab': feedbackLab,
    '/recommendations/feedback/activity': feedbackLab.activity,
    '/recommendations/feedback': { items: feedbackStates, nextCursor: null, feedbackRevision: 7, signalRevision: 3 },
    '/recommendations/signal-overrides': signalOverrides, '/recommendations/anime-signals': animeSignals,
    '/discover/filters': presets, '/settings/recommendations': indexStatusReady,
  }),
  ...getPutRoutes({
    '/recommendations/discover/hidden': hiddenContent,
    '/recommendations/discover/searchdefaults': searchDefaults,
    '/recommendations/defaults': emptyRecommendationDefaults,
  }),
  ...okRoutes('delete', ['/discover/filters/:id', '/preview/:id']),
  emptyApi('post', '/recommendations/anime-signals/sync'),
  postJson('/recommendations/discover/cohort', cohortRail),
  postJson('/recommendations/discover/count', { count: 128 }),
  postJson('/recommendations/feedback/:id/franchise', { changed: 3, titles: [], feedbackRevision: 8, shortlistRemoved: false }),
  postJson('/settings/recommendations/build', { started: true }),
  postJson('/settings/recommendations/prebuilt/download', { installed: true, reason: 'Installed', rowCount: 148_220 }),
  putJson('/settings/recommendations/prebuilt'),
  putJson('/settings/recommendations/fulldump'),
  http.get(api('/recommendations/rabbit-hole/:id'), ({ params, request }) =>
    HttpResponse.json(rabbitHoleFor(String(params.id), (new URL(request.url).searchParams.get('visited') ?? '').split(',').filter(Boolean))),
  ),
  http.post(api('/recommendations/discover/feed'), async ({ request }) => HttpResponse.json(feedItems((await request.json()) as DiscoverFeedRequest))),
  http.post(api('/recommendations/discover/search'), async ({ request }) => HttpResponse.json(searchItems((await request.json()) as DiscoverSearchRequest))),
  http.put(api('/recommendations/discover/following'), async ({ request }) => {
    currentFollowedCreators = (await request.json()) as FollowedCreators
    return HttpResponse.json(currentFollowedCreators)
  }),
  http.post(api('/recommendations'), async ({ request }) => HttpResponse.json(recommendationsPage(((await request.json()) as { page?: number }).page ?? 0))),
  http.post(api('/recommendations/creator'), async ({ request }) => {
    const body = (await request.json()) as CreatorRequest
    if (body.name === 'Nobody Atall') return failWith(404, 'No such creator', 'error.creator.notFound')
    const works = creatorWorks()
    return HttpResponse.json({ name: body.name, roles: body.role ? [body.role] : ['author', 'artist'], workCount: works.length, items: works.slice(body.offset ?? 0, (body.offset ?? 0) + (body.limit ?? 60)) } satisfies CreatorProfile)
  }),
  http.get(api('/recommendations/credits'), ({ request }) => {
    const q = (new URL(request.url).searchParams.get('q') ?? '').toLowerCase()
    const names = [...new Set(seedTitles.flatMap((s) => [s.author, ...(s.artist ? [s.artist] : [])]))]
    return HttpResponse.json(names.filter((n) => n.toLowerCase().includes(q)).slice(0, 8).map((name) => ({ name, roles: ['author'], workCount: seedTitles.filter((s) => s.author === name).length || 1 })))
  }),
  http.get(api('/recommendations/tags/levels'), ({ request }) => HttpResponse.json({ counts: tagLevels(new URL(request.url).searchParams.get('name') ?? '') })),
  http.get(api('/recommendations/detail/:id'), ({ params }) => HttpResponse.json(detailFor(String(params.id)))),
  http.get(api('/recommendations/feedback/:id'), ({ params }) => {
    const state = feedbackStates.find((s) => s.mangaBakaId === Number(params.id))
    return state ? HttpResponse.json(state) : failWith(404, 'No feedback yet', 'error.feedback.notFound')
  }),
  http.put(api('/recommendations/feedback/:id'), async ({ params, request }) => {
    const body = (await request.json()) as { action: string; medium?: string }
    return HttpResponse.json(feedbackMutation(Number(params.id), body.action, body.medium))
  }),
  http.post(api('/recommendations/feedback/events/:eventId/undo'), ({ params }) => HttpResponse.json(feedbackMutation(Number(params.eventId) - 900, 'clear-suppression'))),
  http.put(api('/recommendations/signal-overrides/:id'), async ({ params, request }) => {
    const { ignoreAsSeed } = (await request.json()) as { ignoreAsSeed: boolean }
    return HttpResponse.json({ changed: true, state: { mangaBakaId: Number(params.id), ignoreAsSeed, revision: 2 }, signalRevision: 4 })
  }),
  http.put(api('/recommendations/anime-signals/settings'), async ({ request }) => {
    const body = (await request.json()) as { enabled: boolean; strength?: string }
    return HttpResponse.json({ enabled: body.enabled, strength: body.strength ?? 'balanced' })
  }),
  http.post(api('/discover/filters'), async ({ request }) => HttpResponse.json({ id: 50, sortOrder: 9, ...((await request.json()) as { name: string; spec: SearchDefaults }) } satisfies DiscoverPreset)),
  http.put(api('/discover/filters/:id'), async ({ params, request }) => {
    const current = presets.find((p) => p.id === Number(params.id)) ?? presets[0]
    return HttpResponse.json({ ...current, ...((await request.json()) as Partial<DiscoverPreset>) } satisfies DiscoverPreset)
  }),
  http.put(api('/settings/recommendations/model'), async ({ request }) => HttpResponse.json({ model: ((await request.json()) as { model: string }).model, switching: false, reason: '' })),
  http.post(api('/preview/:id'), ({ params }) => HttpResponse.json(previewReady(String(params.id)))),
  http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(previewReady(String(params.id)))),
  http.get(api('/preview/:id/page/:n'), async ({ params }) => {
    const art = await fetch(`/mock/page/${params.id}/${Number(params.n) + 1}.svg`)
    return new HttpResponse(await art.text(), { headers: { 'Content-Type': 'image/svg+xml' } })
  }),
]

const rootFolders: RootFolder[] = [
  { id: 1, path: '/library/manga', freeSpace: 412_000_000_000, accessible: true },
  { id: 2, path: '/library/manhwa', freeSpace: 96_000_000_000, accessible: true },
]
const librarySettings: LibrarySettings = {
  writeComicInfo: true, folderNamingMode: 'rename',
  incognitoByRating: { safe: 'Off', suggestive: 'Off', erotica: 'Full', pornographic: 'Full' }, newSeriesMonitorMode: 'All',
}

const pendingRequest = (body: CreateSeriesRequestBody): SeriesRequest => ({
  id: 700, kind: body.kind, status: 'Pending', userId: 2, requestedBy: 'reader', metadataProviderId: body.metadataProviderId ?? null,
  seriesId: null, title: 'The Salt Cartographer', coverUrl: cover('The Salt Cartographer'), year: 2023,
  chapterStart: body.chapterStart ?? null, chapterEnd: body.chapterEnd ?? null, note: body.note ?? null,
  created: hoursAgo(0), resolvedAt: null, resolvedBy: null, resolutionNote: null, queuedCount: null,
  editedAt: null, editedBy: null, originalChapterStart: null, originalChapterEnd: null,
})

export const discoverPageHandlers: HttpHandler[] = [
  http.get(api('/recommendations/detail/:id'), ({ params }) => HttpResponse.json(detailFor(String(params.id)))),
  ...getRoutes({
    '/recommendations/reviews': seriesReviews, '/recommendations/reviews/:id': seriesReviews,
    '/series': librarySeries, '/rootfolder': rootFolders, '/settings/library': librarySettings,
    '/upgrade-profiles': [], '/requests': [], '/settings/reader': { defaults: DEFAULT_PREFS, pushToKavita: false }, '/readingprofiles': [],
  }),
  postJson('/series', { ...librarySeries[0], id: 77, warnings: [] } satisfies SeriesDto & { warnings: string[] }),
  http.post(api('/requests'), async ({ request }) => HttpResponse.json(pendingRequest((await request.json()) as CreateSeriesRequestBody))),
  http.get(api('/search/metadata'), ({ request }) => {
    const q = (new URL(request.url).searchParams.get('query') ?? '').toLowerCase()
    return HttpResponse.json(
      seedTitles.map((s, n) => ({ s, n })).filter(({ s }) => s.title.toLowerCase().includes(q)).slice(0, 6).map(({ s, n }) => {
        const item = catalogueItem(n)
        return { providerId: item.providerId, title: s.title, coverUrl: item.coverUrl, year: s.year, status: s.status, description: s.blurb, totalChapters: s.chapters } satisfies MetadataSearchResult
      }),
    )
  }),
]

export const discoverPage = (...variants: HttpHandler[]): HttpHandler[] => [...variants, ...discoverPageHandlers]

export function resetTabState() {
  resetDiscoverMockState()
  try {
    for (const key of Object.keys(sessionStorage)) {
      if (key.startsWith('maki-page:') || key.startsWith('maki-scroll:')) sessionStorage.removeItem(key)
    }
    for (const key of Object.keys(localStorage)) {
      if (key.startsWith('discover') || key.endsWith('-search-mode')) localStorage.removeItem(key)
    }
  } catch {
    // Storage blocked: the page renders from its defaults anyway.
  }
}
