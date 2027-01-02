import { Fragment, memo, useCallback, useMemo, useRef, useState, type RefObject } from 'react'
import { ActionIcon, Badge, Group, Pagination, Skeleton, Stack, Table, Text, VisuallyHidden } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, t as now, plural } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { ListToolbar } from '../../components/ui/ListToolbar'
import { FilterMenuButton, FilterToggleButton } from '../../components/ListControls'
import { IconArrowBackUp, IconChevronDown, IconChevronRight, IconHistory, IconListCheck, IconStack } from '../../lib/icons'
import type { QueueHistoryEntryDto, QueueHistoryStatusFilter, QueueItemDto } from '../../api/types'
import { EmptyState } from '../../components/ui/EmptyState'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { Panel } from '../../components/ui/Panel'
import { SkeletonSwap } from '../../components/ui/SkeletonSwap'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { StatusDot } from '../../components/ui/StatusDot'
import { TagChip } from '../../components/ui/TagChip'
import { queueStatusVisual, statusToken } from '../../components/ui/status'
import { queueItemLabel, queueOriginOrUnknown } from '../../api/queue'
import { useLabel } from '../../i18n-context'
import { listRow, useListKeys, type ListPane, type ListRowState } from '../../lib/useListKeys'
import { useSourceLabel } from '../../sourceLabels'
import { formatTime } from '../../format'
import { Tooltip } from '../../components/ui/Tooltip'
import { upgradeRejectionText, upgradeTransitionLabel } from './shared'
import { byChapter, historyKey, historyRunRange, historyRunStatus, revertOf, sourceCounts } from './historyRuns'
import { HistoryPane } from './HistoryPane'
import { ChapterClusters, LoadFailed } from './parts'
import { HISTORY_PAGE_SIZE, type HistoryListState } from './useHistoryList'
import type { RevertUpgrades } from './useRevertUpgrades'

const HISTORY_FILTERS: { value: QueueHistoryStatusFilter; label: MessageDescriptor }[] = [
  { value: 'all', label: msg`All` },
  { value: 'completed', label: msg`Completed` },
  { value: 'cancelled', label: msg`Cancelled` },
  { value: 'upgrades', label: msg`Upgrades` },
]

/**
 * A run's chapters as chips in chapter order. A chapter from a source other than the run's main one gets a dashed
 * edge; its tooltip names the source.
 */
function HistoryRunChips({ items, mainSource }: { items: QueueItemDto[]; mainSource: string }) {
  const sourceLabel = useSourceLabel()
  return (
    <div className="history-run-chips">
      <ChapterClusters
        items={byChapter(items)}
        chip={(item) => {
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
        }}
      />
    </div>
  )
}

function SourceCell({ name, badge, below }: { name: string; badge: string | null; below: string | null }) {
  return (
    <Table.Td data-priority="low">
      <Stack gap={2}>
        <Group gap={4} wrap="nowrap">
          <Text size="sm" c="var(--ink-3)" truncate>
            {name}
          </Text>
          {badge && (
            <Badge size="sm" variant="light" color="var(--info)" style={{ flexShrink: 0 }}>
              {badge}
            </Badge>
          )}
        </Group>
        {below && (
          <Text size="xs" c="var(--ink-3)" truncate data-tip={below}>
            {below}
          </Text>
        )}
      </Stack>
    </Table.Td>
  )
}

function FinishedCell({ at }: { at: string | null }) {
  return (
    <Table.Td data-priority="low">
      <Text size="xs" c="var(--ink-3)" truncate>
        {at ? <TimeAgo value={at} /> : '-'}
      </Text>
    </Table.Td>
  )
}

