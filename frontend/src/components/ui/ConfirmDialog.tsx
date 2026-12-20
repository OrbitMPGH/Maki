import { DefBtn } from '@/components/ui/Text'
import { useEffect, useRef, type ReactNode } from 'react'
import { Button, Modal, Stack, Text } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { IconTrash, type Icon } from '@/lib/icons'
import { openConfirm } from './confirmEscape'
import { ModalFooter, ModalHeading } from './ModalShell'

export function ConfirmDialog({
  opened,
  onClose,
  title,
  description,
  children,
  status,
  confirmLabel,
  cancelLabel,
  onConfirm,
  loading,
  confirmDisabled,
  tone = 'danger',
  icon: TileIcon = IconTrash,
  zIndex,
}:  {
  opened: boolean; onClose: () => void; title: ReactNode; description?: ReactNode; children?: ReactNode; status?: ReactNode;
  confirmLabel: ReactNode; cancelLabel?: ReactNode; onConfirm: () => void; loading?: boolean; confirmDisabled?: boolean;
  tone?: 'danger' | 'default'; icon?: Icon; zIndex?: number;
}) {
  const closeRef = useRef(onClose)
  useEffect(() => { closeRef.current = onClose })
  useEffect(() => (opened ? openConfirm(() => closeRef.current()) : undefined), [opened])
  return (
    <Modal
      opened={opened} onClose={onClose} closeOnEscape={false} centered zIndex={zIndex}
      title={
        <span className="confirm-title">
          <span className="confirm-tile" data-tone={tone} aria-hidden> <TileIcon size={16} /> </span>
          <span className="confirm-title-text"> <ModalHeading title={title} description={description} /> </span>
        </span>
      }
    >
      <Stack gap="sm">
        {children && <Text size="sm" component="div">{children}</Text>}
        <ModalFooter status={status}>
          <DefBtn onClick={onClose}>{cancelLabel ?? <Trans>Cancel</Trans>}</DefBtn>
          <Button color={tone === 'danger' ? 'var(--danger-fill)' : undefined} loading={loading} disabled={confirmDisabled} onClick={onConfirm}>{confirmLabel}</Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
