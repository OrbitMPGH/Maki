import { http, HttpResponse, type HttpHandler } from 'msw'
import type { WeeklyIssue, WeeklyPick, WeeklyReason } from '../../src/api/discoverWeekly'
import { api, NOW } from './api'
import { catalogueItem } from './discover/fixtures'

/** The story clock's week: NOW is a Monday. */
export const THIS_WEEK = '2026-10-19'
export const LAST_WEEK = '2026-10-12'
export const TWO_WEEKS_AGO = '2026-10-05'

const REASONS: WeeklyReason[] = [
  { key: 'feel', term: null, title: 'Lanterns Over Kasumi', titleId: '1001' },
  { key: 'coread', term: null, title: 'Paper Moon Courier', titleId: '1002' },
  { key: 'theme', term: 'Found Family', title: 'Lanterns Over Kasumi', titleId: '1001' },
  { key: 'readers', term: null, title: null, titleId: null },
  { key: 'feel', term: null, title: 'Paper Moon Courier', titleId: '1002' },
]

/** A pick from the shared catalogue fixtures, at `offset` so different weeks hold different titles. */
export function weeklyPick(n: number, offset = 0): WeeklyPick {
  const item = catalogueItem(n + offset)
  return {
    position: n,
    item,
    type: 'Manga',
    authors: ['Mio Tachibana'],
    genres: item.matchedGenres.slice(0, 4),
    reason: REASONS[n % REASONS.length],
  }
}

export function weeklyIssue(count: number, overrides: Partial<WeeklyIssue> = {}): WeeklyIssue {
  const week = overrides.week ?? THIS_WEEK
  const offset = week === THIS_WEEK ? 0 : week === LAST_WEEK ? 5 : 10
  return {
    week,
    currentWeek: THIS_WEEK,
    isCurrent: week === THIS_WEEK,
    nextRefreshUtc: new Date(NOW.getTime() + 7 * 86_400_000).toISOString(),
    state: 'Ready',
    generatedAtUtc: NOW.toISOString(),
    picks: Array.from({ length: count }, (_, i) => weeklyPick(i, offset)),
    earlierWeek: week === THIS_WEEK ? LAST_WEEK : week === LAST_WEEK ? TWO_WEEKS_AGO : null,
    laterWeek: week === THIS_WEEK ? null : week === LAST_WEEK ? THIS_WEEK : LAST_WEEK,
    ...overrides,
  }
}

const history = [THIS_WEEK, LAST_WEEK, TWO_WEEKS_AGO].map((week) => {
  const issue = weeklyIssue(week === TWO_WEEKS_AGO ? 4 : 5, { week })
  return {
    week,
    count: issue.picks.length,
    ids: issue.picks.map((p) => Number(p.item.providerId)),
    thumbs: issue.picks.map((p) => ({ providerId: p.item.providerId, thumbUrl: p.item.thumbUrl, thumbHash: null })),
  }
})

/** Answers the current week with `current`, and earlier weeks from the fixtures. */
export function weeklyHandlers(current: WeeklyIssue = weeklyIssue(5)): HttpHandler[] {
  return [
    http.get(api('/recommendations/weekly'), () => HttpResponse.json(current)),
    http.get(api('/recommendations/weekly/history'), () => HttpResponse.json({ weeks: history, nextCursor: null })),
    http.get(api('/recommendations/weekly/:monday'), ({ params }) => {
      const week = String(params.monday)
      return HttpResponse.json(week >= THIS_WEEK ? current : weeklyIssue(week === TWO_WEEKS_AGO ? 4 : 5, { week }))
    }),
    http.post(api('/recommendations/weekly/impressions'), () => new HttpResponse(null, { status: 204 })),
  ]
}

export const discoverWeeklyHandlers: HttpHandler[] = weeklyHandlers()
