import { http, HttpResponse, type HttpHandler } from 'msw'
import type { ProgressSummary, RatingImportState, ReadingGoal, ScrobbleStatus } from '../../src/api/hooks'
import type { RootFolder } from '../../src/api/types'
import type { StatsSectionProps } from '../../src/pages/stats/sections/types'
import { api, emptyApi, getJson, getPutRoutes, getRoutes, postJson, putJson } from './api'
import {
  achievements, activityFor, heatmapDays, insightsFor, leaderboard, libraryFor,
  libraryGrowthFor, progressSettings, progressSummaryRich, standingFor, users, type StatsKind,
} from './insights/stats'
import { importReady, scrobbleStatus } from './insights/scrobble'

export * from './insights/stats'
export * from './insights/scrobble'

const rootFolders: RootFolder[] = [{ id: 1, path: '/library', freeSpace: 412_000_000_000, accessible: true }]
const range = (request: Request) => {
  const params = new URL(request.url).searchParams
  return { from: params.get('from') ?? '2026-09-20', to: params.get('to') ?? '2026-10-19' }
}

export const activityHandler = (kind: StatsKind = 'rich') =>
  http.get(api('/stats/activity'), ({ request }) => { const { from, to } = range(request); return HttpResponse.json(activityFor(from, to, kind)) })
export const insightsHandler = (kind: StatsKind = 'rich') =>
  http.get(api('/stats/insights'), ({ request }) => { const { from, to } = range(request); return HttpResponse.json(insightsFor(from, to, kind)) })
export const standingHandler = (kind: StatsKind = 'rich') => getJson('/stats/standing', () => standingFor(kind))
export const libraryHandler = (kind: 'rich' | 'empty' = 'rich') => getJson('/stats/library', () => libraryFor(kind))
export const libraryGrowthHandler = (kind: 'rich' | 'empty' = 'rich') =>
  http.get(api('/stats/library/growth'), ({ request }) => { const { from, to } = range(request); return HttpResponse.json(libraryGrowthFor(from, to, kind)) })
export const yearsHandler = (years: number[] = [2024, 2025, 2026]) => getJson('/stats/years', years)
export const progressSummaryHandler = (summary: ProgressSummary = progressSummaryRich) => getJson('/progress/summary', summary)
export const usersHandler = () => getJson('/users', users)
export const statsPageBase = (summary: ProgressSummary = progressSummaryRich): HttpHandler[] => [
  progressSummaryHandler(summary), usersHandler(), getJson('/rootfolder', rootFolders),
]
export const statsHandlers = (kind: StatsKind): HttpHandler[] => [activityHandler(kind), insightsHandler(kind), standingHandler(kind)]
export const scrobbleStatusHandler = (status: ScrobbleStatus = scrobbleStatus) => getJson('/scrobble/status', status)

export const ratingImportHandlers = (state: RatingImportState = importReady): HttpHandler[] => [
  postJson('/scrobble/import-ratings/:service/preview', { started: true }),
  getJson('/scrobble/import-ratings/:service', state),
  http.post(api('/scrobble/import-ratings/:service/apply'), async ({ request }) =>
    HttpResponse.json({ applied: ((await request.json()) as { seriesIds: number[] }).seriesIds.length }),
  ),
]

export const sectionProps: StatsSectionProps = {
  range: { from: '2026-09-20', to: '2026-10-19' },
  previous: { from: '2026-08-21', to: '2026-09-19' },
  preset: '30d', windowLabel: 'the last 30 days',
}

export const scrobbleHandlers = (status: ScrobbleStatus = scrobbleStatus): HttpHandler[] => [
  scrobbleStatusHandler(status),
  postJson('/scrobble/sync', { message: 'Sync started.' }),
  postJson('/scrobble/match', { message: 'Matched and queued for the next sync.' }),
  postJson('/scrobble/ignore', { message: 'Ignored.' }),
  http.get(api('/scrobble/auth/:service/start'), ({ params }) => HttpResponse.json({ url: `/mock/oauth/${String(params.service)}` })),
  postJson('/scrobble/auth/:service/disconnect', { message: 'Disconnected.' }),
  putJson('/scrobble/sofar'),
  http.put(api('/scrobble/preferences/:service'), async ({ params, request }) => {
    const body = (await request.json()) as { reading: boolean; ratings: boolean; anime?: boolean }
    return HttpResponse.json({ service: String(params.service), reading: body.reading, ratings: body.ratings, anime: body.anime ?? null })
  }),
]

let nextGoalId = 40

export const insightsHandlers: HttpHandler[] = [
  yearsHandler(), activityHandler(), insightsHandler(), standingHandler(), libraryHandler(), libraryGrowthHandler(),
  ...getRoutes({ '/progress/achievements': achievements, '/progress/heatmap': heatmapDays, '/progress/leaderboard': leaderboard, '/rootfolder': rootFolders }),
  ...getPutRoutes({ '/progress/settings': progressSettings }),
  http.put(api('/progress/goals'), async ({ request }) =>
    HttpResponse.json([...progressSummaryRich.goals, { id: nextGoalId++, progress: 0, ...((await request.json()) as Pick<ReadingGoal, 'period' | 'metric' | 'target'>) }] satisfies ReadingGoal[]),
  ),
  emptyApi('delete', '/progress/goals/:id'),
  ...scrobbleHandlers(),
  ...ratingImportHandlers(),
  usersHandler(),
]
