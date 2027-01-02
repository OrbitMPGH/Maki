import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import {
  type HidableChapterColumn,
  parseHiddenColumns,
  serializeHiddenColumns,
} from '../../components/series/chapterTable'
import type { RenderedRow } from '../../components/series/ChapterTableBody'
import { type ChapterRowPlaces, NO_PLACES } from '../../components/series/useChapterTableWindow'
import { writeStored } from '../../components/ui/viewPrefs'
import { useColumnWidths } from '../../lib/useColumnWidths'
import {
  CHAPTER_COLUMNS_STORAGE_KEY,
  CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY,
  type ChapterColumnRoom,
  chapterColumnExtra,
  chapterColumnSpecsWithin,
  type ChapterLayout,
  chapterLayoutFor,
  chapterTableMinWidthFor,
  type HiddenChapterColumns,
  NO_HIDDEN_COLUMNS,
  shownChapterColumns,
} from './columns'
import type { ChapterList } from './useChapterList'
import type { ChapterPicks } from './useChapterPicks'
import type { SeriesPage } from './useSeriesPage'

/** The table element itself: its columns, the layout its width allows, and what sticks to the page. */
export function useChapterTable(page: SeriesPage, picks: ChapterPicks, list: ChapterList) {
  const { isMobile } = page
  const { selectMode, restoreSelectFocus } = picks
  const { hasAnimeMarkers } = list.seasons
  const [hiddenChapterColumns, setHiddenChapterColumns] = useState<HiddenChapterColumns>(() => {
    try {
      return parseHiddenColumns(localStorage.getItem(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY))
    } catch {
      return NO_HIDDEN_COLUMNS
    }
  })
  const toggleChapterColumn = (column: HidableChapterColumn) => {
    const next = new Set(hiddenChapterColumns)
    if (!next.delete(column)) next.add(column)
    setHiddenChapterColumns(next)
    writeStored(CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY, serializeHiddenColumns(next))
  }
  const chapterColumnRoom = useRef<ChapterColumnRoom>({
    panel: 0,
    layout: 'full',
    widths: null,
    hidden: hiddenChapterColumns,
  })
  const [chapterColumnSpecs] = useState(() => chapterColumnSpecsWithin(chapterColumnRoom))
  const { widths: chapterColumnWidths, handleProps: chapterColumnHandle } = useColumnWidths(
      CHAPTER_COLUMNS_STORAGE_KEY,
      chapterColumnSpecs,
      (widths, key, shift) => {
        // Mid-drag nothing renders, so the table's min-width and the season lines are moved by
        // hand. The lines sit at the Chapter cell's end, so they shift by exactly what it grew.
        chapterTable
            ?.querySelector<HTMLElement>('.mantine-TableScrollContainer-scrollContainer')
            ?.style.setProperty(
                '--table-min-width',
                `${chapterTableMinWidthFor(widths, chapterColumnRoom.current.layout, chapterColumnRoom.current.hidden)}px`,
            )
        const overlay = chapterTable?.querySelector<HTMLElement>('.chapter-span-overlay')
        if (overlay) overlay.style.transform = key === 'chapter' && shift ? `translateX(${shift}px)` : ''
      },
  )
  /**
   * State, not a `useRef`: the chapters tab is unmounted whenever another tab is showing
   * (`keepMounted={false}`), and a ref filling in does not re-run an effect. Measured off a plain
   * ref, the overlay effect ran once while the table did not exist and never again, so the season
   * lines only appeared if the page was loaded straight into Chapters.
   */
  const [chapterTable, setChapterTable] = useState<HTMLDivElement | null>(null)
  const [chapterTbody, setChapterTbody] = useState<HTMLTableSectionElement | null>(null)
  // Values only a few of the table's elements read are written as rules in small <style> elements. As custom
  // properties on the panel they would restyle every element in the table. Scoped to this page, because
  // other series pages stay mounted.
  const chapterScope = `chapters-${useId()}`
  const stickyStyleRef = useRef<HTMLStyleElement | null>(null)
  // The volume headings stick under the toolbar, which sticks too and changes height as it wraps
  // or opens the selection bar. Not React state, so ResizeObserver ticks during the selection bar
  // transition never re-render the page.
  const [chapterHead, setChapterHead] = useState<HTMLDivElement | null>(null)
  useEffect(() => {
    if (selectMode || !restoreSelectFocus.current) return
    restoreSelectFocus.current = false
    chapterHead?.querySelector<HTMLElement>('[data-select-button]')?.focus({ preventScroll: true })
  }, [selectMode, chapterHead])
  useEffect(() => {
    if (!chapterHead || !chapterTable) return
    let lastHeight = -1
    const sync = () => {
      // Not offsetHeight: a fractional toolbar would round down and leave a slit above the headings.
      const height = chapterHead.getBoundingClientRect().height
      if (Math.abs(height - lastHeight) < 0.25 || !stickyStyleRef.current) return
      lastHeight = height
      const under = (edge: string) => `.chapter-volume-row{--chapter-sticky-top:calc(${edge} + ${height}px)}`
      stickyStyleRef.current.textContent =
          `.${chapterScope} ${under('var(--page-top-edge)')}` +
          `.surface-frame:not([data-bar-shown]) .${chapterScope} ${under('var(--app-shell-header-offset, 0px)')}`
    }
    sync()
    const observer = new ResizeObserver(sync)
    observer.observe(chapterHead)
    return () => observer.disconnect()
  }, [chapterHead, chapterTable, chapterScope])
  // Only the layout is state, so a window resize re-renders the page when it crosses a threshold
  // rather than on every pixel. The width itself goes to the column specs' drag limits.
  const [chapterLayoutByWidth, setChapterLayoutByWidth] = useState<ChapterLayout>('full')
  /**
   * Width of the widest marker group, which becomes reserved padding on *every* Chapter cell.
   * Without it only the rows that actually carry a badge leave room at the right of the column,
   * and the chapter labels on all the others run straight under the line.
   */
  const [markerSlot, setMarkerSlot] = useState(0)
  /** Width of the widest chapter name in the list. */
  const [nameWidth, setNameWidth] = useState(0)
  // The widest name, the marker slot and the cell's own 16px and 18px. The column holds this from the
  // start, so it doesn't move as other rows scroll in, and the layout budgets for what it takes over the
  // default: the panel doesn't scroll sideways while grouped, and a table wider than it would clip the
  // actions.
  const chapterColumnNeeds = hasAnimeMarkers ? 16 + nameWidth + markerSlot + 18 : 0
  const markerRoom = chapterColumnExtra(chapterColumnNeeds)
  useEffect(() => {
    if (!chapterTable) return
    const observer = new ResizeObserver(([entry]) => {
      chapterColumnRoom.current.panel = entry.contentRect.width
      setChapterLayoutByWidth(chapterLayoutFor(entry.contentRect.width, hiddenChapterColumns, markerRoom))
    })
    observer.observe(chapterTable)
    return () => observer.disconnect()
  }, [chapterTable, hiddenChapterColumns, markerRoom])
  // A panel that can't hold the default columns first drops Released, then turns rows into two-line
  // list rows. A scrolling table squeezed Title to a few characters and pushed the switch and
  // actions out of view.
  const chapterLayout: ChapterLayout = isMobile ? 'list' : chapterLayoutByWidth
  const chapterRowsAsList = chapterLayout === 'list'
  const chapterTableMinWidth = chapterTableMinWidthFor(chapterColumnWidths, chapterLayout, hiddenChapterColumns)
  // A volume heading's name takes Chapter, Released and Title, and its strip takes Source and Status.
  // List rows ignore column spans, so there the strip always gets its own cell and line.
  const shownColumns = shownChapterColumns(chapterLayout, hiddenChapterColumns)
  const volumeNameSpan =
      1 + (hiddenChapterColumns.has('title') ? 0 : 1) + (shownColumns.includes('released') ? 1 : 0)
  const volumeProgressSpan = Math.max(
      chapterRowsAsList ? 1 : 0,
      shownColumns.filter((key) => key === 'source' || key === 'status').length,
  )
  const chapterColumnCount = 2 + volumeNameSpan + volumeProgressSpan
  useLayoutEffect(() => {
    chapterColumnRoom.current.layout = chapterLayout
    chapterColumnRoom.current.widths = chapterColumnWidths
    chapterColumnRoom.current.hidden = hiddenChapterColumns
  }, [chapterLayout, chapterColumnWidths, hiddenChapterColumns])
  const layoutResetKey = `${chapterLayout}|${serializeHiddenColumns(hiddenChapterColumns)}`
  const placesRef = useRef<ChapterRowPlaces>(NO_PLACES)
  const scheduleStickyRef = useRef<() => void>(() => {})
  const scheduleSpansRef = useRef<() => void>(() => {})
  const onTableWindowChange = useCallback(() => {
    scheduleStickyRef.current()
    scheduleSpansRef.current()
  }, [])
  return {
    hiddenChapterColumns,
    toggleChapterColumn,
    chapterColumnWidths,
    chapterColumnHandle,
    chapterTable,
    setChapterTable,
    chapterTbody,
    setChapterTbody,
    chapterScope,
    stickyStyleRef,
    chapterHead,
    setChapterHead,
    markerSlot,
    setMarkerSlot,
    setNameWidth,
    chapterColumnNeeds,
    chapterLayout,
    chapterRowsAsList,
    chapterTableMinWidth,
    volumeNameSpan,
    volumeProgressSpan,
    chapterColumnCount,
    layoutResetKey,
    placesRef,
    scheduleStickyRef,
    scheduleSpansRef,
    onTableWindowChange,
  }
}

