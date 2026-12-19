import { http, HttpResponse, type HttpHandler } from 'msw'
import type { ArchivePreview, SeriesDto } from '../../src/api/types'
import type { SeriesReadingStats } from '../../src/api/seriesReadingStats'
import type { ChapterShape } from './series/fixtures'
import {
  chaptersFor, compareSnapshot, filesFor, mappingsFor, progressFor, providerDetail, relatedItems,
  releases, relinkPlan, renamePlan, resolvedSourceUrl, rootFolders, scanStatusDone, scrobble,
  seriesConversionNone, seriesDto, similarItems, sourceInfos, sourceOrderFor, sourceSearchResults,
  tags, undoRestored, upgradeProfiles,
} from './series/fixtures'
import { api, daysAgo, emptyApi, failWith, getRoutes, hoursAgo, okRoutes, postJson, putJson } from './api'
import { catalogue, seriesLookupHandler } from './shared'
import { notesHandlers } from './notes'
import { outlookFor } from './operations/upcoming'

export * from './series/fixtures'

const noContent = () => new HttpResponse(null, { status: 204 })
const bodyOf = async (request: Request) => ((await request.json().catch(() => ({}))) ?? {}) as Record<string, unknown>

export const scenarios: Record<number, { shape: ChapterShape; overrides?: Partial<SeriesDto> }> = {
  1: { shape: { missing: [17, 18, 52], specials: [10.5, 60.5], upgradeable: 6 }, overrides: { upgradeProfileId: 1 } },
  2: { shape: { trailingMissing: 0 } },
  3: { shape: { missing: [12, 13, 14, 15, 16, 41, 42], trailingMissing: 8, unwanted: [20] } },
  4: { shape: { trailingMissing: 0 } },
  5: { shape: { trailingMissing: 0 } },
  6: { shape: { missing: [88, 89, 90], trailingMissing: 24, limit: 90 } },
  7: { shape: { trailingMissing: 0 } },
}

const idOf = (params: Record<string, string | readonly string[] | undefined>) => Number(params.id)
const known = (id: number) => catalogue.some((s) => s.id === id)
const shapeOf = (id: number): ChapterShape => scenarios[id]?.shape ?? {}
const notFound = () => failWith(404, 'Series not found', 'error.series.notFound')

export const seriesFor = (id: number) => seriesDto(id, scenarios[id]?.overrides)
export const archivedSeriesDto = (id = 1) =>
  seriesDto(id, { ...scenarios[id]?.overrides, monitored: false, archivedAt: hoursAgo(24 * 12), archivedByUserId: 1 })
export const hintedSeriesDto = (id = 2) => ({ ...seriesFor(id), archiveHintEligible: true, finished: true })

export const archivePreview = (preview: Partial<ArchivePreview> = {}): HttpHandler =>
  http.get(api('/series/:id/archive-preview'), () =>
    HttpResponse.json({ freeableBytes: 2_400_000_000, otherActiveReaders: 0, redownloadableChapters: 0, ...preview } satisfies ArchivePreview),
  )

const echoField = (method: 'post' | 'put', path: string, outKey: string, inKey = 'mode', fallback?: unknown) =>
  http[method](api(path), async ({ request }) => HttpResponse.json({ [outKey]: (await bodyOf(request))[inKey] ?? fallback }))

