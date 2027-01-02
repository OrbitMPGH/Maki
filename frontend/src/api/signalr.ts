import type { HubConnection } from '@microsoft/signalr'
import { createElement, useEffect, useRef, useSyncExternalStore } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useLocation } from 'react-router-dom'
import { followedAddsNews } from '../lib/followedAdds'
import { notifications } from '../lib/toast'
import { isPageScrolling } from '../lib/pageScrolling'
import { whenIdle } from '../lib/routePreload'
import { appHistory } from '../lib/pageTransition'
import { apiPost, invalidateKeys } from './apiHelpers'
import { api } from './client'
import { inboxPrefsQuery, invalidateInbox, type InboxPush } from './inbox'
import { InboxToastTitle } from '../components/NotificationBell'
import { refreshNotes } from './notes'
import { createNeedsYouWatch } from './needsYouWatch'
import { isQueueRemovalPending, type SourceMatchProgress, type SourceMatchState } from './hooks'
import { createSeriesListRefresher } from './seriesListPatch'
import { REQUEST_LISTS } from './requests'
import type { ChapterDto, QueueHistoryDto, QueueItemDto } from './types'
import { DIRECT_PROTOCOL } from './directReleases'
import {
  heldQueueRow,
  heldRowArrived,
  patchQueuePage,
  patchQueueSeriesPage,
  patchQueueWaiting,
  patchSeriesQueueChapters,
  QUEUE_BY_SERIES_KEY,
  QUEUE_WAITING_KEY,
  type SeriesQueueChapterDto,
} from './queuePatch'
import type { QueueSeriesPageDto } from './queueSeries'

let connection: HubConnection | null = null
let connectionPromise: Promise<HubConnection> | null = null
// Bumped by stopConnection so a start loop that was in flight when the account changed gives up
// instead of handing the old account's socket to the new one.
let generation = 0

const reconnectListeners = new Set<() => void>()

let connected = false
const connectedListeners = new Set<() => void>()
/** The newest row id each notification stack has toasted. */
const latestStackToast = new Map<string, number>()

function setConnected(next: boolean) {
  if (connected === next) return
  connected = next
  for (const listener of connectedListeners) listener()
}

/** Sent to the reader's own group as each page it asked the server to upscale finishes. */
export interface PageEnhancedEvent {
  chapterId: number
  page: number
  model: string
  state: 'ready' | 'failed' | 'skipped'
}

export const PAGE_ENHANCED = 'pageEnhanced'

// 0, 2, 5, 10 and then 30 s for as long as it takes. The built-in policy gives up after four tries
// (about 45 s), which is shorter than an update or a container restart, and once it has given up
// nothing ever starts the connection again. A tab left open through a restart went deaf until a
// reload without saying so.
const RETRY_DELAYS_MS = [0, 2000, 5000, 10000, 30000]
function retryDelay(attempt: number): number {
  const base = RETRY_DELAYS_MS[Math.min(attempt, RETRY_DELAYS_MS.length - 1)]
  return base + Math.floor(Math.random() * 1000)
}

// The negotiate request is made by the SignalR client, not api(), so a 401 on it never reaches the
// unauthorized handler and an expired session retried forever. Every failed start or reconnect
// asks the API who the caller is instead; a 401 there signs the tab out, which stops the socket.
function checkSession(): void {
  void api('/auth/me').catch(() => {})
}

async function build(): Promise<HubConnection> {
  const { HubConnectionBuilder, LogLevel } = await import('@microsoft/signalr')
  // No credential in the URL: the handshake is same-origin, so the browser sends the session
  // cookie with it. The hub requires an authenticated user and puts the connection in that user's
  // group, which is how instance events reach admins only.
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
  conn.onreconnecting(() => {
    if (conn === connection) setConnected(false)
  })
  conn.onreconnected(() => {
    if (conn === connection) setConnected(true)
    for (const listener of reconnectListeners) listener()
  })
  conn.onclose(() => {
    if (conn === connection) setConnected(false)
  })
  return conn
}

