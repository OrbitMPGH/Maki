import { useApiQuery } from './queryHelpers'

export type CadenceState = 'Unknown' | 'Irregular' | 'Expected' | 'Late' | 'Stalled'
export type RefreshTier = 'Fixed' | 'Unknown' | 'JustReleased' | 'Active' | 'Slowing' | 'Quiet' | 'Announced'
export type ConfidenceLevel = 'high' | 'medium' | 'low'

export interface ReleaseOutlookDto {
  state: CadenceState; releaseDays: number; interval: number | null; spread: number | null
  lastRelease: string | null; windowStart: string | null; windowEnd: string | null
  confidence: number; hits: number; checked: number; announcedAt: string | null
  announcedBy: string | null; refreshing: boolean; refreshTier: RefreshTier
  lastCheckAt: string | null; nextCheckAt: string | null
}

export interface UpcomingSeriesDto {
  seriesId: number; title: string; coverUrl: string | null; outlook: ReleaseOutlookDto
}

export const HIGH_CONFIDENCE = 0.75
export const MIN_CONFIDENCE = 0.55

export const confidenceLevel = (confidence: number): ConfidenceLevel =>
  confidence >= HIGH_CONFIDENCE ? 'high' : confidence >= MIN_CONFIDENCE ? 'medium' : 'low'

export const seriesOutlookKey = (seriesId: number) => ['series', seriesId, 'outlook']

export const useSeriesOutlook = (seriesId: number, enabled = true) =>
  useApiQuery<ReleaseOutlookDto>(seriesOutlookKey(seriesId), `/series/${seriesId}/outlook`, { enabled })

export const useUpcoming = (enabled = true) => useApiQuery<UpcomingSeriesDto[]>(['upcoming'], '/upcoming', { enabled })
