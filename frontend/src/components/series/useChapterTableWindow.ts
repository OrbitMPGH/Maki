import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { onPageScroll, pageScrollTop, pageViewportHeight } from '../../lib/pageScroll'

/** Row count above which chapter rows are windowed so long "All" pages stay fast. */
export const CHAPTER_WINDOW_THRESHOLD = 80

/** Pixels of rows rendered above and below the viewport to absorb fast scrolling. */
const OVERSCAN_PX = 1000

/** Minimum remaining overscan before a scroll recomputes the mounted slice. */
const HYSTERESIS_PX = 500

export interface WindowableChapterRow {
  readonly kind: 'chapter' | 'span' | 'volume'
  readonly collapsed?: boolean
  readonly key: string
}

export interface ChapterTableWindow {
  /** Whether windowing is active for the current row count. */
  active: boolean
  /** Index of the volume header to keep pinned above the top spacer when scrolled mid-volume, or null. */
  pinnedVolumeIndex: number | null
  /** First logical row index to render in the main slice (inclusive). */
  start: number
  /** Last logical row index to render in the main slice (exclusive). */
  end: number
  /** Height of the top spacer row in pixels. */
  padTop: number
  /** Height of the bottom spacer row in pixels. */
  padBottom: number
  /** Where row `index` starts below the table body's top, mounted or not, so a row can be scrolled to. */
  offsetOf: (index: number) => number
}

function defaultRowHeight(row: WindowableChapterRow, index: number, asList: boolean): number {
  if (row.kind === 'volume') return index > 0 ? 66 : 56
  if (row.kind === 'span') return asList ? 84 : 56
  return asList ? 76 : 49
}

/**
 * Windows a chapter table's rows once the page exceeds {@link CHAPTER_WINDOW_THRESHOLD}, keeping
 * only the viewport plus overscan mounted in the DOM. Preserves sticky volume headings by keeping
 * the active volume's header mounted above the top spacer while scrolled into its chapters.
 */