class ConnectionStopped extends Error {}

function ensureConnection(): Promise<HubConnection> {
  // Cache the promise, not the connection: concurrent callers during startup
  // must not each build their own connection.
  if (!connectionPromise) {
    const mine = generation
    const pending = (async () => {
      // Let initial page data finish before opening the SignalR chunk and WebSocket handshake.
      await new Promise<void>((resolve) => {
        const cancel = whenIdle(resolve)
        window.setTimeout(() => {
          cancel()
          resolve()
        }, 250)
      })
      if (mine !== generation) throw new ConnectionStopped()
      for (let attempt = 0; ; attempt++) {
        try {
          const conn = await build()
          await conn.start()
          if (mine !== generation) {
            void conn.stop()
            throw new ConnectionStopped()
          }
          connection = conn
          setConnected(true)
          return conn
        } catch (err) {
          if (err instanceof ConnectionStopped) throw err
          if (mine !== generation) throw new ConnectionStopped()
          // A rejected start or transient chunk load hiccup must not wedge connectionPromise forever.
          checkSession()
          await new Promise((resolve) => setTimeout(resolve, retryDelay(attempt)))
          if (mine !== generation) throw new ConnectionStopped()
        }
      }
    })()
    pending.catch(() => {
      if (connectionPromise === pending) connectionPromise = null
    })
    connectionPromise = pending
  }
  return connectionPromise
}

/**
 * Closes the live connection and forgets it, so the next subscriber opens a fresh one under the
 * account that is signed in by then. Group membership on the server is fixed when a connection
 * opens, so a socket that outlived a sign-out would keep delivering the previous account's inbox
 * and admin events to whoever signed in next on the same tab.
 */
export function stopConnection(): void {
  generation++
  const conn = connection
  connection = null
  connectionPromise = null
  setConnected(false)
  if (conn) void conn.stop()
}

/** Whether the shared live connection is up right now. False while it starts or reconnects. */
export function useHubConnected(): boolean {
  return useSyncExternalStore(watchConnected, () => connected)
}

function watchConnected(listener: () => void) {
  connectedListeners.add(listener)
  return () => {
    connectedListeners.delete(listener)
  }
}

function subscribe(cb: (conn: HubConnection) => void): () => void {
  let cancelled = false
  ensureConnection()
    .then((conn) => {
      if (!cancelled) cb(conn)
    })
    .catch(() => {
      // Only ConnectionStopped reaches here: the start loop never gives up otherwise.
    })
  return () => {
    cancelled = true
  }
}

/** Subscribes to a single hub event outside React, until the returned function is called. */
export function onHubEvent<T>(event: string, handler: (payload: T) => void): () => void {
  const listener = (payload: T) => handler(payload)
  const unsubscribe = subscribe((conn) => conn.on(event, listener))
  return () => {
    unsubscribe()
    connection?.off(event, listener)
  }
}

/** Calls `listener` each time the live connection comes up, after a loss too, until the returned function is called. */
export function onHubUp(listener: () => void): () => void {
  return watchConnected(() => {
    if (connected) listener()
  })
}

let isOldNews: (item: InboxPush) => boolean = () => false

/** A toast that already says what an inbox push would say again. The push still counts under the bell. */
export function quietInboxToast(check: (item: InboxPush) => boolean): void {
  isOldNews = check
}

/** Subscribes to a single hub event while the calling component is mounted. */
export function useHubEvent<T>(event: string, handler: (payload: T) => void) {
  const handlerRef = useRef(handler)
  handlerRef.current = handler

  useEffect(() => {
    const listener = (payload: T) => handlerRef.current(payload)
    const unsubscribe = subscribe((conn) => conn.on(event, listener))

    return () => {
      unsubscribe()
      connection?.off(event, listener)
    }
  }, [event])
}

/** Where a chapter lands once its source is found, or not. */
const SETTLED_AFTER_RESOLVE = new Set(['Queued', 'RateLimited', 'Waiting', 'Failed'])

