import '../../styles/sheet.css'
import type { ReactNode } from 'react'
import { Modal as MantineModal, type ModalProps as MantineModalProps } from '@mantine/core'
import { usePhoneSheet } from '../../lib/phoneSheets'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { sheetTransition } from '../../theme'
import { UnsavedContext } from './closeGuard'
import { useAfterMenu } from './menuSheet'
import { useWindowShell } from './useWindowShell'

export interface ModalProps extends Omit<MantineModalProps, 'ref'> {
  /** Typed work the window knows about. Without it the text fields tell. */
  dirty?: boolean
  /**
   * How it stands on a phone. 'sheet' (the default) is as high as its content, up to 90%. 'full' fills
   * the window. 'own' keeps the caller's look: Discover's window, the setup guide.
   */
  phone?: 'sheet' | 'full' | 'own'
  /** `ConfirmDialog`'s: Escape closes this one and nothing under it. */
  confirm?: boolean
}

/** The grip over a sheet's title, then what Mantine puts in a window. One component at every width, so turning a phone keeps the fields. */
export const SheetFrame = ({ children }: { children?: ReactNode }) => (
  <>
    <div className="sheet-grip" aria-hidden />
    {children}
  </>
)

/**
 * The app's one window. Import it from here, never from Mantine. On a phone it is a sheet from below that a
 * swipe down or Back closes. At every width, closing it asks before typed text is lost, and so does Back. Its
 * own Cancel and Save call the page directly and never ask.
 */
export function Modal({
  dirty,
  phone = 'sheet',
  confirm,
  opened,
  onClose,
  closeOnEscape = true,
  closeOnClickOutside = true,
  children,
  ...props
}: ModalProps) {
  const onPhone = usePhoneWidth()
  const sheet = onPhone && phone !== 'own'
  const shown = useAfterMenu(opened)
  usePhoneSheet(onPhone && phone === 'sheet' && shown)
  const { attach, request, report, dialog } = useWindowShell({
    opened: shown,
    onClose,
    closeOnEscape,
    closeOnClickOutside,
    dirty,
    confirm,
    zIndex: props.zIndex,
    onPhone,
    drags: sheet,
    remembers: phone !== 'own',
  })
  return (
    <>
      <MantineModal
        scrollAreaComponent={SheetFrame}
        {...props}
        {...(sheet && { fullScreen: phone === 'full', centered: false, transitionProps: sheetTransition(shown) })}
        ref={attach}
        data-phone={onPhone ? phone : undefined}
        opened={shown}
        onClose={() => request('button')}
        closeOnEscape={false}
        closeOnClickOutside={closeOnClickOutside}
      >
        <UnsavedContext.Provider value={report}>{children}</UnsavedContext.Provider>
      </MantineModal>
      {dialog}
    </>
  )
}
