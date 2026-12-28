import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiPut, useApiQuery } from './apiHelpers'

export interface RewindSeriesDto {
  /** Null once the series has left the library, or when it sits in a folder you cannot see. */
  seriesId: number | null
  title: string
  coverUrl: string | null
  /** Chapters Maki knows of that you have not read. Null for a series that is gone. */
  left: number | null
  genres: string[]
  /** Erotica or pornographic. Null while no rating is known: not refreshed yet, or gone from the library. */
  mature: boolean | null
  finished: boolean
  /** Its first read fell in this year. */
  started: boolean
  rating: number | null
  /** MangaBaka's average out of ten. */
  communityRating: number | null
}

/** One year, chapter by chapter. Every number and picture in Rewind comes out of `reads`. */
export interface RewindDto {
  year: number
  /** yyyy-MM-dd: 1 January, or the first day read for somebody who began during the year. */
  firstDay: string
  /** yyyy-MM-dd: 31 December, or today while the year is still running. */
  lastDay: string
  chapters: number
  volumes: number
  readingSeconds: number
  series: RewindSeriesDto[]
  /** In reading order: series index, days since `firstDay`, minute of the day, chapters. */
  reads: [number, number, number, number][]
}

export interface RewindCardDto {
  show: boolean
  year: number
  watched: boolean
  /** The page Rewind was closed on before the end. */
  page: string | null
}

const rewindKey = (year: number) => ['stats', 'rewind', year] as const
export const REWIND_CARD_KEY = ['stats', 'rewind', 'card'] as const

export function useRewind(year: number, enabled = true) {
  return useApiQuery<RewindDto>(
    rewindKey(year),
    `/stats/rewind?year=${year}&utcOffsetMinutes=${new Date().getTimezoneOffset()}`,
    { enabled, staleTime: 5 * 60_000 },
  )
}

/** 20 December to 15 January, when Home may offer the year. Mirrors `SeasonYear` in RewindService.cs. */
export function rewindSeason(today = new Date()): boolean {
  const day = today.getDate()
  return today.getMonth() === 11 ? day >= 20 : today.getMonth() === 0 && day <= 15
}

export function useRewindCard(enabled = true) {
  return useApiQuery<RewindCardDto>(
    REWIND_CARD_KEY,
    `/stats/rewind/card?utcOffsetMinutes=${new Date().getTimezoneOffset()}`,
    { enabled: enabled && rewindSeason(), staleTime: 5 * 60_000 },
  )
}

export interface RewindCardUpdate {
  year: number
  hidden?: boolean
  watched?: boolean
  page?: string
}

/** Remembers how far somebody got with a year, or that they put its card away. */
export function useSaveRewindCard() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ year, ...update }: RewindCardUpdate) =>
      apiPut<void>(`/stats/rewind/card/${year}?utcOffsetMinutes=${new Date().getTimezoneOffset()}`, update),
    // Losing the place in Rewind is not worth a toast over it.
    meta: { silent: true },
    onMutate: ({ year, hidden, watched, page }) => {
      queryClient.setQueryData<RewindCardDto>(REWIND_CARD_KEY, (card) =>
        card && card.year === year
          ? {
              ...card,
              show: hidden === undefined ? card.show : !hidden,
              watched: watched ?? card.watched,
              page: watched ? null : (page ?? card.page),
            }
          : card,
      )
    },
  })
}
