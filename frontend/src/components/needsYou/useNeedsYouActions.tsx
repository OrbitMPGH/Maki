import { Suspense, useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { plural, t } from '@lingui/core/macro'
import { useQueryClient } from '@tanstack/react-query'
import { useRunDropFolder } from '../../api/dropFolder'
import { useHealthAction } from '../../api/health'
import {
  useAutoMatchSources,
  useRefreshMetadataDump,
  useResumeQueue,
  useResumeSeriesQueue,
  useRetryFailedQueue,
  useRetryQueueItem,
  useScrobbleAuthStart,
  useScrobbleSyncNow,
} from '../../api/hooks'
import { NEEDS_YOU_KEY, type NeedsYouAction, type NeedsYouEntry } from '../../api/needsYou'
import type { FailedFilter } from '../../api/queue'
import { forget, willLeave } from '../../lib/reflow'
import { retryableLazy } from '../../lib/retryableLazy'
import { notifications } from '../../lib/toast'
import { RemoveFailedDialog } from '../RemoveFailedDialog'

const ImportReviewModal = retryableLazy(() =>
  import('../ImportReviewModal').then((m) => ({ default: m.ImportReviewModal })),
)

/** Work that goes on after the call has answered. The list is read once more after this long. */
const LATER_MS = 10_000

export const needsRowId = (entry: Pick<NeedsYouEntry, 'id'>) => `needs:${entry.id}`

/** What a call left to say. `still`: said only when the entry is there after the reload. */
interface Outcome {
  said?: string
  still?: string
  /** It only started something. */
  later?: boolean
}

/** Sends what the buttons of a Needs you row do, and holds the two windows some of them open. */
export function useNeedsYouActions(): {
  run: (entry: NeedsYouEntry, action: NeedsYouAction, title: string) => void
  /** The entry and the call that is on its way for it. */
  running: (entry: NeedsYouEntry, action: NeedsYouAction) => boolean
  windows: ReactNode
} {
  const queryClient = useQueryClient()
  const retryOne = useRetryQueueItem()
  const retryMany = useRetryFailedQueue()
  const resume = useResumeQueue()
  const resumeSeries = useResumeSeriesQueue()
  const dropFolder = useRunDropFolder()
  const health = useHealthAction()
  const dump = useRefreshMetadataDump()
  const autoMatch = useAutoMatchSources()
  const connect = useScrobbleAuthStart()
  const sync = useScrobbleSyncNow()

  const [busy, setBusy] = useState<Record<string, NeedsYouAction['code']>>({})
  const [reviewing, setReviewing] = useState<number | null>(null)
  const [removing, setRemoving] = useState<{ id: string; title: string; filter: FailedFilter; open: boolean } | null>(null)
  const timers = useRef(new Set<ReturnType<typeof setTimeout>>())
  useEffect(() => {
    const pending = timers.current
    return () => pending.forEach(clearTimeout)
  }, [])

  const reload = () => queryClient.invalidateQueries({ queryKey: NEEDS_YOU_KEY })
  const isListed = (id: string) =>
    queryClient
      .getQueriesData<NeedsYouEntry[]>({ queryKey: [...NEEDS_YOU_KEY, 'list'], type: 'active' })
      .some(([, list]) => list?.some((entry) => entry.id === id))

  const send = async (entry: NeedsYouEntry, action: NeedsYouAction): Promise<Outcome> => {
    const queuedAgain = (count: number) =>
      entry.facts.releases === true
        ? plural(count, { one: '# release is queued again', other: '# releases are queued again' })
        : plural(count, { one: '# chapter is queued again', other: '# chapters are queued again' })
    switch (action.code) {
      case 'queue.retry':
        await retryOne.mutateAsync(action.args.queueItemId)
        return { said: queuedAgain(1) }
      case 'queue.retryFailed': {
        const { reason, source } = action.args
        const { affected } = await retryMany.mutateAsync({ reason, source: source ?? undefined })
        if (affected === 0) return { said: t`Nothing to retry` }
        const queued = queuedAgain(affected)
        const left = entry.count - affected
        return { said: left > 0 ? plural(left, { one: `${queued}, # is not`, other: `${queued}, # are not` }) : queued }
      }
      case 'queue.resume':
        await resume.mutateAsync(action.args.source)
        return {}
      case 'queue.resumeSeries':
        await resumeSeries.mutateAsync(action.args.seriesId)
        return {}
      case 'dropFolder.run':
        await dropFolder.mutateAsync()
        return { still: t`Checked again, and nothing has changed.` }
      case 'checks.refresh':
        await health.mutateAsync({ path: '/refresh' })
        return { still: t`Checked again, and nothing has changed.` }
      case 'checks.refreshSource':
        await health.mutateAsync({ path: `/sources/${encodeURIComponent(action.args.source)}/refresh` })
        return { said: t`Checking its series again`, later: true }
      case 'checks.retryOperation':
        await health.mutateAsync({ path: `/operations/${action.args.operationId}/retry` })
        return { said: t`The repair has started again`, later: true }
      case 'catalogue.refresh':
        await dump.mutateAsync()
        return { said: t`The download has started`, later: true }
      case 'sources.autoMatch': {
        const { queued } = await autoMatch.mutateAsync(action.args.seriesIds)
        return { said: plural(queued, { one: 'Looking for sources for # series', other: 'Looking for sources for # series' }), later: true }
      }
      case 'tracker.sync':
        await sync.mutateAsync()
        return { said: t`The sync has started`, later: true }
      case 'tracker.connect': {
        const { url } = await connect.mutateAsync(action.args.service)
        window.location.href = url
        return {}
      }
      default:
        return {}
    }
  }

  const run = (entry: NeedsYouEntry, action: NeedsYouAction, title: string) => {
    if (action.code === 'queue.reviewImport') {
      setReviewing(action.args.queueItemId)
      return
    }
    if (action.code === 'queue.removeFailed') {
      const { reason, source } = action.args
      // Without both it would remove failures of another cause as well.
      if (!reason || !source) return
      setRemoving({ id: needsRowId(entry), title, filter: { reason, source }, open: true })
      return
    }
    if (busy[entry.id]) return
    setBusy((now) => ({ ...now, [entry.id]: action.code }))
    void (async () => {
      try {
        const { said, still, later } = await send(entry, action)
        willLeave(needsRowId(entry))
        await reload()
        const stays = isListed(entry.id)
        if (stays && !later) forget(needsRowId(entry))
        const message = said ?? (stays ? still : undefined)
        if (message) notifications.show({ message })
        if (later) timers.current.add(setTimeout(() => void reload(), LATER_MS))
      } catch (error) {
        // Every other call reports its own failure (see `reportError` in main.tsx); the health ones leave it to the page.
        if (action.code.startsWith('checks.')) {
          notifications.show({ message: error instanceof Error ? error.message : String(error), color: 'var(--danger)' })
        }
      } finally {
        setBusy(({ [entry.id]: _done, ...rest }) => rest)
      }
    })()
  }

  const running = useCallback(
    (entry: NeedsYouEntry, action: NeedsYouAction) => busy[entry.id] === action.code,
    [busy],
  )

  return {
    run,
    running,
    windows: (
      <>
        {reviewing !== null && (
          <Suspense fallback={null}>
            <ImportReviewModal queueItemId={reviewing} onClose={() => setReviewing(null)} />
          </Suspense>
        )}
        {removing && (
          <RemoveFailedDialog
            opened={removing.open}
            onClose={() => setRemoving({ ...removing, open: false })}
            onRemoved={() => willLeave(removing.id)}
            filter={removing.filter}
            context={removing.title}
          />
        )}
      </>
    ),
  }
}
