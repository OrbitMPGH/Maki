import { Fragment, Suspense, memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { ActionIcon, Anchor, Badge, Button, Checkbox, Group, Loader, Pagination, Progress, Stack, Switch, Table, Tabs, Text, VisuallyHidden } from '@mantine/core'
import { Link, useSearchParams } from 'react-router-dom'
import { useDebouncedValue } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import {
  IconArrowBackUp, IconArrowBarToUp, IconArrowDown, IconArrowUp, IconChevronDown, IconChevronRight,
  IconCircleArrowUp, IconHistory, IconPackage, IconPlayerPause, IconPlayerPlay, IconRefresh,
  IconSearch, IconTarget, IconX,
} from '../lib/icons'
import { retryableLazy } from '../lib/retryableLazy'
import { notifications } from '../lib/toast'
import { announce } from '../lib/announce'
import { reduceMotion } from '../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../lib/motion'
import { useTabSwitched } from '../lib/useTabSwitch'
import { useReorderFocus } from '../lib/reorder'
import {
  useClearQueue, useGroupedQueueHistory, usePauseSeriesQueue, useQueue, useQueueEta, useQueueHistory,
  useQueuePause, useQueueSummary, useRemoveQueueItem, useReorderQueue, useRestoreQueueItem,
  useResumeSeriesQueue, useRetryQueueItem,
} from '../api/hooks'
import {
  QUALITY_TIER_LABELS, isVolumeSearchStarted, upgradeReasonLabel, useCutoffUnmet, useRevertUpgrade,
  useRevertUpgradeGroup, useRunUpgradeScan, useTorrentProposals, useUpgradeHistory, useUpgradeSettings,
  useUpgradesSummary, useVolumeSearch, volumeSearchResultText,
  type QualitySnapshotDto, type UpgradeHistoryRowDto, type UpgradeQueueInfoDto,
} from '../api/upgrades'
import type { QueueHistoryStatusFilter, QueueItemDto } from '../api/types'
import { ApiError } from '../api/client'
import { useAuth } from '../auth/AuthProvider'
import { QueueActions } from '../components/QueueActions'
import { QueuePauseBanner, QueuePauseButton } from '../components/QueuePause'
import { FileQualityBadge } from '../components/series/FileQualityBadge'
import { TorrentProposalCard } from '../components/upgrades/TorrentProposalCard'
import { SearchInput } from '../components/ui/SearchInput'
import { ConfirmDialog } from '../components/ui/ConfirmDialog'
import { EmptyState } from '../components/ui/EmptyState'
import { SectionHeader } from '../components/ui/SectionHeader'
import { SeriesCell } from '../components/SeriesCell'
import { PageHeader } from '../components/ui/PageHeader'
import { Panel } from '../components/ui/Panel'
import { TableSkeleton } from '../components/ui/TableSkeleton'
import { FigureStrip, FigureStripReveal } from '../components/ui/FigureStrip'
import { TimeAgo } from '../components/ui/TimeAgo'
import { StatusDot } from '../components/ui/StatusDot'
import { TagChip, TagChips } from '../components/ui/TagChip'
import { readStored, writeStored } from '../components/ui/viewPrefs'
import { isQueueActive, needsImportReview, queueStatusVisual, statusToken } from '../components/ui/status'
import { SurfaceFrame } from '../components/ui/SurfaceFrame'
import { UpcomingView } from '../components/releases/UpcomingView'
import { MetaList } from '../components/ui/MetaList'
import { Tooltip } from '../components/ui/Tooltip'
import {
  isSeriesPaused, queueErrorMessage, queueEtaSpan, queueEtaText, queueHold, queueItemLabel, queueOriginOrUnknown,
} from '../api/queue'
import { useLabel } from '../i18n-context'
import { useSourceLabel } from '../sourceLabels'
import { chapterLabel, chapterRangeLabel, formatBytes, formatCalendarDate, formatTime } from '../format'

const ImportReviewModal = retryableLazy(() =>
  import('../components/ImportReviewModal').then((m) => ({ default: m.ImportReviewModal })),
)

const PAGE_SIZE = 25
const HISTORY_GROUP_KEY = 'maki.activity.historyGrouped'
const HISTORY_GROUP_VALUES = ['on', 'off'] as const
const HISTORY_FILTERS: { value: QueueHistoryStatusFilter; label: MessageDescriptor }[] = [
  { value: 'all', label: msg`All` },
  { value: 'completed', label: msg`Completed` },
  { value: 'cancelled', label: msg`Cancelled` },
  { value: 'upgrades', label: msg`Upgrades` },
]

type RenderLabel = (m: MessageDescriptor) => string
type SourceLabel = (key: string) => string
type ActivityTab = 'queue' | 'upgrades' | 'upcoming'

interface UpgradeHistoryEntry {
  key: string
  groupId: string | null
  rows: UpgradeHistoryRowDto[]
}

function chapterRowLabel({ chapterNumber, chapterTitle }: { chapterNumber: number | null; chapterTitle: string | null }): string {
  if (chapterNumber === null) return chapterTitle ?? now`One-shot`
  const label = chapterLabel(chapterNumber)
  return chapterTitle ? now`${label}: ${chapterTitle}` : label
}

function snapshotLabel(renderLabel: RenderLabel, sourceLabel: SourceLabel, snapshot: QualitySnapshotDto): string {
  const tierLabel = renderLabel(QUALITY_TIER_LABELS[snapshot.tier])
  const { medianWidth, score } = snapshot
  const source = snapshot.sourceName ? sourceLabel(snapshot.sourceName) : null
  if (source && medianWidth != null) return now`${source} ${tierLabel} ${medianWidth}px (${score})`
  if (source) return now`${source} ${tierLabel} (${score})`
  if (medianWidth != null) return now`${tierLabel} ${medianWidth}px (${score})`
  return now`${tierLabel} (${score})`
}

function snapshotTransitionText(renderLabel: RenderLabel, sourceLabel: SourceLabel, before: QualitySnapshotDto, after: QualitySnapshotDto): string {
  const beforeLabel = snapshotLabel(renderLabel, sourceLabel, before)
  const afterLabel = snapshotLabel(renderLabel, sourceLabel, after)
  return now`${beforeLabel} to ${afterLabel}`
}

function upgradeTransitionLabel(renderLabel: RenderLabel, sourceLabel: SourceLabel, upgrade: UpgradeQueueInfoDto): string | null {
  const target = upgrade.after ?? upgrade.predicted
  if (upgrade.before && target) return snapshotTransitionText(renderLabel, sourceLabel, upgrade.before, target)
  const { replacedFiles } = upgrade
  return replacedFiles != null ? plural(replacedFiles, { one: 'Replaces # file', other: 'Replaces # files' }) : null
}

function groupUpgradeHistory(rows: UpgradeHistoryRowDto[]): UpgradeHistoryEntry[] {
  const entries: UpgradeHistoryEntry[] = []
  const byGroup = new Map<string, UpgradeHistoryEntry>()
  for (const row of rows) {
    if (!row.groupId) {
      entries.push({ key: `row-${row.id}`, groupId: null, rows: [row] })
      continue
    }
    const existing = byGroup.get(row.groupId)
    if (existing) existing.rows.push(row)
    else {
      const entry = { key: `group-${row.groupId}`, groupId: row.groupId, rows: [row] }
      byGroup.set(row.groupId, entry)
      entries.push(entry)
    }
  }
  return entries
}

function upgradeRejectionText(renderLabel: RenderLabel, upgrade: UpgradeQueueInfoDto | null): string | null {
  if (!upgrade || upgrade.outcome !== 'rejected' || !upgrade.reason) return null
  const reason = upgradeReasonLabel(renderLabel, upgrade.reason)
  return reason ? now`Not an upgrade: ${reason}` : null
}

const chapterOrder = (item: QueueItemDto): number => {
  const n = item.chapterNumber === null ? NaN : Number(item.chapterNumber)
  return Number.isFinite(n) ? n : Number.POSITIVE_INFINITY
}

const byChapter = (items: QueueItemDto[]): QueueItemDto[] =>
  [...items].sort((a, b) => chapterOrder(a) - chapterOrder(b) || a.id - b.id)

function sourceCounts(items: QueueItemDto[]): [string, number][] {
  const counts = new Map<string, number>()
  for (const item of items) counts.set(item.sourceName, (counts.get(item.sourceName) ?? 0) + 1)
  return [...counts].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
}

function historyRunRange(items: QueueItemDto[]): string {
  const numbered = byChapter(items).filter((item) => item.chapterNumber !== null)
  return numbered.length === 0 ? queueItemLabel(items[0]) : chapterRangeLabel(numbered[0].chapterNumber!, numbered[numbered.length - 1].chapterNumber!)
}

function historyRunStatus(items: QueueItemDto[]): { tone: string; text: string } {
  const count = items.length
  if (items[0].status === 'Cancelled') {
    return { tone: statusToken(queueStatusVisual('Cancelled').color), text: plural(count, { one: '# cancelled', other: '# cancelled' }) }
  }
  if (!items[0].upgrade) return { tone: 'ok', text: plural(count, { one: '# completed', other: '# completed' }) }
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

const diskHoldLine = (path: string, free: string): string =>
  now`${path} has ${free} free, less than it keeps for downloads`

function useClampPage(page: number, pageCount: number, setPage: (p: number) => void) {
  useEffect(() => {
    if (pageCount > 0 && page > pageCount) setPage(pageCount)
  }, [pageCount, page, setPage])
}

function useToggleSet<T>() {
  const [set, setSet] = useState<Set<T>>(() => new Set())
  const toggle = useCallback((key: T) => {
    setSet((prev) => {
      const next = new Set(prev)
      if (!next.delete(key)) next.add(key)
      return next
    })
  }, [])
  return [set, toggle] as const
}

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

function QueueSeriesCell({ item, small }: { item: QueueItemDto; small?: boolean }) {
  return <SeriesCell seriesId={item.seriesId} title={item.seriesTitle} coverUrl={item.seriesCoverUrl} detail={queueItemLabel(item)} small={small} />
}

function UpgradeBadge({ isUpgrade }: { isUpgrade: boolean }) {
  return (
    <Badge size="sm" variant="light" color="var(--info)">
      {isUpgrade ? <Trans>Upgrade</Trans> : <Trans>Replace</Trans>}
    </Badge>
  )
}

function WhenCell({ value }: { value: string | null }) {
  return (
    <Table.Td data-priority="low">
      <Text size="xs" c="var(--ink-3)" className="tnum" style={{ whiteSpace: 'nowrap' }}>
        {value ? <TimeAgo value={value} /> : '-'}
      </Text>
    </Table.Td>
  )
}

function RevertCell({
  reverted, trashAvailable, loading, disabled, onRevert,
}: {
  reverted: boolean
  trashAvailable: boolean
  loading: boolean
  disabled: boolean
  onRevert: () => void
}) {
  const { t } = useLingui()
  if (reverted) return <Text size="xs" c="var(--ink-3)"><Trans>Reverted</Trans></Text>
  if (!trashAvailable) return <Text size="xs" c="var(--ink-3)"><Trans>Old copy gone</Trans></Text>
  return (
    <Tooltip label={t`Revert this upgrade`}>
      <ActionIcon
        variant="subtle"
        color="var(--neutral)"
        disabled={disabled}
        loading={loading}
        onClick={onRevert}
        aria-label={t`Revert this upgrade`}
      >
        <IconArrowBackUp size={16} />
      </ActionIcon>
    </Tooltip>
  )
}

function TablePanel({ minWidth, className, children }: { minWidth: number; className: string; children: ReactNode }) {
  return (
    <Panel p={0} className="table-panel">
      <Table.ScrollContainer minWidth={minWidth}>
        <Table className={`panel-table ${className}`} verticalSpacing="sm">
          {children}
        </Table>
      </Table.ScrollContainer>
    </Panel>
  )
}

function Pager({ total, value, onChange }: { total: number; value: number; onChange: (page: number) => void }) {
  return total > 1 ? <Group justify="center"><Pagination total={total} value={value} onChange={onChange} /></Group> : null
}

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

interface QueueRowActions {
  clearExitRow: (id: number) => void
  moveToTop: (index: number) => void
  moveItem: (index: number, direction: -1 | 1) => void
  toggleSeriesPause: (seriesId: number, paused: boolean) => void
  review: (id: number) => void
  retry: (id: number) => void
  remove: (item: QueueItemDto, button: HTMLButtonElement) => void
}

const QueueRow = memo(function QueueRow({
  item: q, index, isLast, exiting, hold, diskHoldText, seriesPaused, etaSeconds,
  canManageQueue, reorderPending, pausePending, moveButton, actions,
}: {
  item: QueueItemDto
  index: number
  isLast: boolean
  exiting: boolean
  hold: ReturnType<typeof queueHold>
  diskHoldText: string | null
  seriesPaused: boolean
  etaSeconds: number | null
  canManageQueue: boolean
  reorderPending: boolean
  pausePending: boolean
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
  const scraperRow = q.releaseTitle === null && q.sourceName !== 'torrent'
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
  const tooltipLabel = diskHoldText ?? ([failure, retryInfo].filter(Boolean).join(' - ') || renderLabel(visual.label))
  const isUpgradeOrigin = queueOriginOrUnknown(q.origin) === 'upgrade'
  const rejectionText = q.upgrade ? upgradeRejectionText(renderLabel, q.upgrade) : null
  const statusTip = (failure || retryInfo || diskHoldText) && !rejectionText ? tooltipLabel : undefined
  const transitionText = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
  const upgradeBadge = q.upgrade && (isUpgradeOrigin || q.upgrade.force) && <UpgradeBadge isUpgrade={isUpgradeOrigin} />

  return (
    <Table.Tr
      data-queue-id={q.id}
      data-exiting={exiting || undefined}
      aria-hidden={exiting || undefined}
      inert={exiting || undefined}
      className={exiting ? 'queue-row-leaving' : undefined}
      onAnimationEnd={exiting ? (e) => {
        if (
          e.target instanceof HTMLElement &&
          e.target.parentElement === e.currentTarget &&
          (e.animationName === 'queue-row-leaving' || e.animationName === 'source-row-leaving-reduced')
        ) actions.clearExitRow(q.id)
      } : undefined}
    >
      <Table.Td>
        <QueueSeriesCell item={q} />
        {etaSeconds != null && etaSeconds > 0 && (
          <Text size="xs" c="var(--ink-3)" className="queue-eta">{queueEtaText(etaSeconds)}</Text>
        )}
      </Table.Td>
      <Table.Td data-priority="low">
        {q.status === 'Resolving' ? (
          <Group gap={6} wrap="nowrap">
            <Loader size="xs" />
            <Text size="sm" c="var(--ink-3)"><Trans>Finding source</Trans></Text>
          </Group>
        ) : (
          <Stack gap={2}>
            <Group gap={4} wrap="nowrap">
              <Text size="sm" c="var(--ink-3)">{sourceLabel(q.sourceName)}</Text>
              {upgradeBadge}
            </Group>
            {transitionText && (
              <Text size="xs" c="var(--ink-3)" lineClamp={1} data-tip={transitionText} tabIndex={0}>{transitionText}</Text>
            )}
          </Stack>
        )}
      </Table.Td>
      <Table.Td>
        {q.pagesTotal > 0 ? (
          <Group gap="xs" wrap="nowrap">
            <Progress
              value={(q.pagesDone / q.pagesTotal) * 100}
              style={{ flex: 1 }}
              animated={q.status === 'Downloading'}
              color={q.status === 'Failed' ? 'var(--danger)' : undefined}
              aria-label={t`Download progress`}
            />
            <Text size="xs" c="var(--ink-3)" w={52} className="tnum" ta="right">{q.pagesDone}/{q.pagesTotal}</Text>
          </Group>
        ) : (
          <Text size="xs" c="var(--ink-3)">-</Text>
        )}
      </Table.Td>
      <Table.Td>
        <StatusDot tone={rejectionText || held ? 'warn' : statusToken(visual.color)} live={isQueueActive(q.status)} data-tip={statusTip}>
          {rejectionText ?? (hold === 'paused' ? t`Paused` : hold === 'disk' ? t`Waiting for disk space` : renderLabel(visual.label))}
        </StatusDot>
        {/* Source column is hidden on a phone; keep the badge visible here. */}
        {upgradeBadge && <span className="queue-upgrade-phone">{upgradeBadge}</span>}
        {(q.status === 'Failed' || q.status === 'Waiting') && failure && !rejectionText && (
          <Text size="xs" c="var(--ink-3)" lineClamp={2} maw={320}>{failure}</Text>
        )}
      </Table.Td>
      <Table.Td>
        <Group gap={4} wrap="nowrap" justify="flex-end">
          {reorderable && !exiting && (
            <>
              <ActionIcon
                variant="subtle" color="var(--neutral)" data-tip={t`Move to top`}
                {...moveButton(`${q.id}:top`, index === 0 || reorderPending, () => actions.moveToTop(index))}
                aria-label={t`Move ${itemName} to the top of the queue`}
              >
                <IconArrowBarToUp size={16} />
              </ActionIcon>
              <ActionIcon
                variant="subtle" color="var(--neutral)" data-tip={t`Move up`}
                {...moveButton(`${q.id}:up`, index === 0 || reorderPending, () => actions.moveItem(index, -1))}
                aria-label={t`Move ${itemName} up in the queue`}
              >
                <IconArrowUp size={16} />
              </ActionIcon>
              <ActionIcon
                variant="subtle" color="var(--neutral)" data-tip={t`Move down`}
                {...moveButton(`${q.id}:down`, isLast || reorderPending, () => actions.moveItem(index, 1))}
                aria-label={t`Move ${itemName} down in the queue`}
              >
                <IconArrowDown size={16} />
              </ActionIcon>
            </>
          )}
          {canManageQueue && scraperRow && (reorderable || q.status === 'Resolving') && (
            <ActionIcon
              variant="subtle" color="var(--neutral)"
              data-tip={seriesPaused ? t`Resume this series` : t`Pause this series`}
              disabled={pausePending}
              onClick={() => actions.toggleSeriesPause(q.seriesId, seriesPaused)}
              aria-label={seriesPaused ? t`Resume downloads for ${seriesTitle}` : t`Pause downloads for ${seriesTitle}`}
            >
              {seriesPaused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
            </ActionIcon>
          )}
          {needsImportReview(q.status) && canManageQueue && (
            <Button size="compact-sm" variant="light" color="var(--warn)" onClick={() => actions.review(q.id)}>
              <Trans>Review</Trans>
            </Button>
          )}
          {q.status === 'Failed' && (
            <ActionIcon variant="subtle" color="var(--neutral)" data-tip={t`Retry`} onClick={() => actions.retry(q.id)} aria-label={t`Retry ${itemName}`}>
              <IconRefresh size={16} />
            </ActionIcon>
          )}
          {!exiting && (
            <ActionIcon
              variant="subtle" color="var(--danger)" data-tip={t`Remove`} data-queue-remove=""
              onClick={(e) => actions.remove(q, e.currentTarget)}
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
  const canDownload = can('DownloadChapters')
  const revertUpgrade = useRevertUpgrade()
  const revertGroup = useRevertUpgradeGroup()
  const runScan = useRunUpgradeScan()
  const runVolumeSearch = useVolumeSearch()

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
  const [blockRelease, setBlockRelease] = useState(true)
  const [historyStatus, setHistoryStatus] = useState<QueueHistoryStatusFilter>('all')
  const [historySearch, setHistorySearch] = useState('')
  const [debouncedHistorySearch] = useDebouncedValue(historySearch, 300)
  const [groupHistory, setGroupHistory] = useState(() => readStored(HISTORY_GROUP_KEY, HISTORY_GROUP_VALUES, 'on') === 'on')
  const changeGroupHistory = (on: boolean) => {
    setGroupHistory(on)
    setHistoryPage(1)
    writeStored(HISTORY_GROUP_KEY, on ? 'on' : 'off')
  }

  const queueTabActive = tab === 'queue'
  const groupedHistoryQuery = useGroupedQueueHistory(historyPage, PAGE_SIZE, historyStatus, debouncedHistorySearch, groupHistory && queueTabActive)
  const flatHistoryQuery = useQueueHistory(historyPage, PAGE_SIZE, historyStatus, debouncedHistorySearch, !groupHistory && queueTabActive)
  const historyQuery = groupHistory ? groupedHistoryQuery : flatHistoryQuery
  const history = useMemo(() => {
    if (groupHistory) {
      const data = groupedHistoryQuery.data
      return data && { entries: data.entries, total: data.total, itemTotal: data.itemTotal }
    }
    const data = flatHistoryQuery.data
    return data && { entries: data.items.map((item) => ({ items: [item] })), total: data.total, itemTotal: data.total }
  }, [groupHistory, groupedHistoryQuery.data, flatHistoryQuery.data])
  const historyPageCount = history ? Math.ceil(history.total / PAGE_SIZE) : 0
  const historyFiltered = historyStatus !== 'all' || debouncedHistorySearch.trim() !== ''
  const [expandedRuns, toggleRun] = useToggleSet<number>()

  const [upgradesPage, setUpgradesPage] = useState(1)
  const upgradesTabActive = tab === 'upgrades'
  const upgradesSummaryQuery = useUpgradesSummary(upgradesTabActive)
  const upgradesSummary = upgradesSummaryQuery.data
  const { data: upgradeSettings } = useUpgradeSettings(isAdmin)
  const cutoffUnmetQuery = useCutoffUnmet(upgradesPage, PAGE_SIZE, undefined, upgradesTabActive)
  const cutoffUnmet = cutoffUnmetQuery.data
  const upgradesPageCount = cutoffUnmet ? Math.ceil(cutoffUnmet.total / PAGE_SIZE) : 0

  const [upgradeHistoryPage, setUpgradeHistoryPage] = useState(1)
  const upgradeHistoryQuery = useUpgradeHistory(upgradeHistoryPage, PAGE_SIZE, undefined, upgradesTabActive)
  const upgradeHistory = upgradeHistoryQuery.data
  const upgradeHistoryPageCount = upgradeHistory ? Math.ceil(upgradeHistory.total / PAGE_SIZE) : 0
  const historyEntries = useMemo(() => groupUpgradeHistory(upgradeHistory?.rows ?? []), [upgradeHistory])
  const [expandedGroups, toggleGroup] = useToggleSet<string>()
  const { data: proposals } = useTorrentProposals(undefined, canDownload)
  const nothingUpgraded = upgradeHistory?.total === 0 && (proposals?.length ?? 0) === 0
  const upgradesUnset = nothingUpgraded && upgradesSummary?.profilesConfigured === false && !upgradesSummary.lastScanDate && upgradesSummary.trashFiles === 0
  const upgradesQuiet = nothingUpgraded && upgradesSummary?.profilesConfigured === true && cutoffUnmet?.total === 0
  const pendingProposals = proposals?.length ?? 0

  useClampPage(upgradesPage, upgradesPageCount, setUpgradesPage)
  useClampPage(historyPage, historyPageCount, setHistoryPage)
  useClampPage(upgradeHistoryPage, upgradeHistoryPageCount, setUpgradeHistoryPage)

  const runUpgradeScan = () =>
    runScan.mutate(undefined, {
      onSuccess: () => notifications.show({ message: now`Scan started`, color: 'var(--ok)' }),
      onError: (error) => notifications.show({
        message: error instanceof ApiError && error.status === 409 ? now`A scan is already running` : now`Couldn't start the scan`,
        color: 'var(--danger)',
      }),
    })

  const runUpgradeVolumeSearch = () =>
    runVolumeSearch.mutate(undefined, {
      onSuccess: (result) => notifications.show({
        message: isVolumeSearchStarted(result) ? now`Volume search started` : volumeSearchResultText(renderLabel, result),
        color: 'var(--ok)',
      }),
      onError: (error) => notifications.show({
        message: error instanceof ApiError && error.status === 409 ? now`A scan is already running` : now`Couldn't start the volume search`,
        color: 'var(--danger)',
      }),
    })

  const onRevertError = (error: unknown) => {
    const code = error instanceof ApiError ? error.code : null
    const message =
      code === 'error.upgrades.alreadyReverted' ? now`This upgrade was already reverted`
        : code === 'error.upgrades.trashGone' ? now`The trashed copy of this file is gone`
        : code === 'error.upgrades.notLatest' ? now`A newer upgrade has replaced this file since`
        : code === 'error.upgrades.revertMoveFailed' ? now`A file could not be moved back, nothing was changed`
        : now`Could not revert this upgrade`
    notifications.show({ message, color: 'var(--danger)' })
  }

  const revertUpgradeRow = (historyId: number) => revertUpgrade.mutate(historyId, { onError: onRevertError })
  const revertGroupRow = (groupId: string) => revertGroup.mutate(groupId, { onError: onRevertError })
  const revertBusy = revertUpgrade.isPending || revertGroup.isPending
  const revertingRow = revertUpgrade.isPending ? revertUpgrade.variables : -1
  const revertingGroup = revertGroup.isPending ? revertGroup.variables : ''

  const historyItemRow = (q: QueueItemDto, nested = false) => {
    const visual = queueStatusVisual(q.status)
    const isUpgradeOrigin = queueOriginOrUnknown(q.origin) === 'upgrade'
    const rejectionText = q.upgrade ? upgradeRejectionText(renderLabel, q.upgrade) : null
    const transitionText = q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null
    const showRevert = q.upgrade?.outcome === 'applied' && (q.upgrade.historyId != null || q.upgrade.historyGroupId != null)
    const isReverting = showRevert && (q.upgrade!.historyGroupId ? revertingGroup === q.upgrade!.historyGroupId : revertingRow === q.upgrade!.historyId)
    return (
      <Table.Tr key={q.id}>
        {nested ? (
          <Table.Td className="series-cell-indent">
            <Text size="xs" c="var(--ink-3)" className="tnum">{queueItemLabel(q)}</Text>
          </Table.Td>
        ) : (
          <Table.Td><QueueSeriesCell item={q} small /></Table.Td>
        )}
        <Table.Td data-priority="low">
          <Stack gap={2}>
            <Group gap={4} wrap="nowrap">
              <Text size="sm" c="var(--ink-3)">{sourceLabel(q.sourceName)}</Text>
              {q.upgrade && (isUpgradeOrigin || q.upgrade.force) && <UpgradeBadge isUpgrade={isUpgradeOrigin} />}
            </Group>
            {transitionText && <Text size="xs" c="var(--ink-3)">{transitionText}</Text>}
          </Stack>
        </Table.Td>
        <Table.Td>
          <StatusDot tone={rejectionText ? 'warn' : statusToken(visual.color)}>{rejectionText ?? renderLabel(visual.label)}</StatusDot>
        </Table.Td>
        <WhenCell value={q.completedAt} />
        <Table.Td>
          {showRevert && (
            <RevertCell
              reverted={!!q.upgrade!.reverted}
              trashAvailable={!!q.upgrade!.trashAvailable}
              loading={isReverting}
              disabled={revertBusy && !isReverting}
              onRevert={() => q.upgrade!.historyGroupId ? revertGroupRow(q.upgrade!.historyGroupId) : revertUpgradeRow(q.upgrade!.historyId!)}
            />
          )}
        </Table.Td>
      </Table.Tr>
    )
  }

  const queueItems = useMemo(() => queue?.items ?? [], [queue])
  const truncated = queue ? queue.total > queueItems.length : false
  const shownQueueCount = queueItems.length
  const totalQueueCount = queue?.total ?? 0

  // Smooth exits and FLIP reorders keyed only on row identity/order so progress ticks stay cheap.
  const queueTbodyRef = useRef<HTMLTableSectionElement>(null)
  const prevTopsRef = useRef<Map<number, number>>(new Map())
  const prevQueueItemsRef = useRef<QueueItemDto[] | null>(null)
  const exitTimersRef = useRef<Map<number, number>>(new Map())
  const [exitingRows, setExitingRows] = useState<Array<{ item: QueueItemDto; index: number }>>([])

  const clearExitRow = useCallback((id: number) => {
    const timer = exitTimersRef.current.get(id)
    if (timer !== undefined) {
      window.clearTimeout(timer)
      exitTimersRef.current.delete(id)
    }
    setExitingRows((prev) => (prev.some((r) => r.item.id === id) ? prev.filter((r) => r.item.id !== id) : prev))
  }, [])

  useEffect(() => {
    const timers = exitTimersRef.current
    return () => {
      for (const timer of timers.values()) window.clearTimeout(timer)
      timers.clear()
    }
  }, [])

  useEffect(() => {
    if (!queueTabActive) {
      prevTopsRef.current.clear()
      prevQueueItemsRef.current = null
      for (const timer of exitTimersRef.current.values()) window.clearTimeout(timer)
      exitTimersRef.current.clear()
      setExitingRows((prev) => (prev.length > 0 ? [] : prev))
      return
    }
    if (!queue) return
    const prev = prevQueueItemsRef.current
    prevQueueItemsRef.current = queueItems
    if (!prev) return

    const liveIds = new Set(queueItems.map((q) => q.id))
    for (const id of liveIds) if (exitTimersRef.current.has(id)) clearExitRow(id)
    if (reduceMotion()) {
      setExitingRows((curr) => (curr.length > 0 ? [] : curr))
      return
    }
    const removed = prev.flatMap((item, index) => (liveIds.has(item.id) ? [] : [{ item, index }]))
    if (removed.length === 0) return

    setExitingRows((curr) => {
      const seen = new Set(curr.map((r) => r.item.id))
      const additions = removed.filter((r) => !seen.has(r.item.id))
      return additions.length > 0 ? [...curr, ...additions] : curr
    })
    const fallbackMs = pacedMs(DUR.base) + 140
    for (const { item } of removed) {
      const existing = exitTimersRef.current.get(item.id)
      if (existing !== undefined) window.clearTimeout(existing)
      exitTimersRef.current.set(item.id, window.setTimeout(() => clearExitRow(item.id), fallbackMs))
    }
  }, [queueTabActive, queue, queueItems, clearExitRow])

  const displayQueueRows = useMemo(() => {
    const rows = queueItems.map((item, liveIndex) => ({ item, liveIndex, exiting: false }))
    if (exitingRows.length === 0) return rows
    const liveIds = new Set(queueItems.map((q) => q.id))
    for (const ex of [...exitingRows].filter((r) => !liveIds.has(r.item.id)).sort((a, b) => a.index - b.index)) {
      rows.splice(Math.min(ex.index, rows.length), 0, { item: ex.item, liveIndex: -1, exiting: true })
    }
    return rows
  }, [queueItems, exitingRows])

  const queueRowOrderKey = useMemo(
    () => displayQueueRows.map((r) => `${r.item.id}:${r.exiting ? 'x' : 'l'}`).join(','),
    [displayQueueRows],
  )

  useLayoutEffect(() => {
    const tbody = queueTbodyRef.current
    if (!tbody) {
      prevTopsRef.current.clear()
      return
    }
    const rows = Array.from(tbody.querySelectorAll<HTMLTableRowElement>('tr[data-queue-id]'))
    const tbodyTop = tbody.getBoundingClientRect().top
    const nextTops = new Map<number, number>()
    const hadPrevious = prevTopsRef.current.size > 0
    const allowMotion = !reduceMotion()

    for (const row of rows) {
      const id = Number(row.dataset.queueId)
      const top = row.getBoundingClientRect().top - tbodyTop
      nextTops.set(id, top)
      if (!allowMotion || !hadPrevious || row.hasAttribute('data-exiting')) continue

      const oldTop = prevTopsRef.current.get(id)
      if (oldTop !== undefined) {
        const dy = oldTop - top
        if (Math.abs(dy) >= 1 && Math.abs(dy) < 600) {
          row.getAnimations().forEach((a) => a.cancel())
          row.animate([{ transform: `translateY(${dy}px)` }, { transform: 'translateY(0)' }], { duration: pacedMs(DUR.medium), easing: EASE_CSS })
        }
      } else {
        row.getAnimations().forEach((a) => a.cancel())
        row.animate([{ opacity: 0, transform: 'translateY(-6px)' }, { opacity: 1, transform: 'translateY(0)' }], { duration: pacedMs(DUR.base), easing: EASE_CSS })
      }
    }
    prevTopsRef.current = nextTops
  }, [queueRowOrderKey])

  const focusAdjacentQueueRow = useCallback((removingId: number) => {
    const tbody = queueTbodyRef.current
    if (!tbody) return
    const liveRows = Array.from(tbody.querySelectorAll<HTMLTableRowElement>('tr[data-queue-id]:not([data-exiting])'))
    const idx = liveRows.findIndex((r) => Number(r.dataset.queueId) === removingId)
    if (idx === -1) return
    ;(liveRows[idx + 1] ?? liveRows[idx - 1])?.querySelector<HTMLElement>('[data-queue-remove]')?.focus()
  }, [])

  const moveItem = (index: number, direction: -1 | 1) => {
    const target = index + direction
    if (target < 0 || target >= queueItems.length) return
    const ids = queueItems.map((q) => q.id)
    ;[ids[index], ids[target]] = [ids[target], ids[index]]
    const position = target + 1
    const total = ids.length
    reorder.mutate({ orderedIds: ids, movedId: queueItems[index].id }, { onSuccess: () => announce(t`Moved to position ${position} of ${total}`) })
  }

  const moveToTop = (index: number) => {
    if (index === 0) return
    const ids = queueItems.map((q) => q.id)
    const [id] = ids.splice(index, 1)
    ids.unshift(id)
    reorder.mutate({ orderedIds: ids, movedId: id }, { onSuccess: () => announce(t`Moved to the top of the queue`) })
  }

  const eta = useQueueEta(queueTabActive && queueItems.length > 0).data
  const seriesEta = useMemo(() => new Map((eta?.series ?? []).map((s) => [s.seriesId, s])), [eta])
  const firstRowOfSeries = useMemo(() => {
    const seen = new Set<number>()
    const first = new Set<number>()
    for (const q of queueItems) if (!seen.has(q.seriesId)) { seen.add(q.seriesId); first.add(q.id) }
    return first
  }, [queueItems])

  const toggleSeriesPause = (seriesId: number, paused: boolean) => {
    const onError = () => notifications.show({
      message: paused ? now`Couldn't resume the downloads` : now`Couldn't pause the downloads`,
      color: 'var(--danger)',
    })
    if (paused) resumeSeries.mutate(seriesId, { onError })
    else pauseSeries.mutate({ seriesId }, { onError })
  }

  const queueActionsRef = useRef<QueueRowActions>(null!)
  queueActionsRef.current = {
    clearExitRow, moveToTop, moveItem, toggleSeriesPause,
    review: setReviewing,
    retry: (id) => retry.mutate(id),
    remove: (q, button) => {
      if (q.releaseTitle === null) {
        if (document.activeElement === button) focusAdjacentQueueRow(q.id)
        const undoable = q.sourceName !== 'torrent'
        const itemName = `${q.seriesTitle} ${queueItemLabel(q)}`
        remove.mutateAsync({ id: q.id }).then(() => {
          if (!undoable) return
          notifications.undo({
            message: t`Removed ${itemName} from the queue.`,
            onUndo: () => void restore.mutateAsync(q.id).catch((error: unknown) => notifications.show({
              color: 'var(--danger)',
              message: error instanceof ApiError && error.status === 409 ? error.message : t`Couldn't put ${itemName} back in the queue.`,
            })),
          })
        }).catch(() => {})
        return
      }
      setBlockRelease(true)
      setRemovingRelease(q.id)
    },
  }
  const queueRowActions = useMemo<QueueRowActions>(() => ({
    clearExitRow: (id) => queueActionsRef.current.clearExitRow(id),
    moveToTop: (index) => queueActionsRef.current.moveToTop(index),
    moveItem: (index, direction) => queueActionsRef.current.moveItem(index, direction),
    toggleSeriesPause: (seriesId, paused) => queueActionsRef.current.toggleSeriesPause(seriesId, paused),
    review: (id) => queueActionsRef.current.review(id),
    retry: (id) => queueActionsRef.current.retry(id),
    remove: (item, button) => queueActionsRef.current.remove(item, button),
  }), [])

  const { data: summary } = useQueueSummary()
  const stats = useMemo(() => ({
    active: Math.max(summary?.active ?? 0, queueItems.filter((q) => isQueueActive(q.status)).length),
    queued: Math.max(summary?.queued ?? 0, queueItems.filter((q) => q.status === 'Queued').length),
    review: Math.max(summary?.awaitingImport ?? 0, queueItems.filter((q) => needsImportReview(q.status)).length),
    failed: Math.max(summary?.failed ?? 0, queueItems.filter((q) => q.status === 'Failed').length),
  }), [queueItems, summary])
  const stripShown = stats.active + stats.queued + stats.review + stats.failed > 0
  const tabSwitched = useTabSwitched(tab)

  const renderUpgradesMeta = () => {
    if (!upgradesSummary) return null
    const lastScanText = upgradesSummary.lastScanDate ? formatCalendarDate(upgradesSummary.lastScanDate) : t`never`
    const trashSize = formatBytes(upgradesSummary.trashBytes)
    const trashFilesText = plural(upgradesSummary.trashFiles, { one: '# file', other: '# files' })
    const retentionDays = upgradeSettings?.trashRetentionDays
    const lastVolumeSearchText = upgradesSummary.lastVolumeSearchDate ? formatCalendarDate(upgradesSummary.lastVolumeSearchDate) : t`never`
    return (
      <MetaList
        items={[
          <Trans key="scan">Last library scan: {lastScanText}</Trans>,
          <Trans key="volume">Last volume search: {lastVolumeSearchText}</Trans>,
          <span key="trash">
            <Trans>Trash: {trashSize} across {trashFilesText}</Trans>
            {retentionDays != null && <>{', '}<Plural value={retentionDays} one="kept # day" other="kept # days" /></>}
          </span>,
        ]}
      />
    )
  }

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader
        compact
        title={t`Activity`}
        actions={canManageQueue ? (
          <Group gap="xs">
            <QueuePauseButton />
            <QueueActions onClearQueue={queue && queue.total > 0 ? () => setClearConfirmOpen(true) : undefined} />
          </Group>
        ) : undefined}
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
        <Tabs.List>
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
          <QueuePauseBanner canManage={canManageQueue} />
          {queue && (
            <FigureStripReveal shown={stripShown}>
              <FigureStrip
                figures={[
                  { label: t`In progress`, value: stats.active, tone: 'info' },
                  { label: t`Queued`, value: stats.queued },
                  { label: t`Needs review`, value: stats.review, tone: 'warn' },
                  { label: t`Failed`, value: stats.failed, tone: 'danger' },
                  ...(eta?.queueSeconds ? [{
                    label: t`Time left`,
                    value: queueEtaSpan(eta.queueSeconds),
                    tip: t`A rough guess from how fast each source has been downloading lately. Paused and held downloads are left out.`,
                  }] : []),
                ]}
              />
            </FigureStripReveal>
          )}

          {!queue ? (
            queueQuery.isError ? <LoadFailed query={queueQuery} /> : <TableSkeleton columns={5} rows={2} />
          ) : displayQueueRows.length === 0 ? (
            <EmptyState compact framed mood="asleep" title={t`Nothing in the queue`} actionLabel={t`Open library`} actionTo="/library" />
          ) : (
            <TablePanel minWidth={720} className="activity-queue-table">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th><Trans>Series</Trans></Table.Th>
                  <Table.Th data-priority="low"><Trans>Source</Trans></Table.Th>
                  <Table.Th><Trans>Progress</Trans></Table.Th>
                  <Table.Th><Trans>Status</Trans></Table.Th>
                  <Table.Th><VisuallyHidden><Trans>Actions</Trans></VisuallyHidden></Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody ref={queueTbodyRef}>
                {displayQueueRows.map(({ item: q, liveIndex: index, exiting }) => {
                  const hold = q.status === 'Queued' || q.status === 'RateLimited' ? queueHold(queuePause, q) : null
                  const diskHold = hold === 'disk' ? queuePause?.diskHolds?.find((h) => h.rootFolderId === q.rootFolderId) : undefined
                  const diskHoldText = diskHold ? diskHoldLine(diskHold.path, formatBytes(diskHold.freeBytes)) : null
                  const etaSeconds = firstRowOfSeries.has(q.id) ? (seriesEta.get(q.seriesId)?.seconds ?? null) : null
                  return (
                    <QueueRow
                      key={q.id}
                      item={q}
                      index={index}
                      isLast={index === queueItems.length - 1}
                      exiting={exiting}
                      hold={hold}
                      diskHoldText={diskHoldText}
                      seriesPaused={isSeriesPaused(queuePause, q.seriesId)}
                      etaSeconds={etaSeconds}
                      canManageQueue={canManageQueue}
                      reorderPending={reorder.isPending}
                      pausePending={pauseSeries.isPending || resumeSeries.isPending}
                      moveButton={moveButton}
                      actions={queueRowActions}
                    />
                  )
                })}
              </Table.Tbody>
            </TablePanel>
          )}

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
            title={<Trans>Remove this torrent?</Trans>}
            confirmLabel={<Trans>Remove</Trans>}
            loading={remove.isPending}
            onConfirm={() => {
              if (removingRelease !== null) remove.mutate({ id: removingRelease, blockRelease }, { onSuccess: () => setRemovingRelease(null) })
            }}
          >
            <Checkbox checked={blockRelease} onChange={(e) => setBlockRelease(e.currentTarget.checked)} label={t`Don't grab this release again`} />
          </ConfirmDialog>

          <ConfirmDialog
            opened={clearConfirmOpen}
            onClose={() => setClearConfirmOpen(false)}
            title={<Plural value={queue?.total ?? 0} one="Clear # queued download?" other="Clear # queued downloads?" />}
            description={<Trans>Pending downloads will be removed. Downloads already in progress will be cancelled.</Trans>}
            confirmLabel={<Trans>Clear queue</Trans>}
            loading={clear.isPending}
            onConfirm={() => clear.mutate(undefined, { onSuccess: () => setClearConfirmOpen(false) })}
          />

          <Stack gap="sm" mt="xl">
            <SectionHeader icon={IconHistory} title={t`History`} count={history?.itemTotal} />

            {history && (history.total > 0 || historyFiltered) && (
              <Group gap="sm" justify="space-between" wrap="wrap">
                <TagChips>
                  {HISTORY_FILTERS.map((filter) => (
                    <TagChip
                      key={filter.value}
                      active={historyStatus === filter.value}
                      onClick={() => { setHistoryStatus(filter.value); setHistoryPage(1) }}
                    >
                      {renderLabel(filter.label)}
                    </TagChip>
                  ))}
                </TagChips>
                <Group gap="md" wrap="wrap">
                  <Switch size="sm" label={t`Group chapters`} checked={groupHistory} onChange={(e) => changeGroupHistory(e.currentTarget.checked)} />
                  <SearchInput
                    w={220}
                    placeholder={t`Filter by series`}
                    aria-label={t`Filter by series`}
                    value={historySearch}
                    onClear={() => { setHistorySearch(''); setHistoryPage(1) }}
                    onChange={(e) => { setHistorySearch(e.currentTarget.value); setHistoryPage(1) }}
                  />
                </Group>
              </Group>
            )}

            {!history ? (
              historyQuery.isError ? <LoadFailed query={historyQuery} /> : <TableSkeleton columns={5} />
            ) : history.entries.length === 0 ? (
              historyFiltered ? (
                <EmptyState
                  compact framed
                  title={t`Nothing matches these filters`}
                  actionLabel={t`Clear filters`}
                  onAction={() => { setHistoryStatus('all'); setHistorySearch(''); setHistoryPage(1) }}
                />
              ) : (
                <EmptyState compact framed mood="asleep" title={t`No history yet`} />
              )
            ) : (
              <>
                <TablePanel minWidth={640} className="activity-history-table">
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th><Trans>Series</Trans></Table.Th>
                      <Table.Th data-priority="low"><Trans>Source</Trans></Table.Th>
                      <Table.Th><Trans>Status</Trans></Table.Th>
                      <Table.Th data-priority="low"><Trans>Completed</Trans></Table.Th>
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
                            onClick={(e) => { if (!(e.target as HTMLElement).closest('a, button, input')) toggleRun(runKey) }}
                          >
                            <Table.Td>
                              <SeriesCell
                                seriesId={first.seriesId}
                                title={first.seriesTitle}
                                coverUrl={first.seriesCoverUrl}
                                small
                                detail={
                                  <Group component="span" gap={8} wrap="nowrap">
                                    <span>{historyRunRange(entry.items)}</span>
                                    <Badge size="sm" variant="light" color="var(--neutral)" className="tnum">
                                      {plural(count, { one: '# chapter', other: '# chapters' })}
                                    </Badge>
                                  </Group>
                                }
                              />
                            </Table.Td>
                            <Table.Td data-priority="low">
                              <Stack gap={2}>
                                <Group gap={4} wrap="nowrap">
                                  <Text size="sm" c="var(--ink-3)">{sourceLabel(mainSource)}</Text>
                                  {first.upgrade && <UpgradeBadge isUpgrade />}
                                </Group>
                                {others.length > 0 && <Text size="xs" c="var(--ink-3)">{others.join(', ')}</Text>}
                              </Stack>
                            </Table.Td>
                            <Table.Td><StatusDot tone={status.tone}>{status.text}</StatusDot></Table.Td>
                            <WhenCell value={first.completedAt} />
                            <Table.Td>
                              <ActionIcon
                                variant="subtle" color="var(--neutral)"
                                onClick={() => toggleRun(runKey)}
                                aria-label={t`Chapters of ${runTitle}`}
                                aria-expanded={expanded}
                              >
                                {expanded ? <IconChevronDown size={16} /> : <IconChevronRight size={16} />}
                              </ActionIcon>
                            </Table.Td>
                          </Table.Tr>
                          {expanded && (first.upgrade ? entry.items.map((q) => historyItemRow(q, true)) : (
                            <Table.Tr className="history-run-detail">
                              <Table.Td colSpan={5} className="series-cell-indent">
                                <HistoryRunChips items={entry.items} mainSource={mainSource} />
                              </Table.Td>
                            </Table.Tr>
                          ))}
                        </Fragment>
                      )
                    })}
                  </Table.Tbody>
                </TablePanel>
                <Pager total={historyPageCount} value={historyPage} onChange={setHistoryPage} />
              </>
            )}
          </Stack>
        </Tabs.Panel>

        <Tabs.Panel value="upgrades">
          {!upgradesSummary ? (
            upgradesSummaryQuery.isError ? <LoadFailed query={upgradesSummaryQuery} /> : <TableSkeleton columns={4} rows={4} />
          ) : upgradeHistoryQuery.isPending ? (
            <TableSkeleton columns={4} rows={4} />
          ) : upgradesUnset ? (
            <EmptyState
              compact framed mood="asking"
              title={t`Upgrades are not set up yet`}
              description={t`Give a series a quality profile and Maki replaces files that fall short of it.`}
              actionLabel={isAdmin ? t`Set up quality profiles` : undefined}
              actionTo={isAdmin ? '/settings?tab=downloads&s=profiles' : undefined}
            />
          ) : (
            <Stack gap="xl">
              <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
                <Text component="div" size="sm" c="var(--ink-3)">{renderUpgradesMeta()}</Text>
                {isAdmin && (
                  <Group gap="xs">
                    <Button
                      size="xs" variant="default" leftSection={<IconSearch size={16} />}
                      loading={runVolumeSearch.isPending} disabled={upgradesSummary.scanRunning}
                      onClick={runUpgradeVolumeSearch}
                    >
                      <Trans>Search volumes now</Trans>
                    </Button>
                    <Button
                      size="xs" variant="default" leftSection={<IconRefresh size={16} />}
                      loading={runScan.isPending} disabled={upgradesSummary.scanRunning}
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
                  {proposals.map((proposal) => <TorrentProposalCard key={proposal.id} proposal={proposal} />)}
                </Stack>
              )}

              {upgradesQuiet ? (
                <EmptyState compact framed mood="pleased" title={t`Every file meets its cutoff`} />
              ) : (
                <>
                  <Stack gap="sm">
                    <SectionHeader icon={IconCircleArrowUp} title={t`Recent upgrades`} count={upgradeHistory?.total} />
                    {!upgradeHistory ? (
                      upgradeHistoryQuery.isError ? <LoadFailed query={upgradeHistoryQuery} /> : <TableSkeleton columns={4} />
                    ) : upgradeHistory.rows.length === 0 ? (
                      <EmptyState compact framed mood="asleep" title={t`No upgrades yet`} />
                    ) : (
                      <>
                        <TablePanel minWidth={780} className="activity-upgrade-history-table">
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
                                      <SeriesCell seriesId={first.seriesId} title={first.seriesTitle} coverUrl={first.seriesCoverUrl} detail={chapterRowLabel(first)} />
                                    </Table.Td>
                                    <Table.Td>
                                      <Text size="sm" c="var(--ink-3)">{snapshotTransitionText(renderLabel, sourceLabel, first.before, first.after)}</Text>
                                    </Table.Td>
                                    <WhenCell value={first.createdAt} />
                                    <Table.Td>
                                      <RevertCell
                                        reverted={!!first.revertedAt}
                                        trashAvailable={first.trashAvailable}
                                        loading={revertingRow === first.id}
                                        disabled={revertBusy && revertingRow !== first.id}
                                        onRevert={() => revertUpgradeRow(first.id)}
                                      />
                                    </Table.Td>
                                  </Table.Tr>
                                )
                              }
                              const expanded = expandedGroups.has(groupId)
                              const fileCount = Math.max(first.groupSize, entry.rows.length)
                              const filesText = plural(fileCount, { one: '# file', other: '# files' })
                              const { fileName } = first
                              return (
                                <Fragment key={entry.key}>
                                  <Table.Tr>
                                    <Table.Td>
                                      <Group gap={6} wrap="nowrap" justify="space-between">
                                        <SeriesCell
                                          seriesId={first.seriesId}
                                          title={first.seriesTitle}
                                          coverUrl={first.seriesCoverUrl}
                                          detail={<span style={{ overflowWrap: 'anywhere' }}><Trans>{fileName} replaced {filesText}</Trans></span>}
                                        />
                                        <ActionIcon
                                          variant="subtle" color="var(--neutral)" size="sm"
                                          onClick={() => toggleGroup(groupId)}
                                          aria-label={expanded ? t`Hide replaced files` : t`Show replaced files`}
                                          aria-expanded={expanded}
                                        >
                                          {expanded ? <IconChevronDown size={16} /> : <IconChevronRight size={16} />}
                                        </ActionIcon>
                                      </Group>
                                    </Table.Td>
                                    <Table.Td>
                                      <Text size="sm" c="var(--ink-3)">{snapshotLabel(renderLabel, sourceLabel, first.after)}</Text>
                                    </Table.Td>
                                    <WhenCell value={first.createdAt} />
                                    <Table.Td>
                                      <RevertCell
                                        reverted={entry.rows.every((r) => r.revertedAt)}
                                        trashAvailable={entry.rows.every((r) => r.trashAvailable)}
                                        loading={revertingGroup === groupId}
                                        disabled={revertBusy && revertingGroup !== groupId}
                                        onRevert={() => revertGroupRow(groupId)}
                                      />
                                    </Table.Td>
                                  </Table.Tr>
                                  {expanded && entry.rows.map((row) => (
                                    <Table.Tr key={row.id}>
                                      <Table.Td colSpan={2} className="series-cell-indent">
                                        <Text size="xs" c="var(--ink-3)" className="tnum">
                                          <MetaList inline items={[chapterRowLabel(row), snapshotLabel(renderLabel, sourceLabel, row.before)]} />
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
                        </TablePanel>
                        <Pager total={upgradeHistoryPageCount} value={upgradeHistoryPage} onChange={setUpgradeHistoryPage} />
                      </>
                    )}
                  </Stack>

                  <Stack gap="sm">
                    <SectionHeader icon={IconTarget} title={t`Cutoff unmet`} count={upgradesSummary.profilesConfigured ? cutoffUnmet?.total : undefined} />
                    {!cutoffUnmet ? (
                      cutoffUnmetQuery.isError ? <LoadFailed query={cutoffUnmetQuery} /> : <TableSkeleton columns={5} rows={4} />
                    ) : !upgradesSummary.profilesConfigured ? (
                      <EmptyState
                        compact framed mood="asking"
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
                      <EmptyState compact framed mood="pleased" title={t`Every file meets its cutoff`} />
                    ) : (
                      <>
                        <TablePanel minWidth={780} className="activity-upgrades-table">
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
                                    <SeriesCell seriesId={row.seriesId} title={row.seriesTitle} coverUrl={row.seriesCoverUrl} detail={chapterRowLabel(row)} small />
                                  </Table.Td>
                                  <Table.Td><FileQualityBadge quality={row.quality} /></Table.Td>
                                  <Table.Td data-priority="low">
                                    <Text size="sm" c="var(--ink-3)" className="tnum">{row.quality.score ?? '-'}</Text>
                                  </Table.Td>
                                  <Table.Td data-priority="low">
                                    <Tooltip label={t`Cutoff: ${cutoffLabel}`}>
                                      <Text size="sm" c="var(--ink-3)" lineClamp={1}>{row.profileName}</Text>
                                    </Tooltip>
                                  </Table.Td>
                                  <Table.Td data-priority="low">
                                    <Text size="xs" c="var(--ink-3)" lineClamp={1} style={{ wordBreak: 'break-all' }}>{row.fileName}</Text>
                                  </Table.Td>
                                </Table.Tr>
                              )
                            })}
                          </Table.Tbody>
                        </TablePanel>
                        <Pager total={upgradesPageCount} value={upgradesPage} onChange={setUpgradesPage} />
                      </>
                    )}
                  </Stack>
                </>
              )}
            </Stack>
          )}
        </Tabs.Panel>
      </Tabs>
    </SurfaceFrame>
  )
}
