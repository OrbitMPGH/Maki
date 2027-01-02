import { useState, type ReactNode } from 'react'
import { Checkbox, Stack, Text } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { ApiError } from '../api/client'
import { useFailedQueueGroups, useRemoveFailedQueue } from '../api/hooks'
import { matchesFailure, TORRENT_SOURCE, type FailedFilter } from '../api/queue'
import type { QueueFailureGroupDto } from '../api/types'
import { notifications } from '../lib/toast'
import { ConfirmDialog } from './ui/ConfirmDialog'

/** Other rows match the filter than the question counted. */
const isChanged = (error: Error) => error instanceof ApiError && error.status === 409

const tellNotRemoved = (error: Error) => {
  notifications.show(
    isChanged(error)
      ? { message: error.message, color: 'var(--warn)' }
      : { message: now`Couldn't remove the failed downloads`, color: 'var(--danger)' },
  )
}

const sum = (groups: QueueFailureGroupDto[], of: (group: QueueFailureGroupDto) => number) =>
  groups.reduce((total, group) => total + of(group), 0)

/**
 * Removing failed rows by reason and source. The request names a filter, not rows, so it carries what the question
 * counted: when other rows match by now the server removes nothing and says so, and the new number waits for a
 * fresh confirm.
 */
function useRemoveFailed(filter: FailedFilter, enabled: boolean) {
  const { data: groups, refetch } = useFailedQueueGroups(enabled)
  const remove = useRemoveFailedQueue(tellNotRemoved)
  const matching = (groups ?? []).filter((g) => matchesFailure(g, filter))
  const count = groups ? sum(matching, (g) => g.count) : undefined

  const run = (blockReleases: boolean | undefined, onRemoved: () => void) => {
    if (count === undefined) return
    remove.mutate(
      {
        reason: filter.reason ?? undefined,
        source: filter.source ?? undefined,
        blockReleases,
        expected: { count, idSum: sum(matching, (g) => g.idSum ?? 0) },
      },
      {
        onSuccess: ({ affected }) => {
          notifications.show({
            message: plural(affected, { one: 'Removed # failed download', other: 'Removed # failed downloads' }),
          })
          onRemoved()
        },
        onError: (error) => {
          if (isChanged(error)) void refetch()
        },
      },
    )
  }

  return {
    count,
    includesReleases: matching.some((g) => g.sourceName === TORRENT_SOURCE || (g.releases ?? 0) > 0),
    pending: remove.isPending,
    run,
  }
}

/** The question before failed rows leave the queue: how many go, and whether their releases stay blocked. */
export function RemoveFailedDialog({
  opened,
  onClose,
  onRemoved,
  filter,
  context,
  children,
}: {
  opened: boolean
  onClose: () => void
  /** Called once they are gone, before the window closes. */
  onRemoved?: () => void
  filter: FailedFilter
  /** Which failures these are, when the filter was picked elsewhere. */
  context?: ReactNode
  /** Fields to narrow the filter with. With them the footer repeats the count, which changes with every pick. */
  children?: ReactNode
}) {
  const { t } = useLingui()
  const [blockReleases, setBlockReleases] = useState(true)
  const { count: matchingCount, includesReleases, pending, run } = useRemoveFailed(filter, opened)
  const close = () => {
    setBlockReleases(true)
    onClose()
  }

  return (
    <ConfirmDialog
      opened={opened}
      onClose={close}
      title={
        matchingCount === undefined ? (
          <Trans>Remove failed downloads?</Trans>
        ) : (
          <Plural value={matchingCount} one="Remove # failed download?" other="Remove # failed downloads?" />
        )
      }
      context={context}
      status={
        children && matchingCount !== undefined ? (
          <Plural value={matchingCount} one="# failed download matches" other="# failed downloads match" />
        ) : undefined
      }
      confirmLabel={
        matchingCount === undefined ? <Trans>Remove</Trans> : <Plural value={matchingCount} one="Remove # download" other="Remove # downloads" />
      }
      confirmDisabled={!matchingCount}
      loading={pending}
      onConfirm={() =>
        run(includesReleases ? blockReleases : undefined, () => {
          onRemoved?.()
          close()
        })
      }
    >
      <Stack gap="sm">
        <Text size="sm">
          <Trans>The failure details go too. This can't be undone.</Trans>
        </Text>
        {children}
        {includesReleases && (
          <Checkbox
            checked={blockReleases}
            onChange={(e) => setBlockReleases(e.currentTarget.checked)}
            label={t`Don't grab removed releases again`}
          />
        )}
      </Stack>
    </ConfirmDialog>
  )
}