const seriesMutations: HttpHandler[] = [
  archivePreview(),
  ...okRoutes('delete', ['/series/:id', '/series/:id/anime-resume/dismiss', '/sourcemapping/:id']),
  ...okRoutes('post', ['/series/:id/rating-checkpoint/dismiss', '/series/:id/archive-hint/dismiss', '/reader/chapter/:id/read', '/reader/chapter/:id/unread', '/upgrades/proposals/:id/dismiss', '/series/:id/anime-resume/dismiss', '/sourcemapping/nearmisses/:id/dismiss']),
  ...okRoutes('put', ['/chapter/:id/wanted', '/sourcemapping/ordermode']),
  ...getRoutes({ '/series/:id/rating-history': [], '/mediacover/:id/cover/chapter/:chapterId/pages': { pageCount: 18 }, '/sourcemapping/nearmisses': [] }),
  postJson('/series/:id/refresh', { newChapters: 3 }),
  postJson('/series/:id/rescan', { newFiles: 2, relinked: 1, removed: 0, unrecognized: 1 }),
  postJson('/series/:id/rating/finalize', { rating: 7, provisionalRating: null }),
  postJson('/series/:id/searchmissing', { queued: 6 }),
  postJson('/series/:id/archive', { deleted: 0, failed: 0 }),
  postJson('/series/:id/archive/removefiles', { deleted: 96, failed: 0 }),
  postJson('/series/:id/restore', { queued: 0, queueError: null }),
  postJson('/chapter/:id/search', { queueItemId: 9001 }),
  postJson('/chapter/:id/download-from', { queueItemId: 9002 }),
  putJson('/chapter/link', { fileId: 501, linked: 1 }),
  postJson('/upgrades/volume-search', { started: true }),
  postJson('/upgrades/proposals/:id/grab', { queueItemId: 9100 }),
  postJson('/series/:id/anime-resume/apply', { updated: 38, resumeChapterId: 1390, coveredTo: 38 }),
  putJson('/series/:id/metadata', { lockedFields: ['title'], refreshed: true, coverRestored: false }),
  postJson('/series/:id/metadata/reset', { lockedFields: [], refreshed: true, coverRestored: true }),
  ...['/mediacover/:id/cover', '/mediacover/:id/cover/from-page', '/mediacover/:id/cover/from-source', '/mediacover/:id/cover/from-url'].map((p) => postJson(p, { coverUrl: '/mock/cover/1.svg', lockedFields: ['cover'] })),
  putJson('/sourcemapping/priority', []),
  putJson('/sourcemapping/:id', () => mappingsFor(1)[0]),
  postJson('/sourcemapping/scout', () => ({ running: true, probes: 6, done: 0, measured: 0, startedAtUtc: hoursAgo(0), finishedAtUtc: null, chapters: ['Ch. 12'], sources: [] })),
  postJson('/sourcemapping/automatch', { queued: 1 }),
  postJson('/sourcemapping/snapshots/refresh', { newChapters: 0 }),
  postJson('/sourcemapping/:id/remove', { removedChapters: 0, retainedChapters: 142, detachedFiles: 0, deletedFiles: 0, failedFileDeletions: 0, failedFileDeletionPaths: [] }),
  postJson('/chapter/redownload', { queued: 12, unavailable: 2 }),
  postJson('/scrobble/sync', { message: 'Sync started' }),
  postJson('/scrobble/match', { message: 'Linked to the tracker entry' }),
  postJson('/scrobble/ignore', { message: 'This series will be ignored for that tracker' }),
  echoField('post', '/series/:id/monitormode', 'mode'),
  echoField('post', '/series/:id/readcleanup', 'readFileCleanup'),
  echoField('post', '/series/:id/pageconversion', 'pageConversion'),
  echoField('post', '/series/:id/upgradeprofile', 'upgradeProfileId', 'upgradeProfileId', null),
  echoField('post', '/series/:id/incognito', 'incognito'),
  echoField('post', '/series/:id/notifications', 'notificationMode'),
  echoField('put', '/series/:id/reading-status', 'readingStatus', 'status'),
  echoField('put', '/series/:id/rating', 'rating', 'rating', null),
  echoField('put', '/series/:id/tags', 'tagIds', 'tagIds', []),
  http.post(api('/series/:id/refreshmetadata'), ({ params }) => HttpResponse.json(seriesFor(idOf(params)))),
  http.post(api('/series/:id/move'), ({ params }) => HttpResponse.json(seriesFor(idOf(params)))),
  http.post(api('/series/:id/pageconversion/undo'), async ({ request }) => {
    const { convertAgain } = (await request.json()) as { convertAgain?: boolean }
    return HttpResponse.json({ ...undoRestored, reasons: convertAgain ? [`${undoRestored.restored} files are queued for conversion.`] : [] })
  }),
  http.put(api('/series/:id/rating/provisional'), async ({ request }) => HttpResponse.json({ rating: null, provisionalRating: (await bodyOf(request)).rating ?? null })),
  http.post(api('/series/:id/download/next'), async ({ request }) => HttpResponse.json({ queued: Number((await bodyOf(request)).count ?? 1) })),
  http.delete(api('/series/:id/files'), async ({ request }) => HttpResponse.json({ deleted: ((await request.json().catch(() => [])) as string[]).length, failed: 0 })),
  http.post(api('/series/archive/bulk'), async ({ request }) => {
    const ids = ((await bodyOf(request)).seriesIds as number[] | undefined) ?? []
    return HttpResponse.json({ results: ids.map((seriesId) => ({ seriesId, ok: true, notFound: false, code: null, error: null, permanentDeleteAvailable: false, deleted: 0, failed: 0 })) })
  }),
  http.put(api('/chapter/wanted'), async ({ request }) => HttpResponse.json({ updated: ((await bodyOf(request)).chapterIds as number[] | undefined)?.length ?? 0 })),
  http.put(api('/chapter/unlink'), async ({ request }) => HttpResponse.json({ unlinked: ((await request.json().catch(() => [])) as number[]).length })),
  http.delete(api('/chapter'), async ({ request }) => HttpResponse.json({ deleted: ((await request.json().catch(() => [])) as number[]).length })),
  http.post(api('/chapter/deletefiles'), async ({ request }) => HttpResponse.json({ deleted: ((await request.json().catch(() => [])) as number[]).length, kept: 0, failed: 0, chaptersRemoved: 0 })),
  http.post(api('/reader/chapters/state'), async ({ request }) => HttpResponse.json({ updated: ((await bodyOf(request)).chapterIds as number[] | undefined)?.length ?? 0 })),
  http.post(api('/upgrades/scan'), async ({ request }) =>
    (await bodyOf(request)).chapterId == null
      ? HttpResponse.json({ started: true })
      : HttpResponse.json({ seriesScanned: 1, chaptersChecked: 1, candidatesProbed: 1, enqueued: 1, skipped: {}, queuedFromMappingId: 11, candidates: [{ mappingId: 11, sourceName: 'mangadex', sourceChapterId: 'md-1', reason: 'enqueued', probed: true, pageCount: 26, medianWidth: 1600, score: 94 }] }),
  ),
  http.post(api('/chapter-files/:id/trusted'), async ({ request }) => HttpResponse.json({ trusted: Boolean((await bodyOf(request)).trusted) })),
  http.post(api('/sourcemapping'), async ({ request }) => HttpResponse.json({ ...mappingsFor(1)[0], ...(await bodyOf(request)), id: 99, enabled: true, origin: 'Manual' })),
  http.post(api('/tags'), async ({ request }) => {
    const { label, color } = (await bodyOf(request)) as { label: string; color: string }
    return HttpResponse.json({ id: 99, label, color, seriesCount: 0 })
  }),
]

