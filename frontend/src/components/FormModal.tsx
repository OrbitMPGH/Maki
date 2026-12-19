import type { ReactNode } from 'react'
import { Button, Modal, Stack, type ModalProps } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Trans } from '@lingui/react/macro'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'

export interface FormModalProps extends Omit<ModalProps, 'title' | 'children'> {
  title: ReactNode
  description?: ReactNode
  children: ReactNode
  status?: ReactNode
  actions?: ReactNode
  submitLabel?: ReactNode
  cancelLabel?: ReactNode
  onSubmit?: () => void
  submitLoading?: boolean
  submitDisabled?: boolean
  submitColor?: string
  footer?: boolean
  gap?: 'xs' | 'sm' | 'md' | 'lg' | false
}

export function FormModal({
  title,
  description,
  children,
  status,
  actions,
  submitLabel,
  cancelLabel,
  onSubmit,
  submitLoading,
  submitDisabled,
  submitColor,
  footer = true,
  gap = 'sm',
  size,
  fullScreen,
  onClose,
  ...rest
}: FormModalProps) {
  const phone = useMediaQuery('(max-width: 47.9375em)')
  const showFooter = footer && (actions !== undefined || submitLabel !== undefined || status !== undefined)
  return (
    <Modal
      {...rest}
      onClose={onClose}
      size={size}
      fullScreen={fullScreen ?? (size === MODAL_SIZE.xwide ? phone : undefined)}
      title={<ModalHeading title={title} description={description} />}
    >
      {gap === false ? children : <Stack gap={gap}>{children}</Stack>}
      {showFooter && (
        <ModalFooter status={status}>
          {actions ?? (
            <>
              <Button variant="default" onClick={onClose}>
                {cancelLabel ?? <Trans>Cancel</Trans>}
              </Button>
              <Button color={submitColor} loading={submitLoading} disabled={submitDisabled} onClick={onSubmit}>
                {submitLabel}
              </Button>
            </>
          )}
        </ModalFooter>
      )}
    </Modal>
  )
}
