import { useState } from 'react'
import { Group, NumberInput, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { notifications } from '../../lib/toast'
import { useSetRootFolderMinFree } from '../../api/hooks'
import type { RootFolder } from '../../api/types'
import { GB, keptFree } from './rootFolderSpace'
import type { SettingControlProps } from './SettingRow'

const MAX_GB = 100_000

/**
 * The free space a root folder keeps: downloads into it wait while its drive has less. Whole GB,
 * saved when the field loses focus; 0 means never wait.
 */
export function RootFolderMinFreeInput({
  folder,
  control,
}: {
  folder: RootFolder
  /** From a `SettingRow` that names the field: it then has no words of its own beside it. */
  control?: SettingControlProps
}) {
  const { t } = useLingui()
  const save = useSetRootFolderMinFree()
  const { path } = folder
  const current = Math.round(keptFree(folder) / GB)
  const [draft, setDraft] = useState<number | string>(current)
  const [seen, setSeen] = useState(current)
  if (current !== seen) {
    setSeen(current)
    setDraft(current)
  }

  const commit = () => {
    const gb = typeof draft === 'number' ? Math.min(MAX_GB, Math.max(0, Math.round(draft))) : current
    setDraft(gb)
    if (gb === current) return
    save.mutate(
      { id: folder.id, minFreeBytes: gb * GB },
      {
        onError: () => {
          setDraft(current)
          notifications.show({ message: t`Couldn't save the free space to keep`, color: 'var(--danger)' })
        },
      },
    )
  }

  const input = (
    <NumberInput
      size={control ? 'sm' : 'xs'}
      w={control ? undefined : 110}
      min={0}
      max={MAX_GB}
      allowDecimal={false}
      allowNegative={false}
      clampBehavior="blur"
      suffix=" GB"
      value={draft}
      onChange={setDraft}
      onBlur={commit}
      onKeyDown={(event) => {
        if (event.key === 'Enter') commit()
      }}
      {...(control ?? { 'aria-label': t`Free space to keep on ${path}` })}
      disabled={save.isPending || control?.disabled}
    />
  )
  if (control) return input
  return (
    <Group gap={6} wrap="nowrap">
      <Text size="xs" c="var(--ink-3)" aria-hidden style={{ whiteSpace: 'nowrap' }}>
        <Trans>Keep free</Trans>
      </Text>
      {input}
    </Group>
  )
}
