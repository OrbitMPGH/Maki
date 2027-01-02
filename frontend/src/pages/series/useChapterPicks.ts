import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { ChapterDto } from '../../api/types'
import { chapterLabel } from '../../components/series/chapterTable'
import type { RenderedRow } from '../../components/series/ChapterTableBody'
import { addShown, allShownPicked, dropGone, hiddenPicks, removeShown } from '../../lib/selection'
import { isSpecial } from './chapterFilters'
import type { ChapterList } from './useChapterList'
import type { SeriesPage } from './useSeriesPage'

/** Which chapters are ticked, and whether the table is in select mode. It outlives a change of tab. */
export function useChapterPicks(seriesId: number, chapters: ChapterDto[] | undefined) {
  const [selectMode, setSelectMode] = useState(false)
  const [selected, setSelected] = useState<Set<number>>(new Set())
  /** "2 hidden" pressed: the table shows the picks and nothing else, whatever the filter and search say. */
  const [showPicks, setShowPicks] = useState(false)
  const picksShown = selectMode && showPicks
  // Another series on the same page: its chapters are other chapters.
  const [selectingIn, setSelectingIn] = useState(seriesId)
  if (selectingIn !== seriesId) {
    setSelectingIn(seriesId)
    setSelectMode(false)
    setSelected(new Set())
  }
  const toggleChapterSelected = (id: number) =>
      setSelected((s) => {
        const next = new Set(s)
        if (next.has(id)) next.delete(id)
        else next.add(id)
        return next
      })

  const exitSelectMode = () => {
    setSelectMode(false)
    setSelected(new Set())
    selectAnchor.current = null
  }
  const restoreSelectFocus = useRef(false)
  const closeSelection = useCallback((restoreFocus: boolean) => {
    restoreSelectFocus.current = restoreFocus
    selectAnchor.current = null
    setSelectMode(false)
    setSelected(new Set())
  }, [])

  /** Where the last plain click landed, i.e. the fixed end of a shift-range. */
  const selectAnchor = useRef<number | null>(null)

  // Only a chapter that no longer exists is no pick any more. Hidden ones stay, and the bar counts them.
  useEffect(() => {
    if (!chapters) return
    const existing = new Set(chapters.map((c) => c.id))
    setSelected((s) => dropGone(s, existing))
  }, [chapters])

  return {
    selectMode,
    setSelectMode,
    selected,
    setSelected,
    showPicks,
    setShowPicks,
    picksShown,
    toggleChapterSelected,
    exitSelectMode,
    restoreSelectFocus,
    closeSelection,
    selectAnchor,
  }
}

export type ChapterPicks = ReturnType<typeof useChapterPicks>

