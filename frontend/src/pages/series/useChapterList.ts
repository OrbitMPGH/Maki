import { useCallback, useDeferredValue, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useLingui } from '@lingui/react/macro'
import { useChapterView } from '../../api/hooks'
import type { ChapterProgressDto } from '../../api/reader'
import {
  CHAPTER_SORTS,
  chapterLabel,
  type ChapterSort,
  finishedVolumes,
  groupByVolume,
  isDescendingSort,
  isReleaseSort,
  mostHaveVolumes,
  sortChapters,
  type VolumeGroup,
  volumeKeyOf,
  volumeOf,
  type VolumeQueueState,
} from '../../components/series/chapterTable'
import type { RenderedRow } from '../../components/series/ChapterTableBody'
import { readStored, writeStored } from '../../components/ui/viewPrefs'
import { useKeptWithScroll } from '../../lib/navHistory'
import { CHAPTER_FILTER_STORAGE_KEY, CHAPTER_FILTERS, type ChapterFilter, chapterFilters, isUnwanted } from './chapterFilters'
import { useAnimeSpans } from './useAnimeSpans'
import type { ChapterPicks } from './useChapterPicks'
import type { SeriesPage } from './useSeriesPage'

const CHAPTER_SORT_STORAGE_KEY = 'series-chapter-sort'
const CHAPTER_GROUPING_STORAGE_KEY = 'series-chapter-grouping'
const CHAPTER_GROUPINGS = ['auto', 'on', 'off'] as const
const NO_VOLUME_KEYS: string[] = []
const NO_IDS: ReadonlySet<number> = new Set()
const NO_KEYS: ReadonlySet<string> = new Set()

interface VolumeFolds {
  /** By hand. */
  closed: ReadonlySet<string>
  /** The finished ones someone has pressed open. */
  opened: ReadonlySet<string>
  /** Those the setting folds. Null until they are worked out, and while it is off. */
  finished: ReadonlySet<string> | null
}

const without = (keys: ReadonlySet<string>, key: string): ReadonlySet<string> => {
  if (!keys.has(key)) return keys
  const next = new Set(keys)
  next.delete(key)
  return next
}

/**
 * The chapters as the reader asked for them: filter, search, order, volumes and folded seasons, down to
 * the rows. It knows nothing of the table, so anything can draw from it.
 */
