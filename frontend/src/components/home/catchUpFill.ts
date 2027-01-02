import type { CatchUpSeries } from '../../api/home'
import { secondsLeftOf, secondsOf, type SittingChapter, type SittingSeries } from '../../lib/sitting'

/** How much to read: minutes, a number of chapters where there is no pace, or all that is new. */
export type CatchUpAmount = '15' | '30' | '60' | 'c3' | 'c5' | 'c10' | 'new'

export interface CatchUpRow extends SittingSeries {
  group: CatchUpSeries['group']
}

const TIMES: CatchUpAmount[] = ['15', '30', '60']
const COUNTS: CatchUpAmount[] = ['c3', 'c5', 'c10']

/**
 * The server's answer as a sitting holds it. A chapter that can't be opened now ends its series' part,
 * as a missing one does.
 */
export function catchUpRows(series: CatchUpSeries[], usable: (chapterId: number) => boolean): CatchUpRow[] {
  return series
    .map((s) => {
      const end = s.chapters.findIndex((c) => !usable(c.chapterId))
      const chapters = (end < 0 ? s.chapters : s.chapters.slice(0, end)).map((c): SittingChapter => {
        const rest = c.pageCount > 0 ? 1 - c.page / c.pageCount : 1
        return {
          id: c.chapterId,
          label: c.label,
          number: c.number,
          end: c.endNumber,
          page: c.page,
          pageCount: c.pageCount,
          // The server gives the time for the rest. A sitting needs the whole, as the page moves on.
          seconds: c.seconds === null || rest <= 0 ? c.seconds : c.seconds / rest,
        }
      })
      return { id: s.seriesId, title: s.seriesTitle, coverUrl: s.coverUrl, group: s.group, chapters }
    })
    .filter((s) => s.chapters.length > 0)
}

/** What can be chosen for these rows. Without a pace in any of them there are no times to offer. */
export function amountsFor(rows: CatchUpRow[]): CatchUpAmount[] {
  const paced = rows.some((r) => r.chapters.some((c) => c.seconds !== null))
  return [...(paced ? TIMES : COUNTS), ...(rows.some((r) => r.group === 'new') ? (['new'] as const) : [])]
}

/** The last choice, else half an hour (or five chapters). All that is new only when it takes no longer than that. */
export function defaultAmount(rows: CatchUpRow[], kept: string | null): CatchUpAmount {
  const amounts = amountsFor(rows)
  const before = amounts.find((a) => a === kept)
  if (before) return before
  const usual = amounts[1]
  if (!amounts.includes('new')) return usual
  const chapters = rows.filter((r) => r.group === 'new').flatMap((r) => r.chapters)
  const counted = usual.startsWith('c')
  const takes = counted ? chapters.length : secondsOf(chapters)
  const room = counted ? Number(usual.slice(1)) : Number(usual) * 60
  return takes !== null && takes <= room ? 'new' : usual
}

/**
 * How many chapters of each series fit, by series id. New chapters first, then the ones left partway,
 * then the rest of those series and the ones with little left. Whole chapters only, and at least one.
 */
export function fillRows(rows: CatchUpRow[], amount: CatchUpAmount): Map<number, number> {
  const taken = new Map(rows.map((r) => [r.id, 0]))
  if (amount === 'new') {
    for (const row of rows) if (row.group === 'new') taken.set(row.id, row.chapters.length)
    return taken
  }
  const counted = amount.startsWith('c')
  const known = rows.flatMap((r) => r.chapters.map(secondsLeftOf)).filter((s) => s !== null)
  // A chapter without a pace takes what the others take on average.
  const average = known.length > 0 ? known.reduce((sum, s) => sum + s, 0) / known.length : 0
  let room = counted ? Number(amount.slice(1)) : Number(amount) * 60
  let empty = true
  const take = (row: CatchUpRow, upTo: number) => {
    for (let i = taken.get(row.id)!; i < Math.min(upTo, row.chapters.length); i++) {
      const cost = counted ? 1 : (secondsLeftOf(row.chapters[i]) ?? average)
      if (cost > room && !empty) return
      room -= cost
      empty = false
      taken.set(row.id, i + 1)
    }
  }
  for (const row of rows) if (row.group === 'new') take(row, Infinity)
  for (const row of rows) if (row.group === 'partway') take(row, 1)
  for (const row of rows) if (row.group !== 'new') take(row, Infinity)
  return taken
}

/** What the plus on a series that didn't fit takes in: all that is new, or one chapter. */
export const addedCount = (row: CatchUpRow) => (row.group === 'new' ? row.chapters.length : 1)