/** One download. `nested` is an upgrade of an opened run, which stands under the run's own row. */
const HistoryItemRow = memo(function HistoryItemRow({
  item: q,
  row,
  nested = false,
  revert,
}: {
  item: QueueItemDto
  row?: ListRowState
  nested?: boolean
  revert: RevertUpgrades
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const visual = queueStatusVisual(q.status)
  const isUpgradeOrigin = queueOriginOrUnknown(q.origin) === 'upgrade'
  const rejectionText = q.upgrade ? upgradeRejectionText(renderLabel, q.upgrade) : null
  const target = revertOf(q)
  const reverting = target !== null && (target.group ? revert.revertingGroup === target.group : revert.revertingRow === target.row)
  return (
    <Table.Tr {...(nested ? undefined : listRow(q.id, row))}>
      {nested ? (
        <Table.Td className="series-line-indent">
          <Text size="xs" c="var(--ink-3)" truncate>
            {queueItemLabel(q)}
          </Text>
        </Table.Td>
      ) : (
        <Table.Td>
          <SeriesLine title={q.seriesTitle} titleLines={1} link={false} coverUrl={q.seriesCoverUrl} meta={[queueItemLabel(q)]} />
        </Table.Td>
      )}
      <SourceCell
        name={sourceLabel(q.sourceName)}
        badge={!q.upgrade ? null : isUpgradeOrigin ? t`Upgrade` : q.upgrade.force ? t`Replace` : null}
        below={q.upgrade ? upgradeTransitionLabel(renderLabel, sourceLabel, q.upgrade) : null}
      />
      <Table.Td>
        <StatusDot tone={rejectionText ? 'warn' : statusToken(visual.color)} data-tip={rejectionText ?? undefined}>
          {rejectionText ?? renderLabel(visual.label)}
        </StatusDot>
      </Table.Td>
      <FinishedCell at={q.completedAt} />
      <Table.Td>
        {target?.state === 'reverted' && (
          <Text size="xs" c="var(--ink-3)">
            <Trans>Reverted</Trans>
          </Text>
        )}
        {target?.state === 'gone' && (
          <Text size="xs" c="var(--ink-3)">
            <Trans>Old copy gone</Trans>
          </Text>
        )}
        {target?.state === 'open' && (
          <Tooltip label={t`Revert this upgrade`}>
            <ActionIcon
              variant="subtle"
              color="var(--neutral)"
              disabled={revert.revertBusy && !reverting}
              loading={reverting}
              onClick={() => (target.group ? revert.revertGroupRow(target.group) : revert.revertUpgradeRow(target.row!))}
              aria-label={t`Revert this upgrade`}
            >
              <IconArrowBackUp size={16} />
            </ActionIcon>
          </Tooltip>
        )}
      </Table.Td>
    </Table.Tr>
  )
})

/** One series' burst of downloads. Its chevron opens the chapters under it. */
const HistoryRunRow = memo(function HistoryRunRow({
  entry,
  row,
  expanded,
  onToggle,
  revert,
}: {
  entry: QueueHistoryEntryDto
  row: ListRowState
  expanded: boolean
  onToggle: (key: number) => void
  revert: RevertUpgrades
}) {
  const { t } = useLingui()
  const sourceLabel = useSourceLabel()
  const key = historyKey(entry)
  const [first] = entry.items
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
    <Fragment>
      <Table.Tr {...listRow(key, row)}>
        <Table.Td>
          <SeriesLine
            title={first.seriesTitle}
            titleLines={1}
            link={false}
            coverUrl={first.seriesCoverUrl}
            meta={[historyRunRange(entry.items)]}
            pills={
              <Badge size="sm" variant="light" color="var(--neutral)">
                {plural(count, { one: '# chapter', other: '# chapters' })}
              </Badge>
            }
          />
        </Table.Td>
        <SourceCell
          name={sourceLabel(mainSource)}
          badge={first.upgrade ? t`Upgrade` : null}
          below={others.length > 0 ? others.join(', ') : null}
        />
        <Table.Td>
          <StatusDot tone={status.tone} data-tip={status.text}>
            {status.text}
          </StatusDot>
        </Table.Td>
        <FinishedCell at={first.completedAt} />
        <Table.Td>
          <ActionIcon
            variant="subtle"
            color="var(--neutral)"
            onClick={() => onToggle(key)}
            aria-label={t`Chapters of ${runTitle}`}
            aria-expanded={expanded}
          >
            {expanded ? <IconChevronDown size={16} /> : <IconChevronRight size={16} />}
          </ActionIcon>
        </Table.Td>
      </Table.Tr>
      {expanded &&
        (first.upgrade ? (
          entry.items.map((q) => <HistoryItemRow key={q.id} item={q} nested revert={revert} />)
        ) : (
          <Table.Tr className="history-run-detail">
            <Table.Td colSpan={5} className="series-line-indent">
              <HistoryRunChips items={entry.items} mainSource={mainSource} />
            </Table.Td>
          </Table.Tr>
        ))}
    </Fragment>
  )
})