export const seriesHandlers: HttpHandler[] = [
  ...getRoutes({
    '/series/:id/pageconversion/history': seriesConversionNone, '/series/:id/scrobble': scrobble,
    '/series/:id/metadata/history': [], '/search/resolvesource': resolvedSourceUrl,
    '/upgrades/scan/status': scanStatusDone, '/reader/series/:id/reading-map': { chapters: [] },
  }),
  emptyApi('get', '/series/:id/anime-resume'),
  emptyApi('get', '/reader/series/:id/last-pages'),
  postJson('/release/grab', { queueItemId: 9200 }),
  postJson('/series/:id/relink', { moved: 6, superseded: 1, deleted: 0, kept: 1, failed: 0, freedBytes: 0 }),
  http.get(api('/series/:id'), ({ params }) => (known(idOf(params)) ? HttpResponse.json(seriesFor(idOf(params))) : notFound())),
  http.get(api('/chapter'), ({ request }) => {
    const id = Number(new URL(request.url).searchParams.get('seriesId'))
    return HttpResponse.json(known(id) ? chaptersFor(id, shapeOf(id)) : [])
  }),
  http.get(api('/series/:id/files/summary'), ({ params }) => {
    const id = idOf(params)
    if (!known(id)) return notFound()
    const files = filesFor(id, chaptersFor(id, shapeOf(id)))
    return HttpResponse.json({ count: files.length, unlinkedOnDisk: files.filter((f) => f.onDisk && f.status !== 'linked').length })
  }),
  http.get(api('/series/:id/files'), ({ params }) => {
    const id = idOf(params)
    return known(id) ? HttpResponse.json(filesFor(id, chaptersFor(id, shapeOf(id)))) : notFound()
  }),
  http.get(api('/series/:id/reading-stats'), ({ params }) => (idOf(params) === 1 ? HttpResponse.json(seriesReadingStats) : noContent())),
  http.get(api('/series/:id/related'), ({ params }) => HttpResponse.json(relatedItems(idOf(params)))),
  http.get(api('/series/:id/similar'), ({ params }) => HttpResponse.json(similarItems(idOf(params)))),
  http.get(api('/series/:id/outlook'), ({ params }) => HttpResponse.json(outlookFor(idOf(params)))),
  http.get(api('/series/:id/rename/preview'), ({ params }) => HttpResponse.json(renamePlan(idOf(params)))),
  http.post(api('/series/:id/rename'), ({ params }) => HttpResponse.json({ plan: renamePlan(idOf(params)), applied: true, error: null, warnings: [] })),
  http.post(api('/series/:id/relink/plan'), async ({ params, request }) => {
    const excluded = ((await bodyOf(request)).excludedPaths as string[] | undefined) ?? []
    const plan = relinkPlan(idOf(params))
    return HttpResponse.json({ ...plan, files: plan.files.map((f) => ({ ...f, excluded: excluded.includes(f.relativePath) })) })
  }),
  http.get(api('/release'), ({ request }) => HttpResponse.json({ query: new URL(request.url).searchParams.get('query') ?? 'Lanterns Over Kasumi', releases })),
  http.get(api('/sourcemapping/compare'), ({ request }) => HttpResponse.json(compareSnapshot(Number(new URL(request.url).searchParams.get('seriesId'))))),
  http.post(api('/sourcemapping/compare'), async ({ request }) => HttpResponse.json(compareSnapshot(Number((await bodyOf(request)).seriesId)))),
  http.get(api('/search/source'), ({ request }) => HttpResponse.json(sourceSearchResults(new URL(request.url).searchParams.get('query') ?? ''))),
  http.get(api('/sourcemapping'), ({ request }) => {
    const id = Number(new URL(request.url).searchParams.get('seriesId'))
    return HttpResponse.json(known(id) ? mappingsFor(id) : [])
  }),
  http.get(api('/sourcemapping/quality'), ({ request }) => {
    const id = Number(new URL(request.url).searchParams.get('seriesId'))
    return HttpResponse.json(sourceOrderFor(known(id) ? id : 1))
  }),
  http.get(api('/reader/series/:id/progress'), ({ params }) => {
    const id = idOf(params)
    return HttpResponse.json(known(id) ? progressFor(id, chaptersFor(id, shapeOf(id))) : [])
  }),
  http.get(api('/reader/series/:id/continue'), ({ params }) => {
    const id = idOf(params)
    return HttpResponse.json(known(id) ? { chapterId: id * 1000 + 10 * (catalogue[id - 1].read + 1), page: 0 } : null)
  }),
  ...seriesMutations,
]

