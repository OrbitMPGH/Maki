import { describe, expect, it } from 'vitest'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import type { RenderedRow } from './ChapterTableBody'
import {
  bucketEnds,
  bucketOf,
  numberAt,
  numbersOn,
  rangeBuckets,
  rangeMarks,
  rangeRows,
  rangeScale,
  shareOf,
  stopFor,
} from './chapterRange'
import { finishedVolumes } from './chapterTable'

let nextId = 1
const chapter = (number: number | null, extra: Partial<ChapterDto> = {}) =>
  ({ id: nextId++, number, volume: null, isOneShot: false, wanted: true, hasFile: false, fileMissing: false, language: 'en', ...extra }) as ChapterDto
const run = (from: number, to: number, extra?: Partial<ChapterDto>) =>
  Array.from({ length: to - from + 1 }, (_, i) => chapter(from + i, extra))
const row = (c: ChapterDto): RenderedRow => ({ kind: 'chapter', key: `chapter:${c.id}`, chapter: c })
const progressOf = (read: ChapterDto[], watched: ChapterDto[] = []) =>
  new Map(
    [...read.map((c) => [c, false] as const), ...watched.map((c) => [c, true] as const)].map(([c, w]) => [
      c.id,
      { chapterId: c.id, completed: true, watched: w, external: false, unreadAt: null } as ChapterProgressDto,
    ]),
  )

describe('the scale of the range bar', () => {
  it('needs a hundred numbered chapters', () => {
    expect(rangeScale(run(1, 99))).toBeNull()
    expect(rangeScale([...run(1, 99), chapter(null), chapter(null)])).toBeNull()
    expect(rangeScale(run(1, 100))).not.toBeNull()
    expect(rangeScale([...run(1, 60, { volume: 1 }), ...run(1, 60, { volume: 2 })])).toBeNull()
  })

  it('has equal buckets, at most sixty, over the whole series', () => {
    const scale = rangeScale(run(1, 1394))!
    expect(scale).toMatchObject({ first: 1, last: 1394, start: 1, step: 25, count: 56 })
    expect(bucketEnds(scale, 24)).toEqual([601, 625])
    expect(bucketEnds(scale, 55)).toEqual([1376, 1394])
  })

  it('puts chapter 0 into the first bucket, and a decimal with its whole number', () => {
    const scale = rangeScale(run(0, 1200))!
    expect(bucketEnds(scale, 0)[0]).toBe(0)
    expect(bucketOf(scale, 0)).toBe(0)
    expect(bucketOf(scale, scale.step + 0.5)).toBe(0)
    expect(bucketOf(scale, scale.step + 1)).toBe(1)
  })

  it('starts where the series does', () => {
    const scale = rangeScale(run(701, 900))!
    expect(scale.first).toBe(701)
    expect(shareOf(scale, 701)).toBe(0)
  })

  it('gives up on numbers that are dates or strays', () => {
    expect(rangeScale([...run(1, 120), chapter(20240101)])).toBeNull()
  })

  it('leads from a share of the bar to a number in the series', () => {
    const scale = rangeScale(run(1, 1394))!
    expect(numberAt(scale, 0)).toBe(1)
    expect(numberAt(scale, 1)).toBe(1394)
    expect(numberAt(scale, shareOf(scale, 700))).toBe(700)
  })

  it('has no more marks than have room', () => {
    const scale = rangeScale(run(1, 1394))!
    const marks = rangeMarks(scale, 5).map((m) => m.number)
    expect(marks[0]).toBe(1)
    expect(marks.length).toBeLessThanOrEqual(5)
  })
})

describe('what a bucket holds', () => {
  const chapters = run(1, 100, { hasFile: true })
  const scale = rangeScale(chapters)!

  it('stacks read, watched, on disk and missing', () => {
    const wide = { first: 1, last: 100, start: 1, step: 10, count: 10 }
    const mixed = chapters.map((c, i) => (i >= 6 && i < 10 ? { ...c, hasFile: i < 8, fileMissing: i < 8 } : c))
    const [first] = rangeBuckets(wide, mixed, progressOf(mixed.slice(0, 2), mixed.slice(2, 3)))
    expect(first).toEqual({ total: 10, read: 3, onDisk: 6, missing: 2, fill: [20, 30, 60, 80] })
  })

  it('counts a number in two languages once, in its best state', () => {
    const twice = [...chapters, ...run(1, 100, { language: 'fr' })]
    const buckets = rangeBuckets(scale, twice, progressOf(twice.slice(0, 1)))
    expect(buckets.reduce((sum, b) => sum + b.total, 0)).toBe(100)
    expect(buckets.reduce((sum, b) => sum + b.onDisk, 0)).toBe(100)
    expect(buckets.reduce((sum, b) => sum + b.read, 0)).toBe(1)
  })

  it('leaves out chapters without a number', () => {
    const buckets = rangeBuckets(scale, [chapter(null, { hasFile: true })], new Map())
    expect(buckets.every((b) => b.total === 0 && b.fill[3] === 0)).toBe(true)
  })
})

describe('rows and numbers', () => {
  const [one, two, special, three, five] = [chapter(1), chapter(2), chapter(null), chapter(3), chapter(5)]
  const closed: RenderedRow = { kind: 'volume', key: 'volume:v2', collapsed: true, done: false, group: { key: 'v2', volume: 2, chapters: [three, five] } }
  const rows = rangeRows([row(one), row(two), row(special), closed])

  it('goes to the number, else to the next one the list has, else to the last', () => {
    expect(stopFor(rows, 2)?.row).toBe(1)
    expect(stopFor(rows, 4)).toEqual({ number: 5, row: 3 })
    expect(stopFor(rows, 99)?.number).toBe(5)
    expect(stopFor(rangeRows([row(special)]), 1)).toBeNull()
  })

  it('knows which numbers a stretch of rows shows', () => {
    expect(numbersOn(rows, 0, 1)).toEqual([1, 2])
    expect(numbersOn(rows, 1, 3)).toEqual([2, 5])
    expect(numbersOn(rows, 2, 2)).toBeNull()
  })
})

describe('finished volumes', () => {
  const first = run(1, 3, { volume: 1, hasFile: true })
  const second = run(4, 6, { volume: 2, hasFile: true })

  it('are those with every chapter read or watched', () => {
    const progress = progressOf(first.slice(0, 2), [first[2], second[0]])
    expect([...finishedVolumes([...first, ...second], progress)]).toEqual(['v1'])
  })

  it('are not held open by a chapter nobody wants that has no file', () => {
    const skipped = chapter(3.5, { volume: 1, wanted: false })
    expect([...finishedVolumes([...first, skipped], progressOf(first))]).toEqual(['v1'])
    expect([...finishedVolumes([...first, { ...skipped, wanted: true }], progressOf(first))]).toEqual([])
  })

  it('never include the chapters without a volume', () => {
    const loose = run(7, 8, { hasFile: true })
    expect(finishedVolumes(loose, progressOf(loose)).size).toBe(0)
  })
})
