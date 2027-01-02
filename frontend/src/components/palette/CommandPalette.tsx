import '../../styles/command-palette.css'
import { type MantineTransition } from '@mantine/core'
import { useDisclosure } from '@mantine/hooks'
import { useLingui } from '@lingui/react/macro'
import { useCallback, useEffect, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useRootFolders, useSeriesIdLookup, type RecommendationItem } from '../../api/hooks'
import { SEARCH_SOURCE } from '../../api/shortlist'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_ARRIVE_CSS, MOVE, pacedMs } from '../../lib/motion'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { preloadRoute } from '../../lib/routePreload'
import { useShortcut } from '../../lib/shortcuts'
import { useStableActions } from '../../lib/useStableActions'
import type { NavItem } from '../../nav'
import { CommandPaletteTrigger } from '../CommandPaletteTrigger'
import { LazyDiscoverDetailModal } from '../discover/LazyDiscoverDetailModal'
import { Modal } from '../ui/Modal'
import { leaveWindows, workAtRisk } from '../ui/unsavedWindows'
import { PaletteBody } from './PaletteBody'
import type { Waiting } from './placeRows'
import type { Press } from './rows'
import { useDoer } from './useDoer'
import { useRunner } from './useRunner'

/** Mantine's `pop` with opacity listed first, the order EASE_ARRIVE_CSS is written for. */
const PALETTE_POP: MantineTransition = {
  in: { opacity: 1, transform: 'scale(1)' },
  out: { opacity: 0, transform: `scale(${MOVE.open})` },
  common: { transformOrigin: 'center center' },
  transitionProperty: 'opacity, transform',
}

/** Five covers and a series with its three buttons stand in it without a cut. */
const WIDTH = 660
/** Mantine gives the focus back from a timer after the window has gone, and Discover's window has to find it there. */
const FOCUS_RETURN_MS = 50
const NOTHING_WAITS: Waiting = {}

interface Props {
  navItems: NavItem[]
  /** What waits on a page, by its path. */
  waiting?: Waiting
}

interface ModalProps extends Props {
  opened: boolean
  onClose: () => void
  /** What it opens with in its field. */
  startWith?: string
}

export default function CommandPalette(props: Props) {
  const [opened, { open, close }] = useDisclosure(false)
  useShortcut('app.search', open, { inFields: true })
  return (
    <>
      <CommandPaletteTrigger onOpen={open} />
      <CommandPaletteModal {...props} opened={opened} onClose={close} />
    </>
  )
}

/** Discover's window for a title the catalogue answered with, over the page the search was opened on. */
function TitleWindow({ item, onClose }: { item: RecommendationItem | null; onClose: () => void }) {
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  return (
    <LazyDiscoverDetailModal
      item={item}
      inLibrarySeriesId={item ? seriesIdFor(item) : null}
      rootFolders={rootFolders}
      onClose={onClose}
      savedFrom={SEARCH_SOURCE}
    />
  )
}

export function CommandPaletteModal({ navItems, waiting = NOTHING_WAITS, opened, onClose, startWith = '' }: ModalProps) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const phone = usePhoneWidth()
  const doer = useDoer()

  // Opened again while it still fades out, it starts anew too.
  const [opening, setOpening] = useState(0)
  // Discover's window, or the question of one under this, opens once this one has gone, or the two would share the focus.
  const next = useRef<(() => void) | null>(null)
  const later = useRef<number>(undefined)
  const [title, setTitle] = useState<RecommendationItem | null>(null)
  const [asked, setAsked] = useState(false)
  useEffect(() => () => window.clearTimeout(later.current), [])

  const { go, openTitle } = useStableActions({
    go: ({ to, state }: Extract<Press, { to: string }>) => {
      preloadRoute(new URL(to, window.location.origin).pathname)
      // The window under this one asks about its text first, once the focus is free.
      if (workAtRisk()) next.current = () => leaveWindows(() => navigate(to, { state }))
      else navigate(to, { state })
      onClose()
    },
    openTitle: (item: RecommendationItem) => {
      next.current = () => setTitle(item)
      setAsked(true)
      onClose()
    },
  })
  const { busy, failure, work, forget } = useRunner(opened, opening, onClose, go)
  const [wasOpened, setWasOpened] = useState(opened)
  if (wasOpened !== opened) {
    setWasOpened(opened)
    if (opened) {
      // What was chosen the last time is off.
      next.current = null
      window.clearTimeout(later.current)
      setOpening(opening + 1)
      forget()
    }
  }

  const exited = useCallback(() => {
    const go = next.current
    next.current = null
    if (go) later.current = window.setTimeout(go, FOCUS_RETURN_MS)
  }, [])

  return (
    <>
      {/* Explicit zIndex: opened globally via the mod+K hotkey, which stays live even while
          another modal is open, so this must render above the highest zIndex any other modal
          in the app uses (DiscoverDetailModal's 1000/1001). */}
      <Modal
        opened={opened}
        onClose={onClose}
        // Escape goes back a step first (PaletteBody).
        closeOnEscape={false}
        onExitTransitionEnd={exited}
        centered={false}
        yOffset="min(14dvh, 112px)"
        phone="full"
        className="command-palette-window"
        // On a phone nothing outside it is left to press.
        withCloseButton={phone}
        closeButtonProps={{ 'aria-label': t`Close` }}
        padding={0}
        size={WIDTH}
        transitionProps={{
          transition: reduceMotion() ? 'fade' : PALETTE_POP,
          duration: reduceMotion() ? 0 : pacedMs(DUR.fast),
          timingFunction: EASE_ARRIVE_CSS,
        }}
        zIndex={1100}
        attributes={{ content: { 'aria-label': t`Search` } }}
      >
        <PaletteBody
          key={opening}
          navItems={navItems}
          waiting={waiting}
          opened={opened}
          startWith={startWith}
          phone={phone}
          doer={doer}
          busy={busy}
          failure={failure}
          work={work}
          forgetFailure={forget}
          go={go}
          openTitle={openTitle}
          onClose={onClose}
        />
      </Modal>
      {asked && <TitleWindow item={title} onClose={() => setTitle(null)} />}
    </>
  )
}
