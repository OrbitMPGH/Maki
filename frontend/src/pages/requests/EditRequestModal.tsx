import { useState, type FormEvent } from 'react'
import { Button, Group, NumberInput, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { chapterRangeInline, type SeriesRequest, type useEditSeriesRequest } from '../../api/requests'
import { Modal } from '../../components/ui/Modal'
import { ModalFooter, ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { notifications } from '../../lib/toast'

/** Changes which chapters a pending request asks for. */
export function EditRequestModal({
  request,
  onClose,
  edit,
}: {
  request: SeriesRequest | null
  onClose: () => void
  edit: ReturnType<typeof useEditSeriesRequest>
}) {
  const { t } = useLingui()
  const [start, setStart] = useState<number | ''>('')
  const [end, setEnd] = useState<number | ''>('')
  const [last, setLast] = useState(request)
  if (request !== last) {
    setLast(request)
    if (request) {
      setStart(request.chapterStart ?? '')
      setEnd(request.chapterEnd ?? '')
    }
  }

  const submit = () => {
    if (!request) return
    edit.mutate(
      {
        id: request.id,
        chapterStart: start === '' ? null : start,
        chapterEnd: end === '' ? null : end,
      },
      {
        onSuccess: (result) => {
          onClose()
          const range = chapterRangeInline(result.chapterStart, result.chapterEnd)
          notifications.show({
            message: now`Now ${range}`,
            color: 'var(--ok)',
          })
        },
      },
    )
  }

  const editingTitle = request?.title
  const editingAskedFor = chapterRangeInline(
    request?.originalChapterStart ?? request?.chapterStart ?? null,
    request?.originalChapterEnd ?? request?.chapterEnd ?? null,
  )

  return (
    <Modal
      opened={request !== null}
      onClose={onClose}
      size={MODAL_SIZE.default}
      title={
        <ModalHeading
          title={t`Edit request`}
          description={
            <Trans>
              {editingTitle}, asked for {editingAskedFor}
            </Trans>
          }
        />
      }
    >
      <Stack
        component="form"
        gap="sm"
        onSubmit={(e: FormEvent) => {
          e.preventDefault()
          submit()
        }}
      >
        <Group gap="sm" align="flex-end" className="requests-form-range">
          <NumberInput
            className="requests-form-field"
            label={t`From`}
            placeholder={t`first`}
            value={start}
            onChange={(v) => setStart(typeof v === 'number' ? v : '')}
            min={0}
            step={1}
            decimalScale={3}
          />
          <NumberInput
            className="requests-form-field"
            label={t`To`}
            placeholder={t`latest`}
            value={end}
            onChange={(v) => setEnd(typeof v === 'number' ? v : '')}
            min={0}
            step={1}
            decimalScale={3}
          />
        </Group>

        <ModalFooter status={<Trans>Leave a field blank for no bound. Approving queues exactly this range.</Trans>}>
          <Button variant="default" onClick={onClose}>
            <Trans>Cancel</Trans>
          </Button>
          <Button type="submit" loading={edit.isPending}>
            <Trans>Save range</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
