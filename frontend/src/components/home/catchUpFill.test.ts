import { expect, it } from 'vitest'
import type { CatchUpGroup, CatchUpSeries } from '../../api/home'
import { amountsFor, catchUpRows, defaultAmount, fillRows, type CatchUpAmount } from './catchUpFill'

const series = (seriesId: number, group: CatchUpGroup, minutes: (number | null)[], page = 0): CatchUpSeries => ({
  seriesId,
  seriesTitle: `Series ${seriesId}`,
  coverUrl: null,
  group,
  chapters: minutes.map((m, i) => ({
    chapterId: seriesId * 100 + i,
    label: `Ch.${i + 1}`,
    number: i + 1,
    endNumber: null,
    page: i === 0 ? page : 0,
    pageCount: i === 0 && page > 0 ? 20 : 0,
    seconds: m === null ? null : m * 60,
  })),
})
const rows = (...list: CatchUpSeries[]) => catchUpRows(list, () => true)
const filled = (list: CatchUpSeries[], amount: CatchUpAmount) => Object.fromEntries(fillRows(rows(...list), amount))

const list = [series(1, 'new', [9, 9]), series(2, 'new', [6]), series(3, 'partway', [5, 8], 10), series(4, 'near', [4, 4, 4])]

it('fills the time group by group, with whole chapters', () => {
  expect(filled(list, '15')).toEqual({ 1: 1, 2: 1, 3: 0, 4: 0 })
  expect(filled(list, '30')).toEqual({ 1: 2, 2: 1, 3: 1, 4: 0 })
  // The chapter each was left in comes before the rest of that series.
  expect(filled(list, '60')).toEqual({ 1: 2, 2: 1, 3: 2, 4: 3 })
})

it('takes one chapter even when none fits', () => {
  expect(filled([series(1, 'near', [40, 40])], '15')).toEqual({ 1: 1 })
})

it('takes all that is new and nothing else', () => {
  expect(filled(list, 'new')).toEqual({ 1: 2, 2: 1, 3: 0, 4: 0 })
})

it('counts chapters where there is no pace', () => {
  const untimed = [series(1, 'partway', [null, null, null]), series(2, 'near', [null, null])]
  expect(amountsFor(rows(...untimed))).toEqual(['c3', 'c5', 'c10'])
  expect(filled(untimed, 'c3')).toEqual({ 1: 3, 2: 0 })
  expect(filled(untimed, 'c5')).toEqual({ 1: 3, 2: 2 })
})

it('offers everything new only when something is', () => {
  expect(amountsFor(rows(...list))).toEqual(['15', '30', '60', 'new'])
  expect(amountsFor(rows(list[3]))).toEqual(['15', '30', '60'])
})

it('begins with half an hour, or with everything new when that takes less', () => {
  expect(defaultAmount(rows(series(1, 'new', [9, 9]), series(2, 'new', [6])), null)).toBe('new')
  expect(defaultAmount(rows(series(1, 'new', [10, 10, 10])), null)).toBe('new')
  expect(defaultAmount(rows(series(1, 'new', [10, 10, 11])), null)).toBe('30')
  expect(defaultAmount(rows(list[3]), null)).toBe('30')
  // Without a pace for every new chapter nobody knows how long they take.
  expect(defaultAmount(rows(series(1, 'new', [5, null])), null)).toBe('30')
  expect(defaultAmount(rows(series(1, 'new', [null, null])), null)).toBe('new')
  expect(defaultAmount(rows(series(1, 'new', Array(6).fill(null))), null)).toBe('c5')
})

it('keeps the last choice while it is still offered', () => {
  expect(defaultAmount(rows(...list), '15')).toBe('15')
  expect(defaultAmount(rows(list[3]), 'new')).toBe('30')
})

it('works out the whole chapter from the time for its rest', () => {
  expect(rows(list[2])[0].chapters[0]).toMatchObject({ seconds: 600, page: 10 })
})

it('ends a part at a chapter that cannot be opened here', () => {
  const [row] = catchUpRows([list[3]], (id) => id !== 401)
  expect(row.chapters.map((c) => c.id)).toEqual([400])
  expect(catchUpRows([list[3]], () => false)).toEqual([])
})
