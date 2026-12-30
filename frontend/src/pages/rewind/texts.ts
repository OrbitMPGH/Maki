import { plural, t } from '@lingui/core/macro'
import { formatHour, formatLongDay, formatLongDayRange, formatNumber, formatTime, monthName } from '../../format'
import type { PageId } from './pages'
import type { Month, RewindYear } from './year'
import { dateAt } from './year'

/** The small words Rewind puts beside its pictures: dates, times and counts. Call them while drawing, never at import. */

export const dayText = (y: RewindYear, d: number): string => formatLongDay(dateAt(y, d))
export const monthText = (m: Month, style: 'short' | 'long' = 'long'): string => monthName(m.month, style)
/** "November", for a Rewind of one month. */
export const ownMonth = (y: RewindYear): string => monthName(y.month ?? 1)
/** 5.2 is "05:12". */
export const timeText = (h: number): string => {
  const minutes = Math.floor(h * 60 + 1e-6)
  return formatTime(new Date(2001, 0, 1, Math.floor(minutes / 60), minutes % 60))
}
export const hourText = (h: number): string => formatHour(h)
export const chaptersText = (n: number): string => plural(n, { one: '# chapter', other: '# chapters' })
export const spanText = (y: RewindYear): string => formatLongDayRange(y.firstDay, y.lastDay)
/** "Chapter 12 of 1,332" */
export const placeText = (n: number, of: number): string => {
  const place = formatNumber(n)
  const all = formatNumber(of)
  return t`Chapter ${place} of ${all}`
}

/** What a page is called on its mark at the top, and to a screen reader. */
export function pageText(id: PageId, y: RewindYear): string {
  switch (id) {
    case 'hello':
      return t`Welcome`
    case 'open':
      return t`The whole year`
    case 'first':
      return t`First chapter`
    case 'quiet':
      return y.quiet ? monthText(y.quiet) : ''
    case 'busy':
      return y.busy ? monthText(y.busy) : ''
    case 'genre':
      return t`Genres`
    case 'time':
      return t`Reading time`
    case 'dial':
      return t`Busiest hour`
    case 'hours':
      return t`The day in two halves`
    case 'days':
      return t`Days in a row`
    case 'tower':
      return t`Biggest day`
    case 'guess':
      return t`Your guess`
    case 'race':
      return t`Month by month`
    case 'win':
      return t`Most read`
    case 'fell':
      return t`Finished series`
    case 'scores':
      return t`Your scores`
    case 'dates':
      return t`First dates`
    case 'type':
      return t`Reader type`
    case 'keep':
      return t`Your card`
    case 'bye':
      return t`Goodbye`
  }
}
