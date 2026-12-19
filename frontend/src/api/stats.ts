import { keepPreviousData } from '@tanstack/react-query'
import { qs } from './client'
import { useApiQuery } from './queryHelpers'
import type { NamedCount, ReadingBehaviour } from './hooks'

export interface RhythmDto {
  secondsByWeekdayHour: number[]; totalSeconds: number
  primeStartHour: number | null; primeShare: number | null
  busiestWeekday: number | null; weekendShare: number | null
}

export interface SittingsDto {
  count: number; medianSeconds: number; longestSeconds: number
  longestStartedAt: string; perWeek: number; chaptersPerSittingMedian: number
}

export interface GenreLeanDto { name: string; readShare: number; libraryShare: number }
export interface EraBucketDto { decade: number | null; chapters: number }

export interface TasteMixDto {
  lean: GenreLeanDto[]; types: NamedCount[]; demographics: NamedCount[]; eras: EraBucketDto[]
}

export interface StatsInsightsDto {
  from: string; to: string; timeZone: string; rhythm: RhythmDto
  sittings: SittingsDto | null; taste: TasteMixDto; bookmarksAdded: number
}

export interface BacklogSeriesDto {
  seriesId: number; title: string; coverUrl: string | null; read: number; unread: number
}

export interface BacklogDto {
  unreadChapters: number; seriesWithUnread: number; hoursAtPace: number | null; top: BacklogSeriesDto[]
}

export interface MidwaySeriesDto {
  seriesId: number; title: string; coverUrl: string | null; read: number
  held: number; etaSeconds: number | null; lastReadAt: string
}

export interface CreatorReturnDto {
  name: string; story: boolean; art: boolean; seriesRead: number; chaptersRead: number
}

export interface RatedSeriesDto {
  seriesId: number; title: string; coverUrl: string | null; yours: number; community: number
}

export interface RatingGapDto { meanGap: number; rated: number; series: RatedSeriesDto[] }

export interface StatsStandingDto {
  behaviour: ReadingBehaviour; backlog: BacklogDto; midway: MidwaySeriesDto[]
  creators: CreatorReturnDto[]; ratings: RatingGapDto | null; seriesFullyRead: number
}

export interface SourceReliabilityDto {
  name: string; completed: number; failed: number; medianSecondsToComplete: number | null
}

export interface RequestSummaryDto {
  allUsers: boolean; open: number; resolved90d: number; medianResolveHours: number | null
}

export const useStatsInsights = (from: string, to: string, userId?: number, enabled = true) =>
  useApiQuery<StatsInsightsDto>(
    ['stats', 'insights', from, to, userId ?? 'me'],
    `/stats/insights${qs({ from, to, utcOffsetMinutes: new Date().getTimezoneOffset(), userId: userId || undefined })}`,
    { enabled, placeholderData: keepPreviousData },
  )

export const useStatsStanding = (userId?: number, enabled = true) =>
  useApiQuery<StatsStandingDto>(
    ['stats', 'standing', userId ?? 'me'],
    `/stats/standing${qs({ userId: userId || undefined })}`,
    { enabled, staleTime: 5 * 60 * 1000 },
  )
