import type { ActivityTotals } from '../../../api/hooks'
import { daysInRange, daysSoFar, resolveRange, type DateRange, type RangePreset } from '../StatsRange'

/** Fewer reading days than this and a chart, a ranking or a shelf of the window has nothing to say. */
export const QUIET_DAYS = 3

export const isQuiet = (totals: Pick<ActivityTotals, 'daysActive'>) => totals.daysActive < QUIET_DAYS

/** What a quiet window is called. `begun` is a month or year whose days so far couldn't be anything else. */
export type QuietKind = 'begun' | 'month' | 'stretch' | 'year' | 'all'

export function quietKind(preset: RangePreset, range: DateRange, today?: string): QuietKind {
  if (preset === 'all') return 'all'
  if ((preset === 'month' || preset === 'year') && daysSoFar(range, today) < QUIET_DAYS) return 'begun'
  const days = daysInRange(range)
  return days <= 31 ? 'month' : days < 360 ? 'stretch' : 'year'
}

export interface WiderRange {
  preset: RangePreset
  /** The calendar year of `preset: 'year'`. */
  year: number
  range: DateRange
}

/** The page's windows that reach further than this one, the nearest first. */
export function widerRanges(preset: RangePreset, range: DateRange, earliestYear: number): WiderRange[] {
  const year = Number(range.from.slice(0, 4))
  const wholeYear = range.from.endsWith('-01-01') && range.to.endsWith('-12-31')
  const wider: Record<RangePreset, RangePreset[]> = {
    '30d': ['90d', '12m', 'all'],
    month: ['90d', '12m', 'all'],
    '90d': ['12m', 'all'],
    '12m': ['all'],
    year: wholeYear ? ['all'] : ['year', 'all'],
    all: [],
  }
  return wider[preset]
    .map((next) => ({ preset: next, year, range: resolveRange(next, year, null, earliestYear) }))
    .filter((next) => daysInRange(next.range) > daysInRange(range))
}
