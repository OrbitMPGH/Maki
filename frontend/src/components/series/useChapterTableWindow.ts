import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { onPageScroll, pageScrollTop, pageViewportHeight } from '../../lib/pageScroll'

export const CHAPTER_WINDOW_THRESHOLD = 80
const OVERSCAN_PX = 1000
const HYSTERESIS_PX = 500
export interface WindowableChapterRow { readonly kind: 'chapter' | 'span' | 'volume'; readonly collapsed?: boolean; readonly key: string }
export interface ChapterTableWindow {
  active: boolean; pinnedVolumeIndex: number | null; start: number; end: number; padTop: number; padBottom: number;
  offsetOf: (index: number) => number;
}

function defaultRowHeight(row: WindowableChapterRow, index: number, asList: boolean): number {
  if (row.kind === 'volume') return index > 0 ? 66 : 56
  if (row.kind === 'span') return asList ? 84 : 56
  return asList ? 76 : 49
}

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
  if (prevResetKey.current !== layoutResetKey) { prevResetKey.current = layoutResetKey; heightsRef.current.clear() }
  const offsets = useMemo(() => {
    void measureVersion
    const out = new Float64Array(rows.length + 1)
    const heights = heightsRef.current
    for (let i = 0; i < rows.length; i++) { const r = rows[i]; const h = heights.get(r.key) ?? defaultRowHeight(r, i, asList); out[i + 1] = out[i] + h }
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
    recompute(true)
    let frame = 0
    const onScroll = () => {
      if (frame !== 0) return
      frame = requestAnimationFrame(() => { frame = 0; recompute(false) })
    }
    let lastWidth = tbody.clientWidth
    const observer = new ResizeObserver(() => {
      const width = tbody.clientWidth
      if (width !== lastWidth) { lastWidth = width; heightsRef.current.clear(); setMeasureVersion((v) => v + 1) }
      recompute(true)
    })
    observer.observe(tbody)
    const onFocusIn = (event: FocusEvent) => {
      if (!(event.target instanceof Element)) return
      let visible = true
      try { visible = event.target.matches(':focus-visible') } catch { visible = true }
      if (!visible) return
      const tr = event.target.closest<HTMLElement>('tr[data-row-idx]')
      const idx = tr ? Number(tr.dataset.rowIdx) : NaN
      if (Number.isInteger(idx) && idx >= 0) setFocusedIndex(idx)
    }
    const onFocusOut = (event: FocusEvent) => { if (!(event.relatedTarget instanceof Node) || !tbody.contains(event.relatedTarget)) { setFocusedIndex(null) } }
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
  useLayoutEffect(() => {
    if (!active) return
    recompute(true)
  }, [active, offsets, recompute])
  useLayoutEffect(() => {
    if (!active || !tbody) return
    const heights = heightsRef.current
    let changed = false
    for (const tr of tbody.querySelectorAll<HTMLElement>('tr[data-row-idx]')) {
      const idx = Number(tr.dataset.rowIdx)
      const row = rows[idx]
      if (!row) continue
      if (tr.dataset.pinnedVolume === 'true') continue
      let h = tr.offsetHeight
      if (h <= 0) continue
      const prev = tr.previousElementSibling
      if (row.kind === 'volume' && prev instanceof HTMLElement && prev.classList.contains('chapter-volume-gap')) { h += prev.offsetHeight }
      const stored = heights.get(row.key)
      const expected = stored ?? defaultRowHeight(row, idx, asList)
      if (stored === undefined) {
        heights.set(row.key, h)
        if (Math.abs(h - expected) > 2) changed = true
      } else if (Math.abs(stored - h) > 2) { heights.set(row.key, h); changed = true }
    }
    let measureFrame = 0
    if (changed) { measureFrame = requestAnimationFrame(() => setMeasureVersion((v) => v + 1)) }
    return () => { if (measureFrame !== 0) cancelAnimationFrame(measureFrame) }
  }, [active, tbody, rows, range, asList, layoutResetKey])
  if (!active) { return { active: false, pinnedVolumeIndex: null, start: 0, end: rows.length, padTop: 0, padBottom: 0, offsetOf: () => 0 } }
  let start = Math.min(range[0], rows.length)
  let end = Math.min(Math.max(start, range[1]), rows.length)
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
  const pinnedHeight =
    pinnedVolumeIndex !== null ? Math.max(0, (heightsRef.current.get(rows[pinnedVolumeIndex].key) ?? (pinnedVolumeIndex > 0 ? 66 : 56)) - (pinnedVolumeIndex > 0 ? 10 : 0)) : 0
  const padTop = Math.max(0, Math.round(rawPadTop - pinnedHeight))
  const padBottom = Math.max(0, Math.round(totalHeight - (offsets[end] ?? totalHeight)))
  return { active: true, pinnedVolumeIndex, start, end, padTop, padBottom, offsetOf: (index: number) => offsets[Math.max(0, Math.min(index, rows.length))] ?? 0 }
}