/** Subscribes the query cache to live queue/import events for the app's lifetime. */
export function useLiveEvents() {
  const queryClient = useQueryClient()
  const { pathname } = useLocation()
  useEffect(() => followedAddsNews.path(pathname), [pathname])

  useEffect(() => {
    const seriesList = createSeriesListRefresher(queryClient)
    let summaryTimer: ReturnType<typeof setTimeout> | null = null
    let historyTimer: ReturnType<typeof setTimeout> | null = null
    let queueTimer: ReturnType<typeof setTimeout> | null = null
    let needsYouTimer: ReturnType<typeof setTimeout> | null = null
    const mayChangeNeedsYou = createNeedsYouWatch(queryClient)
    const scheduleQueueRefetch = () => {
      if (queueTimer !== null) return
      queueTimer = setTimeout(() => {
        queueTimer = null
        void queryClient.invalidateQueries({ queryKey: ['queue'] })
      }, 2000)
    }
    let bySeriesTimer: ReturnType<typeof setTimeout> | null = null
    const scheduleBySeriesRefetch = () => {
      if (bySeriesTimer !== null) return
      bySeriesTimer = setTimeout(() => {
        bySeriesTimer = null
        invalidateKeys(queryClient, [QUEUE_BY_SERIES_KEY, QUEUE_WAITING_KEY])
      }, 2000)
    }
    let healthTimer: ReturnType<typeof setTimeout> | null = null
    // A search over many series ends one series at a time.
    const scheduleHealthRefetch = () => {
      if (healthTimer !== null) return
      healthTimer = setTimeout(() => {
        healthTimer = null
        void queryClient.invalidateQueries({ queryKey: ['health-workspace'] })
      }, 2000)
    }
    let seriesTimer: ReturnType<typeof setTimeout> | null = null
    const importedSeries = new Set<number>()

    // A finished download leaves the series queue at once, but its chapter row only gets the file
    // when flushSeriesRefresh refetches the chapters, so the row read Missing in between. The item's
    // last state stays on the series queue until a chapter list with the file lands, re-added if a
    // queue poll drops it first. The timeout covers a list nobody refetches (page closed).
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
      queryClient.setQueryData<QueueHistoryDto>(['queue', 'series', seriesId], (old) =>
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
    const unsubscribeCache = queryClient.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' || event.action.type !== 'success') return
      const [root, a, b] = event.query.queryKey as unknown[]
      if (root === 'chapters' && typeof a === 'number') {
        const items = held.get(a)
        if (!items) return
        const data = event.query.state.data as ChapterDto[] | undefined
        if (!data) return
        const byId = new Map(data.map((c) => [c.id, c]))
        releaseHeld(
          a,
          [...items.values()].filter((q) => heldRowArrived(q, byId)).map((q) => q.id),
        )
      } else if (root === 'queue' && a === 'series' && typeof b === 'number') {
        const items = held.get(b)
        const data = event.query.state.data as QueueHistoryDto | undefined
        if (!items || !data || !Array.isArray(data.items)) return
        const present = new Set(data.items.map((q) => q.id))
        const missing = [...items.values()].filter((q) => !present.has(q.id))
        if (missing.length > 0) {
          queryClient.setQueryData<QueueHistoryDto>(['queue', 'series', b], { ...data, items: [...missing, ...data.items] })
        }
      }
    })

    // A bulk download fires one chapterImported per chapter. The library list is the heaviest thing
    // they touch, so every event just marks work as pending and one timer refreshes it every few
    // seconds. Refetching it parses the whole list and re-renders the page showing it, so a flush
    // that comes due mid-scroll waits for the scroll to stop.
    const flushSeriesRefresh = () => {
      if (isPageScrolling()) {
        seriesTimer = setTimeout(flushSeriesRefresh, 250)
        return
      }
      seriesTimer = null
      const ids = [...importedSeries]
      importedSeries.clear()
      for (const id of ids) {
        invalidateKeys(queryClient, [['chapters', id], ['series-files', id], ['volume-covers', id], ['reader-continue', id], ['reader-ending', id]])
      }
      if (ids.length > 0) {
        void queryClient.invalidateQueries({ queryKey: ['home', 'recently-added'] })
      }
      // How far each request is, for an open Requests page.
      void queryClient.invalidateQueries(REQUEST_LISTS)
      seriesList.flush()
    }
    const scheduleSeriesRefresh = () => {
      if (seriesTimer !== null) return
      seriesTimer = setTimeout(flushSeriesRefresh, 3000)
    }

    // Events sent while the socket was down are gone, and the queue lists are patched in place from
    // events rather than refetched, so a download that finished during a blip stayed "in progress"
    // and a Sources card waited forever for a sourceMatchFinished nobody would resend. Everything
    // the handlers below maintain is refetched once the socket is back.
    const onReconnected = () => {
      for (const queryKey of [
        ['queue'],
        ['queue-summary'],
        ['queue-history'],
        ['queue-pause'],
        ['queue-eta'],
        ['queue-idle'],
        ['inbox'],
        ['notes'],
        ['series'],
        ['series-files'],
        ['volume-covers'],
        ['chapters'],
        ['reader-continue'],
        ['reader-ending'],
        ['reader-progress'],
        ['progress'],
        ['sourcemappings'],
        ['direct-releases'],
        ['sourcenearmisses'],
        ['source-order'],
        ['sourcematch-progress'],
        ['requests'],
        ['needs-you'],
        ['health-workspace'],
        ['home'],
        ['system', 'update'],
        ['settings', 'metadata'],
      ]) {
        void queryClient.invalidateQueries({ queryKey })
      }
    }
    reconnectListeners.add(onReconnected)

    const registered: Array<[string, Parameters<HubConnection['off']>[1]]> = []
    let liveConn: HubConnection | null = null
    const listen = (conn: HubConnection, name: string, handler: Parameters<HubConnection['on']>[1]) => {
      conn.on(name, handler)
      registered.push([name, handler])
    }

    const unsubscribe = subscribe((conn) => {
      liveConn = conn
      // These stop polling once the socket is up, so whatever changed between their first fetch and
      // the handlers below being registered would otherwise stay missed.
      invalidateKeys(queryClient, ['queue-summary', 'queue-pause'])
      listen(conn, 'queueUpdated', (item: QueueItemDto) => {
        const isDone = item.status === 'Completed' || item.status === 'Cancelled'
        // An in-flight progress push arriving before DELETE /queue/{id} lands would otherwise find
        // idx === -1 and re-insert the optimistically removed download at the top of the queue.
        if (!isDone && isQueueRemovalPending(item.id)) return
        // Only the paged lists ['queue', page, pageSize] and the per-series ['queue', 'series', id]
        // hold `items`; the import plan, keyed ['import-plan', id], is outside this prefix. A row
        // past the end of a truncated page is refetched, once per burst, rather than prepended.
        const patch = (old: QueueHistoryDto | undefined) => patchQueuePage(old, item, scheduleQueueRefetch)
        // A list on its way was read before this change and will replace it, and a row waiting for its
        // turn may send nothing more for hours. Progress of a running download follows by itself.
        if (SETTLED_AFTER_RESOLVE.has(item.status) && queryClient.isFetching({ queryKey: ['queue'] }) > 0) {
          scheduleQueueRefetch()
        }
        queryClient.setQueriesData<QueueHistoryDto>({
          queryKey: ['queue'],
          predicate: (q) => typeof q.queryKey[1] === 'number',
        }, patch)
        queryClient.setQueryData<QueueSeriesPageDto>(QUEUE_BY_SERIES_KEY, (old) =>
          patchQueueSeriesPage(old, item, scheduleBySeriesRefetch),
        )
        queryClient.setQueryData<QueueItemDto[]>([...QUEUE_WAITING_KEY, item.seriesId], (old) => patchQueueWaiting(old, item))
        const seriesKey = ['queue', 'series', item.seriesId]
        const shown = queryClient.getQueryData<QueueHistoryDto>(seriesKey)?.items?.find((q) => q.id === item.id)
        const kept = heldQueueRow(item, shown, queryClient.getQueryData<ChapterDto[]>(['chapters', item.seriesId]))
        if (kept) {
          holdCompleted(item, kept)
          queryClient.setQueryData<QueueHistoryDto>(seriesKey, (old) =>
            old ? { ...old, items: old.items.map((q) => (q.id === kept.id ? kept : q)) } : old,
          )
        } else {
          queryClient.setQueryData<QueueHistoryDto>(seriesKey, patch)
        }
        queryClient.setQueryData<SeriesQueueChapterDto[]>([...seriesKey, 'chapters'], (old) =>
          patchSeriesQueueChapters(old, item),
        )
        if (item.protocol === DIRECT_PROTOCOL && item.status !== 'Downloading') {
          void queryClient.invalidateQueries({ queryKey: ['direct-releases', item.seriesId] })
        }
        // The item moved into history, so refresh the paginated history feed, once per burst.
        if (isDone && historyTimer === null) {
          historyTimer = setTimeout(() => {
            historyTimer = null
            void queryClient.invalidateQueries({ queryKey: ['queue-history'] })
          }, 1500)
        }
        // The shell badge reads the summary endpoint; a download burst fires many of these, so
        // coalesce to one refetch per second.
        if (summaryTimer === null) {
          summaryTimer = setTimeout(() => {
            summaryTimer = null
            void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
          }, 1000)
        }
        if (mayChangeNeedsYou(item) && needsYouTimer === null) {
          needsYouTimer = setTimeout(() => {
            needsYouTimer = null
            void queryClient.invalidateQueries({ queryKey: ['needs-you'] })
          }, 2000)
        }
      })

      // Refetched rather than taken from the push: the paused series' titles are filtered to what this
      // viewer may see, and the push is one payload for every manager.
      listen(conn, 'queuePauseChanged', () => {
        invalidateKeys(queryClient, ['queue-pause', 'queue-eta', QUEUE_BY_SERIES_KEY, 'needs-you'])
      })

      // Rows moved to the front for a reader nearing the end of a series. No row changed state, so
      // queueUpdated never fires and the lists would keep the old order.
      listen(conn, 'queueReordered', () => {
        void queryClient.invalidateQueries({ queryKey: ['queue'] })
      })

      // The flush also refreshes Home's recently-added rail (keyed on ChapterFile.DateAdded, which
      // an import just wrote) and the detail page's Read button gate (`reader-continue`).
      listen(conn, 'chapterImported', ({ seriesId }: { seriesId: number }) => {
        importedSeries.add(seriesId)
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      // Track match runs per series so a delayed progress clear from a finished run cannot wipe
      // a newer run's `Searching` pushes.
      const matchGeneration = new Map<number, number>()

      // Auto-matching finished for a series added a moment ago. The sources card, the chapter
      // table and the series row itself (which carries the pending flag the spinner reads) all
      // change at once, so all three are refetched.
      listen(conn, 'sourceMatchFinished', ({ seriesId, failedSources }: { seriesId: number; failedSources?: string[] }) => {
        const gen = matchGeneration.get(seriesId) ?? 0
        queryClient.setQueryData(['sourcematch-failed', seriesId], failedSources ?? [])
        void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
        // Files offers a download in place of Find sources once a series has one.
        scheduleHealthRefetch()
        // Keep the per-source pending rows on screen until the real mappings, source order, and
        // series row finish refetching, so the Sources table swaps cleanly instead of collapsing
        // to empty while the refetches are in flight.
        void Promise.allSettled([
          queryClient.invalidateQueries({ queryKey: ['sourcemappings', seriesId] }),
          queryClient.invalidateQueries({ queryKey: ['direct-releases', seriesId] }),
          queryClient.invalidateQueries({ queryKey: ['sourcenearmisses', seriesId] }),
          // The scout-on-match run is registered before this push goes out; the refetch sees it
          // running and starts the source order's progress polling.
          queryClient.invalidateQueries({ queryKey: ['source-order', seriesId] }),
          // The detail row carries the pending flag the spinner reads, so it refreshes at once;
          // the library list joins the coalesced refresh.
          queryClient.invalidateQueries({ queryKey: ['series', seriesId] }),
        ]).finally(() => {
          if ((matchGeneration.get(seriesId) ?? 0) === gen) {
            queryClient.setQueryData(['sourcematch-progress', seriesId], {})
          }
        })
      })

      // The background search for new sources linked one or more to a series. No progress state to
      // settle: nothing showed a spinner for it.
      listen(conn, 'sourcesDiscovered', ({ seriesId }: { seriesId: number }) => {
        for (const queryKey of [
          ['sourcemappings', seriesId],
          ['direct-releases', seriesId],
          ['sourcenearmisses', seriesId],
          ['source-order', seriesId],
          ['chapters', seriesId],
          ['series', seriesId],
        ]) {
          void queryClient.invalidateQueries({ queryKey })
        }
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      // An imported series' files were linked after its match. The chapter table, the Files tab and
      // the series row (which carries the pending flag the detail page polls on) all change.
      listen(conn, 'seriesFilesLinked', ({ seriesId }: { seriesId: number }) => {
        invalidateKeys(queryClient, [['chapters', seriesId], ['series-files', seriesId], ['series', seriesId]])
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
      })

      // One source's progress inside a match that's still running. Decoration on top of
      // `sourceMatchFinished`, which is still what makes the real rows appear. A client that
      // misses these just sees the finished table, as it did before.
      listen(conn, 
        'sourceMatchProgress',
        ({
          seriesId,
          sourceName,
          state,
        }: {
          seriesId: number
          sourceName: string
          state: SourceMatchState
        }) => {
          if (state === 'Searching') {
            matchGeneration.set(seriesId, (matchGeneration.get(seriesId) ?? 0) + 1)
          }
          queryClient.setQueryData<SourceMatchProgress>(
            ['sourcematch-progress', seriesId],
            (prev) => {
              // The pushes are sent in order but not delivered under any guarantee, so a late
              // 'Searching' must never walk back a source that has already resolved.
              if (state === 'Searching' && prev?.[sourceName]) return prev
              return { ...prev, [sourceName]: state }
            },
          )
          // A new run has started, so the last one's failures no longer describe anything.
          if (state === 'Searching') queryClient.setQueryData(['sourcematch-failed', seriesId], [])
        },
      )

      // Kavita's live sync marked chapters read. Same queries a manual mark-read invalidates.
      listen(conn, 'readProgressChanged', ({ seriesId }: { seriesId: number }) => {
        invalidateKeys(queryClient, [
          ['reader-progress', seriesId],
          ['reader-continue', seriesId],
          ['chapters', seriesId, 'summary'],
          ['series', seriesId],
        ])
        seriesList.mark(seriesId)
        scheduleSeriesRefresh()
        invalidateKeys(queryClient, ['home', 'progress'])
      })

      // Only ids travel: the text and the author come back through the filtered endpoints.
      listen(conn, 'chapterNotesChanged', ({ seriesId, chapterId }: { seriesId: number; chapterId: number }) => {
        refreshNotes(queryClient, seriesId, chapterId)
      })

      listen(conn, 'updateAvailable', () => {
        void queryClient.invalidateQueries({ queryKey: ['system', 'update'] })
      })

      // Admins only: the hub puts this one in the admin group. Covers both the nav badge and an
      // open Requests page, so a request filed while an admin is looking at it lands without a
      // reload.
      listen(conn, 'seriesRequested', () => {
        invalidateKeys(queryClient, ['requests', 'needs-you'])
      })

      // A request was answered, changed, joined or left. For the people on it and the admins, and it
      // says no more than that: the list has the rest.
      listen(conn, 'requestChanged', () => {
        invalidateKeys(queryClient, ['requests', 'needs-you'])
      })

      // Addressed to one user's group, not a broadcast: this is somebody's own mail.
      listen(conn, 'inboxNotification', async (item: InboxPush) => {
        // The push carries the recipient's new unread count, so the badge updates without a
        // round trip. The feed is invalidated rather than patched: it is paged and filtered, and
        // splicing a row into every cached filter combination is more ways to be wrong than it is
        // worth for a refetch of 25 rows.
        queryClient.setQueryData(['inbox', 'unread'], { count: item.unread })
        invalidateKeys(queryClient, [['inbox', 'feed'], ['inbox', 'to-read']])

        // Read through the query client rather than a hook: this handler is registered once for
        // the app's lifetime and must not re-subscribe every time the preference changes. The
        // bell keeps the query cached; ensureQueryData covers a push that beats its first fetch.
        // If the prefs cannot be loaded the toast shows, matching the server default.
        const prefs = await queryClient.ensureQueryData(inboxPrefsQuery).catch(() => null)
        if (prefs?.toasts === false) return
        // The reader owns the whole viewport and the toast stack sits over its bottom bar and tap
        // zone; the badge and feed above are already updated, so the mail is there afterwards.
        // Unlocks and level-ups are the exception: they are raised moments after the chapter's
        // last page, and the reader is where somebody is when they land.
        const earned = item.type === 'achievementUnlocked' || item.type === 'levelUp'
        if (window.location.pathname.startsWith('/read/') && !earned) return
        if (isOldNews(item)) return

        // A repeat folded into a stack arrives as a new row id, so the toast keys on the stack and one
        // still on screen updates in place. Raises push outside the server's write gate, so an older
        // push can land after a newer one; a lower id than the stack's last is that, and is dropped.
        if (item.stack) {
          if (item.id < (latestStackToast.get(item.stack) ?? 0)) return
          latestStackToast.set(item.stack, item.id)
        }
        const id = item.stack ? `inbox-${item.stack}` : `inbox-${item.id}`
        const color = item.level === 'error' ? 'var(--danger)' : item.level === 'warning' ? 'var(--warn)' : undefined
        const { seriesTitle, news, readChapterId } = item
        if (seriesTitle && news) {
          notifications.news({
            id,
            color,
            cover: item.coverUrl,
            title: createElement(InboxToastTitle, { title: seriesTitle, count: item.repeatCount }),
            news,
            read:
              readChapterId == null
                ? undefined
                : {
                    label: seriesTitle,
                    chapterId: readChapterId,
                    onClick: () => {
                      // A repeat may have replaced the row since; then there is nothing left to mark.
                      void apiPost(`/inbox/${item.id}/read`)
                        .catch(() => {})
                        .finally(() => invalidateInbox(queryClient))
                      appHistory.push(`/read/${readChapterId}`)
                    },
                  },
          })
          return
        }
        notifications.show({
          id,
          title: createElement(InboxToastTitle, { title: item.title, count: item.repeatCount }),
          message: item.body,
          color,
          unasked: true,
        })
      })
    })

    return () => {
      unsubscribe()
      reconnectListeners.delete(onReconnected)
      if (summaryTimer !== null) clearTimeout(summaryTimer)
      if (historyTimer !== null) clearTimeout(historyTimer)
      if (queueTimer !== null) clearTimeout(queueTimer)
      if (bySeriesTimer !== null) clearTimeout(bySeriesTimer)
      if (needsYouTimer !== null) clearTimeout(needsYouTimer)
      if (healthTimer !== null) clearTimeout(healthTimer)
      if (seriesTimer !== null) clearTimeout(seriesTimer)
      unsubscribeCache()
      for (const timer of heldTimers.values()) clearTimeout(timer)
      for (const [name, handler] of registered) liveConn?.off(name, handler)
    }
  }, [queryClient])
}