const NO_ENTRIES: QueueHistoryEntryDto[] = []

/**
 * Everything the queue has finished, one row per run of chapters or one per chapter. A picked row opens in the
 * side column. Left out until something has finished.
 */
export function QueueHistory({
  ref,
  list,
  revert: revertState,
}: {
  ref: RefObject<HTMLElement | null>
  list: HistoryListState
  revert: RevertUpgrades
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const {
    historyPage,
    setHistoryPage,
    historyStatus,
    setHistoryStatus,
    historySearch,
    setHistorySearch,
    debouncedHistorySearch,
    groupHistory,
    changeGroupHistory,
    historyQuery,
    history,
    historyPageCount,
    historyFiltered,
    expandedRuns,
    toggleRun,
  } = list

  // The same object while nothing about it changes, so an arrow key draws two rows and not the page.
  const { revertBusy, revertingRow, revertingGroup } = revertState
  const latest = useRef(revertState)
  latest.current = revertState
  const revert = useMemo<RevertUpgrades>(
    () => ({
      revertBusy,
      revertingRow,
      revertingGroup,
      revertUpgradeRow: (id) => latest.current.revertUpgradeRow(id),
      revertGroupRow: (id) => latest.current.revertGroupRow(id),
    }),
    [revertBusy, revertingRow, revertingGroup],
  )
  const toggle = useRef(toggleRun)
  toggle.current = toggleRun
  const onToggle = useCallback((key: number) => toggle.current(key), [])

  const entries = history?.entries ?? NO_ENTRIES
  const keys = useMemo(() => entries.map(historyKey), [entries])
  const [picked, setPicked] = useState<number | null>(null)
  const pane = useRef<ListPane>(null)
  const keysOfList = useListKeys({
    keys,
    picked,
    onPick: setPicked,
    onEdge: (by) => {
      if (historyPage + by < 1 || historyPage + by > historyPageCount) return false
      setHistoryPage(historyPage + by)
    },
    stale: historyQuery.isPlaceholderData,
    pane,
  })
  // The picked download may be on another page by now, or pushed there by new ones.
  const [last, setLast] = useState<QueueHistoryEntryDto | null>(null)
  const at = picked === null ? -1 : keys.indexOf(picked)
  const entry = at >= 0 ? entries[at] : last && historyKey(last) === picked ? last : null
  if (entry && entry !== last) setLast(entry)

  // Rows from before a cleared filter are no answer yet.
  if (history?.total === 0 && !historyFiltered && !historyQuery.isPlaceholderData) return null

  return (
    <>
      <section ref={ref} className="activity-target queue-history">
        <SectionHeader icon={IconHistory} title={t`History`} />
        <SkeletonSwap
          loading={!history && !historyQuery.isError}
          skeleton={
            <Stack gap="sm">
              <Skeleton h={36} w="min(26rem, 80%)" radius="sm" aria-hidden />
              <TableSkeleton columns={5} rowHeight={65} />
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
            ) : null
          ) : (
            <>
              <Panel p={0} className="table-panel">
                <Table className="panel-table activity-history-table" verticalSpacing="sm" layout="fixed">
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
                  <Table.Tbody {...keysOfList.listProps}>
                    {entries.map((one) => {
                      const key = historyKey(one)
                      return one.items.length === 1 ? (
                        <HistoryItemRow key={key} item={one.items[0]} row={keysOfList.rowState(key)} revert={revert} />
                      ) : (
                        <HistoryRunRow
                          key={key}
                          entry={one}
                          row={keysOfList.rowState(key)}
                          expanded={expandedRuns.has(key)}
                          onToggle={onToggle}
                          revert={revert}
                        />
                      )
                    })}
                  </Table.Tbody>
                </Table>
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
      </section>
      <HistoryPane
        ref={pane}
        entry={entry}
        opened={picked !== null}
        itemKey={picked}
        onClose={() => setPicked(null)}
        returnFocus={keysOfList.focus}
        revert={revert}
        foot={{
          at: at < 0 ? undefined : (historyPage - 1) * HISTORY_PAGE_SIZE + at + 1,
          total: history?.total ?? 0,
          onStep: keysOfList.step,
        }}
      />
    </>
  )
}
