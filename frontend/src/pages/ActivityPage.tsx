import { ListToolbar } from '../components/ui/ListToolbar'
import { FilterMenuButton, FilterToggleButton } from '../components/ListControls'
import { Fragment, Suspense, memo, useEffect, useMemo, useRef, useState } from 'react'
import { retryableLazy } from '../lib/retryableLazy'
import { ActionIcon, Anchor, Badge, Button, Checkbox, Group, Loader, Pagination, Skeleton, Stack, Table, Tabs, Text, VisuallyHidden } from '@mantine/core'
import {
  IconArrowBackUp,
  IconArrowBarToUp,
  IconArrowDown,
  IconArrowUp,
  IconChevronDown,
  IconChevronRight,
  IconHistory,
  IconListCheck,
  IconPackage,
  IconPlayerPause,
  IconPlayerPlay,
  IconRefresh,
  IconSearch,
  IconStack,
  IconCircleArrowUp,
  IconTarget,
  IconX,
} from '../lib/icons'
import { Link, useLocation, useSearchParams } from 'react-router-dom'
import { forget, useLastExit, willLeave, willReturn } from '../lib/reflow'
import { notifications } from '../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import { useDebouncedValue } from '@mantine/hooks'
import type { MessageDescriptor } from '@lingui/core'
import { announce } from '../lib/announce'
import { goToOnPage } from '../lib/pageScroll'
import { useTabSwitched } from '../lib/useTabSwitch'
import { useReorderFocus } from '../lib/reorder'
import { usePhoneWidth } from '../lib/phoneWidth'
import {
  useClearQueue,
  useGroupedQueueHistory,
  useQueue,
  useQueueHistory,
  useQueueEta,
  useQueuePause,
  usePauseSeriesQueue,
  useQueueSummary,
  useRemoveQueueItem,
  useRestoreQueueItem,
  useReorderQueue,
  useResumeSeriesQueue,
  useRetryQueueItem,
} from '../api/hooks'
import {
  isVolumeSearchStarted,
  upgradeReasonLabel,
  volumeSearchResultText,
  useCutoffUnmet,
  useRevertUpgrade,
  useRevertUpgradeGroup,
  useRunUpgradeScan,
  useTorrentProposals,
  useUpgradeHistory,
  useUpgradeSettings,
  useUpgradesSummary,
  useVolumeSearch,
  QUALITY_TIER_LABELS,
} from '../api/upgrades'
import type {
  QualitySnapshotDto,
  UpgradeHistoryRowDto,
  UpgradeQueueInfoDto,
} from '../api/upgrades'
import type { QueueHistoryStatusFilter, QueueItemDto } from '../api/types'
import type { NeedsYouEntry } from '../api/needsYou'
import { DIRECT_PROTOCOL } from '../api/directReleases'
import { ApiError } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { QueueActions } from '../components/QueueActions'
import { ProgressBar } from '../components/ui/ProgressBar'

const ImportReviewModal = retryableLazy(() =>
  import('../components/ImportReviewModal').then((m) => ({ default: m.ImportReviewModal })),
)
import { QueuePauseBanner, QueuePauseButton, QueuePauseState } from '../components/QueuePause'
import { FileQualityBadge } from '../components/series/FileQualityBadge'
import { TorrentProposalCard } from '../components/upgrades/TorrentProposalCard'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { EmptyState } from '../components/ui/EmptyState'
import { NeedsYouGroup } from '../components/needsYou/NeedsYouGroup'
import { SectionHeader } from '../components/ui/SectionHeader'
import { SeriesLine } from '../components/ui/SeriesLine'
import { PageBar, PageBarSearch } from '../components/ui/PageBar'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { Reflow } from '../components/ui/Reflow'
import { SkeletonSwap } from '../components/ui/SkeletonSwap'
import { TableSkeleton } from '../components/ui/TableSkeleton'
import { FigureStrip, FigureStripReveal } from '../components/ui/FigureStrip'
import { TimeAgo } from '../components/ui/TimeAgo'
import { StatusDot } from '../components/ui/StatusDot'
import { TagChip } from '../components/ui/TagChip'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import { isQueueActive, needsImportReview, queueStatusVisual, statusToken } from '../components/ui/status'
import {
  isSeriesPaused,
  queueErrorMessage,
  queueEtaSpan,
  queueEtaText,
  queueHold,
  queueCoversText,
  queueDownloading,
  queueItemLabel,
  queueProgressText,
  queueOriginOrUnknown,
} from '../api/queue'
import { useLabel } from '../i18n-context'
import { useSourceLabel } from '../sourceLabels'
import {
  chapterLabel,
  chapterRangeLabel,
  formatBytes,
  formatCalendarDate,
  formatTime,
} from '../format'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { UpcomingView } from '../components/releases/UpcomingView'
import { MetaList } from '../components/ui/MetaList'
import { Menu } from '../components/ui/Menu'
import { OverflowButton } from '../components/ui/OverflowButton'
import { Tooltip } from '../components/ui/Tooltip'

const HISTORY_PAGE_SIZE = 25
const UPGRADES_PAGE_SIZE = 25
const UPGRADE_HISTORY_PAGE_SIZE = 25
const STRIP_SHOWN_KEY = 'maki.activity.strip'

function readStripShown(): boolean {
  try {
    return localStorage.getItem(STRIP_SHOWN_KEY) === '1'
  } catch {
    return false
  }
}

function writeStripShown(shown: boolean) {
  try {
    if (shown) localStorage.setItem(STRIP_SHOWN_KEY, '1')
    else localStorage.removeItem(STRIP_SHOWN_KEY)
  } catch {
    // Without storage the strip opens its row once the counts are in.
  }
}

/** "Ch. 148", "Ch. 148: Title", or the chapter's own title/"One-shot" when it has no number. */
function chapterRowLabel(row: { chapterNumber: number | null; chapterTitle: string | null }): string {
  const { chapterNumber, chapterTitle } = row
  if (chapterNumber === null) return chapterTitle ?? now`One-shot`
  const label = chapterLabel(chapterNumber)
  return chapterTitle ? now`${label}: ${chapterTitle}` : label
}

/**
 * "MangaDex Aggregator 969px (0)": source, tier, width and score, so a same-tier win (moving from
 * one aggregator to a better-scoring one) still reads as a change instead of repeating itself.
 */
function snapshotLabel(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  snapshot: QualitySnapshotDto,
): string {
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[snapshot.tier])
  const { medianWidth, score } = snapshot
  const source = snapshot.sourceName ? sourceLabel(snapshot.sourceName) : null
  if (source && medianWidth != null) return now`${source} ${tierLabel} ${medianWidth}px (${score})`
  if (source) return now`${source} ${tierLabel} (${score})`
  if (medianWidth != null) return now`${tierLabel} ${medianWidth}px (${score})`
  return now`${tierLabel} (${score})`
}

/** "MangaDex Aggregator 969px (0) to MangaFire Aggregator 969px (5)". */
function snapshotTransitionText(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  before: QualitySnapshotDto,
  after: QualitySnapshotDto,
): string {
  const beforeLabel = snapshotLabel(renderLabel, sourceLabel, before)
  const afterLabel = snapshotLabel(renderLabel, sourceLabel, after)
  return now`${beforeLabel} to ${afterLabel}`
}

/** Same as `snapshotTransitionText`, from the before snapshot and whichever after/predicted one has. */
function upgradeTransitionLabel(
  renderLabel: (m: MessageDescriptor) => string,
  sourceLabel: (key: string) => string,
  upgrade: UpgradeQueueInfoDto,
): string | null {
  const { before, replacedFiles } = upgrade
  const target = upgrade.after ?? upgrade.predicted
  if (before && target) return snapshotTransitionText(renderLabel, sourceLabel, before, target)
  if (replacedFiles != null) return plural(replacedFiles, { one: 'Replaces # file', other: 'Replaces # files' })
  return null
}

interface UpgradeHistoryEntry {
  key: string
  groupId: string | null
  rows: UpgradeHistoryRowDto[]
}

/** Rows that share a `groupId` are one volume replacement; the list itself is flat. */
function groupUpgradeHistory(rows: UpgradeHistoryRowDto[]): UpgradeHistoryEntry[] {
  const entries: UpgradeHistoryEntry[] = []
  const byGroup = new Map<string, UpgradeHistoryEntry>()
  for (const row of rows) {
    if (!row.groupId) {
      entries.push({ key: `row-${row.id}`, groupId: null, rows: [row] })
      continue
    }
    const existing = byGroup.get(row.groupId)
    if (existing) {
      existing.rows.push(row)
      continue
    }
    const entry = { key: `group-${row.groupId}`, groupId: row.groupId, rows: [row] }
    byGroup.set(row.groupId, entry)
    entries.push(entry)
  }
  return entries
}

function upgradeReasonText(renderLabel: (m: MessageDescriptor) => string, reason: string | null): string | null {
  if (!reason) return null
  return upgradeReasonLabel(renderLabel, reason)
}