export type ChapterTable = ReturnType<typeof useChapterTable>

// Every volume heading sticks at the same spot for the whole table, so the later one covers the
// earlier ones. A heading whose counts wrapped is taller and would show under its successor, so
// the covered ones are hidden while the successor is stuck. Focus that lands under the stuck
// heading is scrolled clear of it: the browser counts it as on screen and wouldn't move.
export function useStickyVolumes(
  { chapterTable, scheduleStickyRef }: Pick<ChapterTable, 'chapterTable' | 'scheduleStickyRef'>,
  groupingActive: boolean,
  shownRows: RenderedRow[],
) {
  useEffect(() => {
    if (!chapterTable || !groupingActive) return
    let frame = 0
    // One place with the page bar over it and one without.
    const page = chapterTable.closest('.surface-frame')
    let cachedStickAt: { bar: boolean; top: number } | null = null
    const headings = () => [...chapterTable.querySelectorAll<HTMLElement>('tr.chapter-volume-row')]
    /** The heading pinned under the toolbar right now, if any: the last one at its sticky top. */
    const stuckHeading = (rows: HTMLElement[]) => {
      if (rows.length === 0) return null
      const bar = page?.hasAttribute('data-bar-shown') ?? false
      if (cachedStickAt?.bar !== bar) cachedStickAt = { bar, top: parseFloat(getComputedStyle(rows[0]).top) || 0 }
      const { top } = cachedStickAt
      return rows.findLast((row) => row.getBoundingClientRect().top <= top + 1) ?? null
    }
    const update = () => {
      frame = 0
      const rows = headings()
      if (rows.length <= 1) {
        if (rows.length === 1) rows[0].removeAttribute('data-covered')
        return
      }
      const stuck = stuckHeading(rows)
      const stuckIndex = stuck ? rows.indexOf(stuck) : -1
      rows.forEach((row, i) => row.toggleAttribute('data-covered', i < stuckIndex))
    }
    const schedule = () => {
      if (frame === 0) frame = requestAnimationFrame(update)
    }
    scheduleStickyRef.current = schedule
    const onResize = () => {
      cachedStickAt = null
      schedule()
    }
    const revealFocus = (event: FocusEvent) => {
      const el = event.target
      if (!(el instanceof HTMLElement) || el.closest('tr.chapter-volume-row')) return
      const stuck = stuckHeading(headings())
      if (!stuck) return
      const overlap = stuck.getBoundingClientRect().bottom + 8 - el.getBoundingClientRect().top
      if (overlap <= 0) return
      let scroller: HTMLElement | null = el.parentElement
      while (scroller && !(/(auto|scroll)/.test(getComputedStyle(scroller).overflowY) && scroller.scrollHeight > scroller.clientHeight)) {
        scroller = scroller.parentElement
      }
      ;(scroller ?? document.scrollingElement ?? document.documentElement).scrollBy({ top: -overlap })
    }
    // Capture, because the page may scroll an inner element rather than the window.
    document.addEventListener('scroll', schedule, { capture: true, passive: true })
    window.addEventListener('resize', onResize, { passive: true })
    chapterTable.addEventListener('focusin', revealFocus)
    schedule()
    return () => {
      scheduleStickyRef.current = () => {}
      document.removeEventListener('scroll', schedule, { capture: true })
      window.removeEventListener('resize', onResize)
      chapterTable.removeEventListener('focusin', revealFocus)
      cancelAnimationFrame(frame)
    }
  }, [chapterTable, groupingActive, shownRows])
}
