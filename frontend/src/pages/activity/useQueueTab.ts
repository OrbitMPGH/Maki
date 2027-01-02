import { useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { t as now, plural } from '@lingui/core/macro'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'
import { announce } from '../../lib/announce'
import { goToOnPage } from '../../lib/pageScroll'
import { whenTabShown } from '../../lib/tabStage'
import {
  useClearQueue,
  usePauseSeriesQueue,
  useQueueSummary,
  useRemoveQueueItem,
  useRestoreQueueItem,
  useResumeSeriesQueue,
  useRetryQueueItem,
} from '../../api/hooks'
import {
  fetchQueueWaiting,
  useDownloadNext,
  useMoveQueueSeries,
  useQueueSeries,
  useRemoveQueueSeries,
  useRestoreQueueSeries,
  useUndoDownloadNext,
  type QueueSeriesDto,
  type QueueSeriesPageDto,
} from '../../api/queueSeries'
import { useNeedsYou, type NeedsYouEntry } from '../../api/needsYou'
import { ApiError } from '../../api/client'
import type { QueueItemDto } from '../../api/types'
import { queueDownloading, queueItemLabel } from '../../api/queue'
import { isQueueDone, QUEUE_ALL_SERIES_KEY } from '../../api/queuePatch'
import { movesTo, queueRowKey, queueSeriesKey, type ActivityTab } from './shared'

const STRIP_SHOWN_KEY = 'maki.activity.strip'

/** Whether the strip's room is kept while the queue loads: yes, unless this browser last saw an empty one. */
function readStripShown(): boolean {
  try {
    return localStorage.getItem(STRIP_SHOWN_KEY) !== '0'
  } catch {
    return true
  }
}

function writeStripShown(shown: boolean) {
  try {
    localStorage.setItem(STRIP_SHOWN_KEY, shown ? '1' : '0')
  } catch {
    // Without storage an empty strip gives its room back once the counts are in.
  }
}

/** What the queue's cards, rows and chips can do. The same object for as long as the page is open. */
export interface QueueActionsOnRows {
  downloadNext: (series: QueueSeriesDto) => void
  move: (series: QueueSeriesDto, up: boolean) => void
  togglePause: (seriesId: number, paused: boolean) => void
  removeSeries: (series: QueueSeriesDto) => void
  review: (id: number) => void
  retry: (id: number) => void
  remove: (item: QueueItemDto) => void
}

const NO_ROWS: QueueItemDto[] = []
const NO_SERIES: QueueSeriesDto[] = []
const NOTHING_STUCK: NeedsYouEntry[] = []

/** Longer than a source's pause between two chapters. */
const BETWEEN_CHAPTERS = 5_000

/**
 * What the cards show. Between two chapters nothing runs for a moment, so finished cards wait for the next
 * chapter while there is one, instead of closing the section and opening it again.
 */
function useSteadyCards(running: QueueItemDto[], more: boolean): QueueItemDto[] {
  const [shown, setShown] = useState(running)
  const waits = running.length === 0 && more && shown.length > 0 && shown.every((q) => isQueueDone(q.status))
  if (!waits && shown !== running) setShown(running)
  useEffect(() => {
    if (!waits) return
    const timer = window.setTimeout(() => setShown(NO_ROWS), BETWEEN_CHAPTERS)
    return () => window.clearTimeout(timer)
  }, [waits])
  return waits ? shown : running
}

/** What the Queue tab holds. The page calls it, so all of it stays while another tab is open. */
export function useQueueTab(tab: ActivityTab) {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const queueQuery = useQueueSeries(tab === 'queue')
  const queue = queueQuery.data
  const pauseSeries = usePauseSeriesQueue()
  const resumeSeries = useResumeSeriesQueue()
  const retry = useRetryQueueItem()
  const remove = useRemoveQueueItem()
  const restore = useRestoreQueueItem()
  const next = useDownloadNext()
  const undoNext = useUndoDownloadNext()
  const move = useMoveQueueSeries()
  const removeSeries = useRemoveQueueSeries()
  const restoreSeries = useRestoreQueueSeries()
  const clear = useClearQueue()

  const [clearConfirmOpen, setClearConfirmOpen] = useState(false)
  const [reviewing, setReviewing] = useState<number | null>(null)
  const [removingRelease, setRemovingRelease] = useState<number | null>(null)
  // Kept apart from the row's id, so the sentence stays while the dialog closes.
  const [removingCovers, setRemovingCovers] = useState(0)
  const [blockRelease, setBlockRelease] = useState(true)

  const series = queue?.series ?? NO_SERIES
  const upNext = useMemo(() => series.filter((s) => s.waiting > 0), [series])
  const stopped = useMemo(() => series.filter((s) => s.waiting === 0), [series])
  const running = queue?.running ?? NO_ROWS
  const cards = useSteadyCards(running, upNext.some((s) => s.movable && s.hold === null))

  const failedToast = (message: string) => notifications.show({ message, color: 'var(--danger)' })

  const actionsRef = useRef<QueueActionsOnRows>(null!)
  actionsRef.current = {
    downloadNext: ({ seriesId, title, coverUrl, releases }) =>
      next.mutate(seriesId, {
        onSuccess: ({ moved, undo, resumed }) => {
          announce(now`${title} is next`)
          notifications.undo({
            name: title,
            cover: coverUrl,
            did:
              releases > 0
                ? resumed
                  ? now`Resumed, and next in the queue`
                  : now`Next in the queue`
                : resumed
                  ? plural(moved, { one: 'Resumed and next, # chapter moved up', other: 'Resumed and next, # chapters moved up' })
                  : plural(moved, { one: 'Next, # chapter moved up', other: 'Next, # chapters moved up' }),
            onUndo: () => undoNext.mutateAsync({ seriesId, undo }),
          })
        },
      }),
    move: ({ seriesId }, up) => {
      const at = (list: QueueSeriesDto[]) => list.findIndex((s) => s.seriesId === seriesId)
      // One found by the search can stand past the end of the list.
      const list =
        at(upNext) === -1
          ? (queryClient.getQueryData<QueueSeriesPageDto>(QUEUE_ALL_SERIES_KEY)?.series.filter((s) => s.waiting > 0) ?? upNext)
          : upNext
      const position = movesTo(list, at(list), up) + 1
      const total = list.length
      move.mutate({ seriesId, up }, { onSuccess: () => announce(t`Moved to position ${position} of ${total}`) })
    },
    togglePause: (seriesId, paused) => {
      const onError = () => failedToast(paused ? now`Couldn't resume the downloads` : now`Couldn't pause the downloads`)
      if (paused) resumeSeries.mutate(seriesId, { onError })
      else pauseSeries.mutate({ seriesId }, { onError })
    },
    removeSeries: ({ seriesId, title, coverUrl, removable, releases, review }) => {
      if (removable === 0) {
        // Only a release: that asks first, about the one row it is.
        void fetchQueueWaiting(queryClient, seriesId)
          .then((rows) => {
            const release = rows.find((q) => q.releaseTitle !== null)
            if (release) actionsRef.current.remove(release)
          })
          .catch(() => failedToast(now`Couldn't load these downloads`))
        return
      }
      const listed = queueSeriesKey(seriesId)
      if (releases + review === 0) willLeave(listed)
      removeSeries
        .mutateAsync(seriesId)
        .then(({ removed, undo }) => {
          if (undo === null) return
          notifications.undo({
            name: title,
            cover: coverUrl,
            did: plural(removed, { one: '# chapter removed from the queue', other: '# chapters removed from the queue' }),
            onUndo: async () => {
              willReturn(listed)
              try {
                const { skipped } = await restoreSeries.mutateAsync({ seriesId, undo })
                if (skipped > 0) {
                  notifications.show({
                    title,
                    message: plural(skipped, {
                      one: '# chapter stayed out: it was queued again, arrived or went away since.',
                      other: '# chapters stayed out: they were queued again, arrived or went away since.',
                    }),
                  })
                }
              } catch (error) {
                forget(listed)
                throw error
              }
            },
          })
        })
        .catch(() => forget(listed))
    },
    review: setReviewing,
    retry: (id) => retry.mutate(id),
    remove: (q) => {
      if (q.releaseTitle === null) {
        // A chapter row goes at once with Undo; the server keeps it a few minutes to put it back.
        const undoable = q.sourceName !== 'torrent'
        const itemName = `${q.seriesTitle} ${queueItemLabel(q)}`
        const listed = queueRowKey(q)
        willLeave(listed)
        remove
          .mutateAsync({ id: q.id })
          .then(() => {
            if (!undoable) return
            notifications.undo({
              name: itemName,
              cover: q.seriesCoverUrl,
              did: t`Removed from the queue`,
              join: {
                action: 'queue-remove',
                did: (count) => plural(count, { one: '# removed from the queue', other: '# removed from the queue' }),
              },
              onUndo: async () => {
                willReturn(listed)
                try {
                  await restore.mutateAsync(q.id)
                } catch (error) {
                  forget(listed)
                  // 409: the chapter was queued again since. Anything else: past the few minutes, or a restart.
                  if (error instanceof ApiError && error.status === 409) throw error
                  throw new Error(t`Couldn't put ${itemName} back in the queue.`)
                }
              },
            })
          })
          .catch(() => forget(listed))
        return
      }
      setBlockRelease(true)
      setRemovingCovers(q.coveredChapterIds?.length ?? 0)
      setRemovingRelease(q.id)
    },
  }
  const rowActions = useMemo<QueueActionsOnRows>(
    () => ({
      downloadNext: (series) => actionsRef.current.downloadNext(series),
      move: (series, up) => actionsRef.current.move(series, up),
      togglePause: (seriesId, paused) => actionsRef.current.togglePause(seriesId, paused),
      removeSeries: (series) => actionsRef.current.removeSeries(series),
      review: (id) => actionsRef.current.review(id),
      retry: (id) => actionsRef.current.retry(id),
      remove: (item) => actionsRef.current.remove(item),
    }),
    [],
  )

  // What stands in Needs you, so the page doesn't say it a second time and counts the same.
  const [stuck, setNeedsYou] = useState<NeedsYouEntry[] | null>(null)
  const needsYou = stuck ?? NOTHING_STUCK
  const needYou = needsYou.filter((entry) => !entry.retryAt).length
  const waiting = queue?.waiting ?? 0
  const downloading = cards.filter((q) => !isQueueDone(q.status)).length
  const queueLoading = !queue && !queueQuery.isError
  const queueCounts = downloading + waiting + needYou > 0
  // Until both answers are in, the strip's room is kept, so the list never moves down for it.
  const needsYouFailed = useNeedsYou('activity', tab === 'queue').isError
  const counted = queue !== undefined && (stuck !== null || needsYouFailed)
  const [stripLastTime] = useState(readStripShown)
  const stripShown = queueCounts || (!counted && !queueQuery.isError && stripLastTime)
  useEffect(() => {
    if (counted) writeStripShown(queueCounts)
  }, [counted, queueCounts])
  // The first answer is on screen before the strip may move.
  const [arriving, setArriving] = useState(true)
  useEffect(() => {
    if (!counted || !arriving) return
    let frame = requestAnimationFrame(() => {
      frame = requestAnimationFrame(() => setArriving(false))
    })
    return () => cancelAnimationFrame(frame)
  }, [counted, arriving])

  // What "Clear queue" takes: the server clears failed and parked rows along with the waiting ones, and lets a
  // release that is being imported finish. The summary counts a row that looks for a source as active, so what
  // really runs comes from the list.
  const { data: summary } = useQueueSummary()
  const importingReleases = summary?.importingReleases ?? 0
  const inProgress = Math.max(0, (queue ? running.length : queueDownloading(summary)) - importingReleases)
  const inQueue = summary && summary.active + (summary.waiting ?? 0) + summary.failed + summary.awaitingImport - importingReleases
  const clearing = inQueue === undefined ? undefined : { waiting: Math.max(0, inQueue - inProgress), running: Math.min(inQueue, inProgress) }
  const clearable = clearing ? clearing.waiting + clearing.running : waiting + inProgress

  const needsYouRef = useRef<HTMLDivElement>(null)
  const nowRef = useRef<HTMLDivElement>(null)
  const queueRef = useRef<HTMLDivElement>(null)
  // `/activity#queue` leads to what waits, below everything else, once per press and once they are there.
  const location = useLocation()
  const arrivedBy = useRef(location.key)
  const shownFor = useRef<string | null>(null)
  const queueReady = queue !== undefined
  useEffect(() => {
    if (location.hash !== '#queue' || tab !== 'queue' || !queueReady || shownFor.current === location.key) return
    const target = queueRef.current
    // Around everything above it, the columns included.
    const page = needsYouRef.current?.parentElement
    if (!target || !page) return
    if (location.key !== arrivedBy.current) {
      shownFor.current = location.key
      whenTabShown(target, () => goToOnPage(target))
      return
    }
    // The page is still filling: what opens above would push the rows away, so it goes there again until someone acts.
    const observer = new ResizeObserver(() => goToOnPage(target, 'instant'))
    observer.observe(page)
    const acts = ['wheel', 'touchstart', 'pointerdown', 'keydown'] as const
    const stop = () => {
      observer.disconnect()
      window.clearTimeout(timer)
      for (const act of acts) window.removeEventListener(act, done)
    }
    const done = () => {
      shownFor.current = location.key
      stop()
    }
    const timer = window.setTimeout(done, 2000)
    for (const act of acts) window.addEventListener(act, done, { passive: true })
    return stop
  }, [location.hash, location.key, tab, queueReady])

  return {
    queue,
    queueQuery,
    queueLoading,
    cards,
    upNext,
    stopped,
    rowActions,
    waiting,
    downloading,
    needYou,
    stripShown,
    arriving,
    remove,
    removingRelease,
    setRemovingRelease,
    removingCovers,
    blockRelease,
    setBlockRelease,
    reviewing,
    setReviewing,
    clear,
    clearConfirmOpen,
    setClearConfirmOpen,
    summary,
    importingReleases,
    clearing,
    clearable,
    needsYou,
    setNeedsYou,
    needsYouRef,
    nowRef,
    queueRef,
    nextFor: next.isPending ? next.variables : null,
  }
}

export type QueueTabState = ReturnType<typeof useQueueTab>
