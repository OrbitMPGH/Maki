import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { notifications } from '../../lib/toast'
import { useDeleteCustomRail } from '../../api/customRails'
import { ConfirmDialog } from '../ui/ConfirmDialog'

export function DeleteRailDialog({
  opened,
  onClose,
  railId,
  railName,
  onDeleted,
}: {
  opened: boolean
  onClose: () => void
  railId: number | undefined
  railName: string
  onDeleted?: () => void
}) {
  const { t } = useLingui()
  const remove = useDeleteCustomRail()

  return (
    <ConfirmDialog
      opened={opened}
      onClose={onClose}
      title={t`Delete the rail ${railName}?`}
      confirmLabel={<Trans>Delete rail</Trans>}
      loading={remove.isPending}
      onConfirm={() =>
        railId !== undefined &&
        remove.mutate(railId, {
          onSuccess: () => {
            onClose()
            onDeleted?.()
            notifications.show({ color: 'var(--ok)', message: now`Rail deleted` })
          },
        })
      }
    >
      <Trans>Its filters go with it. This can't be undone.</Trans>
    </ConfirmDialog>
  )
}
