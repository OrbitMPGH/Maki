import { http, HttpResponse, type HttpHandler } from 'msw'
import type { ReleaseDayDto, ReleaseOutlookDto, UpcomingSeriesDto } from '../../../src/api/releases'
import { api, cover, daysAgo, daysAhead, hoursAgo } from '../api'
import { catalogue } from '../shared'

/** Release days this many days ago, one chapter each up to `last`. */
const releasesOn = (last: number, ...ago: number[]): ReleaseDayDto[] =>
  ago.map((days, i) => ({ at: daysAgo(days), label: String(last - ago.length + 1 + i), chapters: 1 }))

/** `count` release days, `every` days apart, the last one `ago` days ago. */
const steady = (last: number, count: number, every: number, ago: number) =>
  releasesOn(last, ...Array.from({ length: count }, (_, i) => ago + (count - 1 - i) * every))

const base: ReleaseOutlookDto = {
  state: 'Expected',
  releaseDays: 24,
  interval: 7,
  spread: 0,
  lastRelease: daysAgo(3),
  windowStart: daysAhead(3),
  windowEnd: daysAhead(5),
  confidence: 0.83,
  hits: 9,
  checked: 10,
  announcedAt: null,
  announcedBy: null,
  refreshing: true,
  refreshTier: 'Active',
  lastCheckAt: hoursAgo(1),
  nextCheckAt: daysAhead(1 / 24),
  releases: steady(103, 24, 7, 3),
}

export const expectedOutlook = base

export const announcedOutlook: ReleaseOutlookDto = {
  ...base,
  announcedAt: daysAhead(4),
  announcedBy: 'MANGA Plus',
}

export const mediumOutlook: ReleaseOutlookDto = {
  ...base,
  interval: 14,
  spread: 2,
  windowStart: daysAhead(9),
  windowEnd: daysAhead(13),
  confidence: 0.58,
  hits: 6,
  checked: 10,
  refreshTier: 'Slowing',
  lastRelease: daysAgo(4),
  releases: steady(48, 16, 14, 4),
}

export const lateOutlook: ReleaseOutlookDto = {
  ...base,
  state: 'Late',
  lastRelease: daysAgo(11),
  windowStart: daysAgo(5),
  windowEnd: daysAgo(3),
  releases: steady(48, 12, 7, 11),
}

export const irregularOutlook: ReleaseOutlookDto = {
  ...base,
  state: 'Irregular',
  interval: 12,
  spread: 9,
  windowStart: null,
  windowEnd: null,
  confidence: 0.33,
  hits: 2,
  checked: 10,
  refreshTier: 'Slowing',
  lastRelease: daysAgo(6),
  releases: releasesOn(31, 170, 158, 149, 130, 127, 108, 96, 71, 60, 47, 26, 6),
}

/** Three chapters in a week, then a month without one. */
export const burstsOutlook: ReleaseOutlookDto = {
  ...irregularOutlook,
  lastRelease: daysAgo(12),
  releases: releasesOn(37, 118, 116, 114, 82, 81, 78, 47, 45, 43, 16, 14, 12),
}

/** Nothing for nine months. */
export const quietOutlook: ReleaseOutlookDto = {
  ...irregularOutlook,
  state: 'Stalled',
  refreshTier: 'Quiet',
  lastRelease: daysAgo(280),
  releases: steady(212, 14, 9, 280),
}

export const unknownOutlook: ReleaseOutlookDto = {
  ...base,
  state: 'Unknown',
  releaseDays: 2,
  interval: null,
  spread: null,
  windowStart: null,
  windowEnd: null,
  confidence: 0.5,
  hits: 0,
  checked: 0,
  refreshTier: 'Unknown',
  releases: releasesOn(2, 10, 3),
}

export const finishedOutlook: ReleaseOutlookDto = {
  ...irregularOutlook,
  state: 'Stalled',
  refreshing: false,
  nextCheckAt: null,
  endYear: 2024,
}

/** Series page outlook by catalogue id, so the panel varies across the series stories. */
export const outlookFor = (id: number): ReleaseOutlookDto =>
  [announcedOutlook, expectedOutlook, irregularOutlook, mediumOutlook, lateOutlook][(id - 1) % 5]

const entry = (index: number, outlook: ReleaseOutlookDto): UpcomingSeriesDto => {
  const s = catalogue[index % catalogue.length]
  return { seriesId: s.id, title: s.title, coverUrl: cover(s.id), outlook }
}

export const upcomingItems: UpcomingSeriesDto[] = [
  entry(0, announcedOutlook),
  entry(1, { ...base, windowStart: daysAgo(1), windowEnd: daysAhead(1) }),
  entry(2, base),
  entry(3, mediumOutlook),
  entry(4, { ...mediumOutlook, interval: 30, windowStart: daysAhead(18), windowEnd: daysAhead(24), confidence: 0.67 }),
  entry(5, { ...base, interval: 30, windowStart: daysAhead(40), windowEnd: daysAhead(46) }),
  entry(6, lateOutlook),
  entry(7, { ...irregularOutlook, announcedAt: daysAhead(8), announcedBy: 'MANGA Plus' }),
]

export const upcomingHandlers: HttpHandler[] = [http.get(api('/upcoming'), () => HttpResponse.json(upcomingItems))]
