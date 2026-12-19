import { http, HttpResponse, type HttpHandler } from 'msw'
import type { CustomRail, CustomRailSpec } from '../../src/api/customRails'
import type { HomeReadingResponse } from '../../src/api/hooks'
import { api, getJson, getRoutes, okRoutes, postJson, putJson } from './api'
import { heatmapDays } from './insights/stats'
import {
  animeResumeAllPage, animeResumePage, catalogueItem, continueReading, customRails, homeUi,
  librarySeries, popularPicks, progressSummary, railItems, recentlyAdded, recommendationsResult,
} from './home/fixtures'

export * from './home/fixtures'

export const homeHandlers: HttpHandler[] = [
  ...getRoutes({
    '/home/reading': { continueReading } satisfies HomeReadingResponse,
    '/home/recently-added': recentlyAdded, '/progress/summary': progressSummary, '/progress/heatmap': heatmapDays,
  }),
  ...okRoutes('post', ['/home/reading/:seriesId/hide', '/home/from-anime/:mangaBakaId/dismiss']),
  ...okRoutes('delete', ['/home/reading/:seriesId/hide', '/home/from-anime/:mangaBakaId/dismiss', '/rails/:id']),
  postJson('/rails/count', { count: 128 }),
  http.get(api('/home/from-anime'), ({ request }) =>
    HttpResponse.json(Number(new URL(request.url).searchParams.get('limit') ?? 0) > 100 ? animeResumeAllPage : animeResumePage),
  ),
  http.get(api('/rails'), ({ request }) => {
    const placement = new URL(request.url).searchParams.get('placement')
    return HttpResponse.json(placement ? customRails.filter((r) => r.placement === placement) : customRails)
  }),
  http.get(api('/rails/:id/items'), ({ params, request }) => {
    const rail = customRails.find((r) => r.id === Number(params.id)) ?? customRails[0]
    return HttpResponse.json(railItems(rail, Number(new URL(request.url).searchParams.get('limit') ?? 20)))
  }),
  http.post(api('/rails'), async ({ request }) =>
    HttpResponse.json({ id: 90, sortOrder: 9, ...((await request.json()) as { name: string; placement: CustomRail['placement']; spec: CustomRailSpec }) } satisfies CustomRail),
  ),
  http.put(api('/rails/:id'), async ({ params, request }) => {
    const current = customRails.find((r) => r.id === Number(params.id)) ?? customRails[0]
    return HttpResponse.json({ ...current, ...((await request.json()) as Partial<CustomRail>) } satisfies CustomRail)
  }),
]

export const homePageHandlers: HttpHandler[] = [
  ...getRoutes({
    '/series': librarySeries, '/reader/used': { used: true },
    '/rootfolder': [{ id: 1, path: '/library', freeSpace: 412_000_000_000, accessible: true }],
    '/settings/ui': () => homeUi(),
    '/recommendations/discover': [{ key: 'popular', title: 'Popular', feed: 'Popular', genre: null, items: popularPicks, subtitle: null }],
    '/recommendations/discover/following': { creators: [{ name: 'Aoi Mizuhara', role: 'author' }, { name: 'Studio Lark', role: 'studio' }] },
    '/recommendations/tags': [
      { name: 'Found Family', path: '', count: 812, hasSubtags: false },
      { name: 'Workplace', path: 'Setting', count: 640, hasSubtags: false },
      { name: 'School', path: 'Setting', count: 2210, hasSubtags: true },
    ],
  }),
  putJson('/settings/ui'),
  postJson('/recommendations', recommendationsResult),
  postJson('/recommendations/discover/feed', [3, 5, 7, 9, 11].map((n) => catalogueItem(n))),
  postJson('/recommendations/discover/count', { count: 128 }),
]

export const homePage = (...variants: HttpHandler[]): HttpHandler[] => [...variants, ...homePageHandlers]
export const homeLayoutHandlers = (options: Parameters<typeof homeUi>[0] = {}): HttpHandler[] => [getJson('/settings/ui', () => homeUi(options))]
