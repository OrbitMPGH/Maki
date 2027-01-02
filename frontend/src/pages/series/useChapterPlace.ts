import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'
import type { RenderedRow } from '../../components/series/ChapterTableBody'
import { openingChapter, rowOfChapter } from '../../components/series/nextChapterRow'
import { DUR, pacedMs } from '../../lib/motion'
import { onScrollRestored, useKeptWithScroll, useScrollReturn } from '../../lib/navHistory'
import { onPageScroll, pageScrollTop, pageViewportHeight, scrollPageTo } from '../../lib/pageScroll'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { PAGE_PLACED, whenTabShown } from '../../lib/tabStage'
import type { ChapterFilter } from './chapterFilters'
import type { ChapterList } from './useChapterList'
import type { ChapterPicks } from './useChapterPicks'
import type { ChapterTable } from './useChapterTable'
import type { SeriesPage } from './useSeriesPage'

const NO_ROWS: RenderedRow[] = []
/** How long a place is held after going there: rows that mount around it are measured only then. */
const SETTLE_FRAMES = 4
/** How long after the last scroll the place is looked at once more. */
const REST_MS = 200
/** A smooth scroll that has stood this long has ended, and one that takes longer than the other is someone's own. */
const STILL_MS = 100
const LAND_MS = 1500
/** How long a page opened from a link waits for the place of its list before it shows its top instead. */
const OPENING_MS = 4000
/** Only numbers over zero are kept, and a row that starts further down has a place below it. */
const INTO_BASE = 10_000

/** A place in the list: the chapter at the top of what shows, and how far its row is scrolled past that. */
interface Place {
  id: number
  into: number
}

type Going =
  /** Someone asked for this chapter. It ends up in the middle, marked. Null for the start of the table. */
  | { to: 'chapter'; id: number | null; keepFocus?: boolean }
  /** The volume that starts with this chapter, its heading at the top. */
  | { to: 'volume'; id: number }
  | { to: 'place'; place: Place }
  /** Back to the first row, if the list is scrolled past it. */
  | { to: 'start' }
  /** To the first wanted chapter that shows, or the first row, wherever the page is. */
  | { to: 'first' }

const firstChapter = (row: RenderedRow) =>
  row.kind === 'chapter' ? row.chapter : row.kind === 'span' ? row.rows[0] : row.group.chapters[0]

