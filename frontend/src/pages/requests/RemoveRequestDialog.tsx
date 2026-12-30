import { Trans, useLingui } from '@lingui/react/macro'
import type { SeriesRequest, useDeleteSeriesRequest } from '../../api/requests'
import { ConfirmDialog } from '../../components/ui/ConfirmDialog'

/** Asks before a request goes. `own` words it for the person who asked. */
export function RemoveRequestDialog({
  request,
  onClose,
  remove,
  own,
}: {
  request: SeriesRequest | null
  onClose: () => void
  remove: ReturnType<typeof useDeleteSeriesRequest>
  own?: boolean
}) {
  const { t } = useLingui()
  const removingTitle = request?.title ?? ''
  return (
    <ConfirmDialog
      opened={request !== null}
      onClose={onClose}
      title={own ? <Trans>Cancel this request?</Trans> : <Trans>Delete this request?</Trans>}
      confirmLabel={own ? t`Cancel request` : t`Delete request`}
      loading={remove.isPending}
      onConfirm={() => request && remove.mutate(request.id, { onSuccess: onClose })}
    >
      <Trans>The request for {removingTitle} is removed. This can't be undone.</Trans>
    </ConfirmDialog>
  )
}
