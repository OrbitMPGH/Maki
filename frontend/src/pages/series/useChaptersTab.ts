import { useChapterActions } from './useChapterActions'
import { useChapterList } from './useChapterList'
import { useChapterPicks, useChapterSelection } from './useChapterPicks'
import { useChapterPlace } from './useChapterPlace'
import { useChapterTable, useStickyVolumes } from './useChapterTable'
import type { SeriesPage } from './useSeriesPage'
import type { SeriesWindowsState } from './useSeriesWindows'

/**
 * The Chapters tab's own state. The page calls it, not the tab: panels unmount when another tab opens,
 * and the filter, the search, the ticks, the folds and the place must still be there on the way back.
 */
export function useChaptersTab(page: SeriesPage, windows: SeriesWindowsState, fromLink: boolean) {
  const picks = useChapterPicks(page.seriesId, page.chapters)
  const list = useChapterList(page, picks)
  const table = useChapterTable(page, picks, list)
  const place = useChapterPlace(page, picks, list, table, fromLink)
  const selection = useChapterSelection(page, picks, list, place.shownRows)
  const actions = useChapterActions(page, windows, picks, list, place, selection)
  useStickyVolumes(table, list.groupingActive, place.shownRows)
  return { picks, list, table, place, selection, actions }
}

export type ChaptersTabState = ReturnType<typeof useChaptersTab>
