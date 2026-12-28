import type { QueueSeriesPageDto } from './queueSeries'
import type { ChapterDto, QueueHistoryDto, QueueItemDto } from './types'

/** Activity's list, one entry per series, and the rows of an opened one under its series' id. */
export const QUEUE_BY_SERIES_KEY = ['queue', 'by-series']
/** The same past its 500th series, for the search. */
export const QUEUE_ALL_SERIES_KEY = [...QUEUE_BY_SERIES_KEY, 'all']
export const QUEUE_WAITING_KEY = ['queue', 'waiting']

/** One active queue row of a series, from `GET queue/series/{id}/chapters`: every row, unpaged. */
export interface SeriesQueueChapterDto {
  id: number
  chapterId: number
  status: string
}

/** The chapters a row brings: its own, or those a volume was taken in place of. */
export function queueChapterIds(item: QueueItemDto): readonly number[] {
  if (item.coveredChapterIds) return item.coveredChapterIds
  // A release's row has no chapter, which the server sends as 0.
  return item.chapterId ? [item.chapterId] : []
}

export const isQueueDone = (status: string) => status === 'Completed' || status === 'Cancelled'

/**
 * Applies a `queueUpdated` push to a cached page of queue rows. A row the page does not hold is
 * added only when the page holds the whole queue: on a truncated page it may sit anywhere past the
 * end, and counting it again would inflate `total`. `onUnseen` is told so the caller can refetch.
 */
export function patchQueuePage(
  old: QueueHistoryDto | undefined,
  item: QueueItemDto,
  onUnseen: () => void,
): QueueHistoryDto | undefined {
  if (!old || !Array.isArray(old.items)) return old
  if (isQueueDone(item.status)) {
    const items = old.items.filter((q) => q.id !== item.id)
    // Only decrement when the item was actually on this page, or repeated events
    // would walk the total below the real count.
    const removed = items.length !== old.items.length
    return { ...old, items, total: removed ? Math.max(0, old.total - 1) : old.total }
  }

  const idx = old.items.findIndex((q) => q.id === item.id)
  if (idx === -1) {
    if (old.page > 1 || old.items.length < old.total) {
      onUnseen()
      return old
    }
    return { ...old, items: [item, ...old.items], total: old.total + 1 }
  }

  const next = [...old.items]
  next[idx] = item
  return { ...old, items: next }
}

/** Applies a `queueUpdated` push to a series' whole list of queue rows. */
export function patchSeriesQueueChapters(
  old: SeriesQueueChapterDto[] | undefined,
  item: QueueItemDto,
): SeriesQueueChapterDto[] | undefined {
  if (!old) return old
  const ids = isQueueDone(item.status) ? [] : queueChapterIds(item)
  const current = old.filter((row) => row.id === item.id)
  // A volume's chapters can change while it is queued: more are asked for, or they go their own way.
  if (current.length === ids.length && current.every((row, i) => row.chapterId === ids[i] && row.status === item.status)) {
    return old
  }
  const rows = ids.map((chapterId) => ({ id: item.id, chapterId, status: item.status }))
  const at = old.findIndex((row) => row.id === item.id)
  if (at === -1) return [...old, ...rows]
  return [...old.slice(0, at), ...rows, ...old.slice(at).filter((row) => row.id !== item.id)]
}

/**
 * What a completed row goes on showing until the chapter list has its files: its last state, for the chapters
 * still without one. Null when there is nothing to wait for.
 */
export function heldQueueRow(
  item: QueueItemDto,
  shown: QueueItemDto | undefined,
  chapters: readonly ChapterDto[] | undefined,
): QueueItemDto | null {
  if (item.status !== 'Completed' || !shown) return null
  const brought = new Set(queueChapterIds(item))
  const waiting = (chapters ?? []).filter((c) => brought.has(c.id) && !c.hasFile).map((c) => c.id)
  if (waiting.length === 0) return null
  return item.coveredChapterIds ? { ...shown, coveredChapterIds: waiting } : shown
}

