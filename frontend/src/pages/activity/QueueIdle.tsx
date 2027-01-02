import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { queueRunText } from '../../api/queue'
import { useQueueIdle, type QueueFinishedDto } from '../../api/queueSeries'
import { IconBrandMark } from '../../components/IconBrandMark'
import { Panel } from '../../components/ui/Panel'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { relativeTime } from '../../components/ui/time'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { formatDateTime } from '../../format'
import { ReadButton } from './QueueSide'

/**
 * An empty queue: whether anything is missing, when Maki looks again and what came last. `calm` is off while
 * something has failed or is paused, which the page says above, and then nothing here is called done.
 */
export function QueueIdle({ calm, last }: { calm: boolean; last: QueueFinishedDto | undefined }) {
  const { t } = useLingui()
  const { data: idle, isPending } = useQueueIdle()
  const missing = idle?.missing ?? 0
  const done = calm && missing === 0
  const nextCheck = idle?.nextCheckAt
  // Due by now: the job has it in hand, and a time in the past would read as a fault.
  const due = nextCheck != null && new Date(nextCheck).getTime() <= Date.now()
  return (
    <Panel className="queue-idle">
      <div className="queue-idle-state">
        <span className="brand-mark" aria-hidden>
          <IconBrandMark mood={done ? 'pleased' : 'asleep'} />
        </span>
        <div>
          {/* What it says depends on the answer, which takes a moment longer than the queue. */}
          <h2 className="queue-idle-title" style={isPending ? { visibility: 'hidden' } : undefined}>
            {done ? <Trans>All caught up</Trans> : <Trans>Nothing is running</Trans>}
          </h2>
          {idle && (
            <div className="queue-idle-note">
              {missing > 0 ? (
                <Link to="/library?completeness=behind" className="queue-idle-link">
                  {plural(missing, { one: '# chapter is missing', other: '# chapters are missing' })}
                </Link>
              ) : (
                done && <Trans>Every chapter you follow is on disk.</Trans>
              )}
            </div>
          )}
        </div>
      </div>
      {(idle?.nextCheckAt || idle?.lastCheckAt) && (
        <div>
          <div className="queue-idle-note">
            <Trans>Next check for chapters</Trans>
          </div>
          {nextCheck && (
            <div className="queue-idle-time" data-tip={formatDateTime(nextCheck)}>
              {due ? t`any moment now` : relativeTime(nextCheck)}
            </div>
          )}
          {idle.lastCheckAt && (
            <div className="queue-idle-note">
              <Trans>
                Last one <TimeAgo value={idle.lastCheckAt} />
              </Trans>
            </div>
          )}
        </div>
      )}
      {last && (
        <SeriesLine
          seriesId={last.seriesId}
          title={last.title}
          titleLines={1}
          coverUrl={last.coverUrl}
          above={
            <span className="queue-idle-note">
              <Trans>
                Last download <TimeAgo value={last.finishedAt} />
              </Trans>
            </span>
          }
          meta={[queueRunText(last)]}
          end={last.readChapterId !== null && <ReadButton chapterId={last.readChapterId} seriesTitle={last.title} />}
        />
      )}
    </Panel>
  )
}
