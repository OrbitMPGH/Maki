import { startTransition, useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { onPageScroll, pageScrollTop, pageViewportHeight, scrollPageTo } from '../../lib/pageScroll'
import { whenTabShown } from '../../lib/tabStage'
import { webkit } from '../../lib/webkit'

/** Row count above which chapter rows are windowed. */
export const CHAPTER_WINDOW_THRESHOLD = 80

/** Pixels of rows rendered above and below the viewport to absorb fast scrolling. A quarter of them scrolled through mounts the next few. */
const OVERSCAN_PX = 1000

/** The same just after a jump: along the range bar one follows the other, and each mounts a new screen of rows. */
const JUMP_OVERSCAN_PX = 150

/** How long after the last jump the rows further out are mounted. */
const JUMP_REST_MS = 120

/** How long a slice stands before the page's length follows the heights measured in it. */
const REDRAW_REST_MS = 150

export interface WindowableChapterRow {
  readonly kind: 'chapter' | 'span' | 'volume'
  readonly collapsed?: boolean
  /** A finished volume folded to one line. */
  readonly done?: boolean
  readonly key: string
}

/** Where rows are, mounted or not, in pixels below the table body's top. */
export interface ChapterRowPlaces {
  offsetOf: (index: number) => number
  /** The row at a distance from the table body's top, the first or last one for a distance outside it. */
  indexAt: (y: number) => number
  /** After a jump: mounts the rows on screen now, rather than a frame after the scroll, and the ones around them once it rests. */
  refresh: () => void
}

export const NO_PLACES: ChapterRowPlaces = { offsetOf: () => 0, indexAt: () => 0, refresh: () => {} }

const VOLUME_GAP = 10

/** Folded volumes in a row stand together, without the gap that sets an open one apart. */
export const hasVolumeGap = (rows: readonly WindowableChapterRow[], index: number) =>
  index > 0 && !(rows[index].done && rows[index - 1].done)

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
  places: ChapterRowPlaces
}

function defaultRowHeight(rows: readonly WindowableChapterRow[], index: number, asList: boolean): number {
  const row = rows[index]
  if (row.kind === 'volume') return (row.done ? 48 : 56) + (hasVolumeGap(rows, index) ? VOLUME_GAP : 0)
  if (row.kind === 'span') return asList ? 84 : 56
  return asList ? 76 : 49
}

