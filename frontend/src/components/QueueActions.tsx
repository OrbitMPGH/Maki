import { useMemo, useState } from 'react'
import { ActionIcon, Button, Checkbox, Menu, Select, Stack, Text } from '@mantine/core'
import { IconDots, IconRefresh, IconTrash } from '../lib/icons'
import { notifications, errToast } from '../lib/toast'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { useFailedQueueGroups, useRemoveFailedQueue, useRetryFailedQueue } from '../api/hooks'
import { queueFailureKeyLabel } from '../api/queue'
import type { QueueFailedAction, QueueFailureGroupDto } from '../api/types'
import { useLabel } from '../i18n-context'
import { useSourceLabel } from '../sourceLabels'
import { ModalFooter } from './ui/ModalShell'
import { ConfirmDialog } from './ui/ConfirmDialog'
import { FormModal } from './FormModal'

type Mode = 'retry' | 'remove'
const TORRENT_SOURCE = 'torrent'

export function QueueActions({ onClearQueue }: { onClearQueue?: () => void }) {
  const { t } = useLingui()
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
  const reasonKeys = useMemo(() => [...new Set(all.map((g) => g.reasonKey).filter((k): k is string => k !== null))], [all])
  const sources = useMemo(() => [...new Set(all.map((g) => g.sourceName))], [all])
  const matches = (g: QueueFailureGroupDto, m: Mode | null) =>
    (reason === null || g.reasonKey === reason) && (source === null || g.sourceName === source) && (m !== 'retry' || g.sourceName !== TORRENT_SOURCE)
  const matching = all.filter((g) => matches(g, mode))
  const matchingCount = matching.reduce((sum, g) => sum + g.count, 0)
  const includesTorrents = matching.some((g) => g.sourceName === TORRENT_SOURCE)
  const total = all.reduce((sum, g) => sum + g.count, 0)
  const retryable = all.some((g) => g.sourceName !== TORRENT_SOURCE)
  // offer a pair that matches nothing.
  const reasonOptions = reasonKeys .filter((k) => all.some((g) => g.reasonKey === k && (source === null || g.sourceName === source)))
    .map((k) => ({ value: k, label: queueFailureKeyLabel(k, renderLabel) }))
  const sourceOptions = sources .filter((s) => all.some((g) => g.sourceName === s && (reason === null || g.reasonKey === reason))) .map((s) => ({ value: s, label: sourceLabel(s) }))
  const filter = (): QueueFailedAction => ({ reason: reason ?? undefined, source: source ?? undefined })
  const close = () => { setMode(null); setReason(null); setSource(null); setBlockReleases(true) }
  const runRetry = (action: QueueFailedAction) =>
    retry.mutate(action, {
      onSuccess: ({ affected }) => {
        notifications.show({
          message: affected > 0 ? plural(affected, { one: 'Retrying # failed download', other: 'Retrying # failed downloads' }) : now`Nothing to retry`,
          color: affected > 0 ? 'var(--ok)' : undefined,
        })
        close()
      },
      onError: () => errToast(now`Couldn't retry the failed downloads`),
    })
  const openRetry = () => {
    if (reasonKeys.length <= 1 && sources.length <= 1) { runRetry({}); return }
    setMode('retry')
  }
  const [checking, setChecking] = useState(false)
  const runRemove = async () => {
    setChecking(true)
    const fresh = (await refetchGroups()).data
    setChecking(false)
    if (fresh === undefined) return
    const freshCount = fresh.filter((g) => matches(g, 'remove')).reduce((sum, g) => sum + g.count, 0)
    if (freshCount !== matchingCount) return
    remove.mutate(
      { ...filter(), blockReleases: includesTorrents ? blockReleases : undefined },
      {
        onSuccess: ({ affected }) => { notifications.show({ message: plural(affected, { one: 'Removed # failed download', other: 'Removed # failed downloads' }), }); close() },
        onError: () => errToast(now`Couldn't remove the failed downloads`),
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
      <FormModal opened={mode === 'retry'} onClose={close} centered title={<Trans>Retry failed downloads</Trans>} description={<Trans>Ignores the automatic retry limit.</Trans>}>
        {pickers}
          <ModalFooter status={status}>
            <Button variant="default" onClick={close}><Trans>Cancel</Trans></Button>
            <Button loading={retry.isPending} disabled={matchingCount === 0} onClick={() => runRetry(filter())}><Trans>Retry</Trans></Button>
          </ModalFooter>
      </FormModal>
      <ConfirmDialog
        opened={mode === 'remove'} onClose={close} title={ <Plural value={matchingCount} one="Remove # failed download?" other="Remove # failed downloads?" />}
        status={showPickers ? status : undefined} confirmLabel={<Plural value={matchingCount} one="Remove # download" other="Remove # downloads" />}
        confirmDisabled={matchingCount === 0} loading={remove.isPending || checking} onConfirm={() => void runRemove()}
      >
        <Stack gap="sm">
          <Text size="sm"><Trans>They leave the queue with their failure details. This can't be undone.</Trans></Text>
          {pickers}
          {includesTorrents && (<Checkbox checked={blockReleases} onChange={(e) => setBlockReleases(e.currentTarget.checked)} label={t`Don't grab removed torrent releases again`} />)}
        </Stack>
      </ConfirmDialog>
    </>
  )
  if (total === 0 && !onClearQueue) return null
  return (
    <>
      {retryable && (<Button variant="default" leftSection={<IconRefresh size={16} />} loading={retry.isPending} onClick={openRetry}><Trans>Retry failed</Trans></Button>)}
      <Menu position="bottom-end" withinPortal>
        <Menu.Target><ActionIcon variant="default" size="input-sm" aria-label={t`More queue actions`}><IconDots size={18} /></ActionIcon></Menu.Target>
        <Menu.Dropdown>
          {total > 0 && (<Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => setMode('remove')}><Trans>Remove failed</Trans></Menu.Item>)}
          {onClearQueue && (<Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={onClearQueue}><Trans>Clear queue</Trans></Menu.Item>)}
        </Menu.Dropdown>
      </Menu>
      {dialog}
    </>
  )
}
