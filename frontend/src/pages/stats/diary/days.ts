import { plural } from '@lingui/core/macro'
import type { HeatmapDay } from '../../../api/hooks'
import type { ReadingDayDto, ReadingDaySeriesDto } from '../../../api/stats'
import { formatTimeSpent } from '../../../format'
import { isoDate } from '../StatsRange'

/** A real "yyyy-MM-dd": the address can hold anything. */
export function isDayKey(value: string | null): value is string {
  if (!value || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return false
  const date = new Date(`${value}T00:00:00`)
  return !Number.isNaN(date.getTime()) && isoDate(date) === value
}

/** The days with reading on them, oldest first, keyed "yyyy-MM-dd". */
export function readingDays(days: HeatmapDay[]): HeatmapDay[] {
  return days
    .filter((d) => d.chapters > 0 || d.seconds > 0)
    .map((d) => ({ ...d, date: d.date.slice(0, 10) }))
    .sort((a, b) => (a.date < b.date ? -1 : 1))
}

const noon = (date: string) => new Date(`${date}T12:00:00`).getTime()

/** The reading days next to a day, which may itself have none. Of two equally near, the newer is `nearest`. */
export function daysAround(read: HeatmapDay[], date: string): { before?: string; after?: string; nearest?: string } {
  let before: string | undefined
  let after: string | undefined
  for (const day of read) {
    if (day.date < date) before = day.date
    else if (day.date > date) {
      after = day.date
      break
    }
  }
  const nearest = before && after && noon(date) - noon(before) < noon(after) - noon(date) ? before : (after ?? before)
  return { before, after, nearest }
}

/** "30 chapters, 1 volume, 3h 7m, 764 pages", without what is zero. Empty for a day with nothing. */
export function dayFigures(day: { chapters: number; volumes?: number; seconds: number; pages?: number }): string {
  const volumes = day.volumes ?? 0
  const pages = day.pages ?? 0
  const chapters = day.chapters - volumes
  return [
    chapters > 0 && plural(chapters, { one: '# chapter', other: '# chapters' }),
    volumes > 0 && plural(volumes, { one: '# volume', other: '# volumes' }),
    day.seconds > 0 && formatTimeSpent(day.seconds),
    pages > 0 && plural(pages, { one: '# page', other: '# pages' }),
  ]
    .filter(Boolean)
    .join(', ')
}

export type SeriesMeasure = 'chapters' | 'seconds'

export interface BucketSeries {
  shown: ReadingDaySeriesDto[]
  /** What the rest adds up to, in the measure asked for. */
  rest: number
  /** How many series the rest is. Null when a day held more series than the server sends. */
  restSeries: number | null
  /** False when a series may have read more than counted here, for the same reason. */
  exact: boolean
}

/** The series that lead one bar, a day ("2026-12-18") or a month ("2026-12"). Undefined when nothing was read in it. */
export function bucketSeries(days: ReadingDayDto[], key: string, by: SeriesMeasure, most: number): BucketSeries | undefined {
  const inside = days.filter((d) => d.date.startsWith(key))
  if (inside.length === 0) return undefined
  const merged = new Map<string, ReadingDaySeriesDto>()
  for (const series of inside.flatMap((d) => d.series)) {
    const id = series.seriesId !== null ? `s${series.seriesId}` : series.title
    const sofar = merged.get(id)
    merged.set(
      id,
      sofar
        ? { ...sofar, chapters: sofar.chapters + series.chapters, seconds: sofar.seconds + series.seconds }
        : series,
    )
  }
  const cut = inside.some((d) => d.seriesCount > d.series.length)
  const oneDay = inside.length === 1
  const shown = [...merged.values()]
    .filter((s) => s[by] > 0)
    .sort((a, b) => b[by] - a[by])
    .slice(0, most)
  const total = inside.reduce((sum, d) => sum + d[by], 0)
  return {
    shown,
    rest: total - shown.reduce((sum, s) => sum + s[by], 0),
    restSeries: cut ? null : [...merged.values()].filter((s) => s[by] > 0).length - shown.length,
    exact: oneDay || !cut,
  }
}
