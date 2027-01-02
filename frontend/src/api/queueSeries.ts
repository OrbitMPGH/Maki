import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { api } from './client'
import { apiDelete, apiPost, invalidateKeys, useApiMutation, useApiQuery } from './apiHelpers'
import { useQueuePollInterval } from './hooks'
import { QUEUE_ALL_SERIES_KEY, QUEUE_BY_SERIES_KEY, QUEUE_WAITING_KEY } from './queuePatch'
import type { QueueItemDto } from './types'

/** Chapters `from` to `to`, the same number twice for a single one. */
export interface QueueRangeDto {
  from: number
  to: number
}

/** `client` is a torrent the download client has not started. */
export type QueueWaitKind = 'resolving' | 'rateLimited' | 'earlyAccess' | 'client'

/** What waits for one series. Ranges, counts, titles and sources speak of the stopped rows when nothing waits. */
export interface QueueSeriesDto {
  seriesId: number
  title: string
  coverUrl: string | null
  ranges: QueueRangeDto[]
  /** How many ranges were left out. */
  moreRanges: number
  chapters: number
  /** The title of a chapter without a number, when it is the only one. */
  chapterTitle: string | null
  /** Whole releases that name no chapters. */
  releases: number
  releaseTitle: string | null
  /** The volumes it downloads in place of chapters. Empty when anything else waits beside them. */
  volumes: QueueRangeDto[]
  /** How many chapters those volumes stand for. */
  inPlaceOf: number
  sources: { name: string; count: number }[]
  /** Until the last chapter is done, or null when it can't be told. */
  seconds: number | null
  hold: 'all' | 'series' | 'disk' | 'source' | null
  /** Paused on its own, which Resume lifts. */
  paused: boolean
  /** Why nothing of it can start yet, when that is not a hold. */
  wait: { kind: QueueWaitKind; source: string; until: string | null } | null
  next: boolean
  running: boolean
  movable: boolean
  waiting: number
  /** Chapter rows a remove of the series takes, failed ones included. */
  removable: number
  failed: number
  review: number
}

/** `series` stops at 500 of `total`; `waiting` counts chapters. */
export interface QueueSeriesPageDto {
  running: QueueItemDto[]
  series: QueueSeriesDto[]
  total: number
  waiting: number
  queueSeconds: number | null
}

export interface QueueFinishedDto {
  seriesId: number
  title: string
  coverUrl: string | null
  ranges: QueueRangeDto[]
  moreRanges: number
  chapters: number
  chapterTitle: string | null
  releaseTitle: string | null
  finishedAt: string
  /** The series' first unread chapter, or null when all are read. */
  readChapterId: number | null
}

export interface QueueIdleDto {
  lastCheckAt: string | null
  nextCheckAt: string | null
  missing: number
}

const waitingKey = (seriesId: number) => [...QUEUE_WAITING_KEY, seriesId]
const waitingPath = (seriesId: number) => `/queue/series/${seriesId}/waiting`

/** The time left moves with every page, which sends no new list. */
const TIME_LEFT_POLL = 30_000

/** What downloads now and what waits, one entry per series. Pushes patch its running rows in place. */
export function useQueueSeries(enabled = true) {
  const interval = useQueuePollInterval(enabled)
  return useApiQuery<QueueSeriesPageDto>(QUEUE_BY_SERIES_KEY, '/queue/series', {
    enabled,
    refetchInterval: interval === false ? false : Math.min(interval, TIME_LEFT_POLL),
  })
}

/** Every series of a queue too long to send whole each time. Only for as long as someone searches it. */
export function useAllQueueSeries(enabled: boolean) {
  return useApiQuery<QueueSeriesPageDto>(QUEUE_ALL_SERIES_KEY, '/queue/series?all=true', {
    enabled,
    refetchInterval: TIME_LEFT_POLL,
    meta: { silent: true },
  })
}

/** Every row of one series that is not downloading, for its place in the list opening. */
export function useQueueWaiting(seriesId: number) {
  return useApiQuery<QueueItemDto[]>(waitingKey(seriesId), waitingPath(seriesId), {
    refetchInterval: useQueuePollInterval(true),
    meta: { silent: true },
  })
}

/** The same rows, for a menu that acts on one of them without the list being open. */
export const fetchQueueWaiting = (queryClient: QueryClient, seriesId: number) =>
  queryClient.fetchQuery({
    queryKey: waitingKey(seriesId),
    queryFn: () => api<QueueItemDto[]>(waitingPath(seriesId)),
    staleTime: 5_000,
  })

/** The latest finished downloads, one per series. A finished row refetches it with the history. */
export function useQueueFinished(enabled = true) {
  return useApiQuery<QueueFinishedDto[]>(['queue-history', 'finished'], '/queue/finished?count=4', {
    enabled,
    refetchInterval: useQueuePollInterval(enabled),
    meta: { silent: true },
  })
}

/** What an empty queue has to say about the next check. */
export function useQueueIdle(enabled = true) {
  return useApiQuery<QueueIdleDto>(['queue-idle'], '/queue/idle', { enabled, refetchInterval: 60_000, meta: { silent: true } })
}

const CHANGED = ['queue', 'queue-summary', 'queue-failed', 'needs-you'] as const

export const useDownloadNext = () =>
  useApiMutation((seriesId: number) => apiPost<{ moved: number; undo: string; resumed: boolean }>(`/queue/series/${seriesId}/next`), {
    invalidates: ({ resumed }) => (resumed ? ['queue', 'queue-pause'] : ['queue']),
  })

/** The toast shows its own failure. */
export const useUndoDownloadNext = () =>
  useApiMutation(
    ({ seriesId, undo }: { seriesId: number; undo: string }) =>
      apiPost<{ restored: number; paused: boolean }>(`/queue/series/${seriesId}/next/${undo}/undo`),
    { invalidates: ['queue', 'queue-pause'], meta: { silent: true } },
  )

export const useMoveQueueSeries = () =>
  useApiMutation(
    ({ seriesId, up }: { seriesId: number; up: boolean }) => apiPost<void>(`/queue/series/${seriesId}/move`, { up }),
    { invalidates: ['queue'] },
  )

export const useRemoveQueueSeries = () =>
  useApiMutation((seriesId: number) => apiDelete<{ removed: number; undo: string | null }>(`/queue/series/${seriesId}`), {
    invalidates: CHANGED,
  })

export function useRestoreQueueSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, undo }: { seriesId: number; undo: string }) =>
      apiPost<{ restored: number; skipped: number }>(`/queue/series/${seriesId}/restore/${undo}`),
    meta: { silent: true },
    onSettled: () => invalidateKeys(queryClient, CHANGED),
  })
}
