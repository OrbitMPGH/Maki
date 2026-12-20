import { onChk } from '@/lib/events'
import { Muted } from '@/components/ui/Text'
import type { ReactNode } from 'react'
import { Checkbox, Stack, Text } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ConfirmDialog } from '../ui/ConfirmDialog'
import { useRecycleBinDays } from '@/api/recycleBin'
import { PermanentDeleteFallback } from '../PermanentDeleteFallback'

export function RemoveSeriesDialog({ opened, onClose, title, children, confirmLabel, deleteFiles, onDeleteFilesChange, onConfirm, onConfirmPermanent, loading }:  {
  opened: boolean; onClose: () => void; title: ReactNode; children: ReactNode; confirmLabel?: ReactNode; deleteFiles: boolean;
  onDeleteFilesChange: (value: boolean) => void; onConfirm: () => void; onConfirmPermanent?: () => void; loading?: boolean;
}) {
  const { t } = useLingui()
  const binDays = useRecycleBinDays(opened)
  return (
    <ConfirmDialog opened={opened} onClose={onClose} title={title} confirmLabel={confirmLabel ?? <Trans>Remove series</Trans>} onConfirm={onConfirm} loading={loading}>
      <Stack gap="md">
        <Text size="sm">{children} <Trans>Removing a series from Maki can't be undone.</Trans></Text>
        <Checkbox label={t`Also delete files on disk`} checked={deleteFiles} onChange={onChk(onDeleteFilesChange)} />
        {deleteFiles && (
          <Muted>
            <Plural
              value={binDays}
              one="The files go to the recycle bin for # day and can be restored from Settings until then."
              other="The files go to the recycle bin for # days and can be restored from Settings until then."
            />
          </Muted>
        )}
        {onConfirmPermanent && deleteFiles && (<PermanentDeleteFallback loading={loading} onConfirm={onConfirmPermanent} />)}
      </Stack>
    </ConfirmDialog>
  )
}
