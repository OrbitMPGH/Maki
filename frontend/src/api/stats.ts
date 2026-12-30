import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { api } from './client'
import type { NamedCount, ReadingBehaviour } from './hooks'

// The Stats page's two newer payloads. `stats/insights` follows the page's window like
// `stats/activity`; `stats/standing` does not depend on the window at all, which is why it is a
// separate call rather than more fields on either.

/** 168 buckets, Monday = 0, index `weekday * 24 + hour`, in the reader's time zone. */
export interface RhythmDto {
  secondsByWeekdayHour: number[]
  totalSeconds: number
  /** First hour of the busiest three-hour window. Wraps past midnight: 23 means 23:00 to 02:00. */
  primeStartHour: number | null
  primeShare: number | null
  /** Monday = 0. */
  busiestWeekday: number | null
  weekendShare: number | null
}

export interface SittingsDto {
  count: number
  medianSeconds: number
  longestSeconds: number
  longestStartedAt: string
  perWeek: number
  chaptersPerSittingMedian: number
}

/** Both shares are 0..1. Positive `readShare - libraryShare` means read more than owned. */
export interface GenreLeanDto {
  name: string
  readShare: number
  libraryShare: number
}

/** `decade` is null for series with no release year. */
export interface EraBucketDto {
  decade: number | null
  chapters: number
}

export interface TasteMixDto {
  lean: GenreLeanDto[]
  types: NamedCount[]
  demographics: NamedCount[]
  eras: EraBucketDto[]
}

export interface StatsInsightsDto {
  from: string
  to: string
  timeZone: string
  rhythm: RhythmDto
  /** Null when no sitting falls in the window. */
  sittings: SittingsDto | null
  taste: TasteMixDto
  bookmarksAdded: number
}

export interface BacklogDto {
  unreadChapters: number
  seriesWithUnread: number
  hoursAtPace: number | null
}

export interface SeriesLeftDto {
  seriesId: number
  title: string
  coverUrl: string | null
  read: number
  /** Unread chapters on disk. */
  left: number
  /** At the reader's usual pace. Null without one. */
  etaSeconds: number | null
  /** Complete and wholly on disk, so the last chapter is its end. */
  finishes: boolean
  /** Only on `lastRead`. */
  lastReadAt?: string | null
}

export interface CreatorReturnDto {
  name: string
  story: boolean
  art: boolean
  seriesRead: number
  chaptersRead: number
}

/** `yours` is 1-10, `community` is MangaBaka's score rescaled to 0-10. */
export interface RatedSeriesDto {
  seriesId: number
  title: string
  coverUrl: string | null
  yours: number
  community: number
}

export interface RatingGapDto {
  meanGap: number
  rated: number
  series: RatedSeriesDto[]
}

export interface StatsStandingDto {
  behaviour: ReadingBehaviour
  backlog: BacklogDto
  /** Started series with chapters left, the shortest way to the end first. */
  finishNext: SeriesLeftDto[]
  /** The series read last. Null when nothing was ever read. */
  lastRead: SeriesLeftDto | null
  /** Null under three timed sittings. */
  medianSittingSeconds: number | null
  creators: CreatorReturnDto[]
  /** Null without a MangaBaka dump, or with fewer than three rated series. */
  ratings: RatingGapDto | null
  seriesFullyRead: number
}

/** Last 30 days of the download queue. `name` is a source name, or a protocol when there is none. */
export interface SourceReliabilityDto {
  name: string
  completed: number
  failed: number
  medianSecondsToComplete: number | null
}

/** `allUsers` is true for an admin, whose numbers cover everybody's requests. */
export interface RequestSummaryDto {
  allUsers: boolean
  open: number
  resolved90d: number
  medianResolveHours: number | null
}

/**
 * from/to are inclusive local dates, the same window `useActivityStats` is given. The UTC offset is
 * the fallback for a reader who has never stored a time zone.
 */
export function useStatsInsights(from: string, to: string, userId?: number, enabled = true) {
  return useQuery({
    queryKey: ['stats', 'insights', from, to, userId ?? 'me'],
    queryFn: () =>
      api<StatsInsightsDto>(
        `/stats/insights?from=${from}&to=${to}&utcOffsetMinutes=${new Date().getTimezoneOffset()}` +
          (userId ? `&userId=${userId}` : ''),
      ),
    enabled,
    placeholderData: keepPreviousData,
  })
}

export function useStatsStanding(userId?: number, enabled = true) {
  return useQuery({
    queryKey: ['stats', 'standing', userId ?? 'me'],
    queryFn: () => api<StatsStandingDto>(`/stats/standing${userId ? `?userId=${userId}` : ''}`),
    enabled,
    staleTime: 5 * 60 * 1000,
  })
}

export interface ReadingDaySeriesDto {
  /** Null once the series has left the library, or when you cannot see it. */
  seriesId: number | null
  title: string
  coverUrl: string | null
  chapters: number
  seconds: number
}

/** One local day with reading on it. `date` is "yyyy-MM-dd". */
export interface ReadingDayDto {
  date: string
  /** Chapters and whole volumes, as the year grid counts them. */
  chapters: number
  /** Of those, the whole volumes, which the bars of the timeline leave out. */
  volumes: number
  seconds: number
  pages: number
  /** Most chapters first, then most time. Eight at most; `seriesCount` is all of them. */
  series: ReadingDaySeriesDto[]
  seriesCount: number
}

export interface ReadingDayNoteDto {
  id: number
  seriesId: number
  seriesTitle: string
  chapterId: number
  chapterNumber: number | null
  volume: number | null
  chapterTitle: string | null
  /** Counted from zero. Null for a note on the whole chapter. */
  page: number | null
  text: string
  created: string
}

export interface ReadingDayDetailDto {
  date: string
  chapters: number
  volumes: number
  seconds: number
  pages: number
  /** Seconds per local hour, 24 of them. */
  hours: number[]
  series: ReadingDaySeriesDto[]
  /** Your own, oldest first. Empty for another reader. */
  notes: ReadingDayNoteDto[]
}

/** The days with reading between two inclusive local dates, oldest first. Days without are left out. */
export function useReadingDays(from: string, to: string, userId?: number, enabled = true) {
  return useQuery({
    queryKey: ['stats', 'days', from, to, userId ?? 'me'],
    queryFn: () =>
      api<ReadingDayDto[]>(
        `/stats/days?from=${from}&to=${to}&utcOffsetMinutes=${new Date().getTimezoneOffset()}` +
          (userId ? `&userId=${userId}` : ''),
      ),
    enabled,
    placeholderData: keepPreviousData,
  })
}

/** Everything on one day. All zeros when nothing was read. Asks nothing while `date` is undefined. */
export function useReadingDay(date: string | undefined, userId?: number) {
  return useQuery({
    queryKey: ['stats', 'day', date, userId ?? 'me'],
    queryFn: () =>
      api<ReadingDayDetailDto>(
        `/stats/day/${date}?utcOffsetMinutes=${new Date().getTimezoneOffset()}` + (userId ? `&userId=${userId}` : ''),
      ),
    enabled: date !== undefined,
    placeholderData: keepPreviousData,
  })
}
