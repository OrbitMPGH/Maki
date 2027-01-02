import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react'
import { useLocation, useNavigate, useNavigationType, type Location } from 'react-router-dom'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { pageTitle } from '../nav'
import { SCROLL_PREFIX, onTabStateCleared } from './pageState'
import { onPageScroll, pageScrollTop, scrollPageTo } from './pageScroll'

/**
 * One entry of the in-app history stack, mirroring what the browser is holding.
 *
 * `key` is React Router's per-entry id, which is what makes a POP identifiable: the same URL can
 * appear at several depths (series, similar series, back, a different similar series), so the path
 * alone cannot say where in the stack a POP landed.
 */
interface HistoryEntry {
  key: string
  pathname: string
  search: string
  /**
   * React Router's position of this entry in the browser's history (`history.state.idx`), or null
   * when the browser did not report one. The stack can be a partial view of the real history (a
   * reload starts it at one entry), so distances are measured in this, not in array positions.
   */
  idx: number | null
  /**
   * What a link pointing back here should read. Pages can override it, see {@link usePageLabel}.
   *
   * Either a descriptor, for the names this app gives its own pages, or a plain string, for the
   * ones a page takes from its data (a series title, a creator's name). Kept unrendered because
   * this stack outlives a language change: rendering here would leave the back link naming the
   * page in whatever language was active when you walked past it.
   */
  label: string | MessageDescriptor
}

interface NavHistory {
  entries: HistoryEntry[]
  setLabel: (key: string, label: string) => void
}

const NavHistoryContext = createContext<NavHistory>({ entries: [], setLabel: () => {} })

function historyIndex(): number | null {
  const idx = (window.history.state as { idx?: unknown } | null)?.idx
  return typeof idx === 'number' ? idx : null
}

function entryFor(location: Location): HistoryEntry {
  return {
    key: location.key,
    pathname: location.pathname,
    search: location.search,
    idx: historyIndex(),
    // `pageTitle` answers null for anything it does not recognise. Those pages either register a
    // real label of their own or get the generic word.
    label: pageTitle(location.pathname) ?? msg`Back`,
  }
}

/**
 * Mirrors the browser history stack so a page can offer a back link that names where you came from
 * and returns you there by *popping*, not by pushing a new entry.
 *
 * Popping is the point. A page reached by pushing its origin's URL again is a fresh mount at the
 * top of a growing stack: forward is gone, the browser restores no scroll, and pressing back once
 * more lands you on the page you just left. Walking the stack backwards by the real distance is
 * what makes the button behave like the one in the browser chrome, which is what people expect it
 * to be.
 */
export function NavHistoryProvider({ children }: { children: ReactNode }) {
  const location = useLocation()
  const navigationType = useNavigationType()
  const [entries, setEntries] = useState<HistoryEntry[]>(() => [entryFor(location)])

  useEffect(() => {
    setEntries((prev) => {
      // Already the top of the stack: the first render, or StrictMode replaying this effect.
      if (prev[prev.length - 1]?.key === location.key) return prev

      const seen = prev.findIndex((e) => e.key === location.key)
      if (seen !== -1) return prev.slice(0, seen + 1) // back, by however many entries

      // An unseen POP behind the top is a Back past the start of what this stack knows (a reload
      // began it at one entry): the older entries are not known and the old top is now ahead of
      // us, so the stack restarts here instead of pretending the old top is the origin.
      const idx = historyIndex()
      const topIdx = prev[prev.length - 1]?.idx ?? null
      if (navigationType === 'POP' && idx !== null && topIdx !== null && idx < topIdx) {
        return [entryFor(location)]
      }

      // REPLACE overwrites the entry it landed on rather than adding one, or this stack would
      // outgrow the browser's and every distance computed from it would be too large. A forward
      // POP has no entry to find and is treated as a push, which is what it is as far as depth
      // goes.
      if (navigationType === 'REPLACE') return [...prev.slice(0, -1), entryFor(location)]
      return [...prev, entryFor(location)]
    })
  }, [location, navigationType])

  // Labels carry series titles, so the stack is the previous account's data too. It restarts at the
  // current entry whenever the tab's remembered state is cleared (an explicit sign-out, or a
  // different person signing in), as it would after a reload.
  const locationRef = useRef(location)
  locationRef.current = location
  useEffect(
    () => onTabStateCleared(() => setEntries([entryFor(locationRef.current)])),
    [],
  )

  const setLabel = useCallback((key: string, label: string) => {
    setEntries((prev) => {
      const i = prev.findIndex((e) => e.key === key)
      if (i === -1 || prev[i].label === label) return prev
      const next = [...prev]
      next[i] = { ...next[i], label }
      return next
    })
  }, [])

  const value = useMemo(() => ({ entries, setLabel }), [entries, setLabel])
  return <NavHistoryContext.Provider value={value}>{children}</NavHistoryContext.Provider>
}

