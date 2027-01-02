import {
  type CSSProperties,
  type KeyboardEvent as ReactKeyboardEvent,
  type ReactNode,
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
} from 'react'
import { createPortal } from 'react-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconX } from '../../lib/icons'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_LOOP_CSS, pacedMs } from '../../lib/motion'

/**
 * One cell per chapter. `current` is the chapter you are part-way through, `next` the one Read opens
 * when nothing is part-read; both carry the outside ring. Home's map only uses read, current, next
 * and unread (on disk, not read).
 */
export type CellKind = 'read' | 'current' | 'next' | 'disk' | 'unread' | 'wanted' | 'skipped' | 'gap'

export interface MapCell {
  key: string
  /** Null for a chapter MangaBaka lists that no source has a row for. */
  chapterId: number | null
  /** The chapter the reader opens from this cell, or null when none of it is on disk. */
  opens: number | null
  /** What a numbered cell shows, and the row label when a row starts on it. */
  number: string
  kind: CellKind
  /** The chapter's own label, "Ch. 142", "Vol. 3" or a one-shot's title: the popover's heading. */
  title: string
  /** The state in a sentence-case line: "In progress, page 17 of 44". */
  state: string
  /** The app tooltip: "Ch. 142 · on disk · page 17 of 44". */
  tip: string
  /** "Chapter 142, current, page 17 of 44". */
  label: string
}

export type MapSurface = 'series' | 'home'
type MapMode = 'big' | 'mid' | 'picked' | 'dense'

interface Geometry {
  mode: MapMode
  cell: number
  perRow: number
  labels: boolean
  numbered: boolean
  gi: number
  gg: number
}

/**
 * Cell size and groups of ten per row for the width there is. Short series get big numbered cells
 * that act on one click; long ones dense cells in groups of ten with row labels. A picked range of
 * 100 on the series page gets bigger cells than "All", so picking a range buys legibility.
 */
export function mapGeometry(width: number, count: number, surface: MapSurface, picked: boolean, phone: boolean): Geometry {
  let p: Omit<Geometry, 'cell' | 'perRow'> & { target: number; min: number; maxGroups: number }
  if (surface === 'series' ? count <= 60 : count <= 12) {
    p = { mode: 'big', target: 38, min: 26, maxGroups: 1, labels: false, gi: 4, gg: 10, numbered: true }
  } else if (surface === 'home' && count <= 60) {
    p = { mode: 'mid', target: 24, min: 20, maxGroups: 2, labels: false, gi: 3, gg: 8, numbered: true }
  } else if (surface === 'series' && picked) {
    p = { mode: 'picked', target: 20, min: 16, maxGroups: 2, labels: true, gi: 3, gg: 8, numbered: false }
  } else if (surface === 'series') {
    p = {
      mode: 'dense',
      target: phone ? 10 : width < 400 ? 11 : 12,
      min: 8,
      maxGroups: phone ? 2 : 3,
      labels: true,
      gi: phone ? 2 : 2.5,
      gg: phone ? 6 : 7,
      numbered: false,
    }
  } else {
    p = { mode: 'dense', target: 12, min: 8, maxGroups: phone ? 2 : 5, labels: true, gi: 2.5, gg: 8, numbered: false }
  }
  const lab = p.labels ? 42 : 0
  let groups = p.maxGroups
  let cell = 0
  for (; groups >= 1; groups--) {
    cell = Math.floor((width - lab - (groups - 1) * p.gg - groups * 9 * p.gi) / (10 * groups))
    if (cell >= p.min) break
  }
  if (groups < 1) {
    groups = 1
    cell = p.min
  }
  return {
    mode: p.mode,
    cell: Math.min(cell, p.target),
    perRow: 10 * groups,
    labels: p.labels,
    numbered: p.numbered,
    gi: p.gi,
    gg: p.gg,
  }
}

/** The width a map's box has, kept current. */
export function useBoxWidth<T extends HTMLElement>(): [(el: T | null) => void, number] {
  const [el, setEl] = useState<T | null>(null)
  const [width, setWidth] = useState(0)
  useLayoutEffect(() => {
    if (!el) return
    setWidth(el.clientWidth)
    const observer = new ResizeObserver(() => setWidth(el.clientWidth))
    observer.observe(el)
    return () => observer.disconnect()
  }, [el])
  return [setEl, width]
}

