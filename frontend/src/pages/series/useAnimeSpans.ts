import { type RefObject, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { RenderedRow } from '../../components/series/ChapterTableBody'
import { type AnimeSpan, buildAnimeSpans, mergeAnimeMarkers, pairAnimeMarkers } from '../../lib/animeCoverage'
import type { ChapterTable } from './useChapterTable'
import type { SeriesPage } from './useSeriesPage'

/** The anime seasons over the chapter list: where each begins and ends, and which are folded. */
export function useAnimeSpans(page: SeriesPage, chapterSortedByRelease: boolean) {
  const { series, lastChapterNumber, chapters, progressRows, readStateFor, seriesId } = page
  const animeMarkers = useMemo(
      () => mergeAnimeMarkers(series?.animeStart, series?.animeEnd),
      [series?.animeStart, series?.animeEnd],
  )

  // A season is a run of chapter numbers, so it only means something while the table is in number
  // order. Sorted by release date the markers stay as plain badges and nothing folds.
  const animeSpans = useMemo(() => {
    if (lastChapterNumber === null || chapterSortedByRelease) return [] as AnimeSpan[]
    return buildAnimeSpans(animeMarkers, lastChapterNumber)
  }, [animeMarkers, lastChapterNumber, chapterSortedByRelease])
  // What each volume heading names: every adaptation, including one on a single chapter and any past
  // the lane cap that `animeSpans` drops for the lines.
  const animeRanges = useMemo(
      () => (lastChapterNumber === null ? [] : pairAnimeMarkers(animeMarkers, lastChapterNumber)),
      [animeMarkers, lastChapterNumber],
  )

  /**
   * Which spans are folded into a single summary row. Keyed by span key rather than by index so a
   * metadata refresh that adds a season doesn't silently re-point an open fold at a different one.
   */
  const [foldedSpans, setFoldedSpans] = useState<Set<string>>(new Set())
  const foldsSeeded = useRef(false)

  const chaptersInSpan = useCallback(
      (span: AnimeSpan) =>
          (chapters ?? []).filter((c) => c.number !== null && c.number >= span.from && c.number <= span.to),
      [chapters],
  )

  /**
   * A season whose downloaded chapters are all finished starts folded: read or watched, either
   * way there is nothing left to do in it, so it is the run worth collapsing out of the way on
   * open. `read` covers both: a watched chapter carries `Completed` like any other.
   * <para>
   * Seeded once per series rather than kept in sync, so finishing the last chapter of a season, or
   * watching one off, doesn't yank it shut under the cursor mid-click.
   * </para>
   */
  useEffect(() => {
    // The seasons are known from the summary already, before there is a chapter to look at.
    if (chapters === undefined || progressRows === undefined || animeSpans.length === 0) return
    if (foldsSeeded.current) return
    foldsSeeded.current = true

    const folded = new Set<string>()
    for (const span of animeSpans) {
      // Only what's on disk: a season nobody has downloaded is not a season nobody has left to
      // read, and folding those would hide most of the table on a fresh series.
      const downloaded = chaptersInSpan(span).filter((c) => c.hasFile)
      if (downloaded.length > 0 && downloaded.every((c) => readStateFor(c).read)) {
        folded.add(span.key)
      }
    }
    setFoldedSpans(folded)
  }, [chapters, progressRows, animeSpans, seriesId, chaptersInSpan, readStateFor])

  const refocusSpan = useRef<string | null>(null)
  const toggleSpanFold = useCallback((key: string) => {
    refocusSpan.current = key
    setFoldedSpans((current) => {
      const next = new Set(current)
      if (!next.delete(key)) next.add(key)
      return next
    })
  }, [])

  // Folding swaps the control that was pressed for a different row, so focus would drop to the
  // page; hand it to the span's control in the new layout instead.
  useEffect(() => {
    const key = refocusSpan.current
    refocusSpan.current = null
    if (key === null || (document.activeElement && document.activeElement !== document.body)) return
    document.querySelector<HTMLElement>(`[data-span-fold="${CSS.escape(key)}"]`)?.focus()
  }, [foldedSpans])

  /** The span (if any) a marker at this exact chapter number both starts or ends, so its badge can
   *  double as the fold control and as the line's anchor. A marker that lost its pairing, or its
   *  lane to the cap, stays a plain informational badge, same as before spans existed. */
  // Matched on the label as well as the chapter: a film starting on a season's first chapter would
  // otherwise take the season's span, its line and its fold.
  const spanForMarker = useCallback(
      (num: number, kind: 'start' | 'end', label: string) =>
          animeSpans.find((s) =>
            kind === 'start'
                ? s.from === num && s.label === label
                : !s.openEnded && s.to === num && (s.endLabel ?? s.label) === label),
      [animeSpans],
  )

  /**
   * The rendered marker badges, keyed `{spanKey}:{start|end}`. The season lines are drawn as an
   * overlay positioned off these, so the anchors have to be the real DOM nodes: a season's run is
   * hundreds of variable-height rows and there is no arithmetic that predicts where its end badge
   * lands.
   */
  const markerRefs = useRef(new Map<string, HTMLElement>())
  const setMarkerRef = useCallback((key: string, el: HTMLElement | null) => {
    if (el) markerRefs.current.set(key, el)
    else markerRefs.current.delete(key)
  }, [])

  const hasAnimeMarkers = animeMarkers.size > 0
  return {
    animeMarkers,
    hasAnimeMarkers,
    animeSpans,
    animeRanges,
    foldedSpans,
    toggleSpanFold,
    spanForMarker,
    markerRefs,
    setMarkerRef,
  }
}

export type AnimeSpans = ReturnType<typeof useAnimeSpans>

export interface SpanLine {
  key: string
  spanKey: string
  label: string
  top: number
  height: number
  left: number
  openStart: boolean
  openEnded: boolean
}

/**
 * Measures where each un-folded season's line should run: from just under its start badge down to
 * just above its end badge.
 *
 * This is deliberately an overlay measured from the DOM rather than anything woven into the
 * table. Every in-table approach tried before distorted the rows it crossed: a merged `rowSpan`
 * cell broke the row heights and the read-state tint at its boundaries, and per-cell borders and
 * box-shadows are per-row segments that can't be made to read as one continuous line. An absolute
 * overlay in a `position: relative` wrapper touches no table geometry at all.
 *
 * Positions are rect differences against that wrapper, so page scroll cancels out; the
 * ResizeObserver catches row-height changes and the scroll listener catches the table's own
 * horizontal scroll, which does move the Chapter column under the line.
 */
export function useSpanLines({
  chapterTable,
  animeSpans,
  foldedSpans,
  markerRefs,
  groupingActive,
  shownRows,
  markerSlot,
  setMarkerSlot,
  setNameWidth,
  chapterSortDescending,
  chapterColumnWidths,
  chapterLayout,
  hiddenChapterColumns,
  scheduleSpansRef,
}: {
  chapterTable: HTMLElement | null
  groupingActive: boolean
  shownRows: RenderedRow[]
  chapterSortDescending: boolean
  scheduleSpansRef: RefObject<() => void>
} & Pick<AnimeSpans, 'animeSpans' | 'foldedSpans' | 'markerRefs'>
  & Pick<ChapterTable, 'markerSlot' | 'setMarkerSlot' | 'setNameWidth' | 'chapterColumnWidths' | 'chapterLayout' | 'hiddenChapterColumns'>) {
  const [spanLines, setSpanLines] = useState<SpanLine[]>([])
  // Reset reserved marker width only when the series' anime markers change, so scrolling markers
  // out of a windowed slice never collapses the reserved column padding.
  const slotFor = useRef(animeSpans)
  useEffect(() => {
    if (slotFor.current === animeSpans) return
    slotFor.current = animeSpans
    setMarkerSlot(0)
  }, [animeSpans])
  // What the last measurement was made on. The first one, and the one after the markers got their
  // room, happen before the table is painted, or its columns would jump aside right after.
  const measured = useRef<{ wrap: HTMLElement | null; slot: number }>({ wrap: null, slot: 0 })

  useLayoutEffect(() => {
    const wrap = chapterTable
    if (!wrap) return
    if (animeSpans.length === 0) {
      setSpanLines((current) => (current.length === 0 ? current : []))
      return
    }

    let frame = 0
    const measure = () => {
      frame = 0
      // A column drag moves the lines itself and re-measures once it lets go.
      if (document.body.classList.contains('column-resizing')) return
      const wrapRect = wrap.getBoundingClientRect()
      // Laid out but not yet painted (a hidden tab, a tab being restored). Every rect would read
      // zero and every span would fail the length test below, silently wiping the lines.
      if (wrapRect.height === 0) return
      measured.current = { wrap, slot: markerSlot }

      // Widest marker group in the mounted rows, kept monotonic while scrolling a windowed table.
      let slot = Math.max(24, markerSlot)
      for (const group of wrap.querySelectorAll<HTMLElement>('.chapter-span-markers')) {
        slot = Math.max(slot, group.offsetWidth)
      }
      setMarkerSlot((current) => (current >= slot ? current : slot))
      const names = wrap.querySelector<HTMLElement>('.chapter-widest-names')?.offsetWidth
      if (names) setNameWidth(names)

      const next: typeof spanLines = []
      // Grouped by volume, a season's line stops at each volume heading and picks up again under it,
      // so the rows are split into runs at the headings and every run gets its own piece of line.
      const runs: HTMLElement[][] = [[]]
      for (const row of wrap.querySelectorAll<HTMLElement>('tbody tr')) {
        if (row.classList.contains('chapter-virtual-spacer')) continue
        if (row.classList.contains('chapter-volume-row')) {
          if (runs[runs.length - 1].length > 0) runs.push([])
          continue
        }
        const cell = row.querySelector<HTMLElement>('.chapter-cell[data-chapter-number]')
        if (cell) runs[runs.length - 1].push(cell)
      }
      for (const span of animeSpans) {
        // An end that isn't drawn continues the line; an inferred end is not an actual boundary.
        if (span.openEnded || (!groupingActive && foldedSpans.has(span.key))) continue
        const startBadge = markerRefs.current.get(`${span.key}:start`)
        const endBadge = markerRefs.current.get(`${span.key}:end`)
        for (const [run, runCells] of runs.entries()) {
          const cells = runCells.filter((cell) => {
            const number = Number(cell.dataset.chapterNumber)
            return number >= span.from && number <= span.to
          })
          if (cells.length === 0) continue
          const inRun = (el: HTMLElement | undefined) => (el && cells.some((cell) => cell.contains(el)) ? el : undefined)
          const startEl = inRun(startBadge)
          const endEl = inRun(endBadge)
          // Sorted descending, the end badge is the one on top.
          const topEl = chapterSortDescending ? endEl : startEl
          const bottomEl = chapterSortDescending ? startEl : endEl
          // Clip to the visible run, below the table header. Either badge can be out of the
          // drawn rows or hidden by a filter, both of them in the middle of a long season.
          const top = topEl
              ? topEl.getBoundingClientRect().bottom - wrapRect.top + 2
              : cells[0].getBoundingClientRect().top - wrapRect.top
          const bottom = bottomEl
              ? bottomEl.getBoundingClientRect().top - wrapRect.top - 2
              : cells[cells.length - 1].getBoundingClientRect().bottom - wrapRect.top
          if (bottom - top < 4) continue

          // Centred on the marker's *slot*, not on the badge inside it. Continuation runs with no
          // badge derive the same x directly from the cell's trailing edge (inset-inline-end: 8px).
          const anchor = startEl ?? endEl
          const holder = anchor?.closest('.chapter-span-markers')
          const left = holder
              ? (() => {
                  const holderRect = holder.getBoundingClientRect()
                  return holderRect.left - wrapRect.left + holderRect.width / 2
                })()
              : (() => {
                  const cellRect = cells[0].getBoundingClientRect()
                  return cellRect.right - wrapRect.left - 8 - slot / 2
                })()

          next.push({
            key: `${span.key}:${run}`,
            spanKey: span.key,
            label: span.label,
            top,
            height: bottom - top,
            left,
            openStart: !topEl,
            openEnded: !bottomEl,
          })
        }
      }

      // Same-value bail-out: this runs from a ResizeObserver, and setting state that re-renders
      // into an observed subtree is how those turn into loops.
      setSpanLines((current) =>
          current.length === next.length &&
          current.every((c, i) =>
              c.key === next[i].key && c.label === next[i].label && c.top === next[i].top &&
              c.height === next[i].height && c.left === next[i].left &&
              c.openStart === next[i].openStart && c.openEnded === next[i].openEnded,
          )
              ? current
              : next,
      )
    }

    const schedule = () => {
      if (frame === 0) frame = requestAnimationFrame(measure)
    }
    scheduleSpansRef.current = schedule
    const unsettled = () => measured.current.wrap !== wrap || measured.current.slot !== markerSlot
    if (unsettled()) measure()
    else schedule()
    if (unsettled()) schedule()

    const observer = new ResizeObserver(schedule)
    observer.observe(wrap)
    // The table too, not just the wrapper: a column growing to fit its content is a layout change
    // the lines depend on, and it leaves the wrapper's own box untouched.
    const table = wrap.querySelector('table')
    if (table) observer.observe(table)

    const viewport = wrap.querySelector<HTMLElement>('[data-scrollarea-viewport], .mantine-ScrollArea-viewport')
    viewport?.addEventListener('scroll', schedule, { passive: true })
    return () => {
      scheduleSpansRef.current = () => {}
      if (frame !== 0) cancelAnimationFrame(frame)
      observer.disconnect()
      viewport?.removeEventListener('scroll', schedule)
    }
  }, [chapterTable, animeSpans, foldedSpans, groupingActive, shownRows, markerSlot, chapterSortDescending, chapterColumnWidths, chapterLayout, hiddenChapterColumns])
  return spanLines
}
