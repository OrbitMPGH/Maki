import type { HubConnection } from '@microsoft/signalr'
import { createElement, useEffect, useRef, useSyncExternalStore } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { notifications } from '../lib/toast'
import { isPageScrolling } from '../lib/pageScrolling'
import { whenIdle } from '../lib/routePreload'
import { api } from './client'
import { invalidateAll } from './queryHelpers'
import { inboxPrefsQuery, type InboxPush } from './inbox'
import { InboxToastTitle } from '../components/NotificationBell'
import { refreshNotes } from './notes'
import { isQueueRemovalPending, type SourceMatchProgress, type SourceMatchState } from './hooks'
import { createSeriesListRefresher } from './seriesListPatch'
import type { ChapterDto, QueueHistoryDto, QueueItemDto } from './types'
import { patchQueuePage, patchSeriesQueueChapters, type SeriesQueueChapterDto } from './queuePatch'

let connection: HubConnection | null = null
let connectionPromise: Promise<HubConnection> | null = null
let generation = 0
let connected = false

const reconnectListeners = new Set<() => void>()
const connectedListeners = new Set<() => void>()
const latestStackToast = new Map<string, number>()

function setConnected(next: boolean) {
  if (connected === next) return
  connected = next
  for (const listener of connectedListeners) listener()
}

export interface PageEnhancedEvent {
  chapterId: number
  page: number
  model: string
  state: 'ready' | 'failed' | 'skipped'
}

export const PAGE_ENHANCED = 'pageEnhanced'

const RETRY_DELAYS_MS = [0, 2000, 5000, 10000, 30000]
const retryDelay = (attempt: number) =>
  RETRY_DELAYS_MS[Math.min(attempt, RETRY_DELAYS_MS.length - 1)] + Math.floor(Math.random() * 1000)

const checkSession = () => { void api('/auth/me').catch(() => {}) }

async function build(): Promise<HubConnection> {
  const { HubConnectionBuilder, LogLevel } = await import('@microsoft/signalr')
  const conn = new HubConnectionBuilder()
    .withUrl('/signalr/events')
    .withAutomaticReconnect({
      nextRetryDelayInMilliseconds: (ctx) => {
        checkSession()
        return retryDelay(ctx.previousRetryCount)
      },
    })
    .configureLogging(LogLevel.Warning)
    .build()
  conn.onreconnecting(() => { if (conn === connection) setConnected(false) })
  conn.onreconnected(() => {
    if (conn === connection) setConnected(true)
    for (const listener of reconnectListeners) listener()
  })
  conn.onclose(() => { if (conn === connection) setConnected(false) })
  return conn
}

class ConnectionStopped extends Error {}

function ensureConnection(): Promise<HubConnection> {
  if (!connectionPromise) {
    const mine = generation
    const pending = (async () => {
      await new Promise<void>((resolve) => {
        const cancel = whenIdle(resolve)
        window.setTimeout(() => { cancel(); resolve() }, 250)
      })
      if (mine !== generation) throw new ConnectionStopped()
      for (let attempt = 0; ; attempt++) {
        try {
          const conn = await build()
          await conn.start()
          if (mine !== generation) { void conn.stop(); throw new ConnectionStopped() }
          connection = conn
          setConnected(true)
          return conn
        } catch (err) {
          if (err instanceof ConnectionStopped || mine !== generation) throw new ConnectionStopped()
          checkSession()
          await new Promise((resolve) => setTimeout(resolve, retryDelay(attempt)))
          if (mine !== generation) throw new ConnectionStopped()
        }
      }
    })()
    pending.catch(() => { if (connectionPromise === pending) connectionPromise = null })
    connectionPromise = pending
  }
  return connectionPromise
}

export function stopConnection(): void {
  generation++
  const conn = connection
  connection = null
  connectionPromise = null
  setConnected(false)
  if (conn) void conn.stop()
}

function watchConnected(listener: () => void) {
  connectedListeners.add(listener)
  return () => { connectedListeners.delete(listener) }
}