const isHere = (kind: CellKind) => kind === 'current' || kind === 'next'

/**
 * The grid of cells: one Tab stop (roving tabindex), arrow keys between cells, Home and End to a
 * row's ends, Enter or Space to act. Each cell names itself, and its tooltip is the app's
 * delegated one (`data-tip`).
 */
export function ChapterMapGrid({
  cells,
  geometry,
  label,
  onActivate,
  pulseKey,
  focusKey,
}: {
  cells: readonly MapCell[]
  geometry: Geometry
  label: string
  onActivate: (cell: MapCell, el: HTMLButtonElement) => void
  /** Changing it pulses the current cell once (skipped under reduced motion). */
  pulseKey?: number
  /** Changing it moves the roving stop to the current cell. */
  focusKey?: number
}) {
  const hereIndex = Math.max(0, cells.findIndex((c) => isHere(c.kind)))
  const [stop, setStop] = useState<string | null>(null)
  const refs = useRef(new Map<string, HTMLButtonElement>())
  const stopIndex = stop === null ? -1 : cells.findIndex((c) => c.key === stop)
  const active = stopIndex >= 0 ? stopIndex : hereIndex

  useEffect(() => {
    if (focusKey !== undefined) setStop(null)
  }, [focusKey])

  useEffect(() => {
    if (pulseKey === undefined || pulseKey === 0 || reduceMotion()) return
    const here = cells.find((c) => isHere(c.kind))
    const el = here ? refs.current.get(here.key) : undefined
    const anim = el?.animate?.([{ opacity: 1 }, { opacity: 0.4 }, { opacity: 1 }], {
      duration: pacedMs(DUR.slow),
      // Once the map has opened around it.
      delay: pacedMs(DUR.slow),
      easing: EASE_LOOP_CSS,
    })
    return () => anim?.cancel()
    // Only on a new pulse, not on every cell list.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pulseKey])

  const onKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    const i = active
    const row = geometry.perRow
    const rowStart = i - (i % row)
    let j: number | null = null
    if (event.key === 'ArrowRight') j = i + 1
    else if (event.key === 'ArrowLeft') j = i - 1
    else if (event.key === 'ArrowDown') j = i + row
    else if (event.key === 'ArrowUp') j = i - row
    else if (event.key === 'Home') j = rowStart
    else if (event.key === 'End') j = Math.min(cells.length - 1, rowStart + row - 1)
    if (j === null) return
    event.preventDefault()
    j = Math.max(0, Math.min(cells.length - 1, j))
    const next = cells[j]
    setStop(next.key)
    const el = refs.current.get(next.key)
    el?.focus()
    el?.scrollIntoView({ block: 'nearest' })
  }

  const rows: MapCell[][] = []
  for (let r = 0; r * geometry.perRow < cells.length; r++) rows.push(cells.slice(r * geometry.perRow, (r + 1) * geometry.perRow))

  return (
    <div
      className="cmap"
      role="group"
      aria-label={label}
      data-mode={geometry.mode}
      onKeyDown={onKeyDown}
      style={
        {
          '--cell': `${geometry.cell}px`,
          '--gi': `${geometry.gi}px`,
          '--gg': `${geometry.gg}px`,
          '--rg': `${geometry.gi + (geometry.mode === 'picked' ? 1 : 0.5)}px`,
        } as CSSProperties
      }
    >
      {rows.map((row, r) => {
        const groups: MapCell[][] = []
        for (let g = 0; g < row.length; g += 10) groups.push(row.slice(g, g + 10))
        return (
          <div className="cmap-row" key={r} style={{ '--ri': r } as CSSProperties}>
            {geometry.labels && (
              <span className="cmap-rl tnum" aria-hidden>
                {row[0].number}
              </span>
            )}
            {groups.map((group, g) => (
              <span className="cmap-g" key={g}>
                {group.map((cell, k) => {
                  const index = r * geometry.perRow + g * 10 + k
                  return (
                    <button
                      key={cell.key}
                      ref={(el) => {
                        if (el) refs.current.set(cell.key, el)
                        else refs.current.delete(cell.key)
                      }}
                      type="button"
                      className="run-c tnum"
                      data-k={cell.kind}
                      data-read={(geometry.mode === 'big' && cell.opens) || undefined}
                      tabIndex={index === active ? 0 : -1}
                      aria-label={cell.label}
                      data-tip={cell.tip}
                      data-tip-delay={300}
                      onFocus={() => setStop(cell.key)}
                      onClick={(event) => {
                        setStop(cell.key)
                        onActivate(cell, event.currentTarget)
                      }}
                    >
                      {geometry.numbered ? cell.number : null}
                    </button>
                  )
                })}
              </span>
            ))}
          </div>
        )
      })}
    </div>
  )
}

/** A small sample of a cell's look, for legends and the popover. */
export function CellSwatch({ kind }: { kind: CellKind }) {
  return <i className="run-c" data-k={kind} aria-hidden />
}

/**
 * Names a dense map's chapter before anything opens, so a mis-click on a 10px cell never launches
 * the reader. Escape or Close returns focus to the cell.
 */
export function CellPopover({
  anchor,
  cell,
  action,
  actionLabel,
  primary,
  onClose,
}: {
  anchor: HTMLElement
  cell: MapCell
  action: () => void
  actionLabel: ReactNode
  /** Opens the reader (pink); otherwise a neutral button that goes to the Chapters tab. */
  primary: boolean
  onClose: (refocus: boolean) => void
}) {
  const { t } = useLingui()
  const ref = useRef<HTMLDivElement>(null)
  const [pos, setPos] = useState<{ left: number; top: number } | null>(null)

  useLayoutEffect(() => {
    const el = ref.current
    if (!el) return
    const r = anchor.getBoundingClientRect()
    const w = el.offsetWidth
    const h = el.offsetHeight
    const left = Math.max(8, Math.min(window.innerWidth - w - 8, r.left + r.width / 2 - w / 2))
    let top = r.bottom + 8
    if (top + h > window.innerHeight - 8) top = r.top - 8 - h
    setPos({ left, top })
  }, [anchor])
  // Once placed: a hidden element cannot take focus.
  const placed = pos !== null
  useEffect(() => {
    if (placed) ref.current?.querySelector<HTMLButtonElement>('.cpop-b')?.focus({ preventScroll: true })
  }, [placed])

  useEffect(() => {
    const onDown = (event: PointerEvent) => {
      const target = event.target as Node
      if (ref.current?.contains(target) || anchor.contains(target)) return
      onClose(false)
    }
    const onScroll = () => onClose(false)
    document.addEventListener('pointerdown', onDown)
    window.addEventListener('scroll', onScroll, { passive: true, capture: true })
    return () => {
      document.removeEventListener('pointerdown', onDown)
      window.removeEventListener('scroll', onScroll, { capture: true })
    }
  }, [anchor, onClose])

  const onKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      onClose(true)
      return
    }
    if (event.key === 'Tab') {
      const buttons = [...(ref.current?.querySelectorAll<HTMLButtonElement>('button') ?? [])]
      const i = buttons.indexOf(document.activeElement as HTMLButtonElement)
      event.preventDefault()
      buttons[(i + (event.shiftKey ? -1 : 1) + buttons.length) % buttons.length]?.focus()
    }
  }

  return createPortal(
    <div
      ref={ref}
      className="cpop"
      role="dialog"
      aria-label={cell.label}
      onKeyDown={onKeyDown}
      style={pos ? { left: pos.left, top: pos.top } : { left: -9999, top: 0, visibility: 'hidden' }}
    >
      <div className="cpop-t">
        <span>{cell.title}</span>
        <button type="button" className="cpop-x" aria-label={t`Close`} onClick={() => onClose(true)}>
          <IconX size={13} aria-hidden />
        </button>
      </div>
      <div className="cpop-s">
        <CellSwatch kind={cell.kind} />
        <span>{cell.state}</span>
      </div>
      <button
        type="button"
        className="cpop-b"
        data-variant={primary ? 'brand' : 'default'}
        data-read={(primary && cell.opens) || undefined}
        onClick={() => {
          onClose(false)
          action()
        }}
      >
        {actionLabel}
      </button>
    </div>,
    document.body,
  )
}

/**
 * "Open" for a chapter the reader can show. One it cannot goes to the Chapters tab on the series
 * page, and to the series page from Home.
 */
export function CellActionLabel({ action }: { action: 'open' | 'chapters' | 'series' }) {
  if (action === 'open') return <Trans>Open</Trans>
  return action === 'chapters' ? <Trans>Show in Chapters</Trans> : <Trans>Open series</Trans>
}
