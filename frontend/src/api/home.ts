import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiPost, invalidateKeys, useApiMutation } from './apiHelpers'
import { api } from './client'
import { bumpReadingStatusVersion, HOME_POPULAR_KEY, type DiscoverRail, type HomeReadingResponse } from './hooks'
import type { ReadingStatus } from '../components/ui/status'
import type { SittingAnswer } from '../lib/sitting'

/** Home's popular titles: the same feed without what this reader's library holds, filled up again from further down. */
export function useHomePopular(enabled: boolean) {
  return useQuery({
    queryKey: HOME_POPULAR_KEY,
    queryFn: () => api<DiscoverRail[]>('/recommendations/discover?rail=popular&unowned=true'),
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
  })
}

/** A series as it stood before it was put on hold. */
export interface HeldSeries {
  seriesId: number
  status: ReadingStatus
  auto: boolean
}

/** Puts series of Home's reading list on hold in one request. What it answers is what `useUndoHoldHomeReading` takes. */
export function useHoldHomeReading() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesIds: number[]) => apiPost<{ held: HeldSeries[] }>('/home/reading/hold', { seriesIds }),
    onMutate: async (seriesIds) => {
      for (const id of seriesIds) bumpReadingStatusVersion(id)
      await queryClient.cancelQueries({ queryKey: ['home', 'reading'] })
      const before = queryClient.getQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] })
      queryClient.setQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] }, (data) =>
        data && { ...data, continueReading: data.continueReading.filter((i) => !seriesIds.includes(i.seriesId)) },
      )
      return { before }
    },
    onError: (_error, _seriesIds, held) => {
      for (const [key, data] of held?.before ?? []) queryClient.setQueryData(key, data)
    },
    onSettled: () => invalidateKeys(queryClient, ['series', ['home', 'reading'], 'reader-ending']),
    meta: { silent: true },
  })
}

/** Gives each its own status back, except those that got another one since. */
export function useUndoHoldHomeReading() {
  return useApiMutation((held: HeldSeries[]) => apiPost('/home/reading/hold/undo', { held }), {
    invalidates: ['series', ['home', 'reading'], 'reader-ending'],
    meta: { silent: true },
  })
}

/** Why a series is in "Catch up": chapters came since you were up to date, you stopped in one, or little is left. */
export type CatchUpGroup = 'new' | 'partway' | 'near'

export interface CatchUpChapter {
  chapterId: number
  label: string
  number: number | null
  /** The last number of a file whose chapters are read as one. */
  endNumber: number | null
  /** Where it was left, counted from 0. */
  page: number
  pageCount: number
  /** How long the rest of it takes at your pace. Null when that is unknown. */
  seconds: number | null
}

export interface CatchUpSeries {
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  group: CatchUpGroup
  chapters: CatchUpChapter[]
}

/** What "Catch up" can play, asked for when its panel opens. */
export function useCatchUp(enabled = true) {
  return useQuery({
    queryKey: ['home', 'catch-up'],
    queryFn: () => api<{ series: CatchUpSeries[] }>('/home/catch-up'),
    enabled,
    staleTime: 0,
    meta: { silent: true },
  })
}

/** Which chapters of a list made earlier are still to be read. */
export const askCatchUpLeft = (chapterIds: number[]) => apiPost<SittingAnswer>('/home/catch-up/left', { chapterIds })