export const useHubConnected = (): boolean => useSyncExternalStore(watchConnected, () => connected)

function subscribe(cb: (conn: HubConnection) => void): () => void {
  let cancelled = false
  ensureConnection().then((conn) => { if (!cancelled) cb(conn) }).catch(() => {})
  return () => { cancelled = true }
}

export function onHubEvent<T>(event: string, handler: (payload: T) => void): () => void {
  const listener = (payload: T) => handler(payload)
  const unsubscribe = subscribe((conn) => conn.on(event, listener))
  return () => {
    unsubscribe()
    connection?.off(event, listener)
  }
}

export function useHubEvent<T>(event: string, handler: (payload: T) => void) {
  const handlerRef = useRef(handler)
  handlerRef.current = handler
  useEffect(() => onHubEvent<T>(event, (payload) => handlerRef.current(payload)), [event])
}

const RECONNECT_KEYS = [
  ['queue'], ['queue-summary'], ['queue-history'], ['queue-pause'], ['queue-eta'],
  ['inbox'], ['notes'], ['series'], ['series-files'], ['chapters'],
  ['reader-continue'], ['reader-ending'], ['reader-progress'], ['progress'],
  ['sourcemappings'], ['sourcenearmisses'], ['source-order'], ['sourcematch-progress'],
  ['requests'], ['home'], ['system', 'update'], ['settings', 'metadata'],
] as const

