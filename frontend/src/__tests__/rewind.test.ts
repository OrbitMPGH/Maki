import { i18n } from '@lingui/core'
import { beforeEach, describe, expect, it } from 'vitest'
import { fullYear, oneMonth, smallYear } from '../../.storybook/mocks/rewind'
import type { RewindDto } from '../api/rewind'
import { PAGES, pagesOf } from '../pages/rewind/pages'
import { runRace } from '../pages/rewind/race'
import { picksOf } from '../pages/rewind/scenes/guess'
import { buildWall } from '../pages/rewind/wall'
import { readYear } from '../pages/rewind/year'

const MOST = 5200
const year = (reads: RewindDto['reads'], over: Partial<RewindDto> = {}) =>
  readYear({ ...fullYear(), reads, ...over }, MOST)

beforeEach(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

describe('readYear', () => {
  it('ranks series by chapters and puts the one read first ahead on a tie', () => {
    const y = year([[4, 0, 600, 2], [7, 1, 600, 5], [2, 2, 600, 2]])
    expect(y.series.map((s) => s.chapters)).toEqual([5, 2, 2])
    expect(y.series.map((s) => s.title)).toEqual([7, 4, 2].map((i) => fullYear().series[i].title))
    expect(y.chapters).toBe(9)
    expect(y.pieces).toHaveLength(9)
  })

  it('leaves out reads that point outside the year or at no series', () => {
    const y = year([[0, 0, 600, 1], [0, 365, 600, 1], [99, 3, 600, 1], [0, 4, 600, 0]])
    expect(y.chapters).toBe(1)
  })

  it('keeps to the limit when two series take turns, and every hour keeps its chapters', () => {
    const turns: RewindDto['reads'] = Array.from({ length: 5202 }, (_, i) => [i % 2, Math.floor(i / 20), 600 + (i % 20) * 10, 1])
    const y = year(turns)
    const few = readYear({ ...fullYear(), reads: turns }, 2600)
    expect(few.pieces.length).toBeLessThanOrEqual(2600)
    expect(few.pieces.reduce((sum, p) => sum + p.n, 0)).toBe(5202)
    expect(few.series.map((x) => x.chapters)).toEqual(y.series.map((x) => x.chapters))
    const inHours = Array<number>(24).fill(0)
    for (const p of few.pieces) inHours[p.hr] += p.n
    expect(inHours).toEqual(few.perHour)
  })

  it('puts a day together only when the hours are still too many', () => {
    const reads: RewindDto['reads'] = Array.from({ length: 40 }, (_, i) => [0, Math.floor(i / 4), 480 + (i % 4) * 120, 1])
    expect(readYear({ ...fullYear(), reads }, 40).pieces).toHaveLength(40)
    expect(readYear({ ...fullYear(), reads }, 12).pieces.map((p) => p.n)).toEqual(Array(10).fill(4))
    // Nothing is thrown away, not even past the limit.
    expect(readYear({ ...fullYear(), reads }, 5).pieces).toHaveLength(10)
  })

  it('puts chapters together once there are too many to draw, without losing any', () => {
    const data = fullYear()
    const y = readYear(data, 300)
    expect(y.pieces.length).toBeLessThanOrEqual(300)
    expect(y.pieces.reduce((sum, p) => sum + p.n, 0)).toBe(data.chapters)
    expect(y.series.reduce((sum, s) => sum + s.pieces.length, 0)).toBe(y.pieces.length)
  })

  it('finds the longest run of days', () => {
    const y = year([[0, 3, 600, 1], [0, 4, 600, 1], [0, 5, 600, 4], [0, 9, 600, 9], [0, 10, 600, 9]])
    expect(y.streak).toEqual({ from: 3, to: 5, days: 3, chapters: 6 })
  })

  it('splits the biggest day at its longest break, but not for one straggler', () => {
    const morning: RewindDto['reads'] = [[0, 8, 480, 1], [0, 8, 490, 1], [0, 8, 500, 1]]
    const evening: RewindDto['reads'] = [[0, 8, 1200, 1], [0, 8, 1210, 1], [0, 8, 1220, 1]]
    expect(year([...morning, ...evening]).top).toMatchObject({ day: 8, chapters: 6, early: 3, pause: [500 / 60, 20] })
    expect(year([...morning, evening[0]]).top.pause).toBeNull()
  })

  it('calls no month quiet that reading only began in', () => {
    const reads: RewindDto['reads'] = [[0, 0, 600, 1], [0, 20, 600, 12], [0, 50, 600, 4], [0, 80, 600, 20]]
    const y = year(reads, { firstDay: '2026-07-15', lastDay: '2026-10-31' })
    expect(y.months.map((m) => [m.month, m.whole])).toEqual([[7, false], [8, true], [9, true], [10, true]])
    expect(y.busy?.month).toBe(10)
    expect(y.quiet?.month).toBe(9)
  })

  it('counts a series as a first date only when it was dropped after one day and had more to give', () => {
    const dates = readYear(fullYear(), MOST).dates
    const titles = fullYear().series
    expect(dates.length).toBeGreaterThanOrEqual(3)
    const y = readYear(fullYear(), MOST)
    for (const { s } of dates) {
      expect(y.series[s]).toMatchObject({ days: 1, finished: false, started: true })
      expect(titles.findIndex((x) => x.title === y.series[s].title)).toBeGreaterThanOrEqual(12)
    }
  })
})

describe('what may be shown around', () => {
  it('names no series on the card that is for adults, or whose rating nobody knows', () => {
    const series = fullYear().series.map((s, i) => ({ ...s, mature: i === 0 ? true : i === 1 ? null : false }))
    const y = year([[0, 0, 600, 3], [1, 0, 610, 2], [2, 0, 620, 1]], { series })
    expect(y.series.map((s) => s.shareable)).toEqual([false, false, true])
  })

  it('never calls an adult genre the one somebody kept coming back to', () => {
    const series = fullYear().series.map((s) => ({ ...s, genres: ['Hentai', 'Smut', 'Drama'] }))
    expect(year([[0, 0, 600, 20]], { series }).genres.flatMap((g) => g.genres)).toEqual(['Drama'])
  })
})

describe('pagesOf', () => {
  it('shows every page for a full year', () => {
    expect([...pagesOf(readYear(fullYear(), MOST))].sort()).toEqual([...PAGES].sort())
  })

  it('keeps the welcome, the card and the goodbye for a small one, and drops pictures too thin to read', () => {
    const pages = pagesOf(readYear(smallYear(), MOST))
    expect(pages).toEqual(expect.arrayContaining(['hello', 'open', 'keep', 'bye']))
    for (const id of ['race', 'dial', 'hours', 'fell', 'scores', 'dates', 'type'] as const) expect(pages).not.toContain(id)
  })

  it('shows whichever of the two months came first, first', () => {
    const first: RewindDto['reads'] = [[0, 5, 600, 30], [0, 40, 600, 1], [0, 70, 600, 9]]
    const pages = pagesOf(year(first))
    expect(pages.indexOf('busy')).toBe(pages.indexOf('quiet') - 1)
  })

  it('asks which series was read most only with four to pick from and one right answer', () => {
    const reads = (...chapters: number[]): RewindDto['reads'] => chapters.map((n, i) => [i, i, 600, n])
    expect(pagesOf(year(reads(9, 8, 4, 2)))).toContain('guess')
    expect(pagesOf(year(reads(9, 8, 4)))).not.toContain('guess')
    expect(pagesOf(year(reads(9, 9, 4, 2)))).not.toContain('guess')
  })

  it('offers the four most read series, the same way every time', () => {
    const y = readYear(fullYear(), MOST)
    expect([...picksOf(y)].sort()).toEqual([0, 1, 2, 3])
    expect(picksOf(y)).toEqual(picksOf(y))
  })
})

describe('a month', () => {
  const month = (reads: RewindDto['reads']) => readYear({ ...oneMonth(11), reads }, MOST)

  it('has six pages at most, and none about what kind of reader somebody is', () => {
    expect(pagesOf(readYear(oneMonth(4), MOST))).toEqual(['hello', 'hours', 'days', 'tower', 'win', 'bye'])
  })

  it('leaves out the days in a row and the biggest day when there is nothing to them', () => {
    const scattered: RewindDto['reads'] = [3, 9, 14, 27].map((d) => [0, d, 600, 3])
    expect(pagesOf(month(scattered))).toEqual(['hello', 'hours', 'win', 'bye'])
  })

  it('covers its own days', () => {
    const y = readYear(oneMonth(4), MOST)
    expect([y.month, y.days, y.months.length]).toEqual([4, 30, 1])
  })
})

describe('runRace', () => {
  const y = readYear(fullYear(), MOST)
  const race = runRace(y)

  it('ends with the ranking of the year', () => {
    const best = [...race.final].filter((r) => r.inn).sort((a, b) => a.rank - b.rank)
    expect(best.map((r) => r.chapters)).toEqual(y.series.slice(0, 5).map((s) => s.chapters))
    expect(race.leads[race.leads.length - 1].s).toBe(best[0].s)
  })

  it('never runs backwards, and finds the day of a moment', () => {
    for (let d = 1; d < y.days; d++) expect(race.ms(d)).toBeGreaterThan(race.ms(d - 1))
    for (const d of [0, 12.5, 200.25, 364]) expect(race.day(race.ms(d))).toBeCloseTo(d, 3)
  })

  it('makes a row as long as its chapters, also when a cover stands for several', () => {
    // The same number of covers for both.
    const reads: RewindDto['reads'] = Array.from({ length: 60 }, (_, d) => [[0, d, 600, 9], [1, d, 900, 4]] as RewindDto['reads']).flat()
    const packed = readYear({ ...fullYear(), reads }, 130)
    const { final, finalTop } = runRace(packed)
    const [a, b] = [0, 1].map((n) => final.find((r) => packed.series[r.s].chapters === [540, 240][n])!)
    expect(packed.pieces.length).toBeLessThanOrEqual(130)
    expect((a.v * a.wide) / (b.v * b.wide)).toBeCloseTo(540 / 240)
    expect(finalTop).toBeCloseTo(a.v * a.wide)
    expect(race.final.every((r) => r.wide === 1)).toBe(true)
  })

  it('hurries through the days before the first chapter', () => {
    const late = runRace(year([[0, 300, 600, 9], [1, 320, 600, 9], [2, 350, 600, 9]]))
    expect(late.ms(300) / late.total).toBeLessThan(0.25)
  })
})

describe('buildWall', () => {
  const y = readYear(fullYear(), MOST)

  it.each([false, true])('hangs every cover in a place of its own (narrow: %s)', (narrow) => {
    const wall = buildWall(y, narrow)
    const places = new Set(Array.from(wall.col, (c, i) => `${c},${wall.row[i]}`))
    expect(places.size).toBe(wall.cols * wall.rows)
    expect(wall.col).toHaveLength(wall.chapters + 1 + wall.fillers.length)
  })

  const rowsOf = (wall: ReturnType<typeof buildWall>) => {
    const { left, top, wide, rows } = wall.lettering
    const cells = new Set(Array.from(wall.col, (c, i) => (wall.now[i] ? `${c - left},${wall.row[i] - top}` : '')))
    return Array.from({ length: rows }, (_, r) => Array.from({ length: wide }, (_, c) => (cells.has(`${c},${r}`) ? '#' : '.')).join(''))
  }

  it('writes a month by its short name, in the middle, and never turns it over', () => {
    const wall = buildWall(readYear(oneMonth(11), MOST), false)
    const { left, wide, count } = wall.lettering
    expect([count, wide, left]).toEqual([3, 23, 13])
    expect(rowsOf(wall)[0]).toBe('###..## .#####. ###.###'.replaceAll(' ', '.'))
    expect(wall.next).toEqual(wall.now)
  })

  it('writes the number of the month where the names need other letters', () => {
    i18n.loadAndActivate({ locale: 'ja', messages: {} })
    const wall = buildWall(readYear(oneMonth(4), MOST), true)
    expect(wall.lettering.count).toBe(2)
    expect(rowsOf(wall)[0]).toBe('.####. ...###'.replaceAll(' ', '.'))
  })

  it.each([false, true])('gives the ninja something to look over at the end of every month (narrow: %s)', (narrow) => {
    for (let m = 1; m <= 12; m++) {
      const wall = buildWall(readYear(oneMonth(m), MOST), narrow)
      const { count, cols, gap, perch } = wall.lettering
      const at = (count - 1) * (cols + gap) + perch
      expect(rowsOf(wall)[0][Math.floor(at)] + rowsOf(wall)[0][Math.ceil(at)]).toBe('##')
    }
  })

  it('writes the year and the next one with covers that can be seen', () => {
    const wall = buildWall(y, false)
    const { left, top, cols, gap } = wall.lettering
    const digit = (lit: Uint8Array, n: number) => {
      const cells = new Set(Array.from(wall.col, (c, i) => (lit[i] ? `${c - left - n * (cols + gap)},${wall.row[i] - top}` : '')))
      return Array.from({ length: 9 }, (_, r) => Array.from({ length: cols }, (_, c) => (cells.has(`${c},${r}`) ? '#' : '.')).join(''))
    }
    expect(digit(wall.now, 3)[2]).toBe('###.###')
    expect(digit(wall.now, 3)[3]).toBe('###....')
    expect(digit(wall.next, 3)[2]).toBe('....###')
    expect(digit(wall.now, 0)).toEqual(digit(wall.next, 0))
  })
})
