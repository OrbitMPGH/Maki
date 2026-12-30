import '../../styles/reader'
import {
  memo,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type FocusEvent,
  type MouseEvent,
  type PointerEvent,
  type ReactNode,
} from 'react'
import type { ReaderManifest } from '../../api/reader'
import type {
  AutoScrollControls,
  BarBookmark,
  BarChapters,
  BarEnhance,
  BarNotes,
  BarPlace,
  BarSettings,
  BarTools,
  BarZoom,
  ReaderFootProps,
} from './barParts'
import { usePhoneWidth } from '../../lib/phoneWidth'
import type { ReaderPrefs } from './prefs'
import ReaderFootDesk from './ReaderFootDesk'
import ReaderFootPhone from './ReaderFootPhone'
import { loadSettings, SettingsButton, ViewSheet } from './ReaderFootTools'
import ReaderTopBar, { ReaderTopBarPhone } from './ReaderTopBar'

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

/** Whether it happened on the bar itself. React also sends what happens in the windows a bar opens. */
const onBar = (event: { currentTarget: HTMLElement; target: EventTarget }) => event.currentTarget.contains(event.target as Node)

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
  // The cursor over a bar, a finger on one, keyboard focus inside one, the settings or the chapter list
  // all keep it up. A finger that has let go does not, so the bars of a phone still leave by themselves.
  const [hovered, setHovered] = useState(false)
  const [touched, setTouched] = useState(false)
  const [focused, setFocused] = useState(false)
  const { chaptersOpen, onChapters, onOpenChapter } = tools
  const held = hovered || touched || focused || settingsOpen || chaptersOpen
  useEffect(() => {
    onHold(held)
  }, [held, onHold])

  const phone = usePhoneWidth()
  // What sits above the bottom bar clears it by --reader-bottom-bar. On a phone the tools' names can
  // take a second line, so the variable follows the bar's measured height.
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
    onFocus: (event: FocusEvent<HTMLElement>) => {
      if (!onBar(event) || !(event.target as HTMLElement).matches(':focus-visible')) return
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
    onPointerOver: (event: PointerEvent<HTMLElement>) => {
      if (event.pointerType !== 'touch') setHovered(onBar(event))
    },
    onPointerLeave: () => {
      setHovered(false)
      setTouched(false)
    },
    onPointerDown: (event: PointerEvent<HTMLElement>) => {
      if (event.pointerType === 'touch' && onBar(event)) setTouched(true)
    },
    onPointerUp: () => setTouched(false),
    onPointerCancel: () => setTouched(false),
    ...barFocus,
  }

  const { page } = place
  const chapters = useMemo<BarChapters>(
    () => ({
      opened: chaptersOpen,
      onOpen: () => onChapters(true),
      onClose: () => onChapters(false),
      onChoose: onOpenChapter,
      here: null,
    }),
    [chaptersOpen, onChapters, onOpenChapter],
  )
  // The page is told only while the list is up, so turning one draws nothing in the top bar.
  const shownHere = chaptersOpen && !settings.incognito ? page : null
  const listed = useMemo(() => (shownHere === null ? chapters : { ...chapters, here: { page: shownHere } }), [chapters, shownHere])

  const foot: Omit<ReaderFootProps, 'settings'> = {
    manifest,
    prefs,
    place,
    zoom,
    autoScroll,
    tools,
  }
  const panel = { opened: settingsOpen, onOpenedChange: setSettingsOpen, manifest, prefs, settings, place }

  return (
    <>
      <div className="reader-bar reader-bar-top" {...bar}>
        {phone ? (
          <ReaderTopBarPhone
            manifest={manifest}
            readingCounted={place.readingCounted}
            incognito={settings.incognito}
            chapters={listed}
            status={status}
          />
        ) : (
          <ReaderTopBar
            manifest={manifest}
            prefs={prefs}
            readingCounted={place.readingCounted}
            incognito={settings.incognito}
            chapters={listed}
            bookmark={bookmark}
            notes={notes}
            enhance={enhance}
            status={status}
          />
        )}
      </div>
      <div ref={bottomBar} className="reader-bar reader-bar-bottom" {...bar}>
        {phone ? (
          <ReaderFootPhone
            {...foot}
            bookmark={bookmark}
            notes={notes}
            enhance={enhance}
            settingsOpen={settingsOpen}
            onSettings={() => setSettingsOpen(true)}
            onSettingsNear={loadSettings}
            settings={<ViewSheet {...panel} zoom={zoom} autoScroll={autoScroll} tools={tools} enhance={enhance} />}
            status={footStatus}
          />
        ) : (
          <ReaderFootDesk {...foot} settings={<SettingsButton {...panel} />} />
        )}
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
