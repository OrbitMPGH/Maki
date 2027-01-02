import { describe, expect, it } from 'vitest'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import { finishedChapterCount, finishedHighWater, finishedVolumes, isSkipped, numbersRestart, slotOf } from './chapterTable'

const chapter = (id: number, number: number, volume: number | null, language = 'en') =>
  ({ id, number, volume, language, isOneShot: false, wanted: true, hasFile: true }) as ChapterDto
const read = (...ids: number[]) =>
  new Map(ids.map((chapterId) => [chapterId, { chapterId, completed: true, unreadAt: null } as ChapterProgressDto]))

// Two volumes of three chapters, both numbered from 1, and a newer chapter without a volume.
const volumes = [chapter(1, 1, 1), chapter(2, 2, 1), chapter(3, 3, 1), chapter(4, 1, 2), chapter(5, 2, 2), chapter(6, 3, 2)]
const newest = chapter(7, 1, null)

describe('numbers that start over in each volume', () => {
  it('are told by a chapter 1 in two volumes of one language', () => {
    expect(numbersRestart(volumes)).toBe(true)
    expect(numbersRestart([chapter(1, 1, 1), chapter(2, 1, 2, 'de'), chapter(3, 5, 2)])).toBe(false)
  })

  it('keep the volume in what language copies share', () => {
    expect(slotOf(volumes[0], true)).not.toBe(slotOf(volumes[3], true))
    expect(slotOf(volumes[0], false)).toBe(slotOf(volumes[3], false))
  })

  it('finish one volume at a time', () => {
    expect([...finishedVolumes(volumes, read(1, 2, 3))]).toEqual(['v1'])
  })

  it('skip by place, not by number', () => {
    const skipped = (progress: ReturnType<typeof read>) => {
      const highWater = finishedHighWater([...volumes, newest], progress)
      return [...volumes, newest].filter((c) => isSkipped(c, highWater, progress, null)).map((c) => c.id)
    }
    expect(skipped(read(1, 2, 3, 4))).toEqual([])
    expect(skipped(read(1, 3, 5))).toEqual([2, 4])
    expect(skipped(read(1, 2, 3, 7))).toEqual([4, 5, 6])
    const prologue = chapter(8, 0, null)
    expect(isSkipped(volumes[0], finishedHighWater([...volumes, prologue], read(8)), read(8), null)).toBe(false)
  })
})

it('counts what is done in a finished volume without the chapters nobody wants', () => {
  const unwanted = { ...chapter(9, 4, 1), wanted: false, hasFile: false }
  const inGerman = chapter(10, 2, 1, 'de')
  expect(finishedChapterCount([volumes[0], volumes[1], unwanted], read(1, 2))).toBe(2)
  // Read in another language: done as well, though without a mark of its own.
  expect(finishedChapterCount([volumes[0], volumes[1], inGerman], read(1, 2))).toBe(3)
  expect(finishedChapterCount([unwanted], read(9))).toBe(1)
})