/**
 * Names the current history entry, for any page whose title is not derivable from its path. A
 * series page registers its series' title, so the back link out of a series you reached from
 * another series reads with that series' name instead of the word "Series".
 */
export function usePageLabel(label: string | null | undefined) {
  const { setLabel } = useContext(NavHistoryContext)
  const { key } = useLocation()
  useEffect(() => {
    if (label) setLabel(key, label)
  }, [key, label, setLabel])
}

/** A click that carries enough of a mouse event to tell "open in a new tab" apart from a plain click. */
interface BackClick {
  preventDefault: () => void
  metaKey?: boolean
  ctrlKey?: boolean
  shiftKey?: boolean
  button?: number
}

export interface BackTarget {
  /** Link text: "Discover", "Add series", the title of the series you came from. */
  label: string | MessageDescriptor
  /** Real href, so middle-click and ctrl-click still open the origin in a tab. */
  to: string
  /** Walks the history back to the origin. Falls through to the plain link when there is none. */
  onClick: (e: BackClick) => void
}

/**
 * Where a detail page's back link should point: the last entry in this session's history that is
 * not the page you are on.
 *
 * "Not the page you are on" rather than "not a series page" because tabs and sub-views push
 * entries of their own (the series page's `?tab=` is a push, deliberately, so the browser's back
 * button steps through them). Those all share a pathname, so skipping them takes one comparison
 * and no per-page knowledge, and the distance covers them in a single jump.
 *
 * The reader is skipped too. Reading to a chapter's end and following its link to the series
 * pushes the series on top of the reader, and a back link that drops you into the chapter you just
 * finished is never what anyone wants from it.
 */
export function useBackTarget(fallback: { to: string; label: string | MessageDescriptor }): BackTarget {
  const { entries } = useContext(NavHistoryContext)
  const location = useLocation()
  const navigate = useNavigate()

  const origin = useMemo(() => {
    for (let i = entries.length - 1; i >= 0; i--) {
      const { pathname } = entries[i]
      if (pathname !== location.pathname && !pathname.startsWith('/read/')) {
        const topIdx = entries[entries.length - 1].idx
        const entryIdx = entries[i].idx
        const distance = topIdx !== null && entryIdx !== null ? topIdx - entryIdx : entries.length - 1 - i
        return { entry: entries[i], distance }
      }
    }
    return null
  }, [entries, location.pathname])

  const onClick = useCallback(
    (e: BackClick) => {
      // Leave the modified clicks to the browser: they are asking for a new tab or window, where
      // there is no history to pop.
      if (e.metaKey || e.ctrlKey || e.shiftKey || (e.button != null && e.button !== 0)) return
      if (!origin || origin.distance < 1) return // nothing of ours to pop; the href does the work
      e.preventDefault()
      navigate(-origin.distance)
    },
    [navigate, origin],
  )

  if (!origin) return { ...fallback, onClick }
  return {
    label: origin.entry.label,
    to: `${origin.entry.pathname}${origin.entry.search}`,
    onClick,
  }
}

