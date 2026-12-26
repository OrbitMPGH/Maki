import { useMemo, useState } from 'react'
import { Button, Checkbox, Menu, Modal, Select, Stack, Text } from '@mantine/core'
import { IconRefresh, IconTrash } from '../lib/icons'
import { notifications } from '../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import {
  useFailedQueueGroups,
  useRemoveFailedQueue,
  useRetryFailedQueue,
} from '../api/hooks'
import { queueFailureKeyLabel } from '../api/queue'
import type { QueueFailedAction, QueueFailureGroupDto } from '../api/types'
import { useLabel } from '../i18n-context'
import { usePhoneWidth } from '../lib/phoneWidth'
import { useSourceLabel } from '../sourceLabels'
import { OverflowButton } from './ui/OverflowButton'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { ConfirmDialog } from './ui/ConfirmDialog'

type Mode = 'retry' | 'remove'

const TORRENT_SOURCE = 'torrent'

/**
 * Activity's bulk queue actions: Retry for the Failed rows in view, and the destructive ones (Remove
 * failed, Clear queue) behind a menu so the header isn't a row of red buttons at rest. Retry and
 * Remove can narrow to one failure reason or source. A phone keeps Retry behind the menu too.
 */
export function QueueActions({ onClearQueue }: { onClearQueue?: () => void }) {
  const { t } = useLingui()
  const phone = usePhoneWidth()
  const renderLabel = useLabel()
  const sourceLabel = useSourceLabel()
  const { data: groups, refetch: refetchGroups } = useFailedQueueGroups()
  const retry = useRetryFailedQueue()
  const remove = useRemoveFailedQueue()

  const [mode, setMode] = useState<Mode | null>(null)
  const [reason, setReason] = useState<string | null>(null)
  const [source, setSource] = useState<string | null>(null)
  const [blockReleases, setBlockReleases] = useState(true)

  const all = useMemo(() => groups ?? [], [groups])
  const reasonKeys = useMemo(
    () => [...new Set(all.map((g) => g.reasonKey).filter((k): k is string => k !== null))],
    [all],
  )
  const sources = useMemo(() => [...new Set(all.map((g) => g.sourceName))], [all])

  const matches = (g: QueueFailureGroupDto, m: Mode | null) =>
    (reason === null || g.reasonKey === reason) &&
    (source === null || g.sourceName === source) &&
    // A torrent grab is not resubmitted by a retry, so it is not part of what one would act on.
    (m !== 'retry' || g.sourceName !== TORRENT_SOURCE)
  const matching = all.filter((g) => matches(g, mode))
  const matchingCount = matching.reduce((sum, g) => sum + g.count, 0)
  const includesReleases = matching.some((g) => g.sourceName === TORRENT_SOURCE || (g.releases ?? 0) > 0)

  const total = all.reduce((sum, g) => sum + g.count, 0)
  const retryable = all.some((g) => g.sourceName !== TORRENT_SOURCE)

  // Reasons the chosen source has failed with, and the other way round, so the two lists never
  // offer a pair that matches nothing.
  const reasonOptions = reasonKeys
    .filter((k) => all.some((g) => g.reasonKey === k && (source === null || g.sourceName === source)))
    .map((k) => ({ value: k, label: queueFailureKeyLabel(k, renderLabel) }))
  const sourceOptions = sources
    .filter((s) => all.some((g) => g.sourceName === s && (reason === null || g.reasonKey === reason)))
    .map((s) => ({ value: s, label: sourceLabel(s) }))

  const filter = (): QueueFailedAction => ({
    reason: reason ?? undefined,
    source: source ?? undefined,
  })

  const close = () => {
    setMode(null)
    setReason(null)
    setSource(null)
    setBlockReleases(true)
  }

  const runRetry = (action: QueueFailedAction) =>
    retry.mutate(action, {
      onSuccess: ({ affected }) => {
        notifications.show({
          message:
            affected > 0
              ? plural(affected, { one: 'Retrying # failed download', other: 'Retrying # failed downloads' })
              : now`Nothing to retry`,
          color: affected > 0 ? 'var(--ok)' : undefined,
        })
        close()
      },
      onError: () => notifications.show({ message: now`Couldn't retry the failed downloads`, color: 'var(--danger)' }),
    })

  const openRetry = () => {
    // One reason on one source leaves nothing to choose between.
    if (reasonKeys.length <= 1 && sources.length <= 1) {
      runRetry({})
      return
    }
    setMode('retry')
  }

  // The request names a filter, not rows, and the groups poll every few seconds: failures that landed
  // since would go too. Checked again first, and a count that moved is shown for a fresh confirm.
  const [checking, setChecking] = useState(false)
  const runRemove = async () => {
    setChecking(true)
    const fresh = (await refetchGroups()).data
    setChecking(false)
    if (fresh === undefined) return
    const freshCount = fresh.filter((g) => matches(g, 'remove')).reduce((sum, g) => sum + g.count, 0)
    if (freshCount !== matchingCount) return
    remove.mutate(
      { ...filter(), blockReleases: includesReleases ? blockReleases : undefined },
      {
        onSuccess: ({ affected }) => {
          notifications.show({
            message: plural(affected, { one: 'Removed # failed download', other: 'Removed # failed downloads' }),
          })
          close()
        },
        onError: () => notifications.show({ message: now`Couldn't remove the failed downloads`, color: 'var(--danger)' }),
      },
    )
  }

  const showPickers = reasonOptions.length > 1 || sourceOptions.length > 1 || reason !== null || source !== null

  const pickers = showPickers && (
    <>
      <Select
        label={t`Reason`}
        placeholder={t`All reasons`}
        data={reasonOptions}
        value={reason}
        onChange={setReason}
        clearable
        allowDeselect
        comboboxProps={{ withinPortal: true }}
      />
      <Select
        label={t`Source`}
        placeholder={t`All sources`}
        data={sourceOptions}
        value={source}
        onChange={setSource}
        clearable
        allowDeselect
        comboboxProps={{ withinPortal: true }}
      />
    </>
  )
  const status = <Plural value={matchingCount} one="# failed download matches" other="# failed downloads match" />

  const dialog = (
    <>
      <Modal
        opened={mode === 'retry'}
        onClose={close}
        centered
        title={
          <ModalHeading
            title={<Trans>Retry failed downloads</Trans>}
            description={<Trans>Ignores the automatic retry limit.</Trans>}
          />
        }
      >
        <Stack gap="sm">
          {pickers}
          <ModalFooter status={status}>
            <Button variant="default" onClick={close}>
              <Trans>Cancel</Trans>
            </Button>
            <Button loading={retry.isPending} disabled={matchingCount === 0} onClick={() => runRetry(filter())}>
              <Trans>Retry</Trans>
            </Button>
          </ModalFooter>
        </Stack>
      </Modal>
      <ConfirmDialog
        opened={mode === 'remove'}
        onClose={close}
        title={
          <Plural value={matchingCount} one="Remove # failed download?" other="Remove # failed downloads?" />
        }
        status={showPickers ? status : undefined}
        confirmLabel={<Plural value={matchingCount} one="Remove # download" other="Remove # downloads" />}
        confirmDisabled={matchingCount === 0}
        loading={remove.isPending || checking}
        onConfirm={() => void runRemove()}
      >
        <Stack gap="sm">
          <Text size="sm">
            <Trans>They leave the queue with their failure details. This can't be undone.</Trans>
          </Text>
          {pickers}
          {includesReleases && (
            <Checkbox
              checked={blockReleases}
              onChange={(e) => setBlockReleases(e.currentTarget.checked)}
              label={t`Don't grab removed releases again`}
            />
          )}
        </Stack>
      </ConfirmDialog>
    </>
  )

  if (total === 0 && !onClearQueue) return null

  return (
    <>
      {retryable && !phone && (
        <Button variant="default" leftSection={<IconRefresh size={16} />} loading={retry.isPending} onClick={openRetry}>
          <Trans>Retry failed</Trans>
        </Button>
      )}
      <Menu position="bottom-end" withinPortal>
        <Menu.Target>
          <OverflowButton variant="default" size="input-sm" aria-label={t`More queue actions`} />
        </Menu.Target>
        <Menu.Dropdown>
          {retryable && phone && (
            <Menu.Item leftSection={<IconRefresh size={16} />} disabled={retry.isPending} onClick={openRetry}>
              <Trans>Retry failed</Trans>
            </Menu.Item>
          )}
          {total > 0 && (
            <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => setMode('remove')}>
              <Trans>Remove failed</Trans>
            </Menu.Item>
          )}
          {onClearQueue && (
            <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={onClearQueue}>
              <Trans>Clear queue</Trans>
            </Menu.Item>
          )}
        </Menu.Dropdown>
      </Menu>
      {dialog}
    </>
  )
}
