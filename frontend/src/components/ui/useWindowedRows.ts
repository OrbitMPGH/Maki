import { useCallback, useLayoutEffect, useRef, useState } from 'react'
import { onScrollRestored, pendingScrollRestore } from '../../lib/navHistory'
import { onPageScroll, pageScrollTop, pageViewportHeight } from '../../lib/pageScroll'
import { webkit } from '../../lib/webkit'

/**
 * Row windowing for the library's grid and list views.
 *
 * `.cover-card` / `.series-row` already carry `content-visibility: auto` outside Safari, which is what
 * keeps *painting* a big library cheap: the browser skips layout and paint for anything off screen.
 * What that can't skip is React: every card is still a component instance and ~18 DOM nodes, so a
 * 2,000-series library commits ~36,000 nodes on the first render of the page and holds them for
 * as long as it is mounted. This hook is the other half: it keeps the off-screen rows out of the
 * tree entirely, replacing them with padding on a wrapper element.
 *
 * The trade is real and is why this is thresholded rather than always on: with rows unmounted,
 * the browser's own Ctrl+F can only find what is currently rendered. Below
 * {@link WINDOW_MIN_ITEMS} nothing is windowed, so find-in-page reaches everything; above it the
 * page's own filter box is the practical way to find a series anyway, and mount cost is the thing that
 * actually hurts.
 *
 * Measured, not configured: the row height comes from the first rendered child (in a single column,
 * from each row that has been mounted, since those differ in height) and the column
 * count from the container's resolved `grid-template-columns`, so Mantine's responsive `cols`
 * breakpoints and the three density presets need no duplicate table here. Everything the hook
 * measures is a function of layout only, never of the range it produces, which is what keeps the
 * ResizeObserver from feeding back into itself.
 */

/**
 * Item count at which windowing switches on. Below this the full list renders. Lower in Safari, which
 * works out the styles of every mounted card on each page change, tint and late stylesheet, where
 * Chrome leaves out what `content-visibility` skips.
 */
export const WINDOW_MIN_ITEMS = webkit ? 120 : 600

/** Rows rendered beyond the viewport on each side, so a fast scroll doesn't reach empty space. */
const OVERSCAN_ROWS = 3

/**
 * Items rendered before anything has been measured. Enough to fill a tall viewport at the densest
 * grid (10 columns), and enough to guarantee there is a child for `measure` to read.
 */
const INITIAL_ITEMS = 80

interface Metrics {
  /** Columns in the container, 1 for the list view. */
  perRow: number
  /** Height of one row in pixels, excluding the gap below it. */
  rowHeight: number
  /** Row gap between two rendered rows. */
  gap: number
}

const UNMEASURED: Metrics = { perRow: 1, rowHeight: 0, gap: 0 }

export interface WindowedRows {
  /**
   * Attach to the padded wrapper. Its top edge is the origin row 0 is measured from, which is why
   * it has to be the element that does *not* carry the items.
   */
  outerRef: (el: HTMLDivElement | null) => void
  /**
   * Attach to the element that lays the items out (the grid or the stack). Passed explicitly
   * rather than derived from the wrapper's first child: Mantine's SimpleGrid emits a `<style>`
   * element for its responsive column variables as a *sibling* of its root, so the wrapper's
   * first child is that style tag, not the grid.
   */
  innerRef: (el: HTMLDivElement | null) => void
  /** Render `items.slice(start, end)`. */
  start: number
  end: number
  /** Stand-in height for the rows above and below the rendered slice. */
  padTop: number
  padBottom: number
}

/**
 * @param count Number of items the full list would render.
 * @param enabled Pass false to render everything (small library, or a view that opts out).
 * @param initialItems Items to render before anything has been measured.
 */
