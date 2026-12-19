import { useCallback } from 'react'
import { useQuery } from '@tanstack/react-query'
import { api } from './client'
import type { RecommendationItem } from './hooks'

export interface SeriesLookupRow {
  id: number; mangaBakaId: number | null; coverUrl: string | null; archived: boolean; displayTitle?: string | null
}

// Under ['series'] so any library invalidation refreshes this too.
export const SERIES_LOOKUP_KEY = ['series', 'lookup'] as const

const seriesLookupQuery = {
  queryKey: SERIES_LOOKUP_KEY,
  queryFn: () => api<SeriesLookupRow[]>('/series/lookup'),
  staleTime: 30_000,
} as const

const hasActiveSeries = (rows: SeriesLookupRow[]) => rows.some((s) => !s.archived)
// Plain objects (not Maps) so React Query's structural sharing preserves identity across unchanged refreshes.
const idsByMangaBaka = (rows: SeriesLookupRow[]) => {
  const ids: Record<number, number> = {}
  for (const s of rows) if (s.mangaBakaId != null) ids[s.mangaBakaId] = s.id
  return ids
}
const coversByMangaBaka = (rows: SeriesLookupRow[]) => {
  const covers: Record<number, string> = {}
  for (const s of rows) if (s.mangaBakaId != null && s.coverUrl) covers[s.mangaBakaId] = s.coverUrl
  return covers
}

export const useSeriesLookup = () => useQuery(seriesLookupQuery)
export const useHasLibrary = () => useQuery({ ...seriesLookupQuery, select: hasActiveSeries })

export function useSeriesIdLookup() {
  const { data: ids } = useQuery({ ...seriesLookupQuery, select: idsByMangaBaka })
  return useCallback((item: RecommendationItem) => ids?.[Number(item.providerId)] ?? null, [ids])
}

export function useLibraryCoverLookup() {
  const { data: covers } = useQuery({ ...seriesLookupQuery, select: coversByMangaBaka })
  return useCallback(
    (mangaBakaId: string | null | undefined) => (mangaBakaId ? covers?.[Number(mangaBakaId)] ?? null : null),
    [covers],
  )
}