/** Which rows show, where in them the reader is, and going to a chapter, a number or back to where they were. */
export function useChapterPlace(
  page: SeriesPage,
  picks: ChapterPicks,
  list: ChapterList,
  table: ChapterTable,
  /** Opened from a link to the chapters: a placeholder stands in for the page until the list is at its place. */
  fromLink: boolean,
) {
  const { tab, chapters, chaptersFailed, continueAt, readingStarted, series, continueKnown, changeTab } = page
  const { picksShown, selectAnchor, showPicks, setShowPicks } = picks
  const {
    renderedRows,
    groupingActive,
    chapterSearch,
    chapterFilter,
    chapterSort,
    deferredChapterSearch,
    toggleVolume,
    setChapterFilterPreference,
    setChapterSearch,
    unwantedCount,
    showUnwanted,
    setShowUnwanted,
    askForList,
    shelfShown,
    ready,
  } = list
  const { toggleSpanFold } = list.seasons
  const { chapterTable, chapterTbody, chapterHead, placesRef } = table
  const shownRows = tab === 'chapters' ? renderedRows.rows : NO_ROWS
  const chapterRowsLoading = chapters === undefined

  const cameBack = useScrollReturn()
  const [arrivedOnChapters] = useState(tab === 'chapters')
  const [keptId, keepId] = useKeptWithScroll('chapters')
  const [keptInto, keepInto] = useKeptWithScroll('chapters-into')

  const latest = useRef({ rows: shownRows, groupingActive })
  useLayoutEffect(() => {
    latest.current = { rows: shownRows, groupingActive }
  })

  /** Where rows begin to show under the pinned toolbar and, grouped, the volume heading pinned under that. */
  const listTop = useCallback(
    (row?: RenderedRow) => {
      const top = chapterHead?.getBoundingClientRect().bottom ?? 0
      const { rows, groupingActive } = latest.current
      if (!groupingActive || !chapterTbody || row?.kind === 'volume') return top
      // On a phone one heading is taller than the next, so it is the row's own, or the one pinned now.
      const headings = [...chapterTbody.querySelectorAll<HTMLElement>('tr.chapter-volume-row:not([data-done])')]
      const at = row ? rows.indexOf(row) : -1
      const of = rows.findLastIndex((r, i) => r.kind === 'volume' && i < at)
      const heading = row
        ? headings.find((each) => each.dataset.rowIdx === String(of))
        : headings.findLast((each) => each.getBoundingClientRect().top <= top + 1)
      return top + ((heading ?? headings[0])?.offsetHeight ?? 0)
    },
    [chapterHead, chapterTbody],
  )

  const settling = useRef(0)
  /** Puts a row's top edge `at` pixels under the window's top, and mounts what is around it. */
  const putRowAt = useCallback(
    (index: number, at: () => number) => {
      if (!chapterTbody) return
      cancelAnimationFrame(settling.current)
      const put = () => {
        const top = chapterTbody.getBoundingClientRect().top + placesRef.current.offsetOf(index)
        const off = top - at()
        if (Math.abs(off) < 1) return
        scrollPageTo(Math.max(0, pageScrollTop() + off))
        placesRef.current.refresh()
      }
      put()
      // Pinned things move with the first jump, and rows seen for the first time are measured after it.
      let left = SETTLE_FRAMES
      const settle = () => {
        put()
        if (--left > 0) settling.current = requestAnimationFrame(settle)
      }
      settling.current = requestAnimationFrame(settle)
    },
    [chapterTbody, placesRef],
  )
  /** The place Back leads to, until the reader does something. */
  const returning = useRef<Place | null>(null)
  useEffect(() => {
    const stop = () => {
      cancelAnimationFrame(settling.current)
      returning.current = null
    }
    const acts = ['wheel', 'touchstart', 'pointerdown', 'keydown'] as const
    for (const act of acts) window.addEventListener(act, stop, { passive: true, capture: true })
    return () => {
      stop()
      for (const act of acts) window.removeEventListener(act, stop, { capture: true })
    }
  }, [])

  /** To the top of the list, for the bar over it. The first row keeps the table's header above it. */
  const goToRow = useCallback(
    (index: number) => {
      const header =
        index === 0 && chapterTbody && chapterTable
          ? chapterTbody.getBoundingClientRect().top - chapterTable.getBoundingClientRect().top
          : 0
      putRowAt(index, () => listTop(latest.current.rows[index]) + header)
    },
    [putRowAt, listTop, chapterTbody, chapterTable],
  )

  // The app brings back the page's old offset, sometimes after the list has gone to its place. The offset
  // is the lesser truth of the two: the rows above were measured then and are an estimate now.
  useEffect(
    () =>
      onScrollRestored(() => {
        const { rows } = latest.current
        const index = rowOfChapter(rows, returning.current?.id)
        const { into = 0 } = returning.current ?? {}
        if (index !== null) putRowAt(index, () => listTop(rows[index]) - into)
      }),
    [putRowAt, listTop],
  )

  const placeNow = useCallback((): Place | null => {
    const { rows } = latest.current
    if (!chapterTbody || rows.length === 0) return null
    const { top } = chapterTbody.getBoundingClientRect()
    const y = listTop() - top
    if (y < 1) return null
    let index = placesRef.current.indexAt(y)
    // An open volume's place is that of its first chapter, which is where coming back looks for it.
    const row = rows[index]
    if (row?.kind === 'volume' && !row.collapsed) index++
    const chapter = rows[index] && firstChapter(rows[index])
    return chapter ? { id: chapter.id, into: listTop(rows[index]) - top - placesRef.current.offsetOf(index) } : null
  }, [chapterTbody, listTop, placesRef])

  // Kept as the page scrolls: leaving the tab or the page takes the rows away before anything could ask.
  const lastPlace = useRef<Place | null>(null)
  const keepable = !picksShown && chapterSearch === ''
  useEffect(() => {
    if (!chapterTbody || chapterRowsLoading || tab !== 'chapters') return
    let frame = 0
    let rest = 0
    const keep = () => {
      frame = 0
      const place = placeNow()
      lastPlace.current = place
      // Not while a search or the picks stand in for the list, which Back does not bring back.
      if (!keepable) return
      keepId(place?.id ?? 0)
      keepInto((place?.into ?? 0) + INTO_BASE)
    }
    const unlisten = onPageScroll(() => {
      frame ||= requestAnimationFrame(keep)
      // Again when it rests: after a long jump the rows are only there by then.
      window.clearTimeout(rest)
      rest = window.setTimeout(keep, REST_MS)
    })
    return () => {
      unlisten()
      cancelAnimationFrame(frame)
      window.clearTimeout(rest)
    }
  }, [chapterTbody, chapterRowsLoading, tab, placeNow, keepable, keepId, keepInto])

  const [going, setGoing] = useState<Going | null>(null)

  // Where the table opens, once per page: at the place Back brings back, else at the next chapter when
  // that isn't on the first screen. After that a tab that was left opens where it was.
  const opened = useRef(false)
  const touched = useRef(false)
  const openingKnown = !chapterRowsLoading && series !== undefined && continueKnown && ready && tab === 'chapters'
  const [opening, setOpening] = useState(fromLink)
  // The page shows its top: there is no chapter to open at, or no table to open.
  const opensAtTop =
    tab !== 'chapters' ||
    chaptersFailed ||
    (series !== undefined && continueKnown && !(readingStarted && continueAt)) ||
    (openingKnown && (shelfShown || renderedRows.rows.length === 0))
  if (opening && opensAtTop) setOpening(false)
  useLayoutEffect(() => {
    if (!opening) return
    const showTop = () => {
      touched.current = true
      setOpening(false)
    }
    // A reader who scrolls is at work already, and one on a slow line gets the page without its list.
    const unlisten = onPageScroll(() => pageScrollTop() > 0 && showTop())
    const timer = window.setTimeout(showTop, OPENING_MS)
    return () => {
      unlisten()
      window.clearTimeout(timer)
    }
  }, [opening])
  useLayoutEffect(() => {
    if (!openingKnown || !chapterTbody || going !== null) return
    if (opened.current) {
      const place = lastPlace.current
      if (place) setGoing({ to: 'place', place })
      return
    }
    opened.current = true
    if (cameBack && arrivedOnChapters) {
      if (!keptId) return
      const place = { id: keptId, into: (keptInto ?? INTO_BASE) - INTO_BASE }
      returning.current = place
      setGoing({ to: 'place', place })
      return
    }
    const next = openingChapter({
      next: continueAt?.chapterId ?? null,
      started: readingStarted,
      named: false,
      restored: touched.current,
    })
    const index = rowOfChapter(latest.current.rows, next)
    if (index === null) {
      setOpening(false)
      return
    }
    whenTabShown(chapterTbody, () => {
      // Below what is pinned: on a phone the toolbar and a volume's heading reach further down than that.
      const put = () => putRowAt(index, () => Math.max(pageViewportHeight() / 3, listTop(latest.current.rows[index]) + 8))
      const open = () => {
        const top = chapterTbody.getBoundingClientRect().top + placesRef.current.offsetOf(index)
        // The row and one after it.
        if (top >= pageViewportHeight() - 160) put()
      }
      open()
      // The page bar takes a tab chosen in it to its start after this, and before it is painted.
      queueMicrotask(() => {
        flushSync(open)
        if (!opening) return
        // The placeholder gives way to a page that no longer moves: the bar stands there, and the rows
        // around the place are drawn and measured.
        if (pageScrollTop() > 0) {
          chapterTbody.closest('.surface-frame')?.dispatchEvent(new Event(PAGE_PLACED))
          for (let i = 0; i < SETTLE_FRAMES; i++) flushSync(put)
        }
        flushSync(() => setOpening(false))
      })
    })
    // Once per table body: what it reads may change without opening it again.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [openingKnown, chapterTbody])
  /** The reader is at work in the table already, so it no longer opens anywhere. */
  const holdPlace = () => {
    touched.current = true
  }

  // Another filter, order or grouping starts at its first row. The first view is where the table opens,
  // and grouping is only known with the chapters.
  const view = chapterRowsLoading ? null : `${chapterFilter}|${chapterSort}|${groupingActive}|${showUnwanted}`
  const lastView = useRef(view)
  const beforeSearch = useRef<Place | null>(null)
  const picksWereShown = useRef(picksShown)
  // This and the next two are layout effects ahead of the one that goes there, so that all four see one
  // commit: a filter cleared on the way to a chapter must not send the list back to its start.
  useLayoutEffect(() => {
    if (view === null || view === lastView.current) return
    const first = lastView.current === null
    lastView.current = view
    // The picks are a flat list, so showing them changes the view as well. The effect after this one has it.
    if (first || picksWereShown.current !== picksShown) return
    beforeSearch.current = null
    selectAnchor.current = null
    setGoing((now) => now ?? { to: 'start' })
  }, [view, picksShown, selectAnchor])

  /** Where the list was before it showed only the picks. */
  const beforePicks = useRef<{ place: Place | null; scroll: number } | null>(null)
  const toggleShowPicks = () => {
    if (!showPicks) beforePicks.current = { place: placeNow(), scroll: pageScrollTop() }
    selectAnchor.current = null
    setShowPicks(!showPicks)
  }
  useLayoutEffect(() => {
    if (picksWereShown.current === picksShown) return
    picksWereShown.current = picksShown
    const before = beforePicks.current
    if (picksShown || !before) {
      setGoing({ to: 'start' })
      return
    }
    beforePicks.current = null
    if (before.place) setGoing({ to: 'place', place: before.place })
    else scrollPageTo(before.scroll)
  }, [picksShown])

  // Held by its previous value, so an effect run twice changes nothing.
  const lastSearch = useRef('')
  useLayoutEffect(() => {
    if (chapterSearch === lastSearch.current) return
    const started = lastSearch.current === ''
    lastSearch.current = chapterSearch
    selectAnchor.current = null
    if (chapterSearch !== '') {
      if (started) beforeSearch.current = placeNow()
      setGoing({ to: 'start' })
      return
    }
    const place = beforeSearch.current
    beforeSearch.current = null
    // One chapter found is the one looked for: it stays in view.
    const found = renderedRows.rows.filter((r) => r.kind === 'chapter')
    setGoing((now) =>
      now?.to === 'chapter' || now?.to === 'first'
        ? now
        : found.length === 1
          ? { to: 'chapter', id: found[0].chapter.id, keepFocus: true }
          : place && { to: 'place', place },
    )
  }, [chapterSearch, renderedRows, placeNow, selectAnchor])

  /**
   * "Show in Chapters" from the chapter map: the Chapters tab, at that chapter's row. A filter, a search
   * or the setting that hides the row is cleared for this visit (what is remembered stays), a folded
   * season or closed volume holding it opens, and the shelf gives way to the list. Null just opens the tab, for a chapter no source has.
   */
  const showChapterInTable = (chapterId: number | null) => {
    opened.current = true
    askForList()
    changeTab('chapters')
    setGoing({ to: 'chapter', id: chapterId })
  }
  /** The Chapters tab with only these chapters, for this visit. */
  const showFilteredInTable = (filter: ChapterFilter) => {
    setChapterFilterPreference(filter)
    setChapterSearch('')
    showChapterInTable(null)
    setGoing({ to: 'first' })
  }
  /** A volume pressed on the shelf, by the first of its chapters. */
  const showVolumeInTable = (chapterId: number) => {
    opened.current = true
    askForList()
    setGoing({ to: 'volume', id: chapterId })
  }

  const rowNow = (id: number) => {
    const index = rowOfChapter(latest.current.rows, id)
    const row = index === null ? null : (chapterTbody?.querySelector<HTMLElement>(`tr[data-row-idx="${index}"]`) ?? null)
    return { index, row }
  }
  const middleFor = (row: HTMLElement | null) => (pageViewportHeight() - (row?.offsetHeight ?? 0)) / 2

  /** Rows measured on the way there can cut a smooth scroll short. Once the page stands, it goes the rest. */
  const land = (id: number) => {
    const from = performance.now()
    let since = from
    let last = pageScrollTop()
    const look = () => {
      const now = performance.now()
      const y = pageScrollTop()
      if (y !== last) [last, since] = [y, now]
      if (now - from > LAND_MS) return
      if (now - since < STILL_MS) {
        settling.current = requestAnimationFrame(look)
        return
      }
      const { index, row } = rowNow(id)
      if (index !== null) putRowAt(index, () => middleFor(row))
    }
    settling.current = requestAnimationFrame(look)
  }

  const markRow = (index: number, id: number, keepFocus: boolean) => {
    if (!chapterTbody) return
    // A row that isn't mounted yet can't be scrolled to.
    const top = chapterTbody.getBoundingClientRect().top + placesRef.current.offsetOf(index)
    const far = top < -pageViewportHeight() || top > 2 * pageViewportHeight()
    if (far) putRowAt(index, () => middleFor(rowNow(id).row))
    requestAnimationFrame(() =>
      requestAnimationFrame(() => {
        const { row } = rowNow(id)
        if (!row) return
        if (!far) {
          cancelAnimationFrame(settling.current)
          row.scrollIntoView({ behavior: scrollBehavior(), block: 'center' })
          land(id)
        }
        if (!keepFocus) row.querySelector<HTMLElement>('a[href], button')?.focus({ preventScroll: true })
        row.setAttribute('data-found', '')
        window.setTimeout(() => row.removeAttribute('data-found'), pacedMs(DUR.highlight))
      }),
    )
  }

  const openVolume = (index: number, id: number) => {
    putRowAt(index, () => listTop(latest.current.rows[index]))
    requestAnimationFrame(() => rowNow(id).row?.querySelector<HTMLElement>('a[href], button')?.focus({ preventScroll: true }))
  }

  // After every commit: what it waits for (the deferred rows, the table body) lands in one of them.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useLayoutEffect(() => {
    if (!going || tab !== 'chapters' || chapterRowsLoading) return
    // The rows follow the deferred search: one just typed or cleared has not reached them yet.
    if (deferredChapterSearch !== chapterSearch) return
    if (going.to === 'chapter' || going.to === 'volume') {
      const { id } = going
      if (id === null) {
        setGoing(null)
        if (chapterTable) whenTabShown(chapterTable, () => chapterTable.scrollIntoView({ behavior: scrollBehavior(), block: 'start' }))
        return
      }
      const index = rowOfChapter(shownRows, id)
      const row = index === null ? null : shownRows[index]
      if (row?.kind === 'volume') return toggleVolume(row.group.key)
      if (row?.kind === 'span') return toggleSpanFold(row.span.key)
      if (index === null) {
        if (chapterFilter !== 'all' || chapterSearch !== '') {
          setChapterFilterPreference('all')
          setChapterSearch('')
        } else if (unwantedCount > 0 && !showUnwanted) setShowUnwanted(true)
        else setGoing(null)
        return
      }
      if (!chapterTbody) return
      setGoing(null)
      whenTabShown(chapterTbody, () => (going.to === 'volume' ? openVolume(index, id) : markRow(index, id, going.keepFocus ?? false)))
      return
    }
    if (!chapterTbody) {
      // Nothing to go to: the filter or the search left no rows.
      if (shownRows.length === 0) setGoing(null)
      return
    }
    setGoing(null)
    const place = going.to === 'place' ? going.place : null
    const index = rowOfChapter(shownRows, place?.id)
    whenTabShown(chapterTbody, () => {
      if (going.to === 'first') goToRow(Math.max(0, shownRows.findIndex((row) => row.kind === 'chapter' && row.chapter.wanted)))
      else if (place && index !== null) putRowAt(index, () => listTop(shownRows[index]) - place.into)
      else if (chapterTable && chapterTable.getBoundingClientRect().top < listTop(shownRows[0])) goToRow(0)
    })
  })

  /** Closing a volume whose heading is pinned leads to that heading, not to wherever the page then happens to be. */
  const toggleVolumeInPlace = (key: string) => {
    const index = renderedRows.rows.findIndex((r) => r.kind === 'volume' && r.group.key === key)
    const row = renderedRows.rows[index]
    const pinned = chapterTbody && chapterTbody.getBoundingClientRect().top + placesRef.current.offsetOf(index) < listTop(row)
    toggleVolume(key)
    if (pinned && row?.kind === 'volume' && !row.collapsed) {
      setGoing({ to: 'place', place: { id: row.group.chapters[0].id, into: 0 } })
    }
  }

  return {
    opening,
    shownRows,
    chapterRowsLoading,
    holdPlace,
    listTop,
    goToRow,
    toggleShowPicks,
    showChapterInTable,
    showFilteredInTable,
    showVolumeInTable,
    toggleVolumeInPlace,
  }
}

export type ChapterPlace = ReturnType<typeof useChapterPlace>
