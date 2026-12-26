import { useReduceMotion } from '../../lib/a11yPrefs'
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/** In percent of the pane, which is narrow and clipped, so a page seems to come from its edge. */
const SHIFT = 24
const shift = (dir: number) => (document.documentElement.dir === 'rtl' ? -dir : dir) * SHIFT

interface PaneEntry {
  id: number
  page: string
  dir: number
  node: ReactNode
  exiting: boolean
  animateIn: boolean
}

function DrillPaneItem({
  entry,
  still,
  onExited,
}: {
  entry: PaneEntry
  still: boolean
  onExited: (id: number) => void
}) {
  const ref = useRef<HTMLDivElement>(null)
  const exitedRef = useRef(onExited)
  exitedRef.current = onExited

  // Enter animation runs once on mount for panes navigated into (not the initial pane).
  useLayoutEffect(() => {
    const el = ref.current
    if (!entry.animateIn || entry.exiting || still || !el || typeof el.animate !== 'function') return
    const slideMs = pacedMs(DUR.slide)
    const fadeMs = pacedMs(DUR.medium)
    const delayMs = pacedMs(DUR.fast / 2)
    const move = el.animate(
      [{ transform: `translateX(${shift(entry.dir)}%)` }, { transform: 'translateX(0)' }],
      { duration: slideMs, easing: EASE_CSS },
    )
    const fade = el.animate([{ opacity: 0 }, { opacity: 1 }], {
      duration: fadeMs,
      delay: delayMs,
      fill: 'backwards',
      easing: EASE_MOVE_CSS,
    })
    return () => {
      move.cancel()
      fade.cancel()
    }
    // Only animate on initial mount of the entering pane.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  // Exit animation runs on the same mounted component instance when `entry.exiting` flips true,
  // preserving the leaving pane's state and avoiding a remount or re-running its mount effects.
  useLayoutEffect(() => {
    if (!entry.exiting) return
    const el = ref.current
    if (still || !el || typeof el.animate !== 'function') {
      exitedRef.current(entry.id)
      return
    }
    const slideMs = pacedMs(DUR.slide)
    const fadeMs = pacedMs(DUR.fast)
    const move = el.animate(
      [{ transform: 'translateX(0)' }, { transform: `translateX(${shift(-entry.dir)}%)` }],
      { duration: slideMs, easing: EASE_CSS, fill: 'forwards' },
    )
    const fade = el.animate([{ opacity: 1 }, { opacity: 0 }], {
      duration: fadeMs,
      easing: EASE_MOVE_CSS,
      fill: 'forwards',
    })
    let cancelled = false
    const finish = () => {
      if (!cancelled) exitedRef.current(entry.id)
    }
    void move.finished.then(finish, finish)
    return () => {
      cancelled = true
      move.cancel()
      fade.cancel()
    }
  }, [entry.exiting, entry.dir, entry.id, still])

  return (
    <div
      ref={ref}
      data-drill-pane=""
      inert={entry.exiting || undefined}
      aria-hidden={entry.exiting ? 'true' : undefined}
      style={
        entry.exiting
          ? { position: 'absolute', top: 0, left: 0, right: 0, pointerEvents: 'none' }
          : undefined
      }
    >
      {entry.node}
    </div>
  )
}

/**
 * The pages of a drill-down menu or popover. A deeper page slides in from the right, a shallower
 * one from the left, and the box eases to the new page's height. `bleed` widens the clip past the
 * content so focus outlines on its edge are not cut off; keep it within the container's padding.
 */
export function DrillPanes({
  page,
  depth,
  bleed = 0,
  easeHeight = true,
  children,
}: {
  page: string
  depth: number
  bleed?: number
  /** Off inside a box of fixed height (a drawer), where the pages scroll instead. */
  easeHeight?: boolean
  children: ReactNode
}) {
  const reduce = useReduceMotion()
  const [state, setState] = useState<{
    page: string
    depth: number
    seq: number
    panes: PaneEntry[]
  }>(() => ({
    page,
    depth,
    seq: 0,
    panes: [{ id: 0, page, dir: 1, node: children, exiting: false, animateIn: false }],
  }))

  let current = state
  if (state.page !== page) {
    const dir = depth >= state.depth ? 1 : -1
    const nextId = state.seq + 1
    const kept = reduce
      ? []
      : state.panes.map((p) => (p.exiting ? p : { ...p, exiting: true, dir }))
    current = {
      page,
      depth,
      seq: nextId,
      panes: [...kept, { id: nextId, page, dir, node: children, exiting: false, animateIn: true }],
    }
    setState(current)
  }

  // Keep the active pane's rendered children fresh without mutating frozen exiting snapshots.
  const renderedPanes = current.panes.map((p) => (p.exiting ? p : { ...p, node: children }))

  useEffect(() => {
    if (!reduce) return
    setState((prev) =>
      prev.panes.some((p) => p.exiting)
        ? { ...prev, panes: prev.panes.filter((p) => !p.exiting) }
        : prev,
    )
  }, [reduce])

  const removeExited = (id: number) => {
    setState((prev) => {
      if (!prev.panes.some((p) => p.id === id && p.exiting)) return prev
      return { ...prev, panes: prev.panes.filter((p) => p.id !== id) }
    })
  }

  const innerRef = useRef<HTMLDivElement>(null)
  const [height, setHeight] = useState<number>()
  useLayoutEffect(() => {
    const inner = innerRef.current
    if (!inner || !easeHeight) return
    const observer = new ResizeObserver(() => setHeight(inner.offsetHeight))
    observer.observe(inner)
    return () => observer.disconnect()
  }, [easeHeight])

  const heightTransition =
    easeHeight && height !== undefined && !reduce ? `height ${pacedMs(DUR.slide)}ms ${EASE_MOVE_CSS}` : undefined

  return (
    <div
      style={{
        overflow: 'clip',
        margin: -bleed,
        padding: bleed,
        height: height === undefined ? 'auto' : height + bleed * 2,
        transition: heightTransition,
      }}
    >
      <div ref={innerRef} style={{ position: 'relative' }}>
        {renderedPanes.map((entry) => (
          <DrillPaneItem key={entry.id} entry={entry} still={reduce} onExited={removeExited} />
        ))}
      </div>
    </div>
  )
}
