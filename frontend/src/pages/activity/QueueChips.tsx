import { memo, useState } from 'react'
import { Skeleton, UnstyledButton } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { queueCoversText, queueErrorMessage, queueHold, queueItemLabel, queueOriginOrUnknown, untilText } from '../../api/queue'
import { useQueueWaiting, type QueueSeriesDto } from '../../api/queueSeries'
import type { QueueItemDto, QueuePauseDto } from '../../api/types'
import { ListError } from '../../components/ui/ListState'
import { Menu } from '../../components/ui/Menu'
import { StatusDot } from '../../components/ui/StatusDot'
import { needsImportReview, queueStatusVisual, statusToken } from '../../components/ui/status'
import { formatBytes } from '../../format'
import { useLabel } from '../../i18n-context'
import { IconFileImport, IconRefresh, IconX } from '../../lib/icons'
import { useSourceLabel } from '../../sourceLabels'
import { ChapterClusters } from './parts'
import { upgradeRejectionText, upgradeTransitionLabel } from './shared'
import type { QueueActionsOnRows } from './useQueueTab'

const FIRST = 25
/** Each chip brings a menu, so a series with a thousand of them doesn't open in one go. */
const STEP = 100

/** Why a row waits on its root folder: the folder and what it has free. */
function diskHoldLine(path: string, free: string): string {
  return now`${path} has ${free} free, less than it keeps for downloads`
}

/** What waits for an opened series, one chip for each chapter or release, in the order they will run. */
export function QueueChips({
  id,
  series,
  queuePause,
  canManage,
  actions,
}: {
  id: string
  series: QueueSeriesDto
  queuePause: QueuePauseDto | undefined
  canManage: boolean
  actions: QueueActionsOnRows
}) {
  const { t } = useLingui()
  const query = useQueueWaiting(series.seriesId)
  const [most, setMost] = useState(FIRST)
  const rows = query.data
  const rest = Math.max(0, (rows?.length ?? 0) - most)
  const mainSource = series.sources[0]?.name
  return (
    <div id={id} className="queue-chips mv-fade">
      {rows ? (
        <div className="history-run-chips">
          <ChapterClusters
            items={rows.slice(0, most)}
            chip={(item) => (
              <QueueChip
                key={item.id}
                item={item}
                queuePause={queuePause}
                odd={mainSource !== undefined && item.sourceName !== mainSource}
                canManage={canManage}
                actions={actions}
              />
            )}
          />
          {rest > 0 && (
            <UnstyledButton className="queue-chips-more" onClick={() => setMost(most + STEP)}>
              {t`and ${rest} more`}
            </UnstyledButton>
          )}
        </div>
      ) : query.isError ? (
        <ListError title={t`Couldn't load these downloads`} error={query.error} onRetry={query.refetch} retrying={query.isFetching} />
      ) : (
        <div className="history-run-chips delayed-fallback" aria-hidden>
          {Array.from({ length: Math.min(series.waiting + series.failed + series.review, FIRST) }, (_, i) => (
            <Skeleton key={i} h={24} w={40} radius="sm" />
          ))}
        </div>
      )}
    </div>
  )
}

const QueueChip = memo(function QueueChip({
  item: q,
  queuePause,
  odd,
  canManage,
  actions,
}: {
  item: QueueItemDto
  queuePause: QueuePauseDto | undefined
  /** From another source than most of the series' chapters. */
  odd: boolean
  canManage: boolean
  actions: QueueActionsOnRows
}) {
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const { t } = useLingui()
  const label = queueItemLabel(q)
  const itemName = `${q.seriesTitle} ${label}`
  const visual = queueStatusVisual(q.status)
  const failed = q.status === 'Failed'
  const review = needsImportReview(q.status)
  const { tone, text, detail } = useWhyItWaits(q, queuePause)
  const forced = !q.upgrade ? null : queueOriginOrUnknown(q.origin) === 'upgrade' ? t`Upgrade` : q.upgrade.force ? t`Replace` : null
  const change = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
  return (
    <Menu position="bottom-start" withinPortal sheetTitle={itemName}>
      <Menu.Target>
        <UnstyledButton
          className={odd ? 'tag-chip history-chip history-chip-alt' : 'tag-chip history-chip'}
          data-size="sm"
          data-interactive
          data-reflow-focus
          aria-label={failed || review ? `${label}, ${renderLabel(visual.label)}` : label}
        >
          {(failed || review) && <span className="queue-chip-dot" data-tone={statusToken(visual.color)} />}
          <span className="tag-chip-body">{q.releaseTitle ?? q.chapterNumber ?? label}</span>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown maw={320}>
        <Menu.Label>
          <span className="queue-chip-about">
            <span className="queue-chip-name">{label}</span>
            {q.status !== 'Resolving' && <span>{sourceLabel(q.sourceName)}</span>}
            <StatusDot tone={tone}>{text}</StatusDot>
            {detail.map((line) => (
              <span key={line}>{line}</span>
            ))}
            {queueCoversText(q) && <span>{queueCoversText(q)}</span>}
            {forced && <span>{change ? t`${forced}: ${change}` : forced}</span>}
          </span>
        </Menu.Label>
        {canManage && (
          <>
            {review && (
              <Menu.Item leftSection={<IconFileImport size={16} />} onClick={() => actions.review(q.id)}>
                {t`Review`}
              </Menu.Item>
            )}
            {failed && (
              <Menu.Item leftSection={<IconRefresh size={16} />} onClick={() => actions.retry(q.id)}>
                {t`Retry`}
              </Menu.Item>
            )}
            <Menu.Item color="var(--danger)" leftSection={<IconX size={16} />} onClick={() => actions.remove(q)}>
              {t`Remove`}
            </Menu.Item>
          </>
        )}
      </Menu.Dropdown>
    </Menu>
  )
})

/** A row's state in its own words: what it waits for, or why it stopped, and when Maki looks again. */
function useWhyItWaits(q: QueueItemDto, queuePause: QueuePauseDto | undefined): { tone: string; text: string; detail: string[] } {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const visual = queueStatusVisual(q.status)
  const rejection = upgradeRejectionText(renderLabel, q.upgrade)
  const failure = rejection ? null : queueErrorMessage(q, renderLabel)
  const { retryCount } = q
  const nextAttemptTime = q.nextAttempt ? untilText(q.nextAttempt) : null
  const again =
    q.status === 'Failed' && retryCount > 0
      ? nextAttemptTime
        ? plural(retryCount, { one: `Retried # time. Next attempt at ${nextAttemptTime}.`, other: `Retried # times. Next attempt at ${nextAttemptTime}.` })
        : t`Retried ${retryCount}x`
      : (q.status === 'Waiting' || q.status === 'RateLimited') && nextAttemptTime
        ? t`Next check at ${nextAttemptTime}`
        : null
  const detail = [failure, again].filter((line): line is string => !!line)
  if (rejection) return { tone: 'warn', text: rejection, detail }
  const hold = q.status === 'Queued' || q.status === 'RateLimited' ? queueHold(queuePause, q) : null
  if (hold === 'paused') return { tone: 'neutral', text: t`Paused`, detail }
  if (hold === 'disk') {
    const folder = queuePause?.diskHolds?.find((h) => h.rootFolderId === q.rootFolderId)
    return {
      tone: 'neutral',
      text: t`Waiting for disk space`,
      detail: folder ? [diskHoldLine(folder.path, formatBytes(folder.freeBytes)), ...detail] : detail,
    }
  }
  return { tone: statusToken(visual.color), text: renderLabel(visual.label), detail }
}

