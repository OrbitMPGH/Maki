import { useEffect } from 'react'
import { QueryObserver, hashKey, useQueryClient } from '@tanstack/react-query'
import type { SeriesDto } from '../../api/types'
import { SOURCES_KEY, TAGS_KEY, recommendationDetailKey } from '../../api/hooks'
import { READER_USED_KEY } from '../../api/reader'

/**
 * Keeps what the series page drew in memory while one of its chapters is open. Unused queries are
 * dropped after 90 seconds (main.tsx), which is less than a chapter takes, so Back would otherwise
 * start from an empty page. The observers are disabled: nothing refetches behind the reader, and the
 * page refreshes itself when it mounts. Leaving hands the queries back to the usual 90 seconds.
 */
export function useHoldSeriesPage(seriesId: number | undefined) {
  const queryClient = useQueryClient()
  useEffect(() => {
    if (seriesId === undefined) return
    const series = queryClient.getQueryData<SeriesDto>(['series', seriesId])
    if (!series) return
    // Kept without the series' id: the provider's detail, and the short lists the page takes its
    // Read bar, source names and library tags from.
    const others = [
      recommendationDetailKey(String(series.mangaBakaId)),
      READER_USED_KEY,
      SOURCES_KEY,
      TAGS_KEY,
    ].map((key) => hashKey(key))
    const releases = queryClient
      .getQueryCache()
      .findAll({
        predicate: ({ queryKey, queryHash, state }) =>
          state.data !== undefined && (queryKey.includes(seriesId) || others.includes(queryHash)),
      })
      .map((query) =>
        new QueryObserver(queryClient, { ...query.options, queryKey: query.queryKey, enabled: false }).subscribe(() => {}),
      )
    // The browser keeps a decoded picture only while something points at it.
    let cover: HTMLImageElement | null = null
    if (series.coverUrl) {
      cover = new Image()
      cover.src = series.coverUrl
    }
    return () => {
      for (const release of releases) release()
      cover = null
    }
  }, [queryClient, seriesId])
}
