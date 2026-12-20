import { useCallback, useLayoutEffect, useRef, useState } from 'react'
import { onScrollRestored, pendingScrollRestore } from '../../lib/navHistory'
import { onPageScroll, pageScrollTop, pageViewportHeight } from '../../lib/pageScroll'

export const WINDOW_MIN_ITEMS = 600
const OVERSCAN_ROWS = 3
const INITIAL_ITEMS = 80
interface Metrics { perRow: number; rowHeight: number; gap: number }
const UNMEASURED: Metrics = { perRow: 1, rowHeight: 0, gap: 0 }
export interface WindowedRows {
  outerRef: (el: HTMLDivElement | null) => void; innerRef: (el: HTMLDivElement | null) => void; start: number; end: number; padTop: number;
  padBottom: number;
}

export function useWindowedRows(count: number, enabled: boolean): WindowedRows {
  const [wrapper, setWrapper] = useState<HTMLDivElement | null>(null)
  const [container, setContainer] = useState<HTMLDivElement | null>(null)
  const [metrics, setMetrics] = useState<Metrics>(UNMEASURED)
  const [rows, setRows] = useState<[number, number]>([0, 0])
  const [focusedRow, setFocusedRow] = useState<number | null>(null)
  const sliceStart = useRef(0)
  const perRow = useRef(1)
  const measuredFor = useRef('')
  const measure = useCallback(() => {
    const grid = container
    if (!grid || !(grid.firstElementChild instanceof HTMLElement)) return
    const style = getComputedStyle(grid)
    const nextPerRow = style.display === 'grid' ? Math.max(1, style.gridTemplateColumns.split(' ').filter(Boolean).length) : 1
    const gap = parseFloat(style.rowGap) || 0
    const layoutKey = `${grid.clientWidth}|${nextPerRow}`
    setMetrics((prev) => {
      const rowHeight = prev.rowHeight > 0 && measuredFor.current === layoutKey ? prev.rowHeight : laidOutHeight(grid)
      measuredFor.current = layoutKey
      return prev.perRow === nextPerRow && prev.rowHeight === rowHeight && prev.gap === gap ? prev : { perRow: nextPerRow, rowHeight, gap }
    })
  }, [container])
  const recompute = useCallback(
    (overrideScrollTop?: number) => {
      const stride = metrics.rowHeight + metrics.gap
      if (!wrapper || stride <= 0) return
      const lastIndex = Math.max(0, Math.ceil(count / metrics.perRow) - 1)
      const currentScrollTop = pageScrollTop()
      const scrollTop = overrideScrollTop ?? pendingScrollRestore() ?? currentScrollTop
      const top = wrapper.getBoundingClientRect().top + currentScrollTop
      const first = Math.min(Math.max(0, Math.floor((scrollTop - top) / stride) - OVERSCAN_ROWS), lastIndex)
      const last = Math.min(Math.max(first, Math.ceil((scrollTop + pageViewportHeight() - top) / stride) + OVERSCAN_ROWS), lastIndex)
      setRows((prev) => (prev[0] === first && prev[1] === last ? prev : [first, last]))
    },
    [count, metrics, wrapper],
  )
  useLayoutEffect(() => {
    if (!enabled || !wrapper || !container) return
    measure()
    recompute()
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
    const unlistenRestore = onScrollRestored((restoredTop) => { recompute(restoredTop) })
    const onFocusIn = (event: FocusEvent) => {
      if (!(event.target instanceof Element) || !focusVisible(event.target)) return
      let item: Node | null = event.target
      while (item && item.parentNode !== container) item = item.parentNode
      const index = item ? Array.prototype.indexOf.call(container.children, item) : -1
      if (index >= 0) setFocusedRow(Math.floor((sliceStart.current + index) / perRow.current))
    }
    const onFocusOut = (event: FocusEvent) => { if (!(event.relatedTarget instanceof Node) || !container.contains(event.relatedTarget)) setFocusedRow(null) }
    const onResize = () => { measure(); recompute() }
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
  }, [enabled, wrapper, container, measure, recompute])
  const refs = { outerRef: setWrapper, innerRef: setContainer }
  const result = windowFor(count, enabled, metrics, rows, focusedRow)
  useLayoutEffect(() => { sliceStart.current = result.start; perRow.current = metrics.perRow })
  return { ...refs, ...result }
}

function laidOutHeight(grid: HTMLElement): number {
  for (const child of grid.children) {
    if (!(child instanceof HTMLElement)) continue
    if (child.checkVisibility && !child.checkVisibility({ contentVisibilityAuto: true })) continue
    return child.offsetHeight
  }
  return (grid.firstElementChild as HTMLElement).offsetHeight
}

function focusVisible(element: Element): boolean { try { return element.matches(':focus-visible') } catch { return true } }

function windowFor(
  count: number,
  enabled: boolean,
  metrics: Metrics,
  rows: [number, number],
  focusedRow: number | null,
): Omit<WindowedRows, 'outerRef' | 'innerRef'> {
  if (!enabled) { return { start: 0, end: count, padTop: 0, padBottom: 0 } }
  const stride = metrics.rowHeight + metrics.gap
  if (stride <= 0) { return { start: 0, end: Math.min(count, INITIAL_ITEMS), padTop: 0, padBottom: 0 } }
  const lastIndex = Math.max(0, Math.ceil(count / metrics.perRow) - 1)
  let lastRow = Math.min(rows[1], lastIndex)
  let firstRow = Math.min(rows[0], lastRow)
  if (focusedRow !== null && focusedRow <= lastIndex) { firstRow = Math.min(firstRow, focusedRow); lastRow = Math.max(lastRow, focusedRow) }
  return { start: firstRow * metrics.perRow, end: Math.min(count, (lastRow + 1) * metrics.perRow), padTop: firstRow * stride, padBottom: Math.max(0, (lastIndex - lastRow) * stride) }
}
