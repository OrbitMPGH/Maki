import { Suspense, useMemo, useRef, useState } from 'react'
import { Checkbox } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { retryableLazy } from '../../lib/retryableLazy'
import { goToOnPage } from '../../lib/pageScroll'
import { useLastExit, willLeave } from '../../lib/reflow'
import { useAuth } from '../../auth/AuthProvider'
import { queueEtaSpan } from '../../api/queue'
import { useQueueFinished } from '../../api/queueSeries'
import { useUpcoming } from '../../api/releases'
import type { QueuePauseDto } from '../../api/types'
import { QueuePauseBanner } from '../../components/QueuePause'
import { NeedsYouGroup } from '../../components/needsYou/NeedsYouGroup'
import { place, startOfDay } from '../../components/releases/UpcomingView'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'
import { FigureStrip, FigureStripReveal } from '../../components/ui/FigureStrip'
import { Fold } from '../../components/ui/Fold'
import { SkeletonSwap } from '../../components/ui/SkeletonSwap'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { WorkColumns } from '../../components/ui/WorkColumns'
import { DownloadingNow } from './DownloadingNow'
import { LoadFailed } from './parts'
import { QueueHistory } from './QueueHistory'
import { QueueIdle } from './QueueIdle'
import { ExpectedThisWeek, JustFinished } from './QueueSide'
import { Stopped, UpNext } from './UpNext'
import type { QueueTabState } from './useQueueTab'
import type { ActivityTab } from './shared'
import type { HistoryListState } from './useHistoryList'
import type { RevertUpgrades } from './useRevertUpgrades'

const ImportReviewModal = retryableLazy(() =>
  import('../../components/ImportReviewModal').then((m) => ({ default: m.ImportReviewModal })),
)

const WEEK_DAYS = 7
const SIDE_ROWS = 4

