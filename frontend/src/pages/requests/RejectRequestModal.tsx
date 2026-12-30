import { useState } from 'react'
import { Button, Stack, Textarea } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import type { SeriesRequest, useRejectSeriesRequest } from '../../api/requests'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { notifications } from '../../lib/toast'

export function RejectRequestModal({
  request,
  onClose,
  reject,
}: {
  request: SeriesRequest | null
  onClose: () => void
  reject: ReturnType<typeof useRejectSeriesRequest>
}) {
  const { t } = useLingui()
  const [note, setNote] = useState('')
  const [last, setLast] = useState(request)
  if (request !== last) {
    setLast(request)
    if (request) setNote('')
  }

  const submit = () => {
    if (!request) return
    reject.mutate(
      { id: request.id, note: note.trim() || null },
      {
        onSuccess: () => {
          onClose()
          notifications.show({ message: now`Request rejected`, color: 'var(--neutral)' })
        },
      },
    )
  }

  return (
    <Modal
      opened={request !== null}
      onClose={onClose}
      size={MODAL_SIZE.narrow}
      title={<ModalHeading title={t`Reject request`} description={request?.title} />}
    >
      <Stack gap="sm">
        <Textarea
          label={t`Reason (optional)`}
          placeholder={t`Shown to whoever asked`}
          value={note}
          onChange={(e) => setNote(e.currentTarget.value)}
          autosize
          minRows={2}
        />
        <ModalFooter>
          <Button variant="default" onClick={onClose}>
            <Trans>Cancel</Trans>
          </Button>
          <Button color="var(--danger-fill)" onClick={submit} loading={reject.isPending}>
            <Trans>Reject</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
