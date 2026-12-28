import { t as now } from '@lingui/core/macro'
import { notifications } from '../../lib/toast'
import { useRevertUpgrade, useRevertUpgradeGroup } from '../../api/upgrades'
import { ApiError } from '../../api/client'

/** Putting an upgraded file back. One for the page: the history and the Upgrades tab both offer it. */
export function useRevertUpgrades() {
  const revertUpgrade = useRevertUpgrade()
  const revertGroup = useRevertUpgradeGroup()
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

  return {
    revertUpgradeRow,
    revertGroupRow,
    revertBusy,
    revertingRow,
    revertingGroup,
  }
}

export type RevertUpgrades = ReturnType<typeof useRevertUpgrades>
