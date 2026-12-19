import type { ActivityTotals } from '../../api/hooks'

export const MIN_SITTINGS = 3
export const MIN_TIMED_SECONDS = 15 * 60
export const MIN_SERIES_STARTED = 3

const MIN_DELTA_BASE: Partial<Record<keyof ActivityTotals, number>> = {
  chaptersRead: 5,
  pagesRead: 100,
  readingSeconds: 30 * 60,
  daysActive: 3,
  seriesStarted: 3,
  seriesFinished: 3,
}

export function deltaHasBase(metric: keyof ActivityTotals, previous: number): boolean {
  return previous >= (MIN_DELTA_BASE[metric] ?? 1)
}
