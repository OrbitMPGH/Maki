import { useState } from 'react'
import { useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { useCreateSeriesRequest, type SeriesRequest } from '../../api/requests'
import { RequestForm } from '../../components/RequestForm'
import { Modal } from '../../components/ui/Modal'
import { ModalHeading } from '../../components/ui/ModalShell'
import { MODAL_SIZE } from '../../components/ui/modalSizes'
import { notifications } from '../../lib/toast'

/** The same request once more, with room for what changed since the last answer. */
export function AskAgainModal({ request, onClose }: { request: SeriesRequest | null; onClose: () => void }) {
  const { t } = useLingui()
  const create = useCreateSeriesRequest()
  // Kept while the window closes, so it does not empty on its way out.
  const [shown, setShown] = useState(request)
  const [start, setStart] = useState<number | ''>('')
  const [end, setEnd] = useState<number | ''>('')
  const [note, setNote] = useState('')
  const [wasOpen, setWasOpen] = useState(false)
  if (request && request !== shown) setShown(request)
  // By the opening, not the request: what somebody typed and dropped doesn't come back with the same one.
  if (wasOpen !== (request !== null)) setWasOpen(request !== null)
  if (request && !wasOpen) {
    // What this person asked for, not what an admin made of it.
    setStart((request.editedAt ? request.originalChapterStart : request.chapterStart) ?? '')
    setEnd((request.editedAt ? request.originalChapterEnd : request.chapterEnd) ?? '')
    setNote('')
  }
  const title = shown?.title ?? ''
  const answer = shown?.resolutionNote

  const submit = () => {
    if (!shown) return
    create.mutate(
      {
        kind: shown.kind,
        metadataProviderId: shown.metadataProviderId,
        seriesId: shown.kind === 'Chapters' ? shown.seriesId : null,
        chapterStart: start === '' ? null : start,
        chapterEnd: end === '' ? null : end,
        note: note.trim() || null,
      },
      {
        onSuccess: () => {
          onClose()
          notifications.show({
            title: now`Requested ${title}`,
            message: now`An admin will see it on the Requests page.`,
            color: 'var(--ok)',
          })
        },
      },
    )
  }

  return (
    <Modal
      opened={request !== null}
      onClose={onClose}
      size={MODAL_SIZE.narrow}
      title={<ModalHeading title={t`Ask for ${title} again`} description={answer ? t`The last answer: ${answer}` : undefined} />}
    >
      <RequestForm
        chapterStart={start}
        chapterEnd={end}
        note={note}
        onChapterStart={setStart}
        onChapterEnd={setEnd}
        onNote={setNote}
        onSubmit={submit}
        onCancel={onClose}
        pending={create.isPending}
        label={t`Ask again`}
      />
    </Modal>
  )
}