/** Whether a held row's files are in. A volume may leave a chapter out, so any of its chapters will do. */
export function heldRowArrived(row: QueueItemDto, chapters: ReadonlyMap<number, ChapterDto>): boolean {
  const known = queueChapterIds(row).flatMap((id) => chapters.get(id) ?? [])
  return known.length === 0 || known.some((c) => c.hasFile)
}

/** A chapter that failed on its own can join a volume queued before it, so a failed row shows only when alone. */
const outranks = (a: { id: number; status: string }, b: { id: number; status: string }) => {
  const failed = a.status === 'Failed'
  return failed === (b.status === 'Failed') ? a.id > b.id : !failed
}

/**
 * The queue row each chapter of a series shows: its newest one that has not failed, else its newest. For one row, the full version (the series' first page, with progress and errors) wins over
 * the bare one the whole-series list gives.
 */
export function queueByChapter(
  items: readonly QueueItemDto[],
  rows: readonly SeriesQueueChapterDto[] | undefined,
  series: { id: number; title: string },
): Map<number, QueueItemDto> {
  const map = new Map<number, QueueItemDto>()
  for (const q of items) {
    if (q.seriesId !== series.id) continue
    for (const chapterId of queueChapterIds(q)) {
      const shown = map.get(chapterId)
      if (!shown || outranks(q, shown)) map.set(chapterId, q)
    }
  }
  for (const row of rows ?? []) {
    const shown = map.get(row.chapterId)
    if (shown && (shown.id === row.id || !outranks(row, shown))) continue
    map.set(row.chapterId, bareQueueItem(row, series))
  }
  return map
}

function bareQueueItem(row: SeriesQueueChapterDto, series: { id: number; title: string }): QueueItemDto {
  return {
    id: row.id,
    chapterId: row.chapterId,
    seriesId: series.id,
    seriesTitle: series.title,
    releaseTitle: null,
    chapterTitle: null,
    chapterVolume: null,
    chapterNumber: null,
    sourceName: '',
    status: row.status,
    pagesTotal: 0,
    pagesDone: 0,
    retryCount: 0,
    nextAttempt: null,
    errorKey: null,
    errorParams: null,
    errorMessage: null,
    queuedAt: '',
    completedAt: null,
    origin: 'unknown',
    upgrade: null,
    seriesCoverUrl: null,
  }
}

/** What a worker has taken. The rest of the active rows wait or have stopped. */
const RUNNING = new Set(['FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing'])

const put = (rows: QueueItemDto[], at: number, item: QueueItemDto) => rows.map((q, i) => (i === at ? item : q))

/**
 * Applies a `queueUpdated` push to the list by series. Page progress only replaces its card. Anything that moves a
 * row between the parts calls `onMoved`, because the counts and ranges of its series change with it.
 *
 * A finished card stays until that refetch, or until the next chapter of the same series takes its place, so the
 * cards don't close and open again between two chapters.
 */
export function patchQueueSeriesPage(
  old: QueueSeriesPageDto | undefined,
  item: QueueItemDto,
  onMoved: () => void,
): QueueSeriesPageDto | undefined {
  if (!old) return old
  const { running } = old
  const at = running.findIndex((q) => q.id === item.id)
  if (RUNNING.has(item.status)) {
    if (at !== -1) return { ...old, running: put(running, at, item) }
    onMoved()
    const finished = running.findIndex((q) => q.seriesId === item.seriesId && isQueueDone(q.status))
    return { ...old, running: finished === -1 ? [...running, item] : put(running, finished, item) }
  }
  onMoved()
  if (at === -1) return old
  return { ...old, running: item.status === 'Completed' ? put(running, at, item) : running.filter((q) => q.id !== item.id) }
}

/** The same push for the rows of an opened series. A row it doesn't know waits for the refetch. */
export function patchQueueWaiting(old: QueueItemDto[] | undefined, item: QueueItemDto): QueueItemDto[] | undefined {
  if (!old?.some((q) => q.id === item.id)) return old
  if (RUNNING.has(item.status) || isQueueDone(item.status)) return old.filter((q) => q.id !== item.id)
  return old.map((q) => (q.id === item.id ? item : q))
}
