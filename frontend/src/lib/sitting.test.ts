import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import {
  addReadingTime,
  askedOf,
  bindSitting,
  countLeft,
  dropUnreadable,
  enterChapter,
  finishChapter,
  getSitting,
  inSitting,
  keepSitting,
  nextInSitting,
  passSeries,
  reconcileSitting,
  resetSitting,
  secondsOf,
  startSitting,
  unpassSeries,
} from './sitting'

const chapter = (id: number) => ({ id, label: `Ch.${id}`, number: id, end: null, page: 0, pageCount: 0, seconds: 600 })
const series = () => [
  { id: 1, title: 'One', coverUrl: null, chapters: [chapter(11), chapter(12)] },
  { id: 2, title: 'Two', coverUrl: null, chapters: [chapter(21), chapter(22)] },
  { id: 3, title: 'Three', coverUrl: null, chapters: [chapter(31)] },
]
const next = (from: number) => nextInSitting(getSitting(), from)?.chapter.id ?? null
const stored = (id: number) => JSON.parse(localStorage.getItem(`maki-sitting:${id}`) ?? 'null')

beforeEach(() => {
  bindSitting(null)
  localStorage.clear()
  bindSitting(1)
})
afterEach(() => {
  resetSitting()
  vi.useRealTimers()
})

it('is each account\'s own, and there again after a reload', () => {
  startSitting(series(), true)
  enterChapter(11)
  bindSitting(2)
  expect(getSitting().sitting).toBeNull()
  bindSitting(1)
  expect(getSitting().sitting).toMatchObject({ current: 11 })
})

it('is over a day after it was last used', () => {
  vi.useFakeTimers()
  startSitting(series(), true)
  bindSitting(null)
  vi.advanceTimersByTime(23 * 3_600_000)
  bindSitting(1)
  expect(countLeft(getSitting().sitting)).toBe(5)
  bindSitting(null)
  vi.advanceTimersByTime(2 * 3_600_000)
  bindSitting(1)
  expect(getSitting().sitting).toBeNull()
})

it('ignores a damaged copy', () => {
  bindSitting(null)
  localStorage.setItem('maki-sitting:1', '{"usedAt":1,"series":[{"id":1}]}')
  bindSitting(1)
  expect(getSitting().sitting).toBeNull()
})

it('goes through its chapters in order, and back to one that was jumped over', () => {
  startSitting(series(), true)
  enterChapter(12)
  finishChapter(12)
  expect(next(12)).toBe(21)
  for (const id of [21, 22, 31]) {
    enterChapter(id)
    finishChapter(id)
  }
  expect(next(31)).toBe(11)
  enterChapter(11)
  finishChapter(11)
  expect(next(11)).toBeNull()
  expect(inSitting(getSitting().sitting, 11)).toBe(true)
  expect(inSitting(getSitting().sitting, 31)).toBe(false)
})

it('leaves the list alone when another chapter is opened', () => {
  startSitting(series(), true)
  enterChapter(11)
  const before = getSitting().sitting
  enterChapter(99)
  finishChapter(99)
  expect(getSitting().sitting).toBe(before)
})

it('drops a series passed over once another one opens, and not before', () => {
  startSitting(series(), true)
  enterChapter(12)
  passSeries(2)
  expect(next(12)).toBe(31)
  unpassSeries()
  expect(next(12)).toBe(21)
  passSeries(2)
  enterChapter(31)
  expect(getSitting().sitting?.series.map((s) => s.id)).toEqual([1, 3])
  expect(getSitting()).toMatchObject({ passed: [], sitting: { whole: false } })
})

it('takes out what was read elsewhere, ends a part at a chapter that is gone, and moves the place', () => {
  startSitting(series(), true)
  enterChapter(11)
  const asked = askedOf(getSitting().sitting!, 11)
  expect(asked).toEqual([12, 21, 22, 31])
  reconcileSitting(asked, { left: [{ chapterId: 22, page: 0, pageCount: 0 }, { chapterId: 31, page: 5, pageCount: 20 }], read: [12] })
  // 21 is gone, and 22 comes after it.
  expect(getSitting().sitting?.series.map((s) => [s.id, s.chapters.map((c) => c.id)])).toEqual([[1, [11]], [3, [31]]])
  expect(secondsOf(getSitting().sitting!.series[1].chapters)).toBe(450)
  // It could still be read, so the end can't say that nothing is left.
  expect(getSitting().sitting?.whole).toBe(false)
})

it('still has everything in it when a series is gone whole', () => {
  startSitting(series(), true)
  enterChapter(11)
  reconcileSitting(askedOf(getSitting().sitting!, 11), {
    left: [12, 31].map((chapterId) => ({ chapterId, page: 0, pageCount: 0 })), read: [],
  })
  expect(getSitting().sitting).toMatchObject({ whole: true, series: [{ id: 1 }, { id: 3 }] })
})

it('ends a series at a chapter that is not on this device, and goes on with the next one', () => {
  startSitting(series(), true)
  const without = (...ids: number[]) => (id: number) => !ids.includes(id)
  expect(nextInSitting(getSitting(), 11, without(12))?.chapter.id).toBe(21)
  expect(nextInSitting(getSitting(), 12, without(21))?.chapter.id).toBe(31)
  // One before the chapter on screen has been passed already.
  expect(nextInSitting(getSitting(), 22, without(21))?.chapter.id).toBe(31)
})

it('ends a part at a chapter that can\'t be opened', () => {
  startSitting(series(), true)
  enterChapter(12)
  finishChapter(12)
  dropUnreadable(21)
  expect(getSitting().sitting?.series.map((s) => s.id)).toEqual([1, 3])
  expect(next(12)).toBe(31)
  expect(getSitting().sitting?.whole).toBe(false)
})

it('changes nothing when nothing changed', () => {
  startSitting(series(), true)
  const before = getSitting().sitting!
  const asked = askedOf(before)
  reconcileSitting(asked, { left: asked.map((chapterId) => ({ chapterId, page: 0, pageCount: 0 })), read: [] })
  expect(getSitting().sitting).toBe(before)
})

it('saves nothing while incognito, and forgets what was read in it', () => {
  startSitting(series(), true)
  enterChapter(11)
  const kept = stored(1)
  keepSitting(false)
  finishChapter(11)
  addReadingTime(120)
  enterChapter(12)
  expect(getSitting().sitting).toMatchObject({ done: [11], seconds: 120, current: 12 })
  expect(stored(1)).toEqual(kept)
  keepSitting(true)
  expect(getSitting().sitting).toMatchObject({ done: [], seconds: 0, current: 11 })
})

it('has no time when one chapter has none', () => {
  expect(secondsOf([chapter(1), { ...chapter(2), seconds: null }])).toBeNull()
})
