import '../../styles/sheet.css'
import { createContext, useCallback, useContext, useLayoutEffect, useRef, useState, type ReactNode, type Ref } from 'react'
import {
  Menu as MantineMenu,
  getDefaultZIndex,
  type MenuDropdownProps,
  type MenuProps as MantineMenuProps,
} from '@mantine/core'
import { useMergedRef, useUncontrolled } from '@mantine/hooks'
import { EASE_MOVE_CSS } from '../../lib/motion'
import { usePhoneSheet } from '../../lib/phoneSheets'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useModalHistory } from '../../lib/useModalHistory'
import { sheetTransition } from '../../theme'
import { menuSheetLeaves } from './menuSheet'
import { attachSheetDrag } from './sheetDrag'

export interface MenuProps extends MantineMenuProps {
  /** What the menu is about, as the title of its sheet on a phone. Without one it is the button's own name. */
  sheetTitle?: ReactNode
}

const SheetContext = createContext<{ title: ReactNode; attach: (node: HTMLElement | null) => void } | null>(null)

const under = (zIndex: MenuProps['zIndex']) => (typeof zIndex === 'string' ? `calc(${zIndex} - 1)` : Number(zIndex) - 1)

/**
 * The app's one menu. Import it from here, never from Mantine. On a phone its items come up as a sheet with
 * a dim behind it, instead of over the button. The keys, the roles and the ticks stay Mantine's.
 */
function MenuRoot({ opened, defaultOpened, onChange, sheetTitle, children, ...props }: MenuProps) {
  const phone = usePhoneWidth()
  const [open, setOpen] = useUncontrolled({ value: opened, defaultValue: defaultOpened, finalValue: false, onChange })
  const change = (next: boolean) => {
    if (phone && open && !next) menuSheetLeaves()
    setOpen(next)
  }
  const close = () => {
    change(false)
    props.onClose?.()
  }
  const latest = useRef({ open, close })
  latest.current = { open, close }
  useModalHistory(phone && open, close)
  usePhoneSheet(phone && open)
  const dim = useRef<HTMLDivElement>(null)
  const attach = useCallback((node: HTMLElement | null) => {
    if (!node) return
    return attachSheetDrag(node, {
      parts: () => (latest.current.open ? { sheet: node, dim: dim.current } : null),
      onClose: () => {
        latest.current.close()
        return true
      },
      isOpen: () => latest.current.open,
    })
  }, [])
  const zIndex = props.zIndex ?? getDefaultZIndex('popover')

  return (
    <MantineMenu
      {...props}
      {...(phone && {
        trigger: 'click' as const,
        withArrow: false,
        withOverlay: true,
        hideDetached: false,
        floatingStrategy: 'fixed' as const,
        transitionProps: sheetTransition(open),
        // The dim takes the press outside, so the page under it never gets the click that follows.
        clickOutsideEvents: ['keydown'],
        overlayProps: {
          ref: dim,
          className: 'menu-sheet-dim',
          zIndex: under(zIndex),
          backgroundOpacity: 0.6,
          style: { transitionTimingFunction: EASE_MOVE_CSS },
          // It is outside for the page, though not for React, which would hand the press to the row around it.
          onClick: (event) => {
            event.stopPropagation()
            close()
          },
        },
      })}
      opened={open}
      onChange={change}
    >
      <SheetContext.Provider value={phone ? { title: sheetTitle, attach } : null}>{children}</SheetContext.Provider>
    </MantineMenu>
  )
}

/** The name of the button a menu belongs to, read once it is open. */
function SheetHead({ title }: { title: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null)
  const [name, setName] = useState('')
  useLayoutEffect(() => {
    if (title) return
    const id = ref.current?.closest('[data-menu-dropdown]')?.getAttribute('aria-labelledby')
    const button = id ? document.getElementById(id) : null
    setName(button?.getAttribute('aria-label') ?? button?.textContent?.trim() ?? '')
  }, [title])
  // The dropdown takes its name from the button already.
  return (
    <div className="menu-sheet-head" ref={ref} aria-hidden>
      <div className="sheet-grip" />
      <div className="menu-sheet-title">{title || name}</div>
    </div>
  )
}

function MenuDropdown({ className, children, ref, ...props }: MenuDropdownProps & { ref?: Ref<HTMLDivElement> }) {
  const sheet = useContext(SheetContext)
  const merged = useMergedRef(ref, sheet?.attach)
  return (
    <MantineMenu.Dropdown
      {...props}
      ref={merged}
      data-phone={sheet ? 'sheet' : undefined}
      className={sheet ? `menu-sheet${className ? ` ${className}` : ''}` : className}
    >
      {sheet && <SheetHead title={sheet.title} />}
      {children}
    </MantineMenu.Dropdown>
  )
}

export const Menu = Object.assign(MenuRoot, {
  Target: MantineMenu.Target,
  ContextMenu: MantineMenu.ContextMenu,
  Dropdown: MenuDropdown,
  Item: MantineMenu.Item,
  Label: MantineMenu.Label,
  Divider: MantineMenu.Divider,
  RadioGroup: MantineMenu.RadioGroup,
  RadioItem: MantineMenu.RadioItem,
  CheckboxGroup: MantineMenu.CheckboxGroup,
  CheckboxItem: MantineMenu.CheckboxItem,
  Search: MantineMenu.Search,
})
