import { useEffect, useMemo, useState } from 'react'
import { t as now } from '@lingui/core/macro'
import { notifications } from '../../lib/toast'
import {
  isVolumeSearchStarted,
  useCutoffUnmet,
  useRunUpgradeScan,
  useTorrentProposals,
  useUpgradeHistory,
  useUpgradeSettings,
  useUpgradesSummary,
  useVolumeSearch,
  volumeSearchResultText,
  type UpgradeHistoryRowDto,
} from '../../api/upgrades'
import { ApiError } from '../../api/client'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import type { ActivityTab } from './shared'

const UPGRADES_PAGE_SIZE = 25

const UPGRADE_HISTORY_PAGE_SIZE = 25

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

/** What the Upgrades tab holds. The page calls it, so all of it stays while another tab is open. */
export function useUpgradesTab(tab: ActivityTab) {
  const renderLabel = useLabel()
  const { can } = useAuth()
  const isAdmin = can('Admin')
  const runScan = useRunUpgradeScan()
  const runVolumeSearch = useVolumeSearch()
  const canDownload = can('DownloadChapters')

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
    if (upgradeHistoryPageCount > 0 && upgradeHistoryPage > upgradeHistoryPageCount) {
      setUpgradeHistoryPage(upgradeHistoryPageCount)
    }
  }, [upgradeHistoryPageCount, upgradeHistoryPage])

  return {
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
    pendingProposals,
    runUpgradeScan,
    runUpgradeVolumeSearch,
  }
}

export type UpgradesTabState = ReturnType<typeof useUpgradesTab>