export const seriesPageHandlers: HttpHandler[] = [
  ...notesHandlers,
  ...getRoutes({
    '/series': () => catalogue.map((s) => seriesDto(s.id)),
    '/queue': { items: [], total: 0, page: 1, pageSize: 200 }, '/reader/used': { used: true },
    '/rootfolder': rootFolders, '/recommendations/reviews': { reviews: [], quickTakes: [], unavailable: [] },
    '/recommendations/reviews/:id': { reviews: [], quickTakes: [], unavailable: [] },
    '/tags': tags, '/search/sources': sourceInfos, '/upgrade-profiles': upgradeProfiles,
    '/upgrades/proposals': [], '/settings/sources/priority': { order: sourceInfos.map((s) => s.name), disabled: ['shonenplaza'] },
    '/recyclebin/retention': { days: 14 },
  }),
  http.get(api('/recommendations/detail/:id'), ({ params }) => {
    const entry = catalogue.find((s) => String(s.mangaBakaId) === String(params.id))
    return entry ? HttpResponse.json(providerDetail(entry.id)) : failWith(404, 'Not found')
  }),
]

const weeklyMinutes = [0, 0, 35, 62, 48, 0, 20, 95, 120, 74, 40, 0, 58, 88, 110, 66, 30, 52, 77, 41]
export const seriesReadingStats: SeriesReadingStats = {
  seconds: 42_240, timedChapters: 88, chapterMedianSeconds: 480, elsewhereMedianSeconds: 360, sittings: 37,
  firstReadAt: daysAgo(115), lastReadAt: hoursAgo(26), bucketUnit: 'week',
  timeline: weeklyMinutes.map((minutes, i) => ({ bucket: new Date(Date.UTC(2026, 5, 8 + i * 7)).toISOString().slice(0, 10), seconds: minutes * 60 })),
}

export const seriesMsw = (...variants: HttpHandler[]): HttpHandler[] => [seriesLookupHandler, ...variants, ...seriesPageHandlers]
