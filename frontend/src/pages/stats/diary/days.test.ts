import { i18n } from '@lingui/core'
import { beforeAll, describe, expect, it } from 'vitest'
import type { ReadingDayDto, ReadingDaySeriesDto } from '../../../api/stats'
import { bucketSeries, dayFigures, daysAround, isDayKey, readingDays } from './days'

const heat = (date: string, chapters = 1, seconds = 0) => ({ date, chapters, seconds })
const series = (seriesId: number | null, chapters: number, seconds: number, title = `Series ${seriesId}`): ReadingDaySeriesDto => ({
  seriesId,
  title,
  coverUrl: null,
  chapters,
  seconds,
})
const day = (date: string, list: ReadingDaySeriesDto[], seriesCount = list.length, missing = 0): ReadingDayDto => ({
  date,
  chapters: list.reduce((sum, s) => sum + s.chapters, missing),
  volumes: 0,
  seconds: list.reduce((sum, s) => sum + s.seconds, 0),
  pages: 0,
  series: list,
  seriesCount,
})

describe('isDayKey', () => {
  it('takes a real day and nothing else', () => {
    expect(isDayKey('2026-12-18')).toBe(true)
    for (const bad of [null, '', '2026-12', '2026-02-30', '2026-12-18T00:00', 'yesterday']) expect(isDayKey(bad)).toBe(false)
  })
})

describe('readingDays and daysAround', () => {
  const read = readingDays([heat('2026-12-20'), heat('2026-12-10', 0, 90), heat('2026-12-15', 0, 0), heat('2026-12-12')])

  it('keeps the days with chapters or time, oldest first', () => {
    expect(read.map((d) => d.date)).toEqual(['2026-12-10', '2026-12-12', '2026-12-20'])
  })
  it('steps between reading days', () => {
    expect(daysAround(read, '2026-12-12')).toMatchObject({ before: '2026-12-10', after: '2026-12-20' })
    expect(daysAround(read, '2026-12-20').after).toBeUndefined()
  })
  it('names the nearest day of one without reading, the newer when it is a tie', () => {
    expect(daysAround(read, '2026-12-13').nearest).toBe('2026-12-12')
    expect(daysAround(read, '2026-12-16').nearest).toBe('2026-12-20')
    expect(daysAround(read, '2026-12-25').nearest).toBe('2026-12-20')
    expect(daysAround(read, '2026-01-01').nearest).toBe('2026-12-10')
    expect(daysAround([], '2026-01-01').nearest).toBeUndefined()
  })
})

describe('dayFigures', () => {
  beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))
  it('leaves out what is zero and tells volumes from chapters', () => {
    expect(dayFigures({ chapters: 33, seconds: 11_220, pages: 764 })).toBe('33 chapters, 3h 7m, 764 pages')
    expect(dayFigures({ chapters: 31, volumes: 1, seconds: 0 })).toBe('30 chapters, 1 volume')
    expect(dayFigures({ chapters: 0, seconds: 0 })).toBe('')
  })
})

describe('bucketSeries', () => {
  it('takes the leaders of a day and says what is left', () => {
    const days = [day('2026-12-18', [series(1, 6, 10), series(2, 5, 90), series(3, 4, 20), series(4, 2, 30), series(5, 0, 40)])]
    const chapters = bucketSeries(days, '2026-12-18', 'chapters', 3)!
    expect(chapters.shown.map((s) => s.seriesId)).toEqual([1, 2, 3])
    expect(chapters).toMatchObject({ rest: 2, restSeries: 1, exact: true })
    expect(bucketSeries(days, '2026-12-18', 'seconds', 3)!.shown.map((s) => s.seriesId)).toEqual([2, 5, 4])
    expect(bucketSeries(days, '2026-12-19', 'chapters', 3)).toBeUndefined()
  })
  it('adds a month up by series, and a removed one by its title', () => {
    const days = [
      day('2026-11-30', [series(1, 50, 0)]),
      day('2026-12-01', [series(1, 2, 0), series(null, 3, 0, 'Gone')]),
      day('2026-12-02', [series(1, 2, 0), series(null, 3, 0, 'Gone')]),
    ]
    const month = bucketSeries(days, '2026-12', 'chapters', 3)!
    expect(month.shown.map((s) => [s.title, s.chapters])).toEqual([['Gone', 6], ['Series 1', 4]])
    expect(month).toMatchObject({ rest: 0, restSeries: 0, exact: true })
  })
  it('does not count what the server left out of a day', () => {
    const full = day('2026-12-01', [series(1, 9, 0)], 10, 4)
    expect(bucketSeries([full], '2026-12-01', 'chapters', 3)).toMatchObject({ rest: 4, restSeries: null, exact: true })
    expect(bucketSeries([full, day('2026-12-02', [series(1, 1, 0)])], '2026-12', 'chapters', 3)).toMatchObject({
      restSeries: null,
      exact: false,
    })
  })
})
