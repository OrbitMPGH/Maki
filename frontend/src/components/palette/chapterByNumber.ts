import { queryOptions } from '@tanstack/react-query'
import { api } from '../../api/client'

/** The chapter a typed number names in one series. */
export interface NumberedChapter {
  chapterId: number
  label: string
  onDisk: boolean
  read: boolean
  page: number
  pageCount: number
  /** The unread chapters on disk up to and including it. Null unless asked for. */
  unreadUpTo: number[] | null
}

/** `volume` only counts where a series starts over in every volume. Null when the series has no such chapter. */
export const chapterByNumberQuery = (seriesId: number, number: number, volume: number | null, upTo: boolean) =>
  queryOptions({
    queryKey: ['chapter-by-number', seriesId, number, volume, upTo],
    queryFn: async ({ signal }) =>
      (await api<NumberedChapter | null>(
        `/reader/series/${seriesId}/chapter?number=${number}${volume === null ? '' : `&volume=${volume}`}${upTo ? '&upTo=true' : ''}`,
        { signal },
      )) ?? null,
    // What it says changes with every page read, and nothing tells this key.
    staleTime: 0,
    meta: { silent: true },
  })
