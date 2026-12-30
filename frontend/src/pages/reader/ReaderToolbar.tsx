import '../../styles/reader'
import { memo, useEffect, useLayoutEffect, useRef, useState, type FocusEvent, type MouseEvent, type ReactNode } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import type { ReaderManifest } from '../../api/reader'
import type {
  AutoScrollControls,
  BarBookmark,
  BarEnhance,
  BarNotes,
  BarPlace,
  BarSettings,
  BarTools,
  BarZoom,
  ReaderFootProps,
} from './barParts'
import type { ReaderPrefs } from './prefs'
import ReaderFootDesk from './ReaderFootDesk'
import ReaderFootPhone from './ReaderFootPhone'
import { SettingsButton } from './ReaderFootTools'
import ReaderTopBar from './ReaderTopBar'

export interface ReaderToolbarProps {
  manifest: ReaderManifest
  prefs: ReaderPrefs
  place: BarPlace
  zoom: BarZoom
  bookmark: BarBookmark
  notes: BarNotes
  enhance: BarEnhance
  autoScroll?: AutoScrollControls
  settings: BarSettings
  tools: BarTools
  /** A line for the top bar, and one for the bottom bar on a phone. */
  status?: ReactNode
  footStatus?: ReactNode
  visible: boolean
  /** Keeps the auto-hide from pulling the chrome out from under an open menu or the cursor. */
  onHold: (held: boolean) => void
  /** Brings the chrome up; called when a keyboard user tabs onto a control while it is hidden. */
  onReveal: () => void
}

/** The two bars over the page: when they are up, and what holds them there. */
function ReaderToolbar({
  manifest,
  prefs,
  place,
  zoom,
  bookmark,
  notes,
  enhance,
  autoScroll,
  settings,
  tools,
  status,
  footStatus,
  visible,
  onHold,
  onReveal,
}: ReaderToolbarProps) {
  const [settingsOpen, setSettingsOpen] = useState(false)
  // The cursor over a bar, keyboard focus inside one, or the settings popover all keep it up.
  const [hovered, setHovered] = useState(false)
  const [focused, setFocused] = useState(false)
  useEffect(() => {
    onHold(hovered || focused || settingsOpen)
  }, [hovered, focused, settingsOpen, onHold])

  // Read at once: a phone would otherwise mount the desk's bar first and then its own.
  const phone = useMediaQuery('(max-width: 36em)', undefined, { getInitialValueInEffect: false })
  // What sits above the bottom bar clears it by --reader-bottom-bar. On a phone a crowded tools
  // row wraps and the bar grows, so the variable follows the bar's measured height.
  const bottomBar = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const bar = bottomBar.current
    if (!bar || typeof ResizeObserver === 'undefined') return
    const root = document.documentElement
    const publish = () => {
      const below = parseFloat(getComputedStyle(bar).paddingBottom) || 0
      root.style.setProperty('--reader-bottom-bar', `${Math.round(bar.offsetHeight - below)}px`)
    }
    publish()
    const observer = new ResizeObserver(publish)
    observer.observe(bar)
    return () => {
      observer.disconnect()
      root.style.removeProperty('--reader-bottom-bar')
    }
  }, [])

  // Only keyboard focus counts: a button clicked with the mouse keeps focus, and holding the chrome
  // for that would stop it ever auto-hiding again.
  const barFocus = {
    onFocus: (event: FocusEvent) => {
      if (!(event.target as HTMLElement).matches(':focus-visible')) return
      setFocused(true)
      onReveal()
    },
    onBlur: (event: FocusEvent<HTMLElement>) => {
      if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setFocused(false)
    },
  }

  const bar = {
    'data-visible': visible,
    // Clicks on the bars must not fall through to the page-turn zones behind them.
    onClick: (event: MouseEvent) => event.stopPropagation(),
    onMouseEnter: () => setHovered(true),
    onMouseLeave: () => setHovered(false),
    ...barFocus,
  }

  const foot: ReaderFootProps = {
    manifest,
    prefs,
    place,
    zoom,
    autoScroll,
    tools,
    settings: (
      <SettingsButton
        opened={settingsOpen}
        onOpenedChange={setSettingsOpen}
        manifest={manifest}
        prefs={prefs}
        settings={settings}
        place={place}
      />
    ),
  }

  return (
    <>
      <div className="reader-bar reader-bar-top" {...bar}>
        <ReaderTopBar
          manifest={manifest}
          prefs={prefs}
          readingCounted={place.readingCounted}
          incognito={settings.incognito}
          bookmark={bookmark}
          notes={notes}
          enhance={enhance}
          status={status}
        />
      </div>
      <div ref={bottomBar} className="reader-bar reader-bar-bottom" {...bar}>
        {phone ? <ReaderFootPhone {...foot} status={footStatus} /> : <ReaderFootDesk {...foot} />}
      </div>
    </>
  )
}

const SHOWN_AT_REST = ['manifest', 'prefs', 'zoom', 'bookmark', 'notes', 'enhance', 'autoScroll', 'settings', 'tools', 'onHold', 'onReveal'] as const
const SHOWN_WHEN_UP = [...SHOWN_AT_REST, 'visible', 'place', 'status', 'footStatus'] as const

// While the chrome is hidden, page turns and continuous scrolling only change `place` (and the
// status texts, which nobody sees then), so the hidden bars are not drawn for them. Coming up draws
// them with whatever has changed since.
export default memo(ReaderToolbar, (prev, next) =>
  (prev.visible || next.visible ? SHOWN_WHEN_UP : SHOWN_AT_REST).every((name) => Object.is(prev[name], next[name])),
)
