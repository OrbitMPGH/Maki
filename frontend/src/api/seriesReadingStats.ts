import { useQuery } from '@tanstack/react-query'
import { api } from './client'

export interface SeriesReadingStats {
  seconds: number; timedChapters: number
  chapterMedianSeconds: number | null; elsewhereMedianSeconds: number | null
  sittings: number; firstReadAt: string; lastReadAt: string
  bucketUnit: 'week' | 'month'; timeline: { bucket: string; seconds: number }[]
}

export const seriesReadingStatsKey = (seriesId: number) => ['series', seriesId, 'reading-stats']

export const useSeriesReadingStats = (seriesId: number, enabled = true) =>
  useQuery({
    queryKey: seriesReadingStatsKey(seriesId),
    queryFn: async () => (await api<SeriesReadingStats | undefined>(`/series/${seriesId}/reading-stats`)) ?? null,
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
  })
