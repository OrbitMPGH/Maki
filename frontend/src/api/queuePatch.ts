import type { QueueHistoryDto, QueueItemDto } from './types'

/** One active queue row of a series, from `GET queue/series/{id}/chapters`: every row, unpaged. */
export interface SeriesQueueChapterDto {
  id: number
  chapterId: number
  status: string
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
  if (!old || item.chapterId === null) return old
  if (isQueueDone(item.status)) {
    const next = old.filter((row) => row.id !== item.id)
    return next.length === old.length ? old : next
  }
  const idx = old.findIndex((row) => row.id === item.id)
  if (idx === -1) return [...old, { id: item.id, chapterId: item.chapterId, status: item.status }]
  if (old[idx].status === item.status) return old
  const next = [...old]
  next[idx] = { ...old[idx], status: item.status }
  return next
}

/**
 * The queue row each chapter of a series shows: its newest one, so a retry shows over the failed row it
 * replaced. For one row, the full version (the series' first page, with progress and errors) wins over
 * the bare one the whole-series list gives.
 */
export function queueByChapter(
  items: readonly QueueItemDto[],
  rows: readonly SeriesQueueChapterDto[] | undefined,
  series: { id: number; title: string },
): Map<number, QueueItemDto> {
  const map = new Map<number, QueueItemDto>()
  for (const q of items) {
    if (q.seriesId !== series.id || q.chapterId === null) continue
    const shown = map.get(q.chapterId)
    if (!shown || q.id > shown.id) map.set(q.chapterId, q)
  }
  for (const row of rows ?? []) {
    const shown = map.get(row.chapterId)
    if (shown && shown.id >= row.id) continue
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