/** "Not an upgrade: <reason>" for a rejected upgrade queue/history row, else null. */
function upgradeRejectionText(
  renderLabel: (m: MessageDescriptor) => string,
  upgrade: UpgradeQueueInfoDto | null,
): string | null {
  if (!upgrade || upgrade.outcome !== 'rejected') return null
  const reason = upgradeReasonText(renderLabel, upgrade.reason)
  return reason ? now`Not an upgrade: ${reason}` : null
}

const HISTORY_GROUP_KEY = 'maki.activity.historyGrouped'
const HISTORY_GROUP_VALUES = ['on', 'off'] as const

const HISTORY_FILTERS: { value: QueueHistoryStatusFilter; label: MessageDescriptor }[] = [
  { value: 'all', label: msg`All` },
  { value: 'completed', label: msg`Completed` },
  { value: 'cancelled', label: msg`Cancelled` },
  { value: 'upgrades', label: msg`Upgrades` },
]

function chapterOrder(item: QueueItemDto): number {
  const n = item.chapterNumber === null ? NaN : Number(item.chapterNumber)
  return Number.isFinite(n) ? n : Number.POSITIVE_INFINITY
}

function byChapter(items: QueueItemDto[]): QueueItemDto[] {
  return [...items].sort((a, b) => chapterOrder(a) - chapterOrder(b) || a.id - b.id)
}

/** Each source in a run with its chapter count, the most used first. */
function sourceCounts(items: QueueItemDto[]): [string, number][] {
  const counts = new Map<string, number>()
  for (const item of items) counts.set(item.sourceName, (counts.get(item.sourceName) ?? 0) + 1)
  return [...counts].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
}

/** "Ch. 109–119" from the lowest and highest numbered chapter in a run. */
function historyRunRange(items: QueueItemDto[]): string {
  const numbered = byChapter(items).filter((item) => item.chapterNumber !== null)
  if (numbered.length === 0) return queueItemLabel(items[0])
  return chapterRangeLabel(numbered[0].chapterNumber!, numbered[numbered.length - 1].chapterNumber!)
}

/** "11 completed", or for a run of upgrades what each one came to. Rows in a run share a status. */
function historyRunStatus(items: QueueItemDto[]): { tone: string; text: string } {
  const count = items.length
  if (items[0].status === 'Cancelled') {
    return { tone: statusToken(queueStatusVisual('Cancelled').color), text: plural(count, { one: '# cancelled', other: '# cancelled' }) }
  }
  if (!items[0].upgrade) {
    return { tone: 'ok', text: plural(count, { one: '# completed', other: '# completed' }) }
  }
  const applied = items.filter((item) => item.upgrade?.outcome === 'applied').length
  const rejected = items.filter((item) => item.upgrade?.outcome === 'rejected').length
  const other = count - applied - rejected
  const parts = [
    applied > 0 && plural(applied, { one: '# upgraded', other: '# upgraded' }),
    rejected > 0 && plural(rejected, { one: '# not upgraded', other: '# not upgraded' }),
    other > 0 && plural(other, { one: '# completed', other: '# completed' }),
  ].filter((part): part is string => !!part)
  return { tone: rejected > 0 ? 'warn' : 'ok', text: parts.join(', ') }
}

/**
 * A run's chapters as chips in chapter order, one cluster per volume. A chapter from a source other
 * than the run's main one gets a dashed edge; its tooltip names the source.
 */
function HistoryRunChips({ items, mainSource }: { items: QueueItemDto[]; mainSource: string }) {
  const sourceLabel = useSourceLabel()
  const segments: { volume: number | null; items: QueueItemDto[] }[] = []
  for (const item of byChapter(items)) {
    const last = segments[segments.length - 1]
    if (last && last.volume === item.chapterVolume) last.items.push(item)
    else segments.push({ volume: item.chapterVolume, items: [item] })
  }
  return (
    <div className="history-run-chips">
      {segments.map((segment, index) => (
        <div key={index} className="history-run-segment">
          {segment.volume !== null && <span className="history-run-volume">{now`Vol. ${segment.volume}`}</span>}
          {segment.items.map((item) => {
            const label = queueItemLabel(item)
            const source = sourceLabel(item.sourceName)
            const time = item.completedAt ? formatTime(item.completedAt) : ''
            return (
              <TagChip
                key={item.id}
                size="sm"
                href={item.status === 'Completed' ? `/read/${item.chapterId}` : undefined}
                className={item.sourceName === mainSource ? 'history-chip' : 'history-chip history-chip-alt'}
                title={time ? now`${label}, ${source}, ${time}` : now`${label}, ${source}`}
              >
                {item.chapterNumber ?? label}
              </TagChip>
            )
          })}
        </div>
      ))}
    </div>
  )
}

type ActivityTab = 'queue' | 'upgrades' | 'upcoming'

/** What a section shows in place of its skeleton once its first fetch has failed. */
function QueueSeriesLine({ item, covers, eta }: { item: QueueItemDto; covers?: string | null; eta?: string }) {
  return (
    <SeriesLine
      seriesId={item.seriesId}
      title={item.seriesTitle}
      coverUrl={item.seriesCoverUrl}
      meta={[queueItemLabel(item), covers]}
      metaLines={2}
      keep={eta}
    />
  )
}

/** Why a row waits on its root folder: the folder and what it has free. */
function diskHoldLine(path: string, free: string): string {
  return now`${path} has ${free} free, less than it keeps for downloads`
}

interface QueueRowActions {
  moveToTop: (index: number) => void
  moveItem: (index: number, direction: -1 | 1) => void
  toggleSeriesPause: (seriesId: number, paused: boolean) => void
  review: (id: number) => void
  retry: (id: number) => void
  remove: (item: QueueItemDto) => void
}

/** By chapter where there is one: a row the user puts back has a new id. */
const queueRowKey = (item: Pick<QueueItemDto, 'id' | 'chapterId'>) =>
  item.chapterId === null ? `queue:row-${item.id}` : `queue:${item.chapterId}`