export function useChapterTableWindow(
  rows: readonly WindowableChapterRow[],
  tbody: HTMLTableSectionElement | null,
  groupingActive: boolean,
  asList: boolean,
  layoutResetKey: string,
): ChapterTableWindow {
  const active = rows.length > CHAPTER_WINDOW_THRESHOLD
  const heightsRef = useRef(new Map<string, number>())
  const prevResetKey = useRef(layoutResetKey)
  const [measureVersion, setMeasureVersion] = useState(0)
  const [range, setRange] = useState<[number, number]>([0, 22])
  const [focusedIndex, setFocusedIndex] = useState<number | null>(null)

  if (prevResetKey.current !== layoutResetKey) {
    prevResetKey.current = layoutResetKey
    heightsRef.current.clear()
  }

  // Prefix sums: offsets[i] is the top y of row i; offsets[rows.length] is total content height.
  const offsets = useMemo(() => {
    void measureVersion
    const out = new Float64Array(rows.length + 1)
    const heights = heightsRef.current
    for (let i = 0; i < rows.length; i++) {
      const r = rows[i]
      const h = heights.get(r.key) ?? defaultRowHeight(r, i, asList)
      out[i + 1] = out[i] + h
    }
    return out
  }, [rows, asList, measureVersion])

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
        const topCovered = clampedStart === 0 || off[clampedStart] <= visTop - HYSTERESIS_PX
        const bottomCovered = clampedEnd >= count || off[clampedEnd] >= visBottom + HYSTERESIS_PX
        if (topCovered && bottomCovered) return
      }

      const viewStart = visTop - OVERSCAN_PX
      const viewEnd = visBottom + OVERSCAN_PX

      // Binary search for first row whose bottom > viewStart.
      let lo = 0
      let hi = count
      while (lo < hi) {
        const mid = (lo + hi) >>> 1
        if (off[mid + 1] <= viewStart) lo = mid + 1
        else hi = mid
      }
      const start = Math.min(lo, count)

      // Binary search for first row whose top >= viewEnd.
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

  // Subscribe to scroll, resize, and keyboard focus.
  useLayoutEffect(() => {
    if (!active || !tbody) return

    recompute(true)

    let frame = 0
    const onScroll = () => {
      if (frame !== 0) return
      frame = requestAnimationFrame(() => {
        frame = 0
        recompute(false)
      })
    }

    let lastWidth = tbody.clientWidth
    const observer = new ResizeObserver(() => {
      const width = tbody.clientWidth
      if (width !== lastWidth) {
        lastWidth = width
        heightsRef.current.clear()
        setMeasureVersion((v) => v + 1)
      }
      recompute(true)
    })
    observer.observe(tbody)

    const onFocusIn = (event: FocusEvent) => {
      if (!(event.target instanceof Element)) return
      let visible = true
      try {
        visible = event.target.matches(':focus-visible')
      } catch {
        visible = true
      }
      if (!visible) return
      const tr = event.target.closest<HTMLElement>('tr[data-row-idx]')
      const idx = tr ? Number(tr.dataset.rowIdx) : NaN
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
      observer.disconnect()
      unlisten()
      window.removeEventListener('resize', onScroll)
      tbody.removeEventListener('focusin', onFocusIn)
      tbody.removeEventListener('focusout', onFocusOut)
    }
  }, [active, tbody, recompute])

  // Re-evaluate visible slice when row count, order, or measured offsets change.
  useLayoutEffect(() => {
    if (!active) return
    recompute(true)
  }, [active, offsets, recompute])

  // Measure rendered rows once after commit to refine prefix-sum heights without feedback loops.
  useLayoutEffect(() => {
    if (!active || !tbody) return
    const heights = heightsRef.current
    let changed = false
    for (const tr of tbody.querySelectorAll<HTMLElement>('tr[data-row-idx]')) {
      const idx = Number(tr.dataset.rowIdx)
      const row = rows[idx]
      if (!row) continue
      // Skip the pinned volume header above the top spacer: its gap row is omitted there.
      if (tr.dataset.pinnedVolume === 'true') continue
      let h = tr.offsetHeight
      if (h <= 0) continue
      const prev = tr.previousElementSibling
      if (row.kind === 'volume' && prev instanceof HTMLElement && prev.classList.contains('chapter-volume-gap')) {
        h += prev.offsetHeight
      }
      const stored = heights.get(row.key)
      const expected = stored ?? defaultRowHeight(row, idx, asList)
      if (stored === undefined) {
        heights.set(row.key, h)
        if (Math.abs(h - expected) > 2) changed = true
      } else if (Math.abs(stored - h) > 2) {
        heights.set(row.key, h)
        changed = true
      }
    }
    let measureFrame = 0
    if (changed) {
      measureFrame = requestAnimationFrame(() => setMeasureVersion((v) => v + 1))
    }
    return () => {
      if (measureFrame !== 0) cancelAnimationFrame(measureFrame)
    }
  }, [active, tbody, rows, range, asList, layoutResetKey])

  if (!active) {
    return {
      active: false,
      pinnedVolumeIndex: null,
      start: 0,
      end: rows.length,
      padTop: 0,
      padBottom: 0,
      offsetOf: () => 0,
    }
  }

  let start = Math.min(range[0], rows.length)
  let end = Math.min(Math.max(start, range[1]), rows.length)

  // Keep a keyboard-focused row mounted if it is near the viewport.
  if (focusedIndex !== null && focusedIndex < rows.length) {
    if (focusedIndex < start && start - focusedIndex <= 40) start = focusedIndex
    else if (focusedIndex >= end && focusedIndex - end <= 40) end = focusedIndex + 1
  }

  let pinnedVolumeIndex: number | null = null
  if (groupingActive && start > 0 && start < rows.length && rows[start].kind !== 'volume') {
    for (let i = start - 1; i >= 0; i--) {
      if (rows[i].kind === 'volume') {
        if (!rows[i].collapsed) pinnedVolumeIndex = i
        break
      }
    }
  }

  const totalHeight = offsets[rows.length] ?? 0
  const rawPadTop = offsets[start] ?? 0
  // Subtract the pinned volume header's own height (without its gap row) so scroll height stays exact.
  const pinnedHeight =
    pinnedVolumeIndex !== null
      ? Math.max(0, (heightsRef.current.get(rows[pinnedVolumeIndex].key) ?? (pinnedVolumeIndex > 0 ? 66 : 56)) - (pinnedVolumeIndex > 0 ? 10 : 0))
      : 0
  const padTop = Math.max(0, Math.round(rawPadTop - pinnedHeight))
  const padBottom = Math.max(0, Math.round(totalHeight - (offsets[end] ?? totalHeight)))

  return {
    active: true,
    pinnedVolumeIndex,
    start,
    end,
    padTop,
    padBottom,
    offsetOf: (index: number) => offsets[Math.max(0, Math.min(index, rows.length))] ?? 0,
  }
}