export function useWindowedRows(count: number, enabled: boolean, initialItems = INITIAL_ITEMS): WindowedRows {
  // Both elements live in state rather than refs so that swapping views (grid ↔ list mounts a
  // different pair) re-runs the subscription against the new ones. A ref would leave the
  // ResizeObserver watching the unmounted element.
  const [wrapper, setWrapper] = useState<HTMLDivElement | null>(null)
  const [container, setContainer] = useState<HTMLDivElement | null>(null)
  const [metrics, setMetrics] = useState<Metrics>(UNMEASURED)
  // Null until the first range is worked out. What is mounted stays until then, or turning windowing on
  // would drop every row but the first for one commit: focus lost, covers fading in again.
  const [rows, setRows] = useState<[number, number] | null>(null)
  const [mountedBefore, setMountedBefore] = useState(0)
  if (!enabled && (mountedBefore !== count || rows)) {
    setMountedBefore(count)
    setRows(null)
  }
  // Heights of single-column rows by index, as they were when they left. A spacer that is off by a few
  // pixels moves what is on screen, and scroll anchoring does not correct for changed padding.
  const [heights] = useState(() => new Map<number, number>())
  // The row holding keyboard focus stays mounted, or scrolling away would drop focus to the body.
  const [focusedRow, setFocusedRow] = useState<number | null>(null)
  const sliceStart = useRef(0)
  const perRow = useRef(1)
  const measuredFor = useRef('')

  /**
   * Re-reads the layout facts. Deliberately does not look at the wrapper's own height: that
   * moves with the padding this hook writes, and reading it here would make the ResizeObserver
   * chase its own tail.
   */
  const measure = useCallback(() => {
    const grid = container
    if (!grid || !(grid.firstElementChild instanceof HTMLElement)) return

    const style = getComputedStyle(grid)
    const nextPerRow =
      style.display === 'grid'
        ? Math.max(1, style.gridTemplateColumns.split(' ').filter(Boolean).length)
        : 1
    const gap = parseFloat(style.rowGap) || 0
    // Row height is read once per width and column count. Re-reading it as the slice moves makes it
    // depend on the range (engine cards vary per row, unlaid-out ones report their placeholder),
    // which fed back through the layout effect until React aborted with error #185.
    const layoutKey = `${grid.clientWidth}|${nextPerRow}`
    const sameLayout = measuredFor.current === layoutKey
    if (!sameLayout) heights.clear()
    measuredFor.current = layoutKey
    setMetrics((prev) => {
      const rowHeight = prev.rowHeight > 0 && sameLayout ? prev.rowHeight : laidOutHeight(grid)
      return prev.perRow === nextPerRow && prev.rowHeight === rowHeight && prev.gap === gap
        ? prev
        : { perRow: nextPerRow, rowHeight, gap }
    })
  }, [container, heights])

  /** Picks the row range covering the viewport plus overscan. */
  const recompute = useCallback(
    (overrideScrollTop?: number) => {
      const stride = metrics.rowHeight + metrics.gap
      if (!wrapper || stride <= 0) return

      const lastIndex = Math.max(0, Math.ceil(count / metrics.perRow) - 1)
      // The wrapper's top edge is where row 0 starts and does not move when the padding inside it
      // changes, unlike the inner grid's, which is why the ref goes on the wrapper.
      const currentScrollTop = pageScrollTop()
      const scrollTop = overrideScrollTop ?? pendingScrollRestore() ?? currentScrollTop
      const top = wrapper.getBoundingClientRect().top + currentScrollTop
      if (metrics.perRow === 1 && container) {
        for (const [i, child] of itemsIn(container).entries()) {
          heights.set(sliceStart.current + i, child.getBoundingClientRect().height)
        }
      }
      const first = Math.min(
        Math.max(0, rowAt(scrollTop - top, lastIndex, metrics, heights) - OVERSCAN_ROWS),
        lastIndex,
      )
      const last = Math.min(
        Math.max(
          first,
          rowAt(scrollTop + pageViewportHeight() - top, lastIndex, metrics, heights) + 1 + OVERSCAN_ROWS,
        ),
        lastIndex,
      )
      setRows((prev) => (prev?.[0] === first && prev[1] === last ? prev : [first, last]))
    },
    [count, metrics, wrapper, container, heights],
  )

  const result = windowFor(count, enabled, metrics, rows, focusedRow, Math.max(initialItems, mountedBefore), heights)

  // Ahead of the effect below, which reads both to tell which rows are mounted.
  useLayoutEffect(() => {
    sliceStart.current = result.start
    perRow.current = metrics.perRow
  })

  useLayoutEffect(() => {
    if (!enabled || !wrapper || !container) return

    const focusedItem = (target: EventTarget | Element | null) => {
      // Keyboard focus only: a clicked card would otherwise keep every row up to the viewport mounted.
      if (!(target instanceof Element) || !container.contains(target) || !focusVisible(target)) return
      let item: Node | null = target
      while (item && item.parentNode !== container) item = item.parentNode
      const index = item instanceof Element ? itemsIn(container).indexOf(item) : -1
      if (index >= 0) setFocusedRow(Math.floor((sliceStart.current + index) / perRow.current))
    }

    measure()
    // Focus may have arrived before windowing did.
    if (metrics.rowHeight > 0) focusedItem(document.activeElement)
    recompute()

    // Coalesce to one recompute per frame: a scroll fires far more often than it can paint.
    // While a View Transition is capturing (`data-page-settling`), rAF is paused by the browser,
    // so recompute synchronously to keep the slice aligned with ScrollMemory's restored offset.
    let frame = 0
    const onScroll = () => {
      if (document.documentElement.dataset.pageSettling !== undefined) {
        if (!container.contains(document.activeElement)) setFocusedRow(null)
        recompute()
        return
      }
      if (frame) return
      frame = requestAnimationFrame(() => {
        frame = 0
        if (!container.contains(document.activeElement)) setFocusedRow(null)
        recompute()
      })
    }
    const unlistenRestore = onScrollRestored((restoredTop) => {
      recompute(restoredTop)
    })
    const onFocusIn = (event: FocusEvent) => focusedItem(event.target)
    const onFocusOut = (event: FocusEvent) => {
      if (!(event.relatedTarget instanceof Node) || !container.contains(event.relatedTarget)) setFocusedRow(null)
    }
    const onResize = () => {
      measure()
      recompute()
    }

    // The grid's *width* is what changes the column count and the card height; its height also
    // changes as the rendered slice moves, which is harmless because `measure` reads neither.
    const observer = new ResizeObserver(onResize)
    observer.observe(container)

    const unlisten = onPageScroll(onScroll)
    window.addEventListener('resize', onResize)
    container.addEventListener('focusin', onFocusIn)
    container.addEventListener('focusout', onFocusOut)
    return () => {
      if (frame) cancelAnimationFrame(frame)
      observer.disconnect()
      unlisten()
      unlistenRestore()
      window.removeEventListener('resize', onResize)
      container.removeEventListener('focusin', onFocusIn)
      container.removeEventListener('focusout', onFocusOut)
    }
  }, [enabled, wrapper, container, metrics, measure, recompute])

  return { outerRef: setWrapper, innerRef: setContainer, ...result }
}

