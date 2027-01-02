import { startTransition, useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { onPageScroll, pageScrollTop, pageViewportHeight, scrollPageTo } from '../../lib/pageScroll'
import { whenTabShown } from '../../lib/tabStage'
import { webkit } from '../../lib/webkit'

/** File count at or above which file rows are windowed. */
export const FILE_WINDOW_THRESHOLD = 120

/** Pixels of rows rendered above and below the viewport to absorb fast scrolling. */
const OVERSCAN_PX = 800

/** Initial slice rendered before layout measurement completes. */
const INITIAL_ROWS = 40

/** Estimated height of one `.ops-table` file row before measurement. */
const DEFAULT_ROW_HEIGHT = 49

/** How long a slice stands before total spacer height refreshes after measuring new rows. */
const REDRAW_REST_MS = 150

export interface WindowableFileRow {
  readonly relativePath: string
}

export interface FileTableWindow {
  /** Whether windowing is active for the current row count. */
  active: boolean
  /** First logical row index to render (inclusive). */
  start: number
  /** Last logical row index to render (exclusive). */
  end: number
  /** Top spacer height in pixels. */
  padTop: number
  /** Bottom spacer height in pixels. */
  padBottom: number
}

/**
 * Windows a series files table once there are at least {@link FILE_WINDOW_THRESHOLD} files,
 * mounting only the viewport plus overscan while preserving measured row heights, keyboard focus,
 * and scroll anchoring.
 */
export function useFileTableWindow(
  rows: readonly WindowableFileRow[],
  tbody: HTMLTableSectionElement | null,
  layoutResetKey: string,
): FileTableWindow {
  const active = rows.length >= FILE_WINDOW_THRESHOLD
  const heightsRef = useRef(new Map<string, number>())
  const usualRef = useRef<number | null>(null)
  const prevResetKey = useRef(layoutResetKey)
  const [measureVersion, setMeasureVersion] = useState(0)
  const [range, setRange] = useState<[number, number]>(() => [0, Math.min(rows.length, INITIAL_ROWS)])
  const [focusedIndex, setFocusedIndex] = useState<number | null>(null)

  if (prevResetKey.current !== layoutResetKey) {
    prevResetKey.current = layoutResetKey
    heightsRef.current.clear()
    usualRef.current = null
  }

  const addUp = useCallback(() => {
    const out = new Float64Array(rows.length + 1)
    const heights = heightsRef.current
    const fallback = usualRef.current ?? DEFAULT_ROW_HEIGHT
    for (let i = 0; i < rows.length; i++) {
      out[i + 1] = out[i] + (heights.get(rows[i].relativePath) ?? fallback)
    }
    return out
  }, [rows])

  const offsets = useMemo(() => {
    void layoutResetKey
    void measureVersion
    void range
    return addUp()
  }, [addUp, layoutResetKey, measureVersion, range])

  const offsetsRef = useRef(offsets)
  offsetsRef.current = offsets
  const rowsLengthRef = useRef(rows.length)
  rowsLengthRef.current = rows.length
  const rangeRef = useRef(range)
  rangeRef.current = range

  const recompute = useCallback(
    (force = false) => {
      const count = rowsLengthRef.current
      if (!active || !tbody || count === 0) return
      const off = offsetsRef.current
      const scrollTop = pageScrollTop()
      const viewportH = pageViewportHeight()
      const tbodyTop = tbody.getBoundingClientRect().top + scrollTop
      const visTop = scrollTop - tbodyTop
      const visBottom = visTop + viewportH

      if (!force) {
        const [prevStart, prevEnd] = rangeRef.current
        const clampedStart = Math.min(prevStart, count)
        const clampedEnd = Math.min(Math.max(clampedStart, prevEnd), count)
        const topCovered = clampedStart === 0 || off[clampedStart] <= visTop - OVERSCAN_PX * 0.75
        const bottomCovered = clampedEnd >= count || off[clampedEnd] >= visBottom + OVERSCAN_PX * 0.75
        if (topCovered && bottomCovered) return
      }

      const viewStart = visTop - OVERSCAN_PX
      const viewEnd = visBottom + OVERSCAN_PX

      let lo = 0
      let hi = count
      while (lo < hi) {
        const mid = (lo + hi) >>> 1
        if (off[mid + 1] <= viewStart) lo = mid + 1
        else hi = mid
      }
      const start = Math.min(lo, count)

      lo = start
      hi = count
      while (lo < hi) {
        const mid = (lo + hi) >>> 1
        if (off[mid] < viewEnd) lo = mid + 1
        else hi = mid
      }
      const end = Math.max(start, Math.min(lo, count))

      setRange((prev) => (prev[0] === start && prev[1] === end ? prev : [start, end]))
    },
    [active, tbody],
  )

  useLayoutEffect(() => {
    if (!active || !tbody) return

    whenTabShown(tbody, () => recompute(true))

    let frame = 0
    const onScroll = () => {
      if (frame !== 0) return
      frame = requestAnimationFrame(() => {
        frame = 0
        recompute(false)
      })
    }

    let lastWidth = tbody.clientWidth
    const observer =
      typeof ResizeObserver === 'undefined'
        ? null
        : new ResizeObserver(() => {
            const width = tbody.clientWidth
            if (width <= 0) return
            if (width !== lastWidth) {
              lastWidth = width
              heightsRef.current.clear()
              usualRef.current = null
              setMeasureVersion((v) => v + 1)
              return
            }
            recompute(true)
          })
    observer?.observe(tbody)

    const onFocusIn = (event: FocusEvent) => {
      if (!(event.target instanceof Element)) return
      let visible = true
      try {
        visible = event.target.matches(':focus-visible')
      } catch {
        visible = true
      }
      if (!visible) return
      const tr = event.target.closest<HTMLElement>('tr[data-file-idx]')
      const idx = tr ? Number(tr.dataset.fileIdx) : NaN
      if (Number.isInteger(idx) && idx >= 0) setFocusedIndex(idx)
    }
    const onFocusOut = (event: FocusEvent) => {
      if (!(event.relatedTarget instanceof Node) || !tbody.contains(event.relatedTarget)) {
        setFocusedIndex(null)
      }
    }

    const unlisten = onPageScroll(onScroll)
    window.addEventListener('resize', onScroll, { passive: true })
    tbody.addEventListener('focusin', onFocusIn)
    tbody.addEventListener('focusout', onFocusOut)
    return () => {
      if (frame !== 0) cancelAnimationFrame(frame)
      observer?.disconnect()
      unlisten()
      window.removeEventListener('resize', onScroll)
      tbody.removeEventListener('focusin', onFocusIn)
      tbody.removeEventListener('focusout', onFocusOut)
    }
  }, [active, tbody, recompute])

  useLayoutEffect(() => {
    if (!active) return
    recompute(true)
  }, [active, rows, layoutResetKey, measureVersion, recompute])

  // Keep the visible row anchored when newly measured rows above the viewport refine their height.
  const held = useRef<{ key: string; index: number; y: number } | null>(null)
  const scrolledAt = useRef(0)
  const holdTop = useCallback(() => {
    held.current = null
    if (!active || !tbody) return
    const top = tbody.getBoundingClientRect().top
    if (top >= 0) return
    const index = rowAt(offsetsRef.current, -top)
    const row = tbody.querySelector<HTMLElement>(`tr[data-file-idx="${index}"]`)
    if (row) held.current = { key: rows[index]?.relativePath ?? '', index, y: placeOnPage(row, tbody) }
  }, [active, tbody, rows])

  useLayoutEffect(() => {
    if (!active) return
    const onScroll = () => {
      scrolledAt.current = performance.now()
      holdTop()
    }
    return onPageScroll(onScroll)
  }, [active, holdTop])

  useLayoutEffect(() => {
    const was = held.current
    if (active && tbody && was && rows[was.index]?.relativePath === was.key) {
      const row = tbody.querySelector<HTMLElement>(`tr[data-file-idx="${was.index}"]`)
      const moved = row ? placeOnPage(row, tbody) - was.y : 0
      const flicking = webkit && performance.now() - scrolledAt.current < 150
      if (Math.abs(moved) >= 1 && !flicking) scrollPageTo(pageScrollTop() + moved)
    }
    holdTop()
  })

  // Measure rendered rows after commit to refine prefix-sum heights without layout thrashing.
  const redraw = useRef(0)
  useLayoutEffect(() => () => window.clearTimeout(redraw.current), [])
  useLayoutEffect(() => {
    if (!active || !tbody) return
    const heights = heightsRef.current
    let off = 0
    const measured: number[] = []
    for (const tr of tbody.querySelectorAll<HTMLElement>('tr[data-file-idx]')) {
      const idx = Number(tr.dataset.fileIdx)
      const row = rows[idx]
      if (!row) continue
      const h = tr.getBoundingClientRect().height
      if (h <= 0) continue
      measured.push(h)
      const stored = heights.get(row.relativePath)
      const expected = stored ?? usualRef.current ?? DEFAULT_ROW_HEIGHT
      if (stored !== undefined && Math.abs(stored - h) <= 2) continue
      heights.set(row.relativePath, h)
      off += Math.abs(h - expected)
    }
    if (usualRef.current === null && measured.length > 0) {
      usualRef.current = measured.sort((a, b) => a - b)[measured.length >> 1]
    } else if (off <= 2) {
      return
    }
    offsetsRef.current = addUp()
    window.clearTimeout(redraw.current)
    redraw.current = window.setTimeout(
      () => startTransition(() => setMeasureVersion((v) => v + 1)),
      REDRAW_REST_MS,
    )
  }, [active, tbody, rows, range, layoutResetKey, measureVersion, addUp])

  if (!active) {
    return {
      active: false,
      start: 0,
      end: rows.length,
      padTop: 0,
      padBottom: 0,
    }
  }

  let start = Math.min(range[0], rows.length)
  let end = Math.min(Math.max(start, range[1]), rows.length)
  if (end === start && rows.length > 0) {
    end = Math.min(rows.length, start + INITIAL_ROWS)
  }

  if (focusedIndex !== null && focusedIndex < rows.length) {
    if (focusedIndex < start && start - focusedIndex <= 40) start = focusedIndex
    else if (focusedIndex >= end && focusedIndex - end <= 40) end = focusedIndex + 1
  }

  const totalHeight = offsets[rows.length] ?? 0
  const padTop = Math.max(0, Math.round(offsets[start] ?? 0))
  const padBottom = Math.max(0, Math.round(totalHeight - (offsets[end] ?? totalHeight)))

  return {
    active: true,
    start,
    end,
    padTop,
    padBottom,
  }
}

function placeOnPage(row: HTMLElement, tbody: HTMLElement): number {
  let y = row.getBoundingClientRect().top - tbody.getBoundingClientRect().top
  for (let el: Element | null = tbody; el instanceof HTMLElement; el = el.offsetParent) y += el.offsetTop
  return y
}

function rowAt(offsets: Float64Array, y: number): number {
  let lo = 0
  let hi = offsets.length - 1
  while (lo < hi) {
    const mid = (lo + hi) >>> 1
    if (offsets[mid + 1] <= y) lo = mid + 1
    else hi = mid
  }
  return Math.max(0, Math.min(lo, offsets.length - 2))
}
