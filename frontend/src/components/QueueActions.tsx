import { useMemo, useState } from 'react'
import { Button, Select, Stack } from '@mantine/core'
import { IconRefresh, IconTrash } from '../lib/icons'
import { notifications } from '../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import {
  useFailedQueueGroups,
  useRetryFailedQueue,
} from '../api/hooks'
import { matchesFailure, queueFailureKeyLabel, TORRENT_SOURCE } from '../api/queue'
import type { QueueFailedAction } from '../api/types'
import { useLabel } from '../i18n-context'
import { usePhoneWidth } from '../lib/phoneWidth'
import { useSourceLabel } from '../sourceLabels'
import { OverflowButton } from './ui/OverflowButton'
import { Menu } from './ui/Menu'
import { Modal } from './ui/Modal'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { usePaletteActions, type PaletteAction } from './palette/paletteActions'
import { RemoveFailedDialog } from './RemoveFailedDialog'

type Mode = 'retry' | 'remove'

const RETRY_WORDS = msg({
  message: 'retry, retry failed, try again, failed',
  comment: 'Words typed into the search window, separated by commas.',
})

const retried = (affected: number) =>
  affected > 0
    ? plural(affected, { one: 'Retrying # failed download', other: 'Retrying # failed downloads' })
    : now`Nothing to retry`

/** Retry in the search window, for every failed row there is. */
function useRetryPaletteAction(failed: number) {
  const { t, i18n } = useLingui()
  const { mutateAsync: retry } = useRetryFailedQueue({ silent: true })
  usePaletteActions(
    useMemo((): PaletteAction[] => {
      if (failed === 0) return []
      return [
        {
          id: 'retry-failed',
          words: `${i18n._(RETRY_WORDS)},retry, retry failed, try again, failed`.split(',').map((word) => word.trim()),
          title: t`Retry failed downloads`,
          state: plural(failed, { one: '# failed download', other: '# failed downloads' }),
          icon: IconRefresh,
          allowed: true,
          run: async () => ({ did: retried((await retry({})).affected) }),
        },
      ]
    }, [failed, retry, t, i18n]),
  )
}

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
  const { data: groups } = useFailedQueueGroups()
  const retry = useRetryFailedQueue({ silent: true })

  const [mode, setMode] = useState<Mode | null>(null)
  const [reason, setReason] = useState<string | null>(null)
  const [source, setSource] = useState<string | null>(null)

  const all = useMemo(() => groups ?? [], [groups])
  const reasonKeys = useMemo(
    () => [...new Set(all.map((g) => g.reasonKey).filter((k): k is string => k !== null))],
    [all],
  )
  const sources = useMemo(() => [...new Set(all.map((g) => g.sourceName))], [all])

  // A torrent grab is not resubmitted by a retry, so it is not part of what one would act on.
  const toRetry = all.filter((g) => matchesFailure(g, { reason, source }) && g.sourceName !== TORRENT_SOURCE)
  const matchingCount = toRetry.reduce((sum, g) => sum + g.count, 0)

  const total = all.reduce((sum, g) => sum + g.count, 0)
  const retryable = all.some((g) => g.sourceName !== TORRENT_SOURCE)
  useRetryPaletteAction(all.reduce((sum, g) => (g.sourceName === TORRENT_SOURCE ? sum : sum + g.count), 0))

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
  }

  const runRetry = (action: QueueFailedAction) =>
    retry.mutate(action, {
      onSuccess: ({ affected }) => {
        notifications.show({
          message: retried(affected),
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
      <RemoveFailedDialog opened={mode === 'remove'} onClose={close} filter={{ reason, source }}>
        {pickers || undefined}
      </RemoveFailedDialog>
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
