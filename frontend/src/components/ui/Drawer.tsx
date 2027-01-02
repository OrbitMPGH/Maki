import '../../styles/sheet.css'
import { use } from 'react'
import { Drawer as MantineDrawer, type DrawerProps as MantineDrawerProps } from '@mantine/core'
import { usePhoneSheet } from '../../lib/phoneSheets'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { sheetTransition } from '../../theme'
import { UnsavedContext } from './closeGuard'
import { useAfterMenu } from './menuSheet'
import { SheetFrame } from './Modal'
import { useWindowShell } from './useWindowShell'
import { WindowGate } from './windowGate'

export interface DrawerProps extends Omit<MantineDrawerProps, 'ref'> {
  /** Typed work the drawer knows about. Without it the text fields tell. */
  dirty?: boolean
  /** On a phone it is a sheet from below. 'own' keeps the caller's size and place, for one that already is. */
  phone?: 'sheet' | 'own'
}

/** The app's one drawer. Import it from here, never from Mantine. On a phone it is a sheet, with the rules of `Modal`. */
export function Drawer({
  dirty,
  phone = 'sheet',
  opened,
  onClose,
  onExitTransitionEnd,
  closeOnEscape = true,
  closeOnClickOutside = true,
  children,
  ...props
}: DrawerProps) {
  const onPhone = usePhoneWidth()
  const gate = use(WindowGate)
  const shown = useAfterMenu(opened && (gate?.open ?? true))
  usePhoneSheet(onPhone && shown)
  const { attach, request, report, dialog } = useWindowShell({
    opened: shown,
    onClose,
    closeOnEscape,
    closeOnClickOutside,
    dirty,
    zIndex: props.zIndex,
    onPhone,
    drags: onPhone,
    remembers: true,
  })
  return (
    // What is opened from inside answers for itself.
    <WindowGate value={null}>
      <MantineDrawer
        scrollAreaComponent={SheetFrame}
        {...props}
        {...(onPhone && { transitionProps: sheetTransition(shown) })}
        {...(onPhone && phone === 'sheet' && { position: 'bottom' as const, size: 'auto' })}
        ref={attach}
        data-phone={onPhone ? phone : undefined}
        opened={shown}
        onClose={() => request('button')}
        onExitTransitionEnd={() => {
          onExitTransitionEnd?.()
          gate?.onExited()
        }}
        closeOnEscape={false}
        closeOnClickOutside={closeOnClickOutside}
      >
        <UnsavedContext.Provider value={report}>{children}</UnsavedContext.Provider>
      </MantineDrawer>
      {dialog}
    </WindowGate>
  )
}
