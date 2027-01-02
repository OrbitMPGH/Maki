import { Fragment } from 'react'
import { ActionIcon, Anchor, Button, Group, Pagination, Stack, Table, Text, VisuallyHidden } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  IconArrowBackUp,
  IconChevronDown,
  IconChevronRight,
  IconCircleArrowUp,
  IconPackage,
  IconRefresh,
  IconSearch,
  IconTarget,
} from '../../lib/icons'
import { QUALITY_TIER_LABELS } from '../../api/upgrades'
import { FileQualityBadge } from '../../components/series/FileQualityBadge'
import { TorrentProposalCard } from '../../components/upgrades/TorrentProposalCard'
import { EmptyState } from '../../components/ui/EmptyState'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { Panel } from '../../components/ui/Panel'
import { SkeletonSwap } from '../../components/ui/SkeletonSwap'
import { TableSkeleton } from '../../components/ui/TableSkeleton'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { useLabel } from '../../i18n-context'
import { useSourceLabel } from '../../sourceLabels'
import { formatBytes, formatCalendarDate } from '../../format'
import { MetaList } from '../../components/ui/MetaList'
import { Tooltip } from '../../components/ui/Tooltip'
import { chapterRowLabel, snapshotLabel, snapshotTransitionText } from './shared'
import { LoadFailed } from './parts'
import type { UpgradesTabState } from './useUpgradesTab'
import type { RevertUpgrades } from './useRevertUpgrades'

/** Files that were replaced by better ones, and those that still wait for one. */
export function UpgradesTab({ list, revert }: { list: UpgradesTabState; revert: RevertUpgrades }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const {
    isAdmin,
    runScan,
    runVolumeSearch,
    upgradesPage,
    setUpgradesPage,
    upgradesSummaryQuery,
    upgradesSummary,
    upgradeSettings,
    cutoffUnmetQuery,
    cutoffUnmet,
    upgradesPageCount,
    upgradeHistoryPage,
    setUpgradeHistoryPage,
    upgradeHistoryQuery,
    upgradeHistory,
    upgradeHistoryPageCount,
    historyEntries,
    expandedGroups,
    toggleGroup,
    proposals,
    upgradesUnset,
    upgradesQuiet,
    runUpgradeScan,
    runUpgradeVolumeSearch,
  } = list
  const { revertUpgradeRow, revertGroupRow, revertBusy, revertingRow, revertingGroup } = revert

  return (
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
  )
}
