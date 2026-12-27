import { useEffect, useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import { Link, useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui as useLinguiMacro } from '@lingui/react/macro'
import { IconMenu, IconMenuBold, IconSearch, IconSearchFilled, type Icon } from '../../lib/icons'
import { useBottomEdgeOwner, usePhoneBarHere } from '../../lib/pageEdges'
import { scrollPageTo } from '../../lib/pageScroll'
import { ariaKeyShortcuts, useShortcutBindings } from '../../lib/shortcuts'
import { isActive, isInSection, READING_PATHS, type NavItem } from '../../nav'
import { warmCommandPalette } from '../commandPaletteChunk'
import { PhoneMenu, type NavBadges } from './PhoneMenu'
import '../../styles/phone-bar.css'

/** The sheet gives the focus back a moment after it has gone, so what moves it elsewhere comes after that. */
const FOCUS_RETURN_MS = 50

/**
 * The bar at the bottom of a phone: the places someone reads from, search, and a sheet with the rest.
 * It stands in for the sidebar and is always there, except while a list's selection bar takes its place.
 */
export function PhoneBar({
  items,
  badges,
  searchOpen,
  onSearch,
}: {
  /** Every place this person can open, in the order of the navigation. */
  items: NavItem[]
  badges: NavBadges
  searchOpen: boolean
  onSearch: () => void
}) {
  const { _ } = useLingui()
  const { t } = useLinguiMacro()
  const { pathname } = useLocation()
  const [menuOpen, setMenuOpen] = useState(false)
  const bar = useRef<HTMLElement>(null)
  const menuButton = useRef<HTMLButtonElement>(null)
  const selecting = useBottomEdgeOwner('selection-bar')
  const searchKeys = useShortcutBindings()['app.search']
  usePhoneBarHere(menuOpen)

  const places = items.filter((item) => READING_PATHS.includes(item.path))
  const rest = items.filter((item) => !READING_PATHS.includes(item.path))

  /** What happens once the sheet has gone. */
  const next = useRef<'stay' | 'go' | 'search'>('stay')
  const closeMenu = (then: 'stay' | 'go' | 'search') => {
    next.current = then
    setMenuOpen(false)
  }
  const afterMenu = () => {
    window.setTimeout(() => {
      if (next.current === 'search') onSearch()
      const active = document.activeElement
      if (active !== document.body && !bar.current?.contains(active)) return
      if (next.current === 'go') document.getElementById('main')?.focus({ preventScroll: true })
      else if (next.current === 'stay') menuButton.current?.focus({ preventScroll: true })
    }, FOCUS_RETURN_MS)
  }

  // Back, or anything else that leads to another page.
  const [shownPath, setShownPath] = useState(pathname)
  if (shownPath !== pathname) {
    setShownPath(pathname)
    setMenuOpen(false)
  }
  useEffect(() => {
    if (menuOpen) next.current = 'stay'
  }, [menuOpen])

  // The bar is `inert` from here on, so a focus in it, or in the strip above it, goes to what took its place.
  useLayoutEffect(() => {
    if (!selecting || !document.activeElement?.closest('.phone-bar, .last-chapter-dock')) return
    document.querySelector<HTMLElement>('.selection-bar button')?.focus({ preventScroll: true })
  }, [selecting])

  const openPlace = (item: NavItem) => (e: MouseEvent) => {
    if (menuOpen) closeMenu('go')
    if (!isActive(item, pathname) || e.metaKey || e.ctrlKey || e.shiftKey) return
    // Already there: to the top, and nothing else. Filters and the archive stay as they are.
    e.preventDefault()
    scrollPageTo(0)
  }

  // One at a time: what is open over the page outranks the page.
  const lit = menuOpen
    ? 'menu'
    : searchOpen
      ? 'search'
      : (places.find((item) => isInSection(item, pathname))?.path ??
        (rest.some((item) => isInSection(item, pathname)) ? 'menu' : null))

  const healthIssues = badges['/health']?.count ?? 0

  return (
    <>
      <nav
        ref={bar}
        className="phone-bar"
        aria-label={t`Main`}
        data-away={selecting || undefined}
        inert={selecting}
      >
        {places.map((item) => {
          const current = isActive(item, pathname)
          const active = isInSection(item, pathname)
          return (
            <Link
              key={item.path}
              to={item.path}
              className="phone-bar-item"
              data-lit={lit === item.path || undefined}
              aria-current={current ? 'page' : active ? 'true' : undefined}
              onClick={openPlace(item)}
            >
              <Face icon={item.icon} open={item.iconOpen} lit={lit === item.path}>
                {_(item.label)}
              </Face>
            </Link>
          )
        })}
        <button
          type="button"
          className="phone-bar-item"
          data-lit={lit === 'search' || undefined}
          aria-haspopup="dialog"
          aria-expanded={searchOpen}
          aria-keyshortcuts={searchKeys.length > 0 ? ariaKeyShortcuts(searchKeys) : undefined}
          onClick={() => (menuOpen ? closeMenu('search') : onSearch())}
          onPointerEnter={warmCommandPalette}
          onFocus={warmCommandPalette}
          onTouchStart={warmCommandPalette}
        >
          <Face icon={IconSearch} open={IconSearchFilled} lit={lit === 'search'}>
            <Trans>Search</Trans>
          </Face>
        </button>
        <button
          ref={menuButton}
          type="button"
          className="phone-bar-item"
          data-lit={lit === 'menu' || undefined}
          aria-haspopup="dialog"
          aria-expanded={menuOpen}
          aria-label={
            healthIssues > 0 && !menuOpen
              ? plural(healthIssues, { one: 'Menu, # health problem', other: 'Menu, # health problems' })
              : undefined
          }
          onClick={() => (menuOpen ? closeMenu('stay') : setMenuOpen(true))}
        >
          <Face
            icon={IconMenu}
            open={IconMenuBold}
            lit={lit === 'menu'}
            dot={healthIssues > 0 && !menuOpen && <span className="burger-dot" data-tone={badges['/health']?.tone} aria-hidden />}
          >
            <Trans>Menu</Trans>
          </Face>
        </button>
      </nav>
      <PhoneMenu
        opened={menuOpen}
        onClose={() => closeMenu('stay')}
        onGo={() => closeMenu('go')}
        onExited={afterMenu}
        items={rest}
        badges={badges}
      />
    </>
  )
}

function Face({
  icon,
  open,
  lit,
  dot,
  children,
}: {
  icon: Icon
  open?: Icon
  lit: boolean
  dot?: ReactNode
  children: ReactNode
}) {
  const Glyph = lit && open ? open : icon
  return (
    <>
      <span className="phone-bar-icon">
        <Glyph size={24} />
        {dot}
      </span>
      <span className="phone-bar-label">{children}</span>
    </>
  )
}
