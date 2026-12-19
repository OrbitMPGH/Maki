import { http, HttpResponse, type HttpHandler } from 'msw'
import type { LibraryFilterSpec, SavedFilterDto, TagDto } from '../../src/api/types'
import type { SeriesBulkStatus } from '../../src/api/seriesBulk'
import { api, emptyApi, getRoutes, okRoutes, postJson } from './api'
import { librarySeries, librarySeriesWithArchived, libraryTags, rootFolders, savedFilters, sources, upgradeProfiles } from './library/fixtures'
import { chaptersFor, progressFor } from './series/fixtures'

export * from './library/fixtures'

const countSeries = (path: string, key = 'updated') =>
  http.post(api(path), async ({ request }) => HttpResponse.json({ [key]: ((await request.json()) as { seriesIds: number[] }).seriesIds.length }))

export function bulkJobHandlers(failure: (seriesId: number) => string | null = () => null): HttpHandler[] {
  const jobs = new Map<string, { action: string; ids: number[] }>()
  return [
    http.post(api('/series/monitormode/bulk'), async ({ request }) =>
      HttpResponse.json({ updated: ((await request.json()) as { seriesIds: number[] }).seriesIds.length, skipped: [] }),
    ),
    http.get(api('/series/bulk/:operationId'), ({ params }) => {
      const id = String(params.operationId)
      const job = jobs.get(id)
      if (!job) return new HttpResponse(null, { status: 404 })
      const failures = job.ids.flatMap((seriesId) => {
        const error = failure(seriesId)
        return error ? [{ seriesId, title: null, error }] : []
      })
      return HttpResponse.json({ operationId: id, action: job.action, state: 'finished', total: job.ids.length, done: job.ids.length, succeeded: job.ids.length - failures.length, failed: failures.length, failures } satisfies SeriesBulkStatus)
    }),
    emptyApi('post', '/series/bulk/:operationId/cancel'),
    ...['refresh', 'rescan', 'refreshmetadata', 'searchmissing', 'rename', 'move'].map((action) =>
      http.post(api(`/series/${action}/bulk`), async ({ request }) => {
        const ids = ((await request.json()) as { seriesIds: number[] }).seriesIds
        const operationId = `op-${jobs.size + 1}`
        jobs.set(operationId, { action, ids })
        return HttpResponse.json({ operationId, total: ids.length, skipped: [] }, { status: 202 })
      }),
    ),
  ]
}

export const libraryHandlers: HttpHandler[] = [
  ...bulkJobHandlers(),
  ...getRoutes({
    '/series': librarySeries, '/rootfolder': rootFolders, '/tags': libraryTags, '/library/filters': savedFilters,
    '/search/sources': sources, '/upgrade-profiles': upgradeProfiles, '/reader/used': { used: true }, '/recyclebin/retention': { days: 14 },
  }),
  ...okRoutes('delete', ['/library/filters/:id', '/tags/:id', '/series/:id']),
  postJson('/library/filters/restore'),
  postJson('/series/:id/searchmissing', { queued: 3 }),
  ...['/series/:id/refresh', '/series/:id/refreshmetadata', '/series/:id/updatecomicinfo', '/series/:id/monitormode', '/series/:id/move'].map((p) => postJson(p, {})),
  ...['/tags/bulk', '/series/notifications/bulk', '/series/reading-status/bulk', '/series/upgradeprofile/bulk'].map((p) => countSeries(p)),
  countSeries('/sourcemapping/automatch', 'queued'),
  http.post(api('/library/filters'), async ({ request }) => {
    const { name, spec } = (await request.json()) as { name: string; spec: LibraryFilterSpec }
    return HttpResponse.json({ id: 99, name, spec, sortOrder: 3, isDefault: false } satisfies SavedFilterDto)
  }),
  http.put(api('/library/filters/:id'), async ({ params, request }) => {
    const { name, spec } = (await request.json()) as { name: string; spec: LibraryFilterSpec }
    return HttpResponse.json({ id: Number(params.id), name, spec, sortOrder: 0, isDefault: false } satisfies SavedFilterDto)
  }),
  http.put(api('/library/filters/:id/default'), async ({ params, request }) => {
    const current = savedFilters.find((f) => f.id === Number(params.id)) ?? savedFilters[0]
    return HttpResponse.json({ ...current, isDefault: ((await request.json()) as { isDefault: boolean }).isDefault } satisfies SavedFilterDto)
  }),
  http.put(api('/library/filters/order'), async ({ request }) =>
    HttpResponse.json(((await request.json()) as { ids: number[] }).ids.map((id, i) => ({ ...(savedFilters.find((f) => f.id === id) ?? savedFilters[0]), sortOrder: i }))),
  ),
  http.post(api('/tags'), async ({ request }) => {
    const body = (await request.json()) as { label: string; color?: string }
    return HttpResponse.json({ id: 50, label: body.label, color: body.color ?? 'blue', seriesCount: 0 } satisfies TagDto)
  }),
  http.put(api('/tags/:id'), async ({ params, request }) => {
    const current = libraryTags.find((t) => t.id === Number(params.id)) ?? libraryTags[0]
    return HttpResponse.json({ ...current, ...((await request.json()) as { label?: string; color?: string }) } satisfies TagDto)
  }),
]

export const archivedLibraryHandlers: HttpHandler[] = [
  ...getRoutes({
    '/series': librarySeriesWithArchived,
    '/series/12/archive-preview': { freeableBytes: 0, otherActiveReaders: 0, redownloadableChapters: 75 },
    '/series/:id/archive-preview': { freeableBytes: 3_400_000_000, otherActiveReaders: 0, redownloadableChapters: 0 },
  }),
  http.get(api('/reader/series/4/progress'), () =>
    HttpResponse.json(progressFor(4, chaptersFor(4)).filter((p) => p.chapterId !== 4030 && p.chapterId !== 4050)),
  ),
  ...libraryHandlers,
]

export function seedLibraryPrefs(options: { view?: 'grid' | 'list' | 'table'; density?: 'compact' | 'default' | 'comfortable'; page?: Record<string, unknown> } = {}) {
  try {
    for (const key of Object.keys(sessionStorage)) if (key.startsWith('maki-page:')) sessionStorage.removeItem(key)
    for (const k of ['library-view', 'library-density', 'library-table-columns', 'library-collapsed-groups']) localStorage.removeItem(k)
    if (options.view) localStorage.setItem('library-view', options.view)
    if (options.density) localStorage.setItem('library-density', options.density)
    for (const [key, value] of Object.entries(options.page ?? {})) sessionStorage.setItem(`maki-page:library:${key}`, JSON.stringify({ v: value }))
  } catch {
    // Storage blocked: the page falls back to its defaults.
  }
}