export function useChapterList(page: SeriesPage, picks: ChapterPicks) {
  const { i18n } = useLingui()
  const { hasSpecials, readTracking, filters, chapters, readProgress, volumeQueueStates, progress, progressRows, continueAt, continueKnown } = page
  const { picksShown, selected } = picks
  const { view, known: viewKnown, setView } = useChapterView()
  // Remembered across series, so someone who never wants specials picks Main once rather than on
  // every series they open.
  const [chapterFilterPreference, setChapterFilterPreference] = useState<ChapterFilter>(() =>
      readStored(CHAPTER_FILTER_STORAGE_KEY, CHAPTER_FILTERS, 'all'),
  )
  const setChapterFilter = (value: string) => {
    if (!CHAPTER_FILTERS.includes(value as ChapterFilter)) return
    setChapterFilterPreference(value as ChapterFilter)
    writeStored(CHAPTER_FILTER_STORAGE_KEY, value)
  }
  const [chapterSort, setChapterSortState] = useState<ChapterSort>(() =>
      readStored(CHAPTER_SORT_STORAGE_KEY, CHAPTER_SORTS, 'asc'),
  )
  const chapterSortedByRelease = isReleaseSort(chapterSort)
  const chapterSortDescending = isDescendingSort(chapterSort)
  const setChapterSort = (next: ChapterSort) => {
    setChapterSortState(next)
    writeStored(CHAPTER_SORT_STORAGE_KEY, next)
  }
  const toggleChapterSort = () =>
      setChapterSort(
          chapterSortedByRelease
              ? (chapterSortDescending ? 'releasedAsc' : 'releasedDesc')
              : (chapterSortDescending ? 'asc' : 'desc'),
      )
  const chooseChapterSortKey = (key: 'number' | 'released') =>
      setChapterSort(
          key === 'released'
              ? (chapterSortDescending ? 'releasedDesc' : 'releasedAsc')
              : (chapterSortDescending ? 'desc' : 'asc'),
      )
  const [chapterGroupingPref, setChapterGroupingPref] = useState(() =>
      readStored(CHAPTER_GROUPING_STORAGE_KEY, CHAPTER_GROUPINGS, 'auto'),
  )
  const [folds, setFolds] = useState<VolumeFolds>({ closed: NO_KEYS, opened: NO_KEYS, finished: null })
  const [chapterSearch, setChapterSearch] = useState('')

  // Without a special to hide, "Main" is "All" under a second name, and the read filters mean nothing
  // while reading isn't tracked. Any other remembered filter holds, even with nothing in this series.
  const chapterFilter: ChapterFilter =
      (chapterFilterPreference === 'main' && !hasSpecials) ||
      (!readTracking && (chapterFilterPreference === 'unread' || chapterFilterPreference === 'skipped'))
          ? 'all'
          : chapterFilterPreference

  const deferredChapterSearch = useDeferredValue(chapterSearch)
  const chapterFilterNeedsRead = chapterFilter === 'unread' || chapterFilter === 'skipped'
  const readActiveFilter = chapterFilterNeedsRead ? filters[chapterFilter] : null

  /**
   * What the filter and search leave. "All" picks from this rather than the full chapter list, and a
   * pick outside it is a hidden one.
   *
   * Decoupled from `readProgress` whenever the active filter does not inspect read state, so
   * toggling Read on one chapter does not re-sort and re-group 600 rows under the default filter.
   */
  const matchingChapters = useMemo(() => {
    const query = deferredChapterSearch.trim().toLocaleLowerCase()
    const numberQuery = query.match(/^(?:ch(?:apter)?\.?\s*)?(\d+(?:\.\d+)?)$/)?.[1]
    const activeFilter = readActiveFilter ?? chapterFilters[chapterFilter] ?? chapterFilters.all
    return sortChapters(chapters ?? [], chapterSort)
        .filter(activeFilter)
        .filter((chapter) => {
          if (!query) return true
          const number = chapter.number === null ? '' : String(chapter.number)
          if (numberQuery) return number === numberQuery
          return (
              chapterLabel(chapter).toLocaleLowerCase().includes(query) ||
              chapter.title?.toLocaleLowerCase().includes(query)
          )
        })
  }, [chapters, chapterSort, readActiveFilter, chapterFilter, deferredChapterSearch, i18n.locale])

  // "14 hidden" pressed: shown until the page is left, while the setting stays on.
  const [showUnwanted, setShowUnwanted] = useState(false)
  const setHideUnwanted = (hideUnwanted: boolean) => {
    setShowUnwanted(false)
    setView({ hideUnwanted })
  }
  const unwantedCount = useMemo(
      () => (view.hideUnwanted ? matchingChapters.filter(isUnwanted).length : 0),
      [view.hideUnwanted, matchingChapters],
  )
  const filteredChapters = useMemo(
      () => (unwantedCount > 0 && !showUnwanted ? matchingChapters.filter((c) => !isUnwanted(c)) : matchingChapters),
      [unwantedCount, showUnwanted, matchingChapters],
  )

  /** The rows the table is currently showing, which shift-ranges run over. */
  const picksOnly = picksShown ? selected : null
  const visibleChapters = useMemo(
      () =>
          picksOnly
              ? sortChapters(chapters ?? [], chapterSort).filter((c) => picksOnly.has(c.id))
              : filteredChapters,
      [picksOnly, filteredChapters, chapters, chapterSort],
  )

  const seasons = useAnimeSpans(page, chapterSortedByRelease)
  const { animeSpans, foldedSpans } = seasons

  const hasVolumes = useMemo(() => (chapters ?? []).some((c) => volumeOf(c) !== null), [chapters])
  const groupingDefault = useMemo(() => mostHaveVolumes(chapters ?? []), [chapters])
  // A chapter asked for by number or from its volume is shown in the list. The stored choice stays, and
  // Back from the reader finds the list again.
  const [keptAsList, keepAsList] = useKeptWithScroll('chapters-list')
  const [listAsked, setListAsked] = useState(keptAsList === 1)
  useEffect(() => keepAsList(listAsked ? 1 : 0), [listAsked, keepAsList])
  // Two volumes and four hundred chapters in none make no shelf.
  const shelfOffered = groupingDefault
  const shelfChosen = shelfOffered && view.showAs === 'shelf'
  const shelfShown = shelfChosen && !listAsked
  const chooseShowAs = (showAs: 'list' | 'shelf') => {
    setListAsked(false)
    if (showAs !== view.showAs) setView({ showAs })
  }
  const groupingChosen = chapterGroupingPref === 'auto' ? groupingDefault : chapterGroupingPref === 'on'
  // Volumes follow chapter order, so sorting by release date keeps the table flat. Anime seasons
  // stay as badges and lines inside the volumes; only their folding waits for the flat view.
  const groupingBlockedBy = chapterSortedByRelease ? ('release' as const) : null
  const groupingInList = groupingChosen && hasVolumes && groupingBlockedBy === null
  // The picks alone are a flat list: a closed volume would hide some of them again.
  const groupingActive = groupingInList && !picksShown

  const nextChapter = chapters?.find((c) => c.id === continueAt?.chapterId)
  const nextVolume = nextChapter ? volumeKeyOf(nextChapter) : null
  // Worked out when the page opens and when the setting is turned on, not kept in step: reading the last
  // chapter of a volume must not close it under the pointer.
  const foldsWanted = view.foldFinished && groupingChosen && hasVolumes && readTracking
  const readingKnown = chapters !== undefined && continueKnown && (progressRows !== undefined || progress.obtained === 0)
  if (foldsWanted ? folds.finished === null && readingKnown : folds.finished !== null) {
    setFolds({ ...folds, finished: foldsWanted ? finishedVolumes(chapters ?? [], readProgress) : null })
  }
  // The volume with the next chapter is never one of them.
  const isFinished = useCallback(
      (key: string) => folds.finished !== null && folds.finished.has(key) && key !== nextVolume,
      [folds.finished, nextVolume],
  )
  const isClosed = useCallback(
      (key: string) => folds.closed.has(key) || (isFinished(key) && !folds.opened.has(key)),
      [folds.closed, folds.opened, isFinished],
  )
  const latestIsClosed = useRef(isClosed)
  useLayoutEffect(() => {
    latestIsClosed.current = isClosed
  })
  const toggleVolume = useCallback((key: string) => {
    const closed = latestIsClosed.current(key)
    setFolds((current) => ({
      ...current,
      closed: closed ? without(current.closed, key) : new Set(current.closed).add(key),
      opened: closed ? new Set(current.opened).add(key) : without(current.opened, key),
    }))
  }, [])

  const setChapterGrouping = (on: boolean) => {
    const next = on ? 'on' : 'off'
    setChapterGroupingPref(next)
    writeStored(CHAPTER_GROUPING_STORAGE_KEY, next)
  }

  // Preserve each VolumeGroup's object identity when its chapters didn't change, so toggling
  // Wanted on one chapter or collapsing one volume never re-renders the other 30+ volume headings.
  const prevVolumeGroupsRef = useRef(new Map<string, VolumeGroup>())
  const volumeGroups = useMemo(() => {
    if (!groupingActive) return [] as VolumeGroup[]
    const prev = prevVolumeGroupsRef.current
    const nextCache = new Map<string, VolumeGroup>()
    const groups = groupByVolume(visibleChapters, chapterSortDescending).map((group) => {
      const cached = prev.get(group.key)
      if (
        cached &&
        cached.volume === group.volume &&
        cached.chapters.length === group.chapters.length &&
        cached.chapters.every((c, i) => c === group.chapters[i])
      ) {
        nextCache.set(group.key, cached)
        return cached
      }
      nextCache.set(group.key, group)
      return group
    })
    prevVolumeGroupsRef.current = nextCache
    return groups
  }, [visibleChapters, groupingActive, chapterSortDescending])

  // Per-volume progress and queue slices with referential reuse: marking Chapter 1 read only
  // changes Volume 1's map reference, leaving all other memoized ChapterVolumeRow headers untouched.
  const prevVolumeProgressRef = useRef(new Map<string, ReadonlyMap<number, ChapterProgressDto>>())
  const volumeProgressMaps = useMemo(() => {
    const prev = prevVolumeProgressRef.current
    const nextCache = new Map<string, ReadonlyMap<number, ChapterProgressDto>>()
    for (const group of volumeGroups) {
      const cached = prev.get(group.key)
      let same = Boolean(cached)
      if (same && cached) {
        let count = 0
        for (const c of group.chapters) {
          const cur = readProgress.get(c.id)
          if (cur !== undefined) count++
          if (cached.get(c.id) !== cur) {
            same = false
            break
          }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) {
        nextCache.set(group.key, cached)
      } else {
        const slice = new Map<number, ChapterProgressDto>()
        for (const c of group.chapters) {
          const cur = readProgress.get(c.id)
          if (cur !== undefined) slice.set(c.id, cur)
        }
        nextCache.set(group.key, slice)
      }
    }
    prevVolumeProgressRef.current = nextCache
    return nextCache
  }, [volumeGroups, readProgress])

  const prevVolumeQueueRef = useRef(new Map<string, ReadonlyMap<number, VolumeQueueState>>())
  const volumeQueueMaps = useMemo(() => {
    const prev = prevVolumeQueueRef.current
    const nextCache = new Map<string, ReadonlyMap<number, VolumeQueueState>>()
    for (const group of volumeGroups) {
      const cached = prev.get(group.key)
      let same = Boolean(cached)
      if (same && cached) {
        let count = 0
        for (const c of group.chapters) {
          const cur = volumeQueueStates.get(c.id)
          if (cur !== undefined) count++
          if (cached.get(c.id) !== cur) {
            same = false
            break
          }
        }
        if (same && cached.size !== count) same = false
      }
      if (same && cached) {
        nextCache.set(group.key, cached)
      } else {
        const slice = new Map<number, VolumeQueueState>()
        for (const c of group.chapters) {
          const cur = volumeQueueStates.get(c.id)
          if (cur !== undefined) slice.set(c.id, cur)
        }
        nextCache.set(group.key, slice)
      }
    }
    prevVolumeQueueRef.current = nextCache
    return nextCache
  }, [volumeGroups, volumeQueueStates])

  /**
   * The table's rows, with folded spans collapsed to one summary row each.
   *
   * Everything downstream (shift-ranges, the lane cells below) works over this rather than the
   * raw list, so what the table shows is what the toolbar acts on. A span with no visible chapter
   * under the active filter contributes nothing at all: no lane cell, no summary row.
   */
  const renderedRows = useMemo(() => {
    if (groupingActive) {
      const rows: RenderedRow[] = []
      const volumeKeys: string[] = []
      for (const group of volumeGroups) {
        const collapsed = isClosed(group.key)
        const done = collapsed && isFinished(group.key)
        volumeKeys.push(group.key)
        rows.push({ kind: 'volume', key: `volume:${group.key}`, group, collapsed, done })
        if (!collapsed) {
          for (const chapter of group.chapters) {
            rows.push({ kind: 'chapter', key: `chapter:${chapter.id}`, chapter })
          }
        }
      }
      return { rows, volumeKeys }
    }

    const visibleSpans = animeSpans
        .map((span) => ({
          span,
          rows: visibleChapters.filter(
              (c) => c.number !== null && c.number >= span.from && c.number <= span.to,
          ),
        }))
        .filter((s) => s.rows.length > 0)

    const foldedNow = picksShown ? [] : visibleSpans.filter((s) => foldedSpans.has(s.span.key))
    const emitted = new Set<string>()
    const swallowed = new Set<number>()
    for (const { rows } of foldedNow) {
      for (const c of rows) swallowed.add(c.id)
    }

    const out: RenderedRow[] = []
    for (const c of visibleChapters) {
      if (swallowed.has(c.id)) {
        // The first row a fold swallows is where its summary goes. An inner span nested inside an
        // already-folded one never gets there, so it collapses into the outer summary rather than
        // producing a second row for chapters that are already gone.
        const owner = foldedNow.find((s) => s.rows.some((r) => r.id === c.id))
        if (owner && !emitted.has(owner.span.key)) {
          emitted.add(owner.span.key)
          out.push({ kind: 'span', key: `span:${owner.span.key}`, span: owner.span, rows: owner.rows })
        }
        continue
      }
      out.push({ kind: 'chapter', key: `chapter:${c.id}`, chapter: c })
    }

    return { rows: out, volumeKeys: NO_VOLUME_KEYS }
  }, [visibleChapters, animeSpans, foldedSpans, groupingActive, volumeGroups, isClosed, isFinished, picksShown])

  /** The chapters inside closed volumes. "All" picks them too, and says how many there are. */
  const foldedChapterIds = useMemo(() => {
    const ids = new Set<number>()
    // The shelf shows every volume, whatever is folded in the list.
    if (shelfShown) return NO_IDS
    for (const row of renderedRows.rows) {
      if (row.kind === 'volume' && row.collapsed) for (const c of row.group.chapters) ids.add(c.id)
    }
    return ids.size > 0 ? ids : NO_IDS
  }, [renderedRows, shelfShown])

  return {
    setChapterFilterPreference,
    setChapterFilter,
    chapterSort,
    chapterSortedByRelease,
    chapterSortDescending,
    toggleChapterSort,
    chooseChapterSortKey,
    collapseVolumes: () => setFolds((current) => ({ ...current, closed: new Set(renderedRows.volumeKeys), opened: NO_KEYS })),
    expandVolumes: () => setFolds((current) => ({ ...current, closed: NO_KEYS, opened: current.finished ?? NO_KEYS })),
    toggleVolume,
    view,
    /** The settings that shape the list are known, so it can open where it should. */
    ready: viewKnown && (!foldsWanted || folds.finished !== null),
    setView,
    setHideUnwanted,
    unwantedCount,
    showUnwanted,
    setShowUnwanted,
    chapterSearch,
    setChapterSearch,
    chapterFilter,
    deferredChapterSearch,
    filteredChapters,
    visibleChapters,
    seasons,
    hasVolumes,
    shelfOffered,
    shelfShown,
    /** The list stands in for the shelf this person has chosen. */
    shelfLeft: shelfChosen && listAsked,
    chooseShowAs,
    askForList: () => setListAsked(true),
    groupingChosen,
    groupingBlockedBy,
    groupingActive,
    setChapterGrouping,
    volumeProgressMaps,
    volumeQueueMaps,
    renderedRows,
    foldedChapterIds,
  }
}

export type ChapterList = ReturnType<typeof useChapterList>