/**
 * How long to keep re-applying a restored offset. Async pages render short and grow, and the
 * document is not tall enough to hold the offset until its queries land: on a cold cache the rails
 * on Discover take a couple of seconds, so anything much shorter than this gives up on the page
 * that needs it most.
 */
const RESTORE_WINDOW_MS = 4000
/** Events that mean the reader has taken over and the restore should stop fighting them. */
const USER_SCROLL_EVENTS = ['wheel', 'touchstart', 'keydown', 'pointerdown'] as const

let pendingRestore: { slot: string; target: number } | null = null
const restoreListeners = new Set<(top: number) => void>()

/** The scroll offset `ScrollMemory` is currently restoring on a Back navigation, if any. */
export function pendingScrollRestore(): number | null {
  return pendingRestore?.target ?? null
}

/** Fires synchronously whenever `ScrollMemory` applies a restored scroll offset. */
export function onScrollRestored(listener: (top: number) => void): () => void {
  restoreListeners.add(listener)
  return () => {
    restoreListeners.delete(listener)
  }
}

/**
 * Re-applies an active Back scroll restore synchronously once the destination page has its data
 * and full height, without waiting for a paused `requestAnimationFrame` during a View Transition.
 */
export function reapplyPendingScroll(): boolean {
  if (!pendingRestore) return false
  const target = pendingRestore.target
  const before = pageScrollTop()
  scrollPageTo(target)
  for (const listener of restoreListeners) listener(target)
  return Math.abs(pageScrollTop() - before) >= 1
}

const LIBRARY = '/library'

function storeScroll(slot: string): void {
  try {
    sessionStorage.setItem(slot, String(pageScrollTop()))
  } catch { /* private mode or a full quota; scroll memory is not worth failing over */ }
}

function readStoredScroll(slot: string): number | null {
  try {
    const stored = sessionStorage.getItem(slot)
    if (!stored) return null
    const target = Number(stored)
    return Number.isFinite(target) && target > 0 ? target : null
  } catch {
    return null
  }
}

/**
 * Whether this page was reached by going back (or by a reload) to an offset {@link ScrollMemory}
 * brings back. Settled when the page mounts.
 */
export function useScrollReturn(): boolean {
  const { key, pathname } = useLocation()
  const navigationType = useNavigationType()
  const [returned] = useState(
    () => navigationType === 'POP' && readStoredScroll(`${SCROLL_PREFIX}${key}:${pathname}`) !== null,
  )
  return returned
}

/**
 * A number that belongs to the offset {@link ScrollMemory} brings back, such as the page a table was
 * on: what it was when this history entry was left, or null, and how to keep it up to date.
 */
export function useKeptWithScroll(name: string): [number | null, (value: number) => void] {
  const { key, pathname } = useLocation()
  const returned = useScrollReturn()
  const slot = `${SCROLL_PREFIX}${key}:${pathname}:${name}`
  const [kept] = useState(() => (returned ? readStoredScroll(slot) : null))
  const keep = useCallback(
    (value: number) => {
      try {
        sessionStorage.setItem(slot, String(value))
      } catch { /* as for the offset itself */ }
    },
    [slot],
  )
  return [kept, keep]
}

/**
 * Restores the scroll offset when you go back.
 *
 * React Router only ships `ScrollRestoration` for the data routers, and the browser's own
 * restoration is unreliable in an SPA: on POP the page it measures is the one that has not fetched
 * its data yet, so the offset is clamped to a document that is still a spinner tall. This records
 * the offset per history entry and re-applies it across frames until the content is there.
 *
 * A PUSH or REPLACE to a different path starts at the top. pushState never moves the window, so
 * without this a series opened from halfway down Home opened halfway down too. Search and state
 * changes keep their offset, since filters and modals ride on those. Library is the exception: it
 * stays in memory, and an address without filters finds it as it was left, so its offset comes back.
 */