export function useLiveEvents() {
  const qc = useQueryClient()

  useEffect(() => {
    const seriesList = createSeriesListRefresher(qc)
    const timers: ReturnType<typeof setTimeout>[] = []
    const makeCoalescer = (ms: number, fn: () => void) => {
      let id: ReturnType<typeof setTimeout> | null = null
      const schedule = () => {
        if (id !== null) return
        id = setTimeout(() => { id = null; fn() }, ms)
        timers.push(id)
      }
      return { schedule, clear: () => { if (id !== null) { clearTimeout(id); id = null } } }
    }

    const queueRefetch = makeCoalescer(2000, () => void qc.invalidateQueries({ queryKey: ['queue'] }))
    const historyRefetch = makeCoalescer(1500, () => void qc.invalidateQueries({ queryKey: ['queue-history'] }))
    const summaryRefetch = makeCoalescer(1000, () => void qc.invalidateQueries({ queryKey: ['queue-summary'] }))

    let seriesTimer: ReturnType<typeof setTimeout> | null = null
    const importedSeries = new Set<number>()

    // Keep completed items on the series queue until chapter rows receive the file.
    const held = new Map<number, Map<number, QueueItemDto>>()
    const heldTimers = new Map<number, ReturnType<typeof setTimeout>>()
    const releaseHeld = (seriesId: number, itemIds: number[]) => {
      const items = held.get(seriesId)
      if (!items || itemIds.length === 0) return
      for (const id of itemIds) {
        items.delete(id)
        clearTimeout(heldTimers.get(id))
        heldTimers.delete(id)
      }
      if (items.size === 0) held.delete(seriesId)
      const drop = new Set(itemIds)
      qc.setQueryData<QueueHistoryDto>(['queue', 'series', seriesId], (old) =>
        old && Array.isArray(old.items) ? { ...old, items: old.items.filter((q) => !drop.has(q.id)) } : old,
      )
    }
    const holdCompleted = (item: QueueItemDto, shown: QueueItemDto) => {
      let items = held.get(item.seriesId)
      if (!items) held.set(item.seriesId, (items = new Map()))
      items.set(item.id, shown)
      clearTimeout(heldTimers.get(item.id))
      heldTimers.set(item.id, setTimeout(() => releaseHeld(item.seriesId, [item.id]), 30_000))
    }

    const unsubscribeCache = qc.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' || event.action.type !== 'success') return
      const [root, a, b] = event.query.queryKey as unknown[]
      if (root === 'chapters' && typeof a === 'number') {
        const items = held.get(a)
        const data = event.query.state.data as ChapterDto[] | undefined
        if (!items || !data) return
        const byId = new Map(data.map((c) => [c.id, c]))
        releaseHeld(
          a,
          [...items.values()]
            .filter((q) => {
              const ch = q.chapterId == null ? undefined : byId.get(q.chapterId)
              return !ch || ch.hasFile
            })
            .map((q) => q.id),
        )
      } else if (root === 'queue' && a === 'series' && typeof b === 'number') {
        const items = held.get(b)
        const data = event.query.state.data as QueueHistoryDto | undefined
        if (!items || !data || !Array.isArray(data.items)) return
        const present = new Set(data.items.map((q) => q.id))
        const missing = [...items.values()].filter((q) => !present.has(q.id))
        if (missing.length > 0) qc.setQueryData<QueueHistoryDto>(['queue', 'series', b], { ...data, items: [...missing, ...data.items] })
      }
    })

    const flushSeriesRefresh = () => {
      if (isPageScrolling()) { seriesTimer = setTimeout(flushSeriesRefresh, 250); return }
      seriesTimer = null
      const ids = [...importedSeries]
      importedSeries.clear()
      for (const id of ids) {
        invalidateAll(qc, [['chapters', id], ['series-files', id], ['reader-continue', id], ['reader-ending', id]])
      }
      if (ids.length > 0) void qc.invalidateQueries({ queryKey: ['home', 'recently-added'] })
      seriesList.flush()
    }
    const scheduleSeriesRefresh = () => {
      seriesTimer ??= setTimeout(flushSeriesRefresh, 3000)
    }

    const onReconnected = () => invalidateAll(qc, RECONNECT_KEYS)
    reconnectListeners.add(onReconnected)

    const registered: Array<[string, Parameters<HubConnection['off']>[1]]> = []
    let liveConn: HubConnection | null = null
    const listen = (conn: HubConnection, name: string, handler: Parameters<HubConnection['on']>[1]) => {
      conn.on(name, handler)
      registered.push([name, handler])
    }

    const unsubscribe = subscribe((conn) => {
      liveConn = conn
      invalidateAll(qc, [['queue-summary'], ['queue-pause']])

      listen(conn, 'queueUpdated', (item: QueueItemDto) => {
        const isDone = item.status === 'Completed' || item.status === 'Cancelled'
        if (!isDone && isQueueRemovalPending(item.id)) return
        const patch = (old: QueueHistoryDto | undefined) => patchQueuePage(old, item, queueRefetch.schedule)
        qc.setQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: (q) => typeof q.queryKey[1] === 'number' }, patch)
        const seriesKey = ['queue', 'series', item.seriesId]
        const shown = qc.getQueryData<QueueHistoryDto>(seriesKey)?.items?.find((q) => q.id === item.id)
        const chapter = qc.getQueryData<ChapterDto[]>(['chapters', item.seriesId])?.find((c) => c.id === item.chapterId)
        if (item.status === 'Completed' && shown && chapter && !chapter.hasFile) holdCompleted(item, shown)
        else qc.setQueryData<QueueHistoryDto>(seriesKey, patch)
        qc.setQueryData<SeriesQueueChapterDto[]>([...seriesKey, 'chapters'], (old) => patchSeriesQueueChapters(old, item))
        if (isDone) historyRefetch.schedule()
        summaryRefetch.schedule()
      })

      listen(conn, 'queuePauseChanged', () => invalidateAll(qc, [['queue-pause'], ['queue-eta']]))
      listen(conn, 'queueReordered', () => void qc.invalidateQueries({ queryKey: ['queue'] }))

      listen(conn, 'chapterImported', ({ seriesId }: { seriesId: number }) => {
        importedSeries.add(seriesId)
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      const matchGeneration = new Map<number, number>()

      listen(conn, 'sourceMatchFinished', ({ seriesId, failedSources }: { seriesId: number; failedSources?: string[] }) => {
        const gen = matchGeneration.get(seriesId) ?? 0
        qc.setQueryData(['sourcematch-failed', seriesId], failedSources ?? [])
        void qc.invalidateQueries({ queryKey: ['chapters', seriesId] })
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
        void Promise.allSettled([
          qc.invalidateQueries({ queryKey: ['sourcemappings', seriesId] }),
          qc.invalidateQueries({ queryKey: ['sourcenearmisses', seriesId] }),
          qc.invalidateQueries({ queryKey: ['source-order', seriesId] }),
          qc.invalidateQueries({ queryKey: ['series', seriesId] }),
        ]).finally(() => {
          if ((matchGeneration.get(seriesId) ?? 0) === gen) qc.setQueryData(['sourcematch-progress', seriesId], {})
        })
      })

      listen(conn, 'seriesFilesLinked', ({ seriesId }: { seriesId: number }) => {
        invalidateAll(qc, [['chapters', seriesId], ['series-files', seriesId], ['series', seriesId]])
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      listen(conn, 'sourceMatchProgress', ({ seriesId, sourceName, state }: { seriesId: number; sourceName: string; state: SourceMatchState }) => {
        if (state === 'Searching') matchGeneration.set(seriesId, (matchGeneration.get(seriesId) ?? 0) + 1)
        qc.setQueryData<SourceMatchProgress>(['sourcematch-progress', seriesId], (prev) =>
          state === 'Searching' && prev?.[sourceName] ? prev : { ...prev, [sourceName]: state },
        )
        if (state === 'Searching') qc.setQueryData(['sourcematch-failed', seriesId], [])
      })

      listen(conn, 'readProgressChanged', ({ seriesId }: { seriesId: number }) => {
        invalidateAll(qc, [
          ['reader-progress', seriesId], ['reader-continue', seriesId],
          ['chapters', seriesId, 'summary'], ['series', seriesId], ['home'], ['progress'],
        ])
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      listen(conn, 'chapterNotesChanged', ({ seriesId, chapterId }: { seriesId: number; chapterId: number }) =>
        refreshNotes(qc, seriesId, chapterId),
      )
      listen(conn, 'updateAvailable', () => void qc.invalidateQueries({ queryKey: ['system', 'update'] }))
      listen(conn, 'seriesRequested', () => void qc.invalidateQueries({ queryKey: ['requests'] }))

      listen(conn, 'inboxNotification', async (item: InboxPush) => {
        qc.setQueryData(['inbox', 'unread'], { count: item.unread })
        void qc.invalidateQueries({ queryKey: ['inbox', 'feed'] })
        const prefs = await qc.ensureQueryData(inboxPrefsQuery).catch(() => null)
        if (prefs?.toasts === false) return
        const earned = item.type === 'achievementUnlocked' || item.type === 'levelUp'
        if (window.location.pathname.startsWith('/read/') && !earned) return
        if (item.stack) {
          if (item.id < (latestStackToast.get(item.stack) ?? 0)) return
          latestStackToast.set(item.stack, item.id)
        }
        notifications.show({
          id: item.stack ? `inbox-${item.stack}` : `inbox-${item.id}`,
          title: createElement(InboxToastTitle, { title: item.title, count: item.repeatCount }),
          message: item.body,
          color: item.level === 'error' ? 'var(--danger)' : item.level === 'warning' ? 'var(--warn)' : undefined,
        })
      })
    })

    return () => {
      unsubscribe()
      reconnectListeners.delete(onReconnected)
      queueRefetch.clear()
      historyRefetch.clear()
      summaryRefetch.clear()
      for (const id of timers) clearTimeout(id)
      if (seriesTimer !== null) clearTimeout(seriesTimer)
      unsubscribeCache()
      for (const timer of heldTimers.values()) clearTimeout(timer)
      for (const [name, handler] of registered) liveConn?.off(name, handler)
    }
  }, [qc])
}
