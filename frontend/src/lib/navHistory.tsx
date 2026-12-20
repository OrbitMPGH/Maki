import { createContext, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useLocation, useNavigate, useNavigationType, type Location } from 'react-router-dom'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { pageTitle } from '../nav'
import { SCROLL_PREFIX, onTabStateCleared } from './pageState'
import { onPageScroll, pageScrollTop, scrollPageTo } from './pageScroll'

interface HistoryEntry { key: string; pathname: string; search: string; idx: number | null; label: string | MessageDescriptor }
interface NavHistory { entries: HistoryEntry[]; setLabel: (key: string, label: string) => void }
const NavHistoryContext = createContext<NavHistory>({ entries: [], setLabel: () => {} })

function historyIndex(): number | null { const idx = (window.history.state as { idx?: unknown } | null)?.idx; return typeof idx === 'number' ? idx : null }

function entryFor(location: Location): HistoryEntry {
  return { key: location.key, pathname: location.pathname, search: location.search, idx: historyIndex(), label: pageTitle(location.pathname) ?? msg`Back`, }
}

export function NavHistoryProvider({ children }: { children: ReactNode }) {
  const location = useLocation()
  const navigationType = useNavigationType()
  const [entries, setEntries] = useState<HistoryEntry[]>(() => [entryFor(location)])
  useEffect(() => {
    setEntries((prev) => {
      if (prev[prev.length - 1]?.key === location.key) return prev
      const seen = prev.findIndex((e) => e.key === location.key)
      if (seen !== -1) return prev.slice(0, seen + 1) // back, by however many entries
      const idx = historyIndex()
      const topIdx = prev[prev.length - 1]?.idx ?? null
      if (navigationType === 'POP' && idx !== null && topIdx !== null && idx < topIdx) { return [entryFor(location)] }
      if (navigationType === 'REPLACE') return [...prev.slice(0, -1), entryFor(location)]
      return [...prev, entryFor(location)]
    })
  }, [location, navigationType])
  const locationRef = useRef(location)
  locationRef.current = location
  useEffect(() => onTabStateCleared(() => setEntries([entryFor(locationRef.current)])), [])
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

export function usePageLabel(label: string | null | undefined) {
  const { setLabel } = useContext(NavHistoryContext)
  const { key } = useLocation()
  useEffect(() => { if (label) setLabel(key, label) }, [key, label, setLabel])
}
interface BackClick { preventDefault: () => void; metaKey?: boolean; ctrlKey?: boolean; shiftKey?: boolean; button?: number }
export interface BackTarget { label: string | MessageDescriptor; to: string; onClick: (e: BackClick) => void }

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
      if (e.metaKey || e.ctrlKey || e.shiftKey || (e.button != null && e.button !== 0)) return
      if (!origin || origin.distance < 1) return // nothing of ours to pop; the href does the work
      e.preventDefault()
      navigate(-origin.distance)
    },
    [navigate, origin],
  )
  if (!origin) return { ...fallback, onClick }
  return { label: origin.entry.label, to: `${origin.entry.pathname}${origin.entry.search}`, onClick }
}
const RESTORE_WINDOW_MS = 4000
const USER_SCROLL_EVENTS = ['wheel', 'touchstart', 'keydown', 'pointerdown'] as const
let pendingRestore: { slot: string; target: number } | null = null
const restoreListeners = new Set<(top: number) => void>()

export function pendingScrollRestore(): number | null { return pendingRestore?.target ?? null }

export function onScrollRestored(listener: (top: number) => void): () => void { restoreListeners.add(listener); return () => { restoreListeners.delete(listener) } }

export function reapplyPendingScroll(): boolean {
  if (!pendingRestore) return false
  const target = pendingRestore.target
  const before = pageScrollTop()
  scrollPageTo(target)
  for (const listener of restoreListeners) listener(target)
  return Math.abs(pageScrollTop() - before) >= 1
}

function readStoredScroll(slot: string): number | null {
  try {
    const stored = sessionStorage.getItem(slot)
    if (!stored) return null
    const target = Number(stored)
    return Number.isFinite(target) && target > 0 ? target : null
  } catch { return null }
}

export function ScrollMemory() {
  const location = useLocation()
  const navigationType = useNavigationType()
  const slot = `${SCROLL_PREFIX}${location.key}:${location.pathname}`
  const slotRef = useRef(slot)
  slotRef.current = slot
  const pathRef = useRef(location.pathname)
  const initialMount = useRef(true)
  useEffect(() => { if ('scrollRestoration' in window.history) window.history.scrollRestoration = 'manual' }, [])
  useLayoutEffect(() => {
    if (pathRef.current === location.pathname) return
    pathRef.current = location.pathname
    if (navigationType !== 'POP') { pendingRestore = null; scrollPageTo(0); return }
    const target = !initialMount.current ? readStoredScroll(slot) : null
    pendingRestore = target != null ? { slot, target } : null
  }, [location.pathname, navigationType, slot])
  useEffect(() => {
    let frame = 0
    const onScroll = () => {
      if (frame) return
      frame = requestAnimationFrame(() => {
        frame = 0
        try { sessionStorage.setItem(slotRef.current, String(pageScrollTop())) } catch { /* private mode or a full quota; scroll memory is not worth failing over */ }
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
    const isInitial = initialMount.current
    initialMount.current = false
    if (!isInitial) {
      pendingRestore = { slot, target }
      scrollPageTo(target)
      for (const listener of restoreListeners) listener(target)
    }
    frame = requestAnimationFrame(function step() {
      scrollPageTo(target)
      for (const listener of restoreListeners) listener(target)
      if (Math.abs(pageScrollTop() - target) < 2 || performance.now() > deadline) { stop(); return }
      frame = requestAnimationFrame(step)
    })
    return stop
  }, [slot, navigationType])
  useEffect(() => { initialMount.current = false }, [])
  return null
}
