import { describe, expect, it } from 'vitest'
import type { ChapterProgressDto } from '../../api/reader'
import type { ChapterDto } from '../../api/types'
import type { VolumeQueueState } from './chapterTable'
import { volumesOnShelf } from './shelfVolumes'

const chapter = (id: number, volume: number | null, rest: Partial<ChapterDto> = {}) =>
  ({ id, number: id, volume, fileVolume: null, wanted: true, hasFile: true, fileMissing: false, fileRemovedAt: null, ...rest }) as ChapterDto
const readOf = (...ids: number[]) =>
  new Map(ids.map((id) => [id, { chapterId: id, completed: true, pageIndex: 0, unreadAt: null } as ChapterProgressDto]))

const shelf = (chapters: ChapterDto[], rest: Partial<Parameters<typeof volumesOnShelf>[0]> = {}) =>
  volumesOnShelf({
    chapters,
    descending: false,
    progress: new Map(),
    queue: new Map(),
    readTracking: true,
    nextChapterId: null,
    ...rest,
  })

describe('volumesOnShelf', () => {
  it('has a card for each volume and one last for what is in none', () => {
    const cards = shelf([chapter(1, 1), chapter(2, 1), chapter(3, 2), chapter(4, null)])
    expect(cards.map((c) => c.volume)).toEqual([1, 2, null])
    expect([cards[0].from, cards[0].to]).toEqual([1, 2])
    expect(shelf([chapter(1, 1), chapter(3, 2), chapter(4, null)], { descending: true }).map((c) => c.volume)).toEqual([2, 1, null])
  })

  it('opens the next chapter, else the first unread, else the first', () => {
    const chapters = [chapter(1, 1), chapter(2, 1), chapter(3, 1)]
    expect(shelf(chapters, { progress: readOf(1), nextChapterId: 3 })[0].open?.id).toBe(3)
    expect(shelf(chapters, { progress: readOf(1) })[0].open?.id).toBe(2)
    expect(shelf(chapters, { progress: readOf(1, 2, 3) })[0].open?.id).toBe(1)
    expect(shelf([chapter(1, 1, { hasFile: false })])[0].open).toBeNull()
  })

  it('opens the first unread chapter when the shelf runs backwards', () => {
    expect(shelf([chapter(2, 1), chapter(1, 1)], { descending: true })[0].open?.id).toBe(1)
  })

  it.each<[string, ChapterDto[], Partial<Parameters<typeof volumesOnShelf>[0]>, object]>([
    ['next', [chapter(1, 1), chapter(2, 1)], { progress: readOf(1), nextChapterId: 2 }, { kind: 'next', chapter: chapter(2, 1) }],
    ['read', [chapter(1, 1), chapter(2, 1, { wanted: false, hasFile: false })], { progress: readOf(1) }, { kind: 'read' }],
    ['missing', [chapter(1, 1), chapter(2, 1, { hasFile: false })], { progress: readOf(1) }, { kind: 'missing', count: 1 }],
    ['on disk', [chapter(1, 1), chapter(2, 1)], { progress: readOf(1) }, { kind: 'onDisk', count: 2 }],
    ['not wanted', [chapter(1, 1, { wanted: false, hasFile: false })], {}, { kind: 'notWanted' }],
    ['a file gone', [chapter(1, 1, { fileMissing: true })], {}, { kind: 'fileMissing', count: 1 }],
    ['removed', [chapter(1, 1, { hasFile: false, fileRemovedAt: '2026-12-01' })], {}, { kind: 'removed', count: 1 }],
  ])('says %s', (_, chapters, rest, state) => {
    expect(shelf(chapters, rest)[0].state).toEqual(state)
  })

  it('leaves what waits for its release out of a download, and still calls it missing', () => {
    const queue = new Map<number, VolumeQueueState>([[2, 'held']])
    const [card] = shelf([chapter(1, 1), chapter(2, 1, { hasFile: false })], { queue })
    expect(card.state).toEqual({ kind: 'missing', count: 1 })
    expect(card.missing).toEqual([])
  })

  it('says nothing of reading while that is not tracked', () => {
    const [card] = shelf([chapter(1, 1)], { readTracking: false, progress: readOf(1) })
    expect(card.state).toEqual({ kind: 'onDisk', count: 1 })
    expect(card.read).toBe(false)
  })
})
