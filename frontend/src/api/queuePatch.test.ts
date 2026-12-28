import { describe, expect, it, vi } from 'vitest'
import {
  heldQueueRow,
  heldRowArrived,
  patchQueuePage,
  patchQueueSeriesPage,
  patchQueueWaiting,
  patchSeriesQueueChapters,
  queueByChapter,
} from './queuePatch'
import type { QueueSeriesPageDto } from './queueSeries'
import type { ChapterDto, QueueHistoryDto, QueueItemDto } from './types'

const item = (id: number, status = 'Queued', chapterId: number | null = id): QueueItemDto =>
  ({ id, chapterId, seriesId: 1, status, pagesTotal: 0, pagesDone: 0 }) as QueueItemDto

const page = (ids: number[], total: number): QueueHistoryDto => ({
  items: ids.map((id) => item(id)),
  total,
  page: 1,
  pageSize: 200,
})

// L24-02: a push for a row past the end of the cached first page was prepended and bumped `total`.
describe('patchQueuePage', () => {
  it('leaves a truncated page alone for a row it does not hold, and asks for a refetch', () => {
    const old = page([1, 2], 500)
    const onUnseen = vi.fn()
    expect(patchQueuePage(old, item(400), onUnseen)).toBe(old)
    expect(onUnseen).toHaveBeenCalledOnce()
  })

  it('adds an unseen row when the page holds the whole queue', () => {
    const next = patchQueuePage(page([1, 2], 2), item(3), vi.fn())
    expect(next?.items.map((q) => q.id)).toEqual([3, 1, 2])
    expect(next?.total).toBe(3)
  })
})

// L25-02: the series page read its queue state from the first 200 rows only.
describe('series queue rows', () => {
  it('upserts and drops rows of the whole-series list', () => {
    const rows = [{ id: 1, chapterId: 10, status: 'Queued' }]
    const added = patchSeriesQueueChapters(rows, item(2, 'Queued', 20))
    expect(added).toEqual([...rows, { id: 2, chapterId: 20, status: 'Queued' }])
    expect(patchSeriesQueueChapters(added, item(1, 'Completed', 10))).toEqual([{ id: 2, chapterId: 20, status: 'Queued' }])
  })

  it('shows a chapter only the whole-series list holds, full rows first', () => {
    const map = queueByChapter([item(1, 'Downloading', 10)], [
      { id: 1, chapterId: 10, status: 'Queued' },
      { id: 300, chapterId: 30, status: 'Failed' },
    ], { id: 1, title: 'Series' })
    expect(map.get(10)?.status).toBe('Downloading')
    expect(map.get(30)?.status).toBe('Failed')
  })

  // The whole-series list comes oldest first, and the first bare row per chapter was kept, so an old failed row
  // showed over its newer retry.
  it('shows the newest row of a chapter that has several', () => {
    const series = { id: 1, title: 'Series' }
    const bare = queueByChapter([], [
      { id: 5, chapterId: 10, status: 'Failed' },
      { id: 9, chapterId: 10, status: 'Queued' },
    ], series)
    expect(bare.get(10)?.id).toBe(9)

    const full = queueByChapter([item(9, 'Downloading', 10), item(5, 'Failed', 10)], [
      { id: 5, chapterId: 10, status: 'Failed' },
      { id: 9, chapterId: 10, status: 'Queued' },
    ], series)
    expect(full.get(10)?.status).toBe('Downloading')

    const newerBare = queueByChapter([item(5, 'Failed', 10)], [{ id: 9, chapterId: 10, status: 'Queued' }], series)
    expect(newerBare.get(10)?.id).toBe(9)
  })
})