/** What the ticks mean against the rows on show: ranges, "All", and the picks the filter hides. */
export function useChapterSelection(page: SeriesPage, picks: ChapterPicks, list: ChapterList, shownRows: RenderedRow[]) {
  const { noteCounts, chapters } = page
  const {
    selected,
    showPicks,
    selectMode,
    setShowPicks,
    selectAnchor,
    setSelected,
    toggleChapterSelected,
    setSelectMode,
    picksShown,
  } = picks
  const { filteredChapters, visibleChapters, foldedChapterIds } = list
  // Only notes the viewer can see; other people's private notes are not announced.
  const selectedNoteCount = useMemo(() => {
    let total = 0
    for (const id of selected) {
      const counts = noteCounts.get(id)
      if (counts) total += counts.total
    }
    return total
  }, [selected, noteCounts])
  const hiddenIds = useMemo(
      () => (selected.size === 0 ? [] : hiddenPicks(selected, new Set(filteredChapters.map((c) => c.id)))),
      [selected, filteredChapters],
  )
  const hiddenCount = hiddenIds.length
  if (showPicks && (!selectMode || hiddenCount === 0)) setShowPicks(false)

  /** One entry per displayed row; a folded span is a single step carrying every chapter it hides. */
  const rangeUnits = useMemo(
      () =>
          shownRows.map((r) =>
              r.kind === 'chapter'
                  ? { ids: [r.chapter.id] }
                  : r.kind === 'span'
                      ? { ids: r.rows.map((c) => c.id) }
                      // An open header is just a divider in a range. A folded one stands in for
                      // the chapters it hides, like a folded season.
                      : { ids: r.collapsed ? r.group.chapters.map((c) => c.id) : [] },
          ),
      [shownRows],
  )

  const clickChapterRow = (id: number, shiftKey: boolean) => {
    // Ranges walk the *rendered* rows, so a folded season counts as one step and drags in every
    // chapter it hides. Walking the raw visible list instead would select rows the user cannot see
    // while skipping the ones the fold is standing in for.
    const units = rangeUnits
    const anchor = selectAnchor.current
    const from = anchor === null ? -1 : units.findIndex((u) => u.ids.includes(anchor))
    const to = units.findIndex((u) => u.ids.includes(id))

    if (shiftKey && from !== -1 && to !== -1) {
      // Shift-clicking drags a text selection across the rows it spans; nothing here is text the
      // user wants highlighted, so drop it.
      window.getSelection()?.removeAllRanges()
      const [lo, hi] = from <= to ? [from, to] : [to, from]
      const range = units.slice(lo, hi + 1).flatMap((u) => u.ids)
      // The anchor stays put, so walking the far end of the range up and down re-draws it from
      // the same start instead of ratcheting forward one row at a time.
      setSelected((s) => addShown(s, range))
      return
    }

    selectAnchor.current = id
    toggleChapterSelected(id)
  }

  /** The tick box of a folded season or a volume heading, for every chapter it stands for. */
  const togglePicks = (ids: number[]) => {
    selectAnchor.current = ids[0] ?? null
    setSelected((s) => (allShownPicked(s, ids) ? removeShown(s, ids) : addShown(s, ids)))
  }

  /** "Select these chapters" starts a selection. In one that is already on it adds to it. */
  const selectChapters = (ids: number[]) => {
    selectAnchor.current = null
    setSelected((s) => addShown(selectMode ? s : new Set<number>(), ids))
    setSelectMode(true)
  }

  const selectedCount = selected.size
  const pickable = picksShown ? visibleChapters : filteredChapters
  const pickableIds = pickable.map((c) => c.id)
  const pickableFolded = pickableIds.reduce((n, id) => (foldedChapterIds.has(id) ? n + 1 : n), 0)
  const selectedFolded = [...selected].reduce((n, id) => (foldedChapterIds.has(id) ? n + 1 : n), 0)
  const pickableSpecials = pickable.filter(isSpecial)
  // "Main" is everything that isn't a decimal-numbered special, so one-shots land there rather than in
  // neither, where the menu could never reach them.
  const pickableMain = pickable.filter((c) => !isSpecial(c))
  const pickChapters = (list: ChapterDto[]) => {
    selectAnchor.current = null
    setSelected((s) => addShown(s, list.map((c) => c.id)))
  }
  const allPicked = allShownPicked(selected, pickableIds)
  const mainCount = pickableMain.length
  const specialsCount = pickableSpecials.length
  const nameOfChapter = (id: number) => {
    const chapter = chapters?.find((c) => c.id === id)
    return chapter ? chapterLabel(chapter) : `#${id}`
  }
  const hiddenNames = hiddenIds.map(nameOfChapter)

  return {
    selectedNoteCount,
    hiddenIds,
    hiddenCount,
    clickChapterRow,
    togglePicks,
    selectChapters,
    selectedCount,
    selectedFolded,
    pickableIds,
    pickableFolded,
    pickableSpecials,
    pickableMain,
    pickChapters,
    allPicked,
    mainCount,
    specialsCount,
    nameOfChapter,
    hiddenNames,
  }
}

export type ChapterSelection = ReturnType<typeof useChapterSelection>
