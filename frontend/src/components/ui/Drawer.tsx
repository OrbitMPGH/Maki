import '../../styles/sheet.css'
import { Drawer as MantineDrawer, type DrawerProps as MantineDrawerProps } from '@mantine/core'
import { usePhoneSheet } from '../../lib/phoneSheets'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { sheetTransition } from '../../theme'
import { UnsavedContext } from './closeGuard'
import { useAfterMenu } from './menuSheet'
import { SheetFrame } from './Modal'
import { useWindowShell } from './useWindowShell'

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
  closeOnEscape = true,
  closeOnClickOutside = true,
  children,
  ...props
}: DrawerProps) {
  const onPhone = usePhoneWidth()
  const shown = useAfterMenu(opened)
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
    <>
      <MantineDrawer
        scrollAreaComponent={SheetFrame}
        {...props}
        {...(onPhone && { transitionProps: sheetTransition(shown) })}
        {...(onPhone && phone === 'sheet' && { position: 'bottom' as const, size: 'auto' })}
        ref={attach}
        data-phone={onPhone ? phone : undefined}
        opened={shown}
        onClose={() => request('button')}
        closeOnEscape={false}
        closeOnClickOutside={closeOnClickOutside}
      >
        <UnsavedContext.Provider value={report}>{children}</UnsavedContext.Provider>
      </MantineDrawer>
      {dialog}
    </>
  )
}
