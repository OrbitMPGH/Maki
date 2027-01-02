import type { CSSProperties, ReactNode } from 'react'
import { VisuallyHidden } from '@mantine/core'
import { Modal } from './Modal'
import { ModalFooter } from './ModalShell'
import { MODAL_SIZE } from './modalSizes'

export interface SheetProps {
  opened: boolean
  onClose: () => void
  /** Named for screen readers. Shown as the sheet's title unless `titleHidden`. */
  title: string
  titleHidden?: boolean
  children: ReactNode
  /** Buttons that stay at the bottom, above the safe area. */
  footer?: ReactNode
  /** Leaves this much of the window free below it. A CSS length. The phone bar uses it. */
  bottomInset?: string
  /** Typed text would be lost: every way of closing but `onClose` called by you asks first. */
  dirty?: boolean
  zIndex?: number
  onExited?: () => void
}

/** A sheet that comes up from the bottom of a phone, and a small window on a wide screen. */
export function Sheet({ opened, onClose, title, titleHidden, children, footer, bottomInset, dirty, zIndex, onExited }: SheetProps) {
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      dirty={dirty}
      zIndex={zIndex}
      size={MODAL_SIZE.narrow}
      onExitTransitionEnd={onExited}
      title={titleHidden ? <VisuallyHidden>{title}</VisuallyHidden> : title}
      data-title-hidden={titleHidden || undefined}
      data-inset={bottomInset ? '' : undefined}
      style={bottomInset ? ({ '--sheet-inset': bottomInset } as CSSProperties) : undefined}
    >
      {children}
      {footer && <ModalFooter>{footer}</ModalFooter>}
    </Modal>
  )
}