/** The mounted items in order, without a removed one that `Reflow` keeps among them while it fades. */
const itemsIn = (container: Element) => [...container.children].filter((child) => !child.hasAttribute('inert'))

/** Where a row starts, from the top of row 0. */
function rowTop(row: number, { perRow, rowHeight, gap }: Metrics, heights: ReadonlyMap<number, number>): number {
  if (perRow > 1) return row * (rowHeight + gap)
  let top = 0
  for (let i = 0; i < row; i++) top += (heights.get(i) ?? rowHeight) + gap
  return top
}

/** The row at a distance from the top of row 0. */
function rowAt(y: number, lastIndex: number, metrics: Metrics, heights: ReadonlyMap<number, number>): number {
  if (metrics.perRow > 1) return Math.floor(y / (metrics.rowHeight + metrics.gap))
  let bottom = 0
  for (let i = 0; i <= lastIndex; i++) {
    bottom += (heights.get(i) ?? metrics.rowHeight) + metrics.gap
    if (bottom > y) return i
  }
  return lastIndex
}

/** Height of the first child the browser has laid out, skipping content-visibility placeholders. */
function laidOutHeight(grid: HTMLElement): number {
  for (const child of grid.children) {
    if (!(child instanceof HTMLElement)) continue
    if (child.checkVisibility && !child.checkVisibility({ contentVisibilityAuto: true })) continue
    return child.offsetHeight
  }
  return (grid.firstElementChild as HTMLElement).offsetHeight
}

function focusVisible(element: Element): boolean {
  try {
    return element.matches(':focus-visible')
  } catch {
    return true
  }
}

function windowFor(
  count: number,
  enabled: boolean,
  metrics: Metrics,
  rows: [number, number] | null,
  focusedRow: number | null,
  initialItems: number,
  heights: ReadonlyMap<number, number>,
): Omit<WindowedRows, 'outerRef' | 'innerRef'> {
  if (!enabled) {
    return { start: 0, end: count, padTop: 0, padBottom: 0 }
  }

  const stride = metrics.rowHeight + metrics.gap
  if (stride <= 0) {
    // First pass: render enough to fill the viewport and to give `measure` something to read.
    return { start: 0, end: Math.min(count, initialItems), padTop: 0, padBottom: 0 }
  }

  const lastIndex = Math.max(0, Math.ceil(count / metrics.perRow) - 1)
  // Clamped here as well as in `recompute`: a filter that shrinks the list re-renders with the
  // previous range still in state, and an unclamped `start` past the end would render nothing.
  let lastRow = Math.min(rows ? rows[1] : Math.ceil(initialItems / metrics.perRow) - 1, lastIndex)
  let firstRow = Math.min(rows ? rows[0] : 0, lastRow)
  if (focusedRow !== null && focusedRow <= lastIndex) {
    firstRow = Math.min(firstRow, focusedRow)
    lastRow = Math.max(lastRow, focusedRow)
  }
  return {
    start: firstRow * metrics.perRow,
    end: Math.min(count, (lastRow + 1) * metrics.perRow),
    padTop: rowTop(firstRow, metrics, heights),
    // One stride per hidden row below: the grid renders no gap after the last visible row, so
    // each skipped row owes its own gap as well as its height.
    padBottom: Math.max(
      0,
      rowTop(lastIndex + 1, metrics, heights) - rowTop(lastRow + 1, metrics, heights),
    ),
  }
}