export function ScrollMemory() {
  const location = useLocation()
  const navigationType = useNavigationType()
  // Path as well as key: a reload starts a fresh stack whose first entry is always keyed
  // "default", so a key alone would hand one page the offset another page left behind.
  const slot = `${SCROLL_PREFIX}${location.key}:${location.pathname}`
  const slotRef = useRef(slot)
  slotRef.current = slot
  const pathRef = useRef(location.pathname)
  const libraryTop = useRef(0)
  const initialMount = useRef(true)

  useEffect(() => {
    if ('scrollRestoration' in window.history) window.history.scrollRestoration = 'manual'
  }, [])

  useLayoutEffect(() => {
    if (pathRef.current === location.pathname) {
      // A replaced address gets a new key, so without this Back would find no offset under it.
      if (navigationType === 'REPLACE') storeScroll(slot)
      return
    }
    pathRef.current = location.pathname
    if (navigationType !== 'POP') {
      pendingRestore = null
      const top = location.pathname === LIBRARY && location.search === '' ? libraryTop.current : 0
      scrollPageTo(top)
      if (location.pathname === LIBRARY) {
        libraryTop.current = top
        if (top > 0) for (const listener of restoreListeners) listener(top)
      }
      return
    }
    const target = !initialMount.current ? readStoredScroll(slot) : null
    if (location.pathname === LIBRARY) libraryTop.current = target ?? 0
    pendingRestore = target != null ? { slot, target } : null
  }, [location.pathname, location.search, navigationType, slot])

  // Recorded continuously rather than on unmount: a POP unmounts the old page *after* the router
  // has already moved, so anything read in a cleanup is the new page's offset, not the old one's.
  useEffect(() => {
    let frame = 0
    const onScroll = () => {
      if (frame) return
      frame = requestAnimationFrame(() => {
        frame = 0
        if (pathRef.current === LIBRARY) libraryTop.current = pageScrollTop()
        storeScroll(slotRef.current)
      })
    }
    const unlisten = onPageScroll(onScroll)
    return () => {
      unlisten()
      if (frame) cancelAnimationFrame(frame)
    }
  }, [])

  useEffect(() => {
    if (navigationType !== 'POP') return
    const target = readStoredScroll(slot)
    if (target == null) return

    let frame = 0
    const stop = () => {
      if (frame) cancelAnimationFrame(frame)
      frame = 0
      if (pendingRestore?.slot === slot) pendingRestore = null
      for (const ev of USER_SCROLL_EVENTS) window.removeEventListener(ev, stop)
    }
    for (const ev of USER_SCROLL_EVENTS) window.addEventListener(ev, stop, { passive: true })

    const deadline = performance.now() + RESTORE_WINDOW_MS
    // Sync scroll only on in-app Back (for view-transition capture); on initial cold load let rAF
    // restore after first paint so scrollTo never forces a synchronous layout during mount.
    const isInitial = initialMount.current
    initialMount.current = false
    if (!isInitial) {
      pendingRestore = { slot, target }
      scrollPageTo(target)
      for (const listener of restoreListeners) listener(target)
    }
    frame = requestAnimationFrame(function step() {
      scrollPageTo(target)
      // Before the listeners: one that knows a better place (the chapter list, whose rows are measured
      // anew) goes there from here, and going on would pull the page back and forth between the two.
      const landed = Math.abs(pageScrollTop() - target) < 2
      for (const listener of restoreListeners) listener(target)
      // Landed, or out of patience: the document may simply never get that tall again, if rows
      // were deleted or filtered away while we were gone.
      if (landed || performance.now() > deadline) {
        stop()
        return
      }
      frame = requestAnimationFrame(step)
    })
    return stop
  }, [slot, navigationType])

  useEffect(() => {
    initialMount.current = false
  }, [])

  return null
}