describe('a volume in place of chapters', () => {
  // The server sends 0 for the chapter of a release.
  const volume = (status: string, covered: number[] | null) =>
    ({ ...item(7, status, 0), releaseTitle: 'Series v02', coveredChapterIds: covered }) as QueueItemDto

  it('is the queue row of each of them', () => {
    const map = queueByChapter([volume('Downloading', [11, 12])], [{ id: 3, chapterId: 13, status: 'Queued' }], { id: 1, title: 'Series' })
    expect([...map].map(([chapterId, row]) => [chapterId, row.id]).sort()).toEqual([[11, 7], [12, 7], [13, 3]])
  })

  it('keeps the series rows in step as chapters join, and leave for their own downloads', () => {
    const before = [{ id: 3, chapterId: 13, status: 'Queued' }]
    const one = patchSeriesQueueChapters(before, volume('Queued', [11]))!
    const two = patchSeriesQueueChapters(one, volume('Downloading', [11, 12]))!
    expect(two).toEqual([
      ...before,
      { id: 7, chapterId: 11, status: 'Downloading' },
      { id: 7, chapterId: 12, status: 'Downloading' },
    ])
    expect(patchSeriesQueueChapters(two, volume('Downloading', [11, 12]))).toBe(two)
    expect(patchSeriesQueueChapters(two, volume('Failed', null))).toEqual(before)
    expect(patchSeriesQueueChapters(two, volume('Completed', [11, 12]))).toEqual(before)
  })

  it('shows over a newer row of its chapter that failed', () => {
    const series = { id: 1, title: 'Series' }
    const failed = [{ id: 40, chapterId: 12, status: 'Failed' }]
    expect(queueByChapter([volume('Queued', [11, 12])], failed, series).get(12)?.id).toBe(7)
    expect(queueByChapter([volume('Queued', [11, 12]), item(40, 'Failed', 12)], [], series).get(12)?.id).toBe(7)
    expect(queueByChapter([volume('Failed', [11, 12])], failed, series).get(12)?.id).toBe(40)
    expect(queueByChapter([volume('Failed', [11])], [{ id: 5, chapterId: 11, status: 'Queued' }], series).get(11)?.id).toBe(5)
  })

  it('stays, once complete, for the chapters it names last that have no file yet', () => {
    const chapters = (...withFile: number[]) => [11, 12, 13].map((id) => ({ id, hasFile: withFile.includes(id) }) as ChapterDto)
    const byId = (list: ChapterDto[]) => new Map(list.map((c) => [c.id, c]))
    const shown = volume('Downloading', [11])
    const done = volume('Completed', [11, 12, 13])

    // 12 and 13 joined after the last progress update, and 11 came from elsewhere meanwhile.
    const kept = heldQueueRow(done, shown, chapters(11))!
    expect(kept).toEqual({ ...shown, coveredChapterIds: [12, 13] })
    expect(heldRowArrived(kept, byId(chapters(11)))).toBe(false)
    expect(heldRowArrived(kept, byId(chapters(11, 13)))).toBe(true)
    expect(heldRowArrived(kept, new Map())).toBe(true)

    expect(heldQueueRow(done, shown, chapters(11, 12, 13))).toBeNull()
    expect(heldQueueRow(done, undefined, chapters())).toBeNull()
    expect(heldQueueRow(volume('Failed', [11]), shown, chapters())).toBeNull()
  })

  it('that nobody asked chapters of stands for none', () => {
    const rows = [{ id: 3, chapterId: 13, status: 'Queued' }]
    expect(patchSeriesQueueChapters(rows, volume('Downloading', null))).toBe(rows)
  })
})

describe('patchQueueSeriesPage', () => {
  const list = (running: QueueItemDto[]): QueueSeriesPageDto => ({
    running,
    series: [{ seriesId: 1, waiting: 500 } as QueueSeriesPageDto['series'][number]],
    total: 1,
    waiting: 500,
    queueSeconds: 100,
  })

  it('takes the page progress of a download without asking for the list again', () => {
    const onMoved = vi.fn()
    let page: QueueSeriesPageDto | undefined = list([item(1, 'Downloading')])
    const { series } = page
    for (let done = 1; done <= 40; done++) {
      page = patchQueueSeriesPage(page, { ...item(1, 'Downloading'), pagesTotal: 40, pagesDone: done }, onMoved)
    }
    expect(page?.running.map((q) => q.pagesDone)).toEqual([40])
    // The rows below are drawn by reference, so the same list means that none of them draws again.
    expect(page?.series).toBe(series)
    expect(onMoved).not.toHaveBeenCalled()
  })

  it('gives the next chapter of a series the card of the finished one, and asks once per change', () => {
    const onMoved = vi.fn()
    const finished = patchQueueSeriesPage(list([item(1, 'Importing'), item(9, 'Downloading')]), item(1, 'Completed'), onMoved)
    expect(finished?.running.map((q) => [q.id, q.status])).toEqual([[1, 'Completed'], [9, 'Downloading']])
    const next = patchQueueSeriesPage(finished, item(2, 'FetchingPages'), onMoved)
    expect(next?.running.map((q) => q.id)).toEqual([2, 9])
    expect(onMoved).toHaveBeenCalledTimes(2)
  })

  it('drops a download that was cancelled or failed', () => {
    for (const status of ['Cancelled', 'Failed']) {
      const onMoved = vi.fn()
      expect(patchQueueSeriesPage(list([item(1, 'Downloading')]), item(1, status), onMoved)?.running).toEqual([])
      expect(onMoved).toHaveBeenCalledOnce()
    }
  })

  it('asks for the list when a waiting row changes, which only the server can count', () => {
    const onMoved = vi.fn()
    const old = list([])
    expect(patchQueueSeriesPage(old, item(3, 'Resolving'), onMoved)).toBe(old)
    expect(onMoved).toHaveBeenCalledOnce()
    expect(patchQueueSeriesPage(undefined, item(3), onMoved)).toBeUndefined()
    expect(onMoved).toHaveBeenCalledOnce()
  })
})

describe('patchQueueWaiting', () => {
  it('drops a row that started or finished and replaces one that changed', () => {
    const rows = [item(1), item(2)]
    expect(patchQueueWaiting(rows, item(1, 'Downloading'))?.map((q) => q.id)).toEqual([2])
    expect(patchQueueWaiting(rows, item(2, 'Failed'))?.map((q) => q.status)).toEqual(['Queued', 'Failed'])
    expect(patchQueueWaiting(rows, item(7))).toBe(rows)
  })
})
