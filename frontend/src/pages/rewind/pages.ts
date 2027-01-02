import type { RewindYear } from './year'
import { MAX_DATES } from './year'

export const PAGES = [
  'hello', 'open', 'first', 'quiet', 'busy', 'genre', 'time', 'dial', 'hours', 'days', 'tower', 'guess', 'race', 'win', 'fell',
  'scores', 'dates', 'type', 'keep', 'bye',
] as const
export type PageId = (typeof PAGES)[number]

/** A page is left out when the year has too little for it: a short picture reads as a broken one. */
const NEEDS: Partial<Record<PageId, (y: RewindYear) => boolean>> = {
  quiet: (y) => y.quiet !== null,
  busy: (y) => y.busy !== null,
  genre: (y) => y.genres.length > 0,
  time: (y) => y.hours >= 5 && y.pieces.length >= 30,
  dial: (y) => y.chapters >= 10,
  hours: (y) => y.chapters >= 10,
  days: (y) => y.streak.days >= 3 && y.chapters >= 10,
  tower: (y) => y.top.pieces.length >= 10,
  // With two series level at the top there is no right answer.
  guess: (y) => y.series.length >= 4 && y.series[0].chapters >= 3 && y.series[0].chapters > y.series[1].chapters,
  race: (y) => y.months.length >= 3 && y.series.length >= 3,
  win: (y) => y.series.length > 0 && y.series[0].chapters >= 3,
  fell: (y) => y.series.length >= 8 && y.open.length >= 3,
  scores: (y) => y.scores.length >= 5,
  dates: (y) => y.dates.length >= Math.min(3, MAX_DATES),
  type: (y) => y.chapters >= 10,
}

/** A month is over in a minute: what somebody did in it, and not what kind of reader that makes them. */
const MONTH_PAGES = new Set<PageId>(['hello', 'hours', 'days', 'tower', 'win', 'bye'])

/** The pages this year has, in the order they are flown through: whichever of the two months comes first is seen first. */
export function pagesOf(y: RewindYear): PageId[] {
  const pages = PAGES.filter((id) => (y.month === null || MONTH_PAGES.has(id)) && (NEEDS[id]?.(y) ?? true))
  if (y.quiet && y.busy && y.busy.start < y.quiet.start) {
    const at = pages.indexOf('quiet')
    pages.splice(at, 2, 'busy', 'quiet')
  }
  return pages
}
