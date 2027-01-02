import { useState } from 'react'
import type { ModalProps } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { IconPencil } from '../../lib/icons'
import { LazyOverlay } from '../LazyOverlay'
import { ConfirmDialog } from './ConfirmDialog'

/** What every window, drawer and details panel asks before unsaved work is lost. `question` null is closed. */
export function DiscardQuestion({
  question,
  zIndex,
  onKeep,
  onDiscard,
}: {
  question: 'typed' | 'changed' | null
  zIndex?: ModalProps['zIndex']
  onKeep: () => void
  onDiscard: () => void
}) {
  const [asked, setAsked] = useState<'typed' | 'changed'>('typed')
  if (question && question !== asked) setAsked(question)
  return (
    <LazyOverlay open={question !== null}>
      {(committed) => (
        <ConfirmDialog
          opened={committed && question !== null}
          onClose={onKeep}
          icon={IconPencil}
          zIndex={zIndex}
          title={asked === 'typed' ? <Trans>Discard what you typed?</Trans> : <Trans>Discard changes?</Trans>}
          cancelLabel={<Trans>Keep editing</Trans>}
          confirmLabel={<Trans>Discard</Trans>}
          onConfirm={onDiscard}
        />
      )}
    </LazyOverlay>
  )
}
