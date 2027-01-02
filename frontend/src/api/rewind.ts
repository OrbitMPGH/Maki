import { useCallback } from 'react'
import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { api } from './client'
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

/** One year or one month, chapter by chapter. Every number and picture in Rewind comes out of `reads`. */
export interface RewindDto {
  year: number
  /** 1 to 12 for a month's Rewind, null for a year's. */
  month: number | null
  /** yyyy-MM-dd: 1 January or the 1st of the month, or the first day read for somebody who began during it. */
  firstDay: string
  /** yyyy-MM-dd: 31 December or the end of the month, or today while it is still running. */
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

/** A card of the shelf: a year, or a finished month with enough read in it. */
export interface RewindShelfItemDto {
  year: number
  month: number | null
  chapters: number
  /** At most four, most read first. */
  covers: string[]
  running: boolean
  /** Over, and never played. Never set on another reader's shelf. */
  new: boolean
}

const rewindKey = (year: number) => ['stats', 'rewind', year] as const
export const REWIND_CARD_KEY = ['stats', 'rewind', 'card'] as const
const REWIND_SHELF_KEY = ['stats', 'rewind', 'shelf'] as const

export function useRewindShelf(userId?: number) {
  return useApiQuery<RewindShelfItemDto[]>(
    [...REWIND_SHELF_KEY, userId ?? 'me'],
    `/stats/rewind/shelf?utcOffsetMinutes=${new Date().getTimezoneOffset()}${userId === undefined ? '' : `&userId=${userId}`}`,
    { staleTime: 5 * 60_000 },
  )
}

/** The Rewind of a year or a month, when it is wanted. Another reader's with `userId`. */
export function useFetchRewind() {
  const queryClient = useQueryClient()
  return useCallback(
    ({ year, month }: Pick<RewindDto, 'year' | 'month'>, userId?: number) => {
      const query = new URLSearchParams({ year: String(year), utcOffsetMinutes: String(new Date().getTimezoneOffset()) })
      if (month !== null) query.set('month', String(month))
      if (userId !== undefined) query.set('userId', String(userId))
      return queryClient.fetchQuery({
        queryKey: month === null && userId === undefined ? rewindKey(year) : [...rewindKey(year), month, userId ?? 'me'],
        queryFn: () => api<RewindDto>(`/stats/rewind?${query}`),
        staleTime: 5 * 60_000,
      })
    },
    [queryClient],
  )
}

const notNew = (queryClient: QueryClient, year: number, month: number | null) => {
  queryClient.setQueryData<RewindShelfItemDto[]>([...REWIND_SHELF_KEY, 'me'], (shelf) =>
    shelf?.map((item) => (item.year === year && item.month === month ? { ...item, new: false } : item)),
  )
}

/** Takes the "New" off a card once its Rewind was opened. */
export function useRewindPlayed() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ year, month }: Pick<RewindDto, 'year' | 'month'>) =>
      apiPut<void>(
        `/stats/rewind/played/${year}?utcOffsetMinutes=${new Date().getTimezoneOffset()}${month === null ? '' : `&month=${month}`}`,
      ),
    // A card that stays new is not worth a toast.
    meta: { silent: true },
    onMutate: ({ year, month }) => notNew(queryClient, year, month),
  })
}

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

/** The year Play Rewind means: the one that just ended while Home still offers it, unless nothing was read in it. */
export function yearToPlay(years: readonly number[] | undefined, today = new Date()): number {
  const year = today.getFullYear()
  return rewindSeason(today) && today.getMonth() === 0 && years?.includes(year - 1) !== false ? year - 1 : year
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
      if (watched || page) notNew(queryClient, year, null)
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