/**
 * Windows a chapter table's rows once there are more than {@link CHAPTER_WINDOW_THRESHOLD}, keeping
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
  // What most chapter rows turned out to be here. Rows nobody has seen yet count as that tall, so that
  // they hardly move anything when they do mount.
  const usualRef = useRef<number | null>(null)
  const prevResetKey = useRef(layoutResetKey)
  const [measureVersion, setMeasureVersion] = useState(0)
  // No rows until the tab stands. Whatever takes the page to its place does that in the same moment, so the
  // first rows to mount are the ones that show.
  const [range, setRange] = useState<[number, number]>([0, 0])
  const standing = useRef(false)
  const [focusedIndex, setFocusedIndex] = useState<number | null>(null)

  if (prevResetKey.current !== layoutResetKey) {
    prevResetKey.current = layoutResetKey
    heightsRef.current.clear()
    usualRef.current = null
  }

  // Prefix sums: offsets[i] is the top y of row i; offsets[rows.length] is total content height.
  const addUp = useCallback(() => {
    const out = new Float64Array(rows.length + 1)
    const heights = heightsRef.current
    for (let i = 0; i < rows.length; i++) {
      const r = rows[i]
      const h = heights.get(r.key) ?? (r.kind === 'chapter' ? usualRef.current : null) ?? defaultRowHeight(rows, i, asList)
      out[i + 1] = out[i] + h
    }
    return out
  }, [rows, asList])
  // Each new slice is drawn with every height known by then.
  const offsets = useMemo(() => {
    void measureVersion
    void range
    return addUp()
  }, [addUp, measureVersion, range])

  const offsetsRef = useRef(offsets)
  offsetsRef.current = offsets
  const rowsLengthRef = useRef(rows.length)
  rowsLengthRef.current = rows.length
  const rangeRef = useRef(range)
  rangeRef.current = range

  /** Running while the rows further out wait for a jump to rest. */
  const resting = useRef(0)
  const recompute = useCallback(
    (force = false) => {
      const count = rowsLengthRef.current
      if (!active || !tbody || count === 0 || !standing.current) return
      const off = offsetsRef.current
      const scrollTop = pageScrollTop()
      const viewportH = pageViewportHeight()
      const overscan = resting.current === 0 ? OVERSCAN_PX : JUMP_OVERSCAN_PX
      const tbodyTop = tbody.getBoundingClientRect().top + scrollTop
      const visTop = scrollTop - tbodyTop
      const visBottom = visTop + viewportH

      if (!force) {
        const [prevStart, prevEnd] = rangeRef.current
        const clampedStart = Math.min(prevStart, count)
        const clampedEnd = Math.min(Math.max(clampedStart, prevEnd), count)
        const topCovered = clampedStart === 0 || off[clampedStart] <= visTop - overscan * 0.75
        const bottomCovered = clampedEnd >= count || off[clampedEnd] >= visBottom + overscan * 0.75
        if (topCovered && bottomCovered) return
      }

      const viewStart = visTop - overscan
      const viewEnd = visBottom + overscan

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
  const jumped = useCallback(() => {
    standing.current = true
    window.clearTimeout(resting.current)
    resting.current = window.setTimeout(() => {
      resting.current = 0
      startTransition(() => recompute(true))
    }, JUMP_REST_MS)
    recompute(true)
  }, [recompute])

  // Subscribe to scroll, resize, and keyboard focus.
  useLayoutEffect(() => {
    if (!active || !tbody) return

    whenTabShown(tbody, jumped)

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
        usualRef.current = null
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
      window.clearTimeout(resting.current)
      resting.current = 0
      standing.current = false
      observer.disconnect()
      unlisten()
      window.removeEventListener('resize', onScroll)
      tbody.removeEventListener('focusin', onFocusIn)
      tbody.removeEventListener('focusout', onFocusOut)
    }
  }, [active, tbody, recompute, jumped])

  // Re-evaluate visible slice when row count, order, or measured offsets change.
  useLayoutEffect(() => {
    if (!active) return
    recompute(true)
  }, [active, rows, measureVersion, recompute])

  // Rows that mount or are measured above the window move the ones in it. The browser's own correction
  // leaves out Safari and doesn't know a spacer from a row, so it is off for this table (series.css) and
  // the scroll follows here: the row at the window's top edge stays where it was.
  const held = useRef<{ key: string; index: number; y: number } | null>(null)
  const scrolledAt = useRef(0)
  const holdTop = useCallback(() => {
    held.current = null
    if (!active || !tbody) return
    const top = tbody.getBoundingClientRect().top
    if (top >= 0) return
    const index = rowAt(offsetsRef.current, -top)
    const row = tbody.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]:not(.chapter-volume-row)`)
    if (row) held.current = { key: rows[index]?.key, index, y: placeOnPage(row, tbody) }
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
    if (active && tbody && was && rows[was.index]?.key === was.key) {
      const row = tbody.querySelector<HTMLElement>(`tr[data-row-idx="${was.index}"]`)
      const moved = row ? placeOnPage(row, tbody) - was.y : 0
      // A scroll set from script ends a flick on iOS. A few pixels of movement in it don't show.
      const flicking = webkit && performance.now() - scrolledAt.current < 150
      if (Math.abs(moved) >= 1 && !flicking) scrollPageTo(pageScrollTop() + moved)
    }
    holdTop()
  })

  // Measure rendered rows once after commit to refine prefix-sum heights without feedback loops. The rows
  // are where they are, so only the page's length is off until the next slice, or until this one has stood
  // a moment. Drawing every slice twice made a fast scroll cost twice as much.
  const redraw = useRef(0)
  useLayoutEffect(() => () => window.clearTimeout(redraw.current), [])
  useLayoutEffect(() => {
    if (!active || !tbody) return
    const heights = heightsRef.current
    // Summed up: a pixel in each of twenty rows is most of a row by the last one.
    let off = 0
    const chapterHeights: number[] = []
    for (const tr of tbody.querySelectorAll<HTMLElement>('tr[data-row-idx]')) {
      const idx = Number(tr.dataset.rowIdx)
      const row = rows[idx]
      if (!row) continue
      let h = tr.getBoundingClientRect().height
      if (h <= 0) continue
      const prev = tr.previousElementSibling
      // The pinned heading stands without its gap row. It counts all the same: after a jump into a volume it is
      // the only one there, and an unknown height would move the rows each time it is pinned or let go.
      if (tr.dataset.pinnedVolume === 'true') h += hasVolumeGap(rows, idx) ? VOLUME_GAP : 0
      else if (row.kind === 'volume' && prev instanceof HTMLElement && prev.classList.contains('chapter-volume-gap')) {
        h += prev.getBoundingClientRect().height
      }
      if (row.kind === 'chapter') chapterHeights.push(h)
      const stored = heights.get(row.key)
      const expected = stored ?? (row.kind === 'chapter' ? usualRef.current : null) ?? defaultRowHeight(rows, idx, asList)
      if (stored !== undefined && Math.abs(stored - h) <= 2) continue
      heights.set(row.key, h)
      off += Math.abs(h - expected)
    }
    // Settled once for a layout: following each new row would move all the ones nobody has seen.
    if (usualRef.current === null && chapterHeights.length > 0) {
      usualRef.current = chapterHeights.sort((a, b) => a - b)[chapterHeights.length >> 1]
    } else if (off <= 2) return
    offsetsRef.current = addUp()
    window.clearTimeout(redraw.current)
    redraw.current = window.setTimeout(() => startTransition(() => setMeasureVersion((v) => v + 1)), REDRAW_REST_MS)
  }, [active, tbody, rows, range, asList, layoutResetKey, addUp])

  // Lasts as long as the table body, so whoever asks always gets the latest rows.
  const places = useMemo<ChapterRowPlaces>(() => {
    if (!tbody) return NO_PLACES
    // The rows that are there say it themselves. Heights nobody has measured are an estimate, and on a
    // phone, where titles wrap, the estimates of a few hundred rows are soon several rows off.
    const at = (index: number) =>
      tbody.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]:not([data-pinned-volume="true"])`)
    const startOf = (row: Element): number => {
      const before = row.previousElementSibling
      // A stuck heading is not where it belongs, but what stands before it is.
      if (!row.classList.contains('chapter-volume-row')) return row.getBoundingClientRect().top - tbody.getBoundingClientRect().top
      return before ? startOf(before) + before.getBoundingClientRect().height : 0
    }
    // With its gap, which is how the heights are added up.
    const startWithGap = (row: Element) =>
      row.previousElementSibling?.classList.contains('chapter-volume-gap') ? startOf(row.previousElementSibling) : startOf(row)
    return {
      offsetOf: (index) => {
        const row = at(index)
        if (row) return startWithGap(row)
        return active ? (offsetsRef.current[Math.max(0, Math.min(index, rowsLengthRef.current))] ?? 0) : 0
      },
      indexAt: (y) => {
        const mounted = tbody.querySelectorAll<HTMLElement>('tr[data-row-idx]:not([data-pinned-volume="true"])')
        let lo = 0
        let hi = mounted.length
        while (lo < hi) {
          const mid = (lo + hi) >>> 1
          if (startWithGap(mounted[mid]) <= y) lo = mid + 1
          else hi = mid
        }
        const row = mounted[lo - 1]
        const inside = row && (lo < mounted.length || y < startOf(row) + row.getBoundingClientRect().height)
        if (active && !inside) return rowAt(offsetsRef.current, y)
        return row ? Number(row.dataset.rowIdx) : 0
      },
      refresh: active ? jumped : () => {},
    }
  }, [active, tbody, jumped])

  if (!active) {
    return {
      active: false,
      pinnedVolumeIndex: null,
      start: 0,
      end: rows.length,
      padTop: 0,
      padBottom: 0,
      places,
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
      ? Math.max(
          0,
          (heightsRef.current.get(rows[pinnedVolumeIndex].key) ?? defaultRowHeight(rows, pinnedVolumeIndex, asList)) -
            (hasVolumeGap(rows, pinnedVolumeIndex) ? VOLUME_GAP : 0),
        )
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
    places,
  }
}

/** How far down the page a row is laid out. Neither a scroll nor the page still rising in counts as movement. */
function placeOnPage(row: HTMLElement, tbody: HTMLElement): number {
  let y = row.getBoundingClientRect().top - tbody.getBoundingClientRect().top
  for (let el: Element | null = tbody; el instanceof HTMLElement; el = el.offsetParent) y += el.offsetTop
  return y
}

/** The row at `y` in prefix sums of row heights, the first or last one outside them. */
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