/** What needs someone, what downloads now, what waits and what is done, with what just came and what is expected beside it. */
export function QueueTab({
  list,
  history,
  revert,
  queuePause,
  onTab,
}: {
  list: QueueTabState
  history: HistoryListState
  revert: RevertUpgrades
  queuePause: QueuePauseDto | undefined
  onTab: (tab: ActivityTab) => void
}) {
  const { t } = useLingui()
  const { can } = useAuth()
  const canManageQueue = can('ManageDownloadQueue')
  const {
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
    needsYou,
    setNeedsYou,
    needsYouRef,
    nowRef,
    queueRef,
    nextFor,
  } = list

  const finished = useQueueFinished().data ?? []
  const upcoming = useUpcoming().data
  const expected = useMemo(
    () =>
      place(upcoming ?? [], startOfDay(new Date()))
        .filter((placed) => placed.first < WEEK_DAYS)
        .slice(0, SIDE_ROWS)
        .map((placed) => placed.item),
    [upcoming],
  )

  const busy = cards.length + upNext.length > 0
  // The last cards stay while their section closes. It opens slowly only once the page has stood without it.
  const nowShown = useLastExit(cards.length, true)
  const [lastCards, setLastCards] = useState(cards)
  if (cards.length > 0 && lastCards !== cards) setLastCards(cards)
  const nowCards = cards.length > 0 ? cards : lastCards
  const [wasIdle, setWasIdle] = useState(false)
  if (queue && cards.length === 0 && !wasIdle) setWasIdle(true)
  const paused =
    queuePause !== undefined &&
    (queuePause.all !== null ||
      queuePause.sources.length + (queuePause.series?.length ?? 0) + (queuePause.diskHolds?.length ?? 0) > 0)
  const calm = needYou === 0 && stopped.length === 0 && !paused
  const historyRef = useRef<HTMLElement>(null)
  const goTo = (ref: { current: HTMLElement | null }) => () => ref.current && goToOnPage(ref.current)
  const rows = { queuePause, canManage: canManageQueue, nextFor, actions: rowActions }

  return (
    <>
      <div ref={needsYouRef} className="activity-target">
        {/* Before the list is there, nothing can be pushed away. */}
        <NeedsYouGroup area="activity" onEntries={setNeedsYou} firstAtOnce={!queue} />
      </div>
      <QueuePauseBanner canManage={canManageQueue} disk={!needsYou.some((entry) => entry.kind === 'disk-full')} />
      <FigureStripReveal shown={stripShown} still={arriving}>
        <SkeletonSwap
          loading={!queue}
          skeleton={
            <FigureStrip
              loading
              figures={[t`Downloading`, t`Waiting`, t`Need you`, t`Time left`].map((label) => ({ label, value: 0 }))}
            />
          }
        >
          <FigureStrip
            figures={[
              { label: t`Downloading`, value: downloading, tone: 'info', onPress: goTo(nowRef) },
              { label: t`Waiting`, value: waiting, onPress: goTo(queueRef) },
              { label: t`Need you`, value: needYou, tone: 'warn', onPress: goTo(needsYouRef) },
              {
                label: t`Time left`,
                value: queue?.queueSeconds ? queueEtaSpan(queue.queueSeconds) : '-',
                zero: !queue?.queueSeconds,
                onPress: goTo(upNext.length > 0 ? queueRef : nowRef),
                tip: t`A rough guess from how fast each source has been downloading lately. Paused and held downloads are left out.`,
              },
            ]}
          />
        </SkeletonSwap>
      </FigureStripReveal>

      <WorkColumns
        side={
          busy && finished.length + expected.length > 0 ? (
            <>
              {finished.length > 0 && <JustFinished finished={finished} onAll={goTo(historyRef)} />}
              {expected.length > 0 && <ExpectedThisWeek expected={expected} onAll={() => onTab('upcoming')} />}
            </>
          ) : undefined
        }
      >
        <SkeletonSwap loading={queueLoading} skeleton={<TableSkeleton columns={3} rows={4} rowHeight={65} />}>
          <div ref={nowRef} className="activity-target queue-part">
            {nowShown && (
              <Fold moves={wasIdle} closing={cards.length === 0} gap="var(--section-space)">
                <DownloadingNow
                  items={nowCards}
                  // A finished card stays for a moment, so the heading never says 0 above one.
                  count={downloading || nowCards.length}
                  series={upNext}
                  canManage={canManageQueue}
                  actions={rowActions}
                />
              </Fold>
            )}
          </div>
          <div ref={queueRef} className="activity-target queue-part">
            {!queue ? (
              <LoadFailed query={queueQuery} />
            ) : busy ? (
              upNext.length > 0 && (
                <UpNext waiting={waiting} unlisted={Math.max(0, queue.total - queue.series.length)} rows={upNext} {...rows} />
              )
            ) : (
              <QueueIdle calm={calm} last={finished[0]} />
            )}
          </div>
          {stopped.length > 0 && <Stopped rows={stopped} {...rows} />}
          {queue && !busy && expected.length > 0 && (
            <ExpectedThisWeek wide expected={expected} onAll={() => onTab('upcoming')} />
          )}
          <QueueHistory ref={historyRef} list={history} revert={revert} />
        </SkeletonSwap>
      </WorkColumns>

      {reviewing !== null && (
        <Suspense fallback={null}>
          <ImportReviewModal queueItemId={reviewing} onClose={() => setReviewing(null)} />
        </Suspense>
      )}

      <ConfirmDialog
        opened={removingRelease !== null}
        onClose={() => setRemovingRelease(null)}
        title={<Trans>Remove this release?</Trans>}
        description={
          removingCovers > 0 ? (
            <Plural
              value={removingCovers}
              one="The chapter it was taken in place of stays wanted, but won't download until you or Smart Download queues it."
              other="The # chapters it was taken in place of stay wanted, but won't download until you or Smart Download queues them."
            />
          ) : undefined
        }
        confirmLabel={<Trans>Remove</Trans>}
        loading={remove.isPending}
        onConfirm={() => {
          if (removingRelease === null) return
          willLeave(`queue:row-${removingRelease}`)
          remove.mutate({ id: removingRelease, blockRelease }, { onSuccess: () => setRemovingRelease(null) })
        }}
      >
        <Checkbox
          checked={blockRelease}
          onChange={(e) => setBlockRelease(e.currentTarget.checked)}
          label={t`Don't grab this release again`}
        />
      </ConfirmDialog>
    </>
  )
}