const QueueRow = memo(function QueueRow({
  item: q,
  index,
  isLast,
  hold,
  diskHoldText,
  seriesPaused,
  etaSeconds,
  canManageQueue,
  reorderPending,
  pausePending,
  phone,
  moveButton,
  actions,
}: {
  item: QueueItemDto
  index: number
  isLast: boolean
  hold: ReturnType<typeof queueHold>
  diskHoldText: string | null
  seriesPaused: boolean
  etaSeconds: number | null
  canManageQueue: boolean
  reorderPending: boolean
  pausePending: boolean
  /** Two lines instead of columns, with the buttons behind one menu. */
  phone: boolean
  moveButton: ReturnType<typeof useReorderFocus>
  actions: QueueRowActions
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const visual = queueStatusVisual(q.status)
  const held = hold !== null
  const reorderable = q.status === 'Queued' || q.status === 'RateLimited'
  const itemName = `${q.seriesTitle} ${queueItemLabel(q)}`
  const seriesTitle = q.seriesTitle
  const pausable = q.protocol === DIRECT_PROTOCOL || (q.releaseTitle === null && q.sourceName !== 'torrent')
  const canPause = pausable && (reorderable || q.status === 'Resolving')
  const { retryCount, nextAttempt } = q
  const nextAttemptTime = nextAttempt ? formatTime(nextAttempt) : null
  const retryInfo =
    q.status === 'Failed' && retryCount > 0
      ? nextAttemptTime
        ? plural(retryCount, {
            one: `Retried # time. Next attempt at ${nextAttemptTime}.`,
            other: `Retried # times. Next attempt at ${nextAttemptTime}.`,
          })
        : t`Retried ${retryCount}x`
      : q.status === 'Waiting' && nextAttemptTime
        ? t`Next check at ${nextAttemptTime}`
        : null
  const failure = queueErrorMessage(q, renderLabel)
  const tooltipLabel =
    diskHoldText ?? ([failure, retryInfo].filter(Boolean).join(' - ') || renderLabel(visual.label))
  const isUpgradeOrigin = queueOriginOrUnknown(q.origin) === 'upgrade'
  const rejectionText = q.upgrade ? upgradeRejectionText(renderLabel, q.upgrade) : null
  const statusTip = (failure || retryInfo || diskHoldText) && !rejectionText ? tooltipLabel : undefined
  const transitionText = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
  const upgradeBadge = q.upgrade && (isUpgradeOrigin || q.upgrade.force) && (
    <Badge size="sm" variant="light" color="var(--info)">
      {isUpgradeOrigin ? <Trans>Upgrade</Trans> : <Trans>Replace</Trans>}
    </Badge>
  )

  const eta = etaSeconds != null && etaSeconds > 0 ? queueEtaText(etaSeconds) : undefined

  const review = needsImportReview(q.status) && canManageQueue && (
    <Button
      size={phone ? 'xs' : 'compact-sm'}
      h={phone ? 44 : undefined}
      variant="light"
      color="var(--warn)"
      onClick={() => actions.review(q.id)}
    >
      <Trans>Review</Trans>
    </Button>
  )

  return (
    <Table.Tr data-reflow={queueRowKey(q)}>
      <Table.Td data-stack="lead">
        <QueueSeriesLine item={q} covers={queueCoversText(q)} eta={phone ? undefined : eta} />
      </Table.Td>
      <Table.Td data-priority="low">
        {q.status === 'Resolving' ? (
          <Group gap={6} wrap="nowrap">
            <Loader size="xs" />
            <Text size="sm" c="var(--ink-3)">
              <Trans>Finding source</Trans>
            </Text>
          </Group>
        ) : (
          <Stack gap={2}>
            <Group gap={4} wrap="nowrap">
              <Text size="sm" c="var(--ink-3)">
                {sourceLabel(q.sourceName)}
              </Text>
              {upgradeBadge}
            </Group>
            {transitionText && (
              <Text size="xs" c="var(--ink-3)" lineClamp={1} data-tip={transitionText} tabIndex={0}>
                {transitionText}
              </Text>
            )}
          </Stack>
        )}
      </Table.Td>
      <Table.Td className="queue-progress">
        {q.pagesTotal > 0 && (
          <Group gap="xs" wrap="nowrap">
            <ProgressBar
              kind="working"
              value={q.pagesDone}
              max={q.pagesTotal}
              moving={q.status === 'Downloading'}
              tone={q.status === 'Failed' ? 'danger' : undefined}
              style={{ flex: 1 }}
            />
            <Text size="xs" c="var(--ink-3)" w={52} className="tnum" ta="right">
              {queueProgressText(q)}
            </Text>
          </Group>
        )}
        {phone && eta && (
          <Text size="xs" c="var(--ink-3)">
            {eta}
          </Text>
        )}
      </Table.Td>
      <Table.Td className="queue-status">
        <StatusDot
          tone={rejectionText || held ? 'warn' : statusToken(visual.color)}
          live={isQueueActive(q.status)}
          data-tip={statusTip}
        >
          {rejectionText ??
            (hold === 'paused'
              ? t`Paused`
              : hold === 'disk'
                ? t`Waiting for disk space`
                : renderLabel(visual.label))}
        </StatusDot>
        {/* The source column is hidden on a phone; the badge is the one part of it a phone keeps. */}
        {upgradeBadge && <span className="queue-upgrade-phone">{upgradeBadge}</span>}
        {(q.status === 'Failed' || q.status === 'Waiting') && failure && !rejectionText && (
          <Text size="xs" c="var(--ink-3)" lineClamp={2} maw={320}>
            {failure}
          </Text>
        )}
        {phone && review}
      </Table.Td>
      <Table.Td data-stack="end">
        <Group gap={4} wrap="nowrap" justify="flex-end">
          {canManageQueue && !phone && reorderable && (
            <>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                data-tip={t`Move to top`}
                {...moveButton(`${q.id}:top`, index === 0 || reorderPending, () => actions.moveToTop(index))}
                aria-label={t`Move ${itemName} to the top of the queue`}
              >
                <IconArrowBarToUp size={16} />
              </ActionIcon>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                data-tip={t`Move up`}
                {...moveButton(`${q.id}:up`, index === 0 || reorderPending, () => actions.moveItem(index, -1))}
                aria-label={t`Move ${itemName} up in the queue`}
              >
                <IconArrowUp size={16} />
              </ActionIcon>
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                data-tip={t`Move down`}
                {...moveButton(`${q.id}:down`, isLast || reorderPending, () => actions.moveItem(index, 1))}
                aria-label={t`Move ${itemName} down in the queue`}
              >
                <IconArrowDown size={16} />
              </ActionIcon>
            </>
          )}
          {canManageQueue && !phone && canPause && (
            <ActionIcon
              variant="subtle"
              color="var(--neutral)"
              data-tip={seriesPaused ? t`Resume this series` : t`Pause this series`}
              disabled={pausePending}
              onClick={() => actions.toggleSeriesPause(q.seriesId, seriesPaused)}
              aria-label={
                seriesPaused
                  ? t`Resume downloads for ${seriesTitle}`
                  : t`Pause downloads for ${seriesTitle}`
              }
            >
              {seriesPaused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
            </ActionIcon>
          )}
          {!phone && review}
          {canManageQueue && !phone && q.status === 'Failed' && (
            <ActionIcon
              variant="subtle"
              color="var(--neutral)"
              data-tip={t`Retry`}
              onClick={() => actions.retry(q.id)}
              aria-label={t`Retry ${itemName}`}
            >
              <IconRefresh size={16} />
            </ActionIcon>
          )}
          {canManageQueue && phone && (
            <Menu position="bottom-end" withinPortal sheetTitle={itemName}>
              <Menu.Target>
                <OverflowButton size={44} data-reflow-focus aria-label={t`More actions for ${itemName}`} />
              </Menu.Target>
              <Menu.Dropdown>
                {q.status === 'Failed' && (
                  <Menu.Item leftSection={<IconRefresh size={16} />} onClick={() => actions.retry(q.id)}>
                    {t`Retry`}
                  </Menu.Item>
                )}
                {reorderable && (
                  <>
                    <Menu.Item
                      leftSection={<IconArrowBarToUp size={16} />}
                      disabled={index === 0 || reorderPending}
                      onClick={() => actions.moveToTop(index)}
                    >
                      {t`Move to top`}
                    </Menu.Item>
                    <Menu.Item
                      leftSection={<IconArrowUp size={16} />}
                      disabled={index === 0 || reorderPending}
                      onClick={() => actions.moveItem(index, -1)}
                    >
                      {t`Move up`}
                    </Menu.Item>
                    <Menu.Item
                      leftSection={<IconArrowDown size={16} />}
                      disabled={isLast || reorderPending}
                      onClick={() => actions.moveItem(index, 1)}
                    >
                      {t`Move down`}
                    </Menu.Item>
                  </>
                )}
                {canPause && (
                  <Menu.Item
                    leftSection={seriesPaused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
                    disabled={pausePending}
                    onClick={() => actions.toggleSeriesPause(q.seriesId, seriesPaused)}
                  >
                    {seriesPaused ? t`Resume this series` : t`Pause this series`}
                  </Menu.Item>
                )}
                <Menu.Item color="var(--danger)" leftSection={<IconX size={16} />} onClick={() => actions.remove(q)}>
                  {t`Remove`}
                </Menu.Item>
              </Menu.Dropdown>
            </Menu>
          )}
          {canManageQueue && !phone && (
            <ActionIcon
              variant="subtle"
              color="var(--danger)"
              data-tip={t`Remove`}
              data-reflow-focus
              onClick={() => actions.remove(q)}
              aria-label={t`Remove ${itemName} from the queue`}
            >
              <IconX size={16} />
            </ActionIcon>
          )}
        </Group>
      </Table.Td>
    </Table.Tr>
  )
})

function LoadFailed({ query }: { query: { error: unknown; isRefetching: boolean; refetch: () => unknown } }) {
  const { t } = useLingui()
  return (
    <EmptyState
      compact
      title={t`Couldn't load this section`}
      description={query.error instanceof Error ? query.error.message : String(query.error)}
      actionLabel={query.isRefetching ? t`Retrying…` : t`Retry`}
      onAction={() => void query.refetch()}
    />
  )
}

export default function ActivityPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const queueQuery = useQueue()
  const queue = queueQuery.data
  const queuePause = useQueuePause().data
  const pauseSeries = usePauseSeriesQueue()
  const resumeSeries = useResumeSeriesQueue()
  const retry = useRetryQueueItem()
  const remove = useRemoveQueueItem()
  const restore = useRestoreQueueItem()
  const reorder = useReorderQueue()
  const moveButton = useReorderFocus()
  const clear = useClearQueue()
  const { can } = useAuth()
  const canManageQueue = can('ManageDownloadQueue')
  const isAdmin = can('Admin')
  const revertUpgrade = useRevertUpgrade()
  const revertGroup = useRevertUpgradeGroup()
  const runScan = useRunUpgradeScan()
  const runVolumeSearch = useVolumeSearch()
  const canDownload = can('DownloadChapters')

  // URL-synced like SeriesDetailPage's chapters/files/details tabs, so a link to Activity can point
  // straight at Upgrades and a refresh doesn't bounce back to Queue.
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedTab = searchParams.get('tab')
  const tab: ActivityTab = requestedTab === 'upgrades' || requestedTab === 'upcoming' ? requestedTab : 'queue'
  const changeTab = (value: string | null) => {
    if (!value) return
    const next = new URLSearchParams(searchParams)
    if (value === 'queue') next.delete('tab')
    else next.set('tab', value)
    setSearchParams(next, { replace: true })
  }

  const [historyPage, setHistoryPage] = useState(1)
  const [clearConfirmOpen, setClearConfirmOpen] = useState(false)
  const [reviewing, setReviewing] = useState<number | null>(null)
  const [removingRelease, setRemovingRelease] = useState<number | null>(null)
  // Kept apart from the row's id, so the sentence stays while the dialog closes.
  const [removingCovers, setRemovingCovers] = useState(0)
  const [blockRelease, setBlockRelease] = useState(true)
  const [historyStatus, setHistoryStatus] = useState<QueueHistoryStatusFilter>('all')
  const [historySearch, setHistorySearch] = useState('')
  const [debouncedHistorySearch] = useDebouncedValue(historySearch, 300)
  const [groupHistory, setGroupHistory] = useState(
    () => readStored(HISTORY_GROUP_KEY, HISTORY_GROUP_VALUES, 'on') === 'on',
  )
  const changeGroupHistory = (on: boolean) => {
    setGroupHistory(on)
    setHistoryPage(1)
    writeStored(HISTORY_GROUP_KEY, on ? 'on' : 'off')
  }
  // Only the Queue tab shows the history, so the other tabs neither fetch nor poll it.
  const queueTabActive = tab === 'queue'
  const groupedHistoryQuery = useGroupedQueueHistory(
    historyPage,
    HISTORY_PAGE_SIZE,
    historyStatus,
    debouncedHistorySearch,
    groupHistory && queueTabActive,
  )
  const flatHistoryQuery = useQueueHistory(
    historyPage,
    HISTORY_PAGE_SIZE,
    historyStatus,
    debouncedHistorySearch,
    !groupHistory && queueTabActive,
  )
  const historyQuery = groupHistory ? groupedHistoryQuery : flatHistoryQuery
  const history = useMemo(() => {
    if (groupHistory) {
      const data = groupedHistoryQuery.data
      return data && { entries: data.entries, total: data.total, itemTotal: data.itemTotal }
    }
    const data = flatHistoryQuery.data
    return data && { entries: data.items.map((item) => ({ items: [item] })), total: data.total, itemTotal: data.total }
  }, [groupHistory, groupedHistoryQuery.data, flatHistoryQuery.data])
  const historyPageCount = history ? Math.ceil(history.total / HISTORY_PAGE_SIZE) : 0
  const historyFiltered = historyStatus !== 'all' || debouncedHistorySearch.trim() !== ''
  const [expandedRuns, setExpandedRuns] = useState<Set<number>>(new Set())
  const toggleRun = (key: number) =>
    setExpandedRuns((prev) => {
      const next = new Set(prev)
      if (!next.delete(key)) next.add(key)
      return next
    })

  const [upgradesPage, setUpgradesPage] = useState(1)
  const upgradesTabActive = tab === 'upgrades'
  // Gated on the tab being open: an instance-wide cutoff evaluation is real work, and Queue is the
  // tab most people leave open, so it shouldn't keep re-running one in the background.
  const upgradesSummaryQuery = useUpgradesSummary(upgradesTabActive)
  const upgradesSummary = upgradesSummaryQuery.data
  const { data: upgradeSettings } = useUpgradeSettings(isAdmin)
  const cutoffUnmetQuery = useCutoffUnmet(upgradesPage, UPGRADES_PAGE_SIZE, undefined, upgradesTabActive)
  const cutoffUnmet = cutoffUnmetQuery.data
  const upgradesPageCount = cutoffUnmet ? Math.ceil(cutoffUnmet.total / UPGRADES_PAGE_SIZE) : 0

  const [upgradeHistoryPage, setUpgradeHistoryPage] = useState(1)
  const upgradeHistoryQuery = useUpgradeHistory(
    upgradeHistoryPage,
    UPGRADE_HISTORY_PAGE_SIZE,
    undefined,
    upgradesTabActive,
  )
  const upgradeHistory = upgradeHistoryQuery.data
  const upgradeHistoryPageCount = upgradeHistory ? Math.ceil(upgradeHistory.total / UPGRADE_HISTORY_PAGE_SIZE) : 0
  const historyEntries = useMemo(() => groupUpgradeHistory(upgradeHistory?.rows ?? []), [upgradeHistory])
  const [expandedGroups, setExpandedGroups] = useState<Set<string>>(new Set())
  const toggleGroup = (groupId: string) =>
    setExpandedGroups((prev) => {
      const next = new Set(prev)
      if (!next.delete(groupId)) next.add(groupId)
      return next
    })
  // The proposals list is small, unlike the cutoff evaluation behind the summary, so the tab badge
  // can be live while Queue is showing.
  const { data: proposals } = useTorrentProposals(undefined, canDownload)
  // One fact gets one state: with nothing upgraded and nothing waiting, the two empty sections
  // collapse into the line that says why.
  const nothingUpgraded = upgradeHistory?.total === 0 && (proposals?.length ?? 0) === 0
  const upgradesUnset =
    nothingUpgraded &&
    upgradesSummary?.profilesConfigured === false &&
    !upgradesSummary.lastScanDate &&
    upgradesSummary.trashFiles === 0
  const upgradesQuiet = nothingUpgraded && upgradesSummary?.profilesConfigured === true && cutoffUnmet?.total === 0
  const pendingProposals = proposals?.length ?? 0

  const runUpgradeScan = () =>
    runScan.mutate(undefined, {
      onSuccess: () => {
        notifications.show({
          message: now`Scan started`,
          color: 'var(--ok)',
        })
      },
      onError: (error) => {
        notifications.show({
          message:
            error instanceof ApiError && error.status === 409
              ? now`A scan is already running`
              : now`Couldn't start the scan`,
          color: 'var(--danger)',
        })
      },
    })

  const onRevertError = (error: unknown) => {
    const code = error instanceof ApiError ? error.code : null
    const message =
      code === 'error.upgrades.alreadyReverted'
        ? now`This upgrade was already reverted`
        : code === 'error.upgrades.trashGone'
          ? now`The trashed copy of this file is gone`
          : code === 'error.upgrades.notLatest'
            ? now`A newer upgrade has replaced this file since`
            : code === 'error.upgrades.revertMoveFailed'
              ? now`A file could not be moved back, nothing was changed`
              : now`Could not revert this upgrade`
    notifications.show({ message, color: 'var(--danger)' })
  }

  const revertUpgradeRow = (historyId: number) => revertUpgrade.mutate(historyId, { onError: onRevertError })
  const revertGroupRow = (groupId: string) => revertGroup.mutate(groupId, { onError: onRevertError })
  // One row spins while its own revert is in flight; every other revert button waits for it.
  const revertBusy = revertUpgrade.isPending || revertGroup.isPending
  const revertingRow = revertUpgrade.isPending ? revertUpgrade.variables : -1
  const revertingGroup = revertGroup.isPending ? revertGroup.variables : ''

  const historyItemRow = (q: QueueItemDto, nested = false) => {
    const visual = queueStatusVisual(q.status)
    const isUpgradeOrigin = queueOriginOrUnknown(q.origin) === 'upgrade'
    const rejectionText = q.upgrade ? upgradeRejectionText(renderLabel, q.upgrade) : null
    const transitionText = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
    const showRevert =
      q.upgrade?.outcome === 'applied' &&
      (q.upgrade.historyId != null || q.upgrade.historyGroupId != null)
    return (
      <Table.Tr key={q.id}>
        {nested ? (
          <Table.Td className="series-line-indent">
            <Text size="xs" c="var(--ink-3)">
              {queueItemLabel(q)}
            </Text>
          </Table.Td>
        ) : (
          <Table.Td>
            <QueueSeriesLine item={q} />
          </Table.Td>
        )}
        <Table.Td data-priority="low">
          <Stack gap={2}>
            <Group gap={4} wrap="nowrap">
              <Text size="sm" c="var(--ink-3)">
                {sourceLabel(q.sourceName)}
              </Text>
              {q.upgrade && (isUpgradeOrigin || q.upgrade.force) && (
                <Badge size="sm" variant="light" color="var(--info)">
                  {isUpgradeOrigin ? <Trans>Upgrade</Trans> : <Trans>Replace</Trans>}
                </Badge>
              )}
            </Group>
            {transitionText && (
              <Text size="xs" c="var(--ink-3)">
                {transitionText}
              </Text>
            )}
          </Stack>
        </Table.Td>
        <Table.Td>
          <StatusDot tone={rejectionText ? 'warn' : statusToken(visual.color)}>
            {rejectionText ?? renderLabel(visual.label)}
          </StatusDot>
        </Table.Td>
        <Table.Td data-priority="low">
          <Text size="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
            {q.completedAt ? <TimeAgo value={q.completedAt} /> : '-'}
          </Text>
        </Table.Td>
        <Table.Td>
          {showRevert &&
            (q.upgrade!.reverted ? (
              <Text size="xs" c="var(--ink-3)">
                <Trans>Reverted</Trans>
              </Text>
            ) : !q.upgrade!.trashAvailable ? (
              <Text size="xs" c="var(--ink-3)">
                <Trans>Old copy gone</Trans>
              </Text>
            ) : (
              <Tooltip label={t`Revert this upgrade`}>
                <ActionIcon
                  variant="subtle"
                  color="var(--neutral)"
                  disabled={
                    revertBusy &&
                    !(q.upgrade!.historyGroupId
                      ? revertingGroup === q.upgrade!.historyGroupId
                      : revertingRow === q.upgrade!.historyId)
                  }
                  loading={
                    q.upgrade!.historyGroupId
                      ? revertingGroup === q.upgrade!.historyGroupId
                      : revertingRow === q.upgrade!.historyId
                  }
                  onClick={() =>
                    q.upgrade!.historyGroupId
                      ? revertGroupRow(q.upgrade!.historyGroupId)
                      : revertUpgradeRow(q.upgrade!.historyId!)
                  }
                  aria-label={t`Revert this upgrade`}
                >
                  <IconArrowBackUp size={16} />
                </ActionIcon>
              </Tooltip>
            ))}
        </Table.Td>
      </Table.Tr>
    )
  }

  const runUpgradeVolumeSearch = () =>
    runVolumeSearch.mutate(undefined, {
      onSuccess: (result) => {
        notifications.show({
          message: isVolumeSearchStarted(result) ? now`Volume search started` : volumeSearchResultText(renderLabel, result),
          color: 'var(--ok)',
        })
      },
      onError: (error) => {
        notifications.show({
          message:
            error instanceof ApiError && error.status === 409
              ? now`A scan is already running`
              : now`Couldn't start the volume search`,
          color: 'var(--danger)',
        })
      },
    })

  // The list can shrink out from under the current page (a profile edit, a file getting upgraded
  // elsewhere), which would otherwise strand the view on a page past the end showing an empty table
  // with no pager to get back.
  useEffect(() => {
    if (upgradesPageCount > 0 && upgradesPage > upgradesPageCount) setUpgradesPage(upgradesPageCount)
  }, [upgradesPageCount, upgradesPage])

  useEffect(() => {
    if (historyPageCount > 0 && historyPage > historyPageCount) setHistoryPage(historyPageCount)
  }, [historyPageCount, historyPage])

  useEffect(() => {
    if (upgradeHistoryPageCount > 0 && upgradeHistoryPage > upgradeHistoryPageCount) {
      setUpgradeHistoryPage(upgradeHistoryPageCount)
    }
  }, [upgradeHistoryPageCount, upgradeHistoryPage])

  const queueItems = useMemo(() => queue?.items ?? [], [queue])
  const truncated = queue ? queue.total > queueItems.length : false
  const shownQueueCount = queueItems.length
  const totalQueueCount = queue?.total ?? 0

  // Rows also move for what the queue does by itself. Keyed on their order alone, so the page progress
  // that arrives many times a second never measures or moves anything.
  const queueTbodyRef = useRef<HTMLTableSectionElement>(null)
  const queueOrder = useMemo(() => queueItems.map((q) => q.id).join(','), [queueItems])
  const showQueueRows = useLastExit(queueItems.length, true)

  const moveItem = (index: number, direction: -1 | 1) => {
    const target = index + direction
    if (target < 0 || target >= queueItems.length) {
      return
    }
    const ids = queueItems.map((q) => q.id)
    ;[ids[index], ids[target]] = [ids[target], ids[index]]
    const position = target + 1
    const total = ids.length
    reorder.mutate(
      { orderedIds: ids, movedId: queueItems[index].id },
      { onSuccess: () => announce(t`Moved to position ${position} of ${total}`) },
    )
  }

  const moveToTop = (index: number) => {
    if (index === 0) {
      return
    }
    const ids = queueItems.map((q) => q.id)
    const [id] = ids.splice(index, 1)
    ids.unshift(id)
    reorder.mutate({ orderedIds: ids, movedId: id }, { onSuccess: () => announce(t`Moved to the top of the queue`) })
  }

  // Only while the queue tab shows rows, since it polls.
  const eta = useQueueEta(tab === 'queue' && queueItems.length > 0).data
  const seriesEta = useMemo(() => new Map((eta?.series ?? []).map((s) => [s.seriesId, s])), [eta])
  // The time left for a series sits on its first row only, so a long run of one series says it once.
  const firstRowOfSeries = useMemo(() => {
    const seen = new Set<number>()
    const first = new Set<number>()
    for (const q of queueItems) {
      if (seen.has(q.seriesId)) continue
      seen.add(q.seriesId)
      first.add(q.id)
    }
    return first
  }, [queueItems])
  const toggleSeriesPause = (seriesId: number, paused: boolean) => {
    const onError = () =>
      notifications.show({
        message: paused ? now`Couldn't resume the downloads` : now`Couldn't pause the downloads`,
        color: 'var(--danger)',
      })
    if (paused) resumeSeries.mutate(seriesId, { onError })
    else pauseSeries.mutate({ seriesId }, { onError })
  }

  const queueActionsRef = useRef<QueueRowActions>({
    moveToTop,
    moveItem,
    toggleSeriesPause,
    review: setReviewing,
    retry: (id) => retry.mutate(id),
    remove: () => {},
  })
  queueActionsRef.current = {
    moveToTop,
    moveItem,
    toggleSeriesPause,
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
  const queueRowActions = useMemo<QueueRowActions>(
    () => ({
      moveToTop: (index) => queueActionsRef.current.moveToTop(index),
      moveItem: (index, direction) => queueActionsRef.current.moveItem(index, direction),
      toggleSeriesPause: (seriesId, paused) => queueActionsRef.current.toggleSeriesPause(seriesId, paused),
      review: (id) => queueActionsRef.current.review(id),
      retry: (id) => queueActionsRef.current.retry(id),
      remove: (item) => queueActionsRef.current.remove(item),
    }),
    [],
  )

  // The list is one page; the summary counts the whole queue, the same numbers the sidebar badge shows.
  // The two poll apart, so the strip never says fewer than the rows below it.
  const { data: summary } = useQueueSummary()
  const stats = useMemo(() => {
    const listedReview = queueItems.filter((q) => needsImportReview(q.status)).length
    const listedFailed = queueItems.filter((q) => q.status === 'Failed').length
    const listedDownloading = queueItems.filter((q) => isQueueActive(q.status) && q.status !== 'Queued').length
    const listedQueued = queueItems.filter((q) => q.status === 'Queued').length
    return {
      downloading: Math.max(queueDownloading(summary), listedDownloading),
      queued: Math.max(summary?.queued ?? 0, listedQueued),
      review: Math.max(summary?.awaitingImport ?? 0, listedReview),
      failed: Math.max(summary?.failed ?? 0, listedFailed),
    }
  }, [queueItems, summary])
  const queueLoading = !queue && !queueQuery.isError
  const queueCounts = stats.downloading + stats.queued + stats.review + stats.failed > 0
  // While the queue loads, the strip's place is held if this browser last saw one.
  const [stripLastTime] = useState(readStripShown)
  const stripShown = queue ? queueCounts : queueLoading && stripLastTime
  useEffect(() => {
    if (queue) writeStripShown(queueCounts)
  }, [queue, queueCounts])
  // What "Clear queue" takes, from the summary alone: the server clears failed and parked rows along with
  // the waiting ones, and lets a release that is being imported finish.
  const importingReleases = summary?.importingReleases ?? 0
  const clearing = summary && {
    waiting: (summary.queued ?? 0) + (summary.waiting ?? 0) + summary.failed + summary.awaitingImport,
    running: Math.max(0, queueDownloading(summary) - importingReleases),
  }
  const clearable = clearing ? clearing.waiting + clearing.running : (queue?.total ?? 0)
  // What stands in Needs you, so the page doesn't say it a second time.
  const [needsYou, setNeedsYou] = useState<NeedsYouEntry[]>([])
  const needsYouRef = useRef<HTMLDivElement>(null)
  const queueRef = useRef<HTMLDivElement>(null)
  const failuresGrouped = needsYou.some((entry) => entry.kind === 'download-failed' && !entry.retryAt)
  const showFailed = () => {
    const target = (failuresGrouped ? needsYouRef : queueRef).current
    if (target) goToOnPage(target)
  }
  // `/activity#queue` leads to the rows below everything else, once per press and once they are there.
  const location = useLocation()
  const arrivedBy = useRef(location.key)
  const shownFor = useRef<string | null>(null)
  const queueReady = queue !== undefined
  useEffect(() => {
    if (location.hash !== '#queue' || tab !== 'queue' || !queueReady || shownFor.current === location.key) return
    const target = queueRef.current
    if (!target?.parentElement) return
    if (location.key !== arrivedBy.current) {
      shownFor.current = location.key
      goToOnPage(target)
      return
    }
    // The page is still filling: what opens above would push the rows away, so it goes there again until someone acts.
    const observer = new ResizeObserver(() => goToOnPage(target, 'instant'))
    observer.observe(target.parentElement)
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
  const tabSwitched = useTabSwitched(tab)
  const tabRow = useRef<HTMLDivElement>(null)
  const phone = usePhoneWidth()

  return (
    <SurfaceFrame pageStyle="operational" data-page-bar="wide">
      <PageBar
        title={t`Activity`}
        tabs={[
          { value: 'queue', label: t`Queue` },
          { value: 'upgrades', label: t`Upgrades`, count: pendingProposals > 0 ? pendingProposals : undefined },
          { value: 'upcoming', label: t`Upcoming` },
        ]}
        value={tab}
        onChange={changeTab}
        watch={tabRow}
        meta={<QueuePauseState />}
        actions={
          <>
            <PageBarSearch />
            {canManageQueue && <QueuePauseButton size="xs" />}
          </>
        }
      />
      <PageHeader
        compact
        title={t`Activity`}
        actions={
          canManageQueue ? (
            <Group gap="xs" wrap="nowrap">
              <QueuePauseButton iconOnly={phone} />
              <QueueActions onClearQueue={clearable > 0 ? () => setClearConfirmOpen(true) : undefined} />
            </Group>
          ) : undefined
        }
      />

      <Tabs
        value={tab}
        variant="unstyled"
        className="tab-stage"
        data-tab-switched={tabSwitched || undefined}
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        onChange={changeTab}
        keepMounted={false}
      >
        <Tabs.List ref={tabRow}>
          <Tabs.Tab value="queue"><Trans>Queue</Trans></Tabs.Tab>
          <Tabs.Tab value="upgrades">
            <Trans>Upgrades</Trans>
            {pendingProposals > 0 && <span className="series-tab-count tnum">{pendingProposals}</span>}
          </Tabs.Tab>
          <Tabs.Tab value="upcoming"><Trans>Upcoming</Trans></Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="upcoming">
          <UpcomingView />
        </Tabs.Panel>

        <Tabs.Panel value="queue">
          <div ref={needsYouRef} className="activity-target">
            <NeedsYouGroup area="activity" onEntries={setNeedsYou} />
          </div>
          <QueuePauseBanner canManage={canManageQueue} disk={!needsYou.some((entry) => entry.kind === 'disk-full')} />
          <FigureStripReveal shown={stripShown}>
            <SkeletonSwap
              loading={!queue}
              skeleton={
                <FigureStrip
                  loading
                  figures={[t`Downloading`, t`Queued`, t`Needs review`, t`Failed`].map((label) => ({ label, value: 0 }))}
                />
              }
            >
              <FigureStrip
                figures={[
                  { label: t`Downloading`, value: stats.downloading, tone: 'info' },
                  { label: t`Queued`, value: stats.queued },
                  { label: t`Needs review`, value: stats.review, tone: 'warn' },
                  { label: t`Failed`, value: stats.failed, tone: 'danger', action: t`Show`, onPress: showFailed },
                  ...(eta?.queueSeconds
                    ? [
                        {
                          label: t`Time left`,
                          value: queueEtaSpan(eta.queueSeconds),
                          tip: t`A rough guess from how fast each source has been downloading lately. Paused and held downloads are left out.`,
                        },
                      ]
                    : []),
                ]}
              />
            </SkeletonSwap>
          </FigureStripReveal>

          {/* Two rows stand as tall as the empty state, so an idle queue does not pull History up. */}
          <div ref={queueRef} className="activity-target">
          <SkeletonSwap loading={queueLoading} skeleton={<TableSkeleton columns={5} rows={2} />}>
          {!queue ? (
            <LoadFailed query={queueQuery} />
          ) : !showQueueRows ? (
            <EmptyState
              compact
              framed
              mood="asleep"
              title={t`Nothing in the queue`}
              actionLabel={t`Open library`}
              actionTo="/library"
            />
          ) : (
            <Panel p={0} className="table-panel">
              <Table.ScrollContainer minWidth={720} scrollAreaProps={{ scrollbars: 'x' }}>
                <Table className="panel-table activity-queue-table table-stack" verticalSpacing="sm">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>
                        <Trans>Series</Trans>
                      </Table.Th>
                      <Table.Th data-priority="low">
                        <Trans>Source</Trans>
                      </Table.Th>
                      <Table.Th>
                        <Trans>Progress</Trans>
                      </Table.Th>
                      <Table.Th>
                        <Trans>Status</Trans>
                      </Table.Th>
                      <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody ref={queueTbodyRef}>
                    <Reflow within={queueTbodyRef} kind="row" order={queueOrder}>
                      {queueItems.map((q, index) => {
                        const hold =
                          q.status === 'Queued' || q.status === 'RateLimited' ? queueHold(queuePause, q) : null
                        const diskHold =
                          hold === 'disk' ? queuePause?.diskHolds?.find((h) => h.rootFolderId === q.rootFolderId) : undefined
                        const diskHoldText = diskHold ? diskHoldLine(diskHold.path, formatBytes(diskHold.freeBytes)) : null
                        const etaSeconds = firstRowOfSeries.has(q.id) ? (seriesEta.get(q.seriesId)?.seconds ?? null) : null
                        return (
                          <QueueRow
                            key={q.id}
                            item={q}
                            index={index}
                            isLast={index === queueItems.length - 1}
                            hold={hold}
                            diskHoldText={diskHoldText}
                            seriesPaused={isSeriesPaused(queuePause, q.seriesId)}
                            etaSeconds={etaSeconds}
                            canManageQueue={canManageQueue}
                            reorderPending={reorder.isPending}
                            pausePending={pauseSeries.isPending || resumeSeries.isPending}
                            phone={phone}
                            moveButton={moveButton}
                            actions={queueRowActions}
                          />
                        )
                      })}
                    </Reflow>
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            </Panel>
          )}
          </SkeletonSwap>
          </div>

          {truncated && (
            <Text size="xs" c="var(--ink-3)" mt="xs">
              <Trans>
                Showing {shownQueueCount} of {totalQueueCount} queued items. The rest are still queued
                and will download, they're just not listed here.
              </Trans>
            </Text>
          )}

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

          <ConfirmDialog
            opened={clearConfirmOpen}
            onClose={() => setClearConfirmOpen(false)}
            title={
              <Plural
                value={clearable}
                one="Clear # queued download?"
                other="Clear # queued downloads?"
              />
            }
            items={[
              ...(clearing?.waiting === 0
                ? []
                : [
                    {
                      effect: 'goes' as const,
                      label: clearing ? (
                        <Plural value={clearing.waiting} one="# waiting download" other="# waiting downloads" />
                      ) : (
                        <Trans>Waiting downloads</Trans>
                      ),
                      note:
                        summary && summary.failed + summary.awaitingImport > 0 ? (
                          <Trans>Failed ones and releases waiting for review go too.</Trans>
                        ) : undefined,
                    },
                  ]),
              ...(clearing?.running === 0
                ? []
                : [
                    {
                      effect: 'goes' as const,
                      label: clearing ? (
                        <Plural value={clearing.running} one="# download in progress" other="# downloads in progress" />
                      ) : (
                        <Trans>Downloads in progress</Trans>
                      ),
                      note: clearing?.running === 1 ? <Trans>It is cancelled.</Trans> : <Trans>They are cancelled.</Trans>,
                    },
                  ]),
              { effect: 'stays', label: <Trans>Everything already downloaded</Trans> },
              ...(importingReleases > 0
                ? [{ effect: 'stays' as const, label: <Trans>A release being imported finishes</Trans> }]
                : []),
            ]}
            confirmLabel={<Trans>Clear queue</Trans>}
            loading={clear.isPending}
            onConfirm={() => {
              clear.mutate(undefined, { onSuccess: () => setClearConfirmOpen(false) })
            }}
          />

          <Stack gap="sm" mt="xl">
            <SectionHeader icon={IconHistory} title={t`History`} />

            <SkeletonSwap
              loading={!history && !historyQuery.isError}
              skeleton={
                <Stack gap="sm">
                  <Skeleton h={36} w="min(26rem, 80%)" radius="sm" aria-hidden />
                  <TableSkeleton columns={5} />
                </Stack>
              }
            >
            <Stack gap="sm">
            {history && (history.total > 0 || historyFiltered) && (
              <ListToolbar
                label={t`Search and filter the history`}
                search={{
                  value: historySearch,
                  onChange: (value) => {
                    setHistorySearch(value)
                    setHistoryPage(1)
                  },
                  onClear: () => {
                    setHistorySearch('')
                    setHistoryPage(1)
                  },
                  placeholder: t`Search series`,
                  pending: historySearch !== debouncedHistorySearch || (debouncedHistorySearch !== '' && historyQuery.isPlaceholderData),
                }}
                filterCount={historyStatus === 'all' ? 0 : 1}
                filters={
                  <>
                    <FilterMenuButton
                      icon={IconListCheck}
                      label={t`Status`}
                      anyLabel={t`All`}
                      value={historyStatus === 'all' ? null : historyStatus}
                      onChange={(value) => {
                        setHistoryStatus((value ?? 'all') as QueueHistoryStatusFilter)
                        setHistoryPage(1)
                      }}
                      options={HISTORY_FILTERS.filter((filter) => filter.value !== 'all').map((filter) => ({
                        value: filter.value,
                        label: renderLabel(filter.label),
                      }))}
                    />
                    <FilterToggleButton icon={IconStack} label={t`Grouped`} pressed={groupHistory} onChange={changeGroupHistory} />
                  </>
                }
                count={
                  groupHistory ? (
                    <Plural value={history.total} one="# run" other="# runs" />
                  ) : (
                    <Plural value={history.itemTotal} one="# chapter" other="# chapters" />
                  )
                }
                shown={groupHistory ? history.total : history.itemTotal}
              />
            )}

            {!history ? (
              <LoadFailed query={historyQuery} />
            ) : history.entries.length === 0 ? (
              historyFiltered ? (
                <EmptyState
                  compact
                  framed
                  title={t`Nothing matches these filters`}
                  actionLabel={t`Clear filters`}
                  onAction={() => {
                    setHistoryStatus('all')
                    setHistorySearch('')
                    setHistoryPage(1)
                  }}
                />
              ) : (
                <EmptyState
                  compact
                  framed
                  mood="asleep"
                  title={t`No history yet`}
                />
              )
            ) : (
              <>
                <Panel p={0} className="table-panel">
                  <Table.ScrollContainer minWidth={640}>
                    <Table className="panel-table activity-history-table" verticalSpacing="sm">
                      <Table.Thead>
                        <Table.Tr>
                          <Table.Th>
                            <Trans>Series</Trans>
                          </Table.Th>
                          <Table.Th data-priority="low">
                            <Trans>Source</Trans>
                          </Table.Th>
                          <Table.Th>
                            <Trans>Status</Trans>
                          </Table.Th>
                          <Table.Th data-priority="low">
                            <Trans>Completed</Trans>
                          </Table.Th>
                          <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                        </Table.Tr>
                      </Table.Thead>
                      <Table.Tbody>
                        {history.entries.map((entry) => {
                          if (entry.items.length === 1) return historyItemRow(entry.items[0])
                          const runKey = entry.items[entry.items.length - 1].id
                          const expanded = expandedRuns.has(runKey)
                          const first = entry.items[0]
                          const runTitle = first.seriesTitle
                          const count = entry.items.length
                          const sources = sourceCounts(entry.items)
                          const [mainSource] = sources[0]
                          const others = sources.slice(1).map(([source, n]) => {
                            const name = sourceLabel(source)
                            return plural(n, { one: `# from ${name}`, other: `# from ${name}` })
                          })
                          const status = historyRunStatus(entry.items)
                          return (
                            <Fragment key={`run-${runKey}`}>
                              <Table.Tr
                                className="history-run-head"
                                onClick={(event) => {
                                  if ((event.target as HTMLElement).closest('a, button, input')) return
                                  toggleRun(runKey)
                                }}
                              >
                                <Table.Td>
                                  <SeriesLine
                                    seriesId={first.seriesId}
                                    title={first.seriesTitle}
                                    coverUrl={first.seriesCoverUrl}
                                    meta={[historyRunRange(entry.items)]}
                                    pills={
                                      <Badge size="sm" variant="light" color="var(--neutral)">
                                        {plural(count, { one: '# chapter', other: '# chapters' })}
                                      </Badge>
                                    }
                                  />
                                </Table.Td>
                                <Table.Td data-priority="low">
                                  <Stack gap={2}>
                                    <Group gap={4} wrap="nowrap">
                                      <Text size="sm" c="var(--ink-3)">
                                        {sourceLabel(mainSource)}
                                      </Text>
                                      {first.upgrade && (
                                        <Badge size="sm" variant="light" color="var(--info)">
                                          <Trans>Upgrade</Trans>
                                        </Badge>
                                      )}
                                    </Group>
                                    {others.length > 0 && (
                                      <Text size="xs" c="var(--ink-3)">
                                        {others.join(', ')}
                                      </Text>
                                    )}
                                  </Stack>
                                </Table.Td>
                                <Table.Td>
                                  <StatusDot tone={status.tone}>{status.text}</StatusDot>
                                </Table.Td>
                                <Table.Td data-priority="low">
                                  <Text size="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
                                    {first.completedAt ? <TimeAgo value={first.completedAt} /> : '-'}
                                  </Text>
                                </Table.Td>
                                <Table.Td>
                                  <ActionIcon
                                    variant="subtle"
                                    color="var(--neutral)"
                                    onClick={() => toggleRun(runKey)}
                                    aria-label={t`Chapters of ${runTitle}`}
                                    aria-expanded={expanded}
                                  >
                                    {expanded ? <IconChevronDown size={16} /> : <IconChevronRight size={16} />}
                                  </ActionIcon>
                                </Table.Td>
                              </Table.Tr>
                              {expanded &&
                                (first.upgrade ? (
                                  entry.items.map((q) => historyItemRow(q, true))
                                ) : (
                                  <Table.Tr className="history-run-detail">
                                    <Table.Td colSpan={5} className="series-line-indent">
                                      <HistoryRunChips items={entry.items} mainSource={mainSource} />
                                    </Table.Td>
                                  </Table.Tr>
                                ))}
                            </Fragment>
                          )
                        })}
                      </Table.Tbody>
                    </Table>
                  </Table.ScrollContainer>
                </Panel>

                {historyPageCount > 1 && (
                  <Group justify="center">
                    <Pagination total={historyPageCount} value={historyPage} onChange={setHistoryPage} />
                  </Group>
                )}
              </>
            )}
            </Stack>
            </SkeletonSwap>
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="upgrades">
          <SkeletonSwap
            loading={upgradesSummary ? upgradeHistoryQuery.isPending : !upgradesSummaryQuery.isError}
            skeleton={<TableSkeleton columns={4} rows={4} />}
          >
          {!upgradesSummary ? (
            <LoadFailed query={upgradesSummaryQuery} />
          ) : upgradesUnset ? (
            <EmptyState
              compact
              framed
              mood="asking"
              title={t`Upgrades are not set up yet`}
              description={t`Give a series a quality profile and Maki replaces files that fall short of it.`}
              actionLabel={isAdmin ? t`Set up quality profiles` : undefined}
              actionTo={isAdmin ? '/settings?tab=downloads&s=profiles' : undefined}
            />
          ) : (
            <Stack gap="xl">
              <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
                <Text component="div" size="sm" c="var(--ink-3)">
                  {(() => {
                    // The daily job is the only thing that writes `lastScanDate`; a per-series scan
                    // from this same button doesn't touch it, so the label says which one this is.
                    const lastScanText = upgradesSummary.lastScanDate
                      ? formatCalendarDate(upgradesSummary.lastScanDate)
                      : t`never`
                    const trashSize = formatBytes(upgradesSummary.trashBytes)
                    const trashFilesText = plural(upgradesSummary.trashFiles, { one: '# file', other: '# files' })
                    const retentionDays = upgradeSettings?.trashRetentionDays
                    const lastVolumeSearchText = upgradesSummary.lastVolumeSearchDate
                      ? formatCalendarDate(upgradesSummary.lastVolumeSearchDate)
                      : t`never`
                    return (
                      <MetaList
                        items={[
                          <Trans key="scan">Last library scan: {lastScanText}</Trans>,
                          <Trans key="volume">Last volume search: {lastVolumeSearchText}</Trans>,
                          <span key="trash">
                            <Trans>Trash: {trashSize} across {trashFilesText}</Trans>
                            {retentionDays != null && (
                              <>
                                {', '}
                                <Plural value={retentionDays} one="kept # day" other="kept # days" />
                              </>
                            )}
                          </span>,
                        ]}
                      />
                    )
                  })()}
                </Text>
                {isAdmin && (
                  <Group gap="xs">
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconSearch size={16} />}
                      loading={runVolumeSearch.isPending}
                      disabled={upgradesSummary.scanRunning}
                      onClick={runUpgradeVolumeSearch}
                    >
                      <Trans>Search volumes now</Trans>
                    </Button>
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconRefresh size={16} />}
                      loading={runScan.isPending}
                      disabled={upgradesSummary.scanRunning}
                      onClick={runUpgradeScan}
                    >
                      {upgradesSummary.scanRunning ? <Trans>Scan running…</Trans> : <Trans>Scan now</Trans>}
                    </Button>
                  </Group>
                )}
              </Group>

              {proposals && proposals.length > 0 && (
                <Stack gap="sm">
                  <SectionHeader icon={IconPackage} title={t`Volume releases waiting for you`} count={proposals.length} />
                  {proposals.map((proposal) => (
                    <TorrentProposalCard key={proposal.id} proposal={proposal} />
                  ))}
                </Stack>
              )}

              {upgradesQuiet && (
                <EmptyState
                  compact
                  framed
                  mood="pleased"
                  title={t`Every file meets its cutoff`}
                />
              )}

              {!upgradesQuiet && (
              <Stack gap="sm">
                <SectionHeader icon={IconCircleArrowUp} title={t`Recent upgrades`} count={upgradeHistory?.total} />
                {!upgradeHistory ? (
                  upgradeHistoryQuery.isError ? (
                    <LoadFailed query={upgradeHistoryQuery} />
                  ) : (
                    <TableSkeleton columns={4} />
                  )
                ) : upgradeHistory.rows.length === 0 ? (
                  <EmptyState
                    compact
                    framed
                    mood="asleep"
                    title={t`No upgrades yet`}
                  />
                ) : (
                  <>
                    <Panel p={0} className="table-panel">
                      <Table.ScrollContainer minWidth={780}>
                        <Table className="panel-table activity-upgrade-history-table" verticalSpacing="sm">
                          <Table.Thead>
                            <Table.Tr>
                              <Table.Th><Trans>Series</Trans></Table.Th>
                              <Table.Th><Trans>Change</Trans></Table.Th>
                              <Table.Th data-priority="low"><Trans>When</Trans></Table.Th>
                              <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                            </Table.Tr>
                          </Table.Thead>
                          <Table.Tbody>
                            {historyEntries.map((entry) => {
                              const [first] = entry.rows
                              const { groupId } = entry
                              if (!groupId) {
                                return (
                                  <Table.Tr key={entry.key}>
                                    <Table.Td>
                                      <SeriesLine
                                        seriesId={first.seriesId}
                                        title={first.seriesTitle}
                                        coverUrl={first.seriesCoverUrl}
                                        meta={[chapterRowLabel(first)]}
                                        metaLines={2}
                                      />
                                    </Table.Td>
                                    <Table.Td>
                                      <Text size="sm" c="var(--ink-3)">
                                        {snapshotTransitionText(renderLabel, sourceLabel, first.before, first.after)}
                                      </Text>
                                    </Table.Td>
                                    <Table.Td data-priority="low">
                                      <Text size="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
                                        <TimeAgo value={first.createdAt} />
                                      </Text>
                                    </Table.Td>
                                    <Table.Td>
                                      {first.revertedAt ? (
                                        <Text size="xs" c="var(--ink-3)">
                                          <Trans>Reverted</Trans>
                                        </Text>
                                      ) : !first.trashAvailable ? (
                                        <Text size="xs" c="var(--ink-3)">
                                          <Trans>Old copy gone</Trans>
                                        </Text>
                                      ) : (
                                        <Tooltip label={t`Revert this upgrade`}>
                                          <ActionIcon
                                            variant="subtle"
                                            color="var(--neutral)"
                                            disabled={revertBusy && revertingRow !== first.id}
                                            loading={revertingRow === first.id}
                                            onClick={() => revertUpgradeRow(first.id)}
                                            aria-label={t`Revert this upgrade`}
                                          >
                                            <IconArrowBackUp size={16} />
                                          </ActionIcon>
                                        </Tooltip>
                                      )}
                                    </Table.Td>
                                  </Table.Tr>
                                )
                              }
                              const expanded = expandedGroups.has(groupId)
                              const fileCount = Math.max(first.groupSize, entry.rows.length)
                              const filesText = plural(fileCount, { one: '# file', other: '# files' })
                              const { fileName } = first
                              const reverted = entry.rows.every((r) => r.revertedAt)
                              const revertable = entry.rows.every((r) => r.trashAvailable)
                              return (
                                <Fragment key={entry.key}>
                                  <Table.Tr>
                                    <Table.Td>
                                      <SeriesLine
                                        seriesId={first.seriesId}
                                        title={first.seriesTitle}
                                        coverUrl={first.seriesCoverUrl}
                                        meta={[<Trans key="replaced">{fileName} replaced {filesText}</Trans>]}
                                        metaLines={2}
                                        end={
                                          <ActionIcon
                                            variant="subtle"
                                            color="var(--neutral)"
                                            size="sm"
                                            onClick={() => toggleGroup(groupId)}
                                            aria-label={expanded ? t`Hide replaced files` : t`Show replaced files`}
                                            aria-expanded={expanded}
                                          >
                                            {expanded ? <IconChevronDown size={16} /> : <IconChevronRight size={16} />}
                                          </ActionIcon>
                                        }
                                      />
                                    </Table.Td>
                                    <Table.Td>
                                      <Text size="sm" c="var(--ink-3)">
                                        {snapshotLabel(renderLabel, sourceLabel, first.after)}
                                      </Text>
                                    </Table.Td>
                                    <Table.Td data-priority="low">
                                      <Text size="xs" c="var(--ink-3)" style={{ whiteSpace: 'nowrap' }}>
                                        <TimeAgo value={first.createdAt} />
                                      </Text>
                                    </Table.Td>
                                    <Table.Td>
                                      {reverted ? (
                                        <Text size="xs" c="var(--ink-3)">
                                          <Trans>Reverted</Trans>
                                        </Text>
                                      ) : !revertable ? (
                                        <Text size="xs" c="var(--ink-3)">
                                          <Trans>Old copy gone</Trans>
                                        </Text>
                                      ) : (
                                        <Tooltip label={t`Revert this upgrade`}>
                                          <ActionIcon
                                            variant="subtle"
                                            color="var(--neutral)"
                                            disabled={revertBusy && revertingGroup !== groupId}
                                            loading={revertingGroup === groupId}
                                            onClick={() => revertGroupRow(groupId)}
                                            aria-label={t`Revert this upgrade`}
                                          >
                                            <IconArrowBackUp size={16} />
                                          </ActionIcon>
                                        </Tooltip>
                                      )}
                                    </Table.Td>
                                  </Table.Tr>
                                  {expanded &&
                                    entry.rows.map((row) => (
                                      <Table.Tr key={row.id}>
                                        <Table.Td colSpan={2} className="series-line-indent">
                                          <Text size="xs" c="var(--ink-3)">
                                            <MetaList
                                              inline
                                              items={[chapterRowLabel(row), snapshotLabel(renderLabel, sourceLabel, row.before)]}
                                            />
                                          </Text>
                                        </Table.Td>
                                        <Table.Td data-priority="low" />
                                        <Table.Td />
                                      </Table.Tr>
                                    ))}
                                </Fragment>
                              )
                            })}
                          </Table.Tbody>
                        </Table>
                      </Table.ScrollContainer>
                    </Panel>

                    {upgradeHistoryPageCount > 1 && (
                      <Group justify="center">
                        <Pagination
                          total={upgradeHistoryPageCount}
                          value={upgradeHistoryPage}
                          onChange={setUpgradeHistoryPage}
                        />
                      </Group>
                    )}
                  </>
                )}
              </Stack>
              )}

              {!upgradesQuiet && (
              <Stack gap="sm">
                <SectionHeader
                  icon={IconTarget}
                  title={t`Cutoff unmet`}
                  count={upgradesSummary.profilesConfigured ? cutoffUnmet?.total : undefined}
                />
                <SkeletonSwap
                  loading={!cutoffUnmet && !cutoffUnmetQuery.isError}
                  skeleton={<TableSkeleton columns={5} rows={4} />}
                >
                {!cutoffUnmet ? (
                  <LoadFailed query={cutoffUnmetQuery} />
                ) : !upgradesSummary.profilesConfigured ? (
                  <EmptyState
                    compact
                    framed
                    mood="asking"
                    title={t`No quality profile assigned yet`}
                    description={
                      <Trans>
                        Set one up in{' '}
                        <Anchor component={Link} to="/settings?tab=downloads&s=profiles">
                          Settings - Quality profiles
                        </Anchor>
                        .
                      </Trans>
                    }
                  />
                ) : cutoffUnmet.total === 0 ? (
                  <EmptyState
                    compact
                    framed
                    mood="pleased"
                    title={t`Every file meets its cutoff`}
                  />
                ) : (
                  <Stack gap="sm">
                    <Panel p={0} className="table-panel">
                      <Table.ScrollContainer minWidth={780}>
                        <Table className="panel-table activity-upgrades-table" verticalSpacing="sm">
                          <Table.Thead>
                            <Table.Tr>
                              <Table.Th><Trans>Series</Trans></Table.Th>
                              <Table.Th><Trans>Current file</Trans></Table.Th>
                              <Table.Th data-priority="low"><Trans>Score</Trans></Table.Th>
                              <Table.Th data-priority="low"><Trans>Profile</Trans></Table.Th>
                              <Table.Th data-priority="low"><Trans>File name</Trans></Table.Th>
                            </Table.Tr>
                          </Table.Thead>
                          <Table.Tbody>
                            {cutoffUnmet.rows.map((row) => {
                              const cutoffLabel = renderLabel(QUALITY_TIER_LABELS[row.cutoff])
                              return (
                              <Table.Tr key={row.fileId}>
                                <Table.Td>
                                  <SeriesLine
                                    seriesId={row.seriesId}
                                    title={row.seriesTitle}
                                    coverUrl={row.seriesCoverUrl}
                                    meta={[chapterRowLabel(row)]}
                                    metaLines={2}
                                  />
                                </Table.Td>
                                <Table.Td>
                                  <FileQualityBadge quality={row.quality} />
                                </Table.Td>
                                <Table.Td data-priority="low">
                                  <Text size="sm" c="var(--ink-3)">
                                    {row.quality.score ?? '-'}
                                  </Text>
                                </Table.Td>
                                <Table.Td data-priority="low">
                                  <Tooltip label={t`Cutoff: ${cutoffLabel}`}>
                                    <Text size="sm" c="var(--ink-3)" lineClamp={1}>
                                      {row.profileName}
                                    </Text>
                                  </Tooltip>
                                </Table.Td>
                                <Table.Td data-priority="low">
                                  <Text size="xs" c="var(--ink-3)" lineClamp={1} style={{ wordBreak: 'break-all' }}>
                                    {row.fileName}
                                  </Text>
                                </Table.Td>
                              </Table.Tr>
                              )
                            })}
                          </Table.Tbody>
                        </Table>
                      </Table.ScrollContainer>
                    </Panel>

                    {upgradesPageCount > 1 && (
                      <Group justify="center">
                        <Pagination total={upgradesPageCount} value={upgradesPage} onChange={setUpgradesPage} />
                      </Group>
                    )}
                  </Stack>
                )}
                </SkeletonSwap>
              </Stack>
              )}
            </Stack>
          )}
          </SkeletonSwap>
        </Tabs.Panel>
      </Tabs>
    </SurfaceFrame>
  )
}
