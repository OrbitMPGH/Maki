import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from './client'
import type { RecommendationItem } from './hooks'

/**
 * What the anime-resume resolver worked out for one manga: which anime covers it, how far, and
 * where to pick the manga back up. Shared shape between the series page, the Discover modal and
 * the Home rail; the extra library-only fields live on {@link SeriesAnimeResume}.
 *
 * `inLibrarySeriesId` is set only on the catalogue shape `recommendations/detail/{id}` sends
 * (`GET api/v1/recommendations/detail/{id}`); the series endpoint below never sets it, since the
 * caller already knows which series it asked about.
 */
export interface AnimeResume {
  animeTitle: string
  services: string[]
  score: number | null
  basis: 'allSeasons' | 'seasonCount'
  coveredTo: number
  resumeAt: number
  coveredLabel: string | null
  nextLabel: string | null
  nextFrom: number | null
  nextTo: number | null
  inLibrarySeriesId?: number | null
}

/** The series-page shape: {@link AnimeResume} plus what the library already knows about progress. */
export interface SeriesAnimeResume extends AnimeResume {
  readTo: number | null
  resumeChapterId: number | null
  resumeChapterLabel: string | null
  resumeDownloaded: boolean
  unmarkedCount: number
}

/**
 * One poster on Home's "Continue from the anime" rail. `seriesId` is null for a manga that is not
 * in the library yet; `catalogue` is then its dump row, which is what the Discover modal opens.
 * `mangaBakaId` is set on both kinds and is what a dismissal is keyed on.
 */
export interface HomeAnimeResumeItem {
  seriesId: number | null
  mangaBakaId: number
  seriesTitle: string
  coverUrl: string | null
  animeTitle: string
  score: number | null
  coveredTo: number
  coveredLabel: string | null
  resumeChapterId: number | null
  resumeChapterLabel: string | null
  catalogue: RecommendationItem | null
}

export const seriesAnimeResumeKey = (seriesId: number) => ['anime-resume', 'series', seriesId]

/**
 * The series page's anime-resume callout data, or null when there is nothing to say: no matched
 * anime, opted out of anime signals, already read past the anime, or dismissed at this coverage.
 * A 204 from the server means the same thing and is normalized to null here.
 */
export function useSeriesAnimeResume(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: seriesAnimeResumeKey(seriesId),
    queryFn: () =>
      api<SeriesAnimeResume | undefined>(`/series/${seriesId}/anime-resume`).then((r) => r ?? null),
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
  })
}

export interface ApplyAnimeResumeResult {
  updated: number
  resumeChapterId: number | null
  coveredTo: number
}

/**
 * Marks chapters 1..coveredTo watched (or, with `markWatched: false`, only raises the reading
 * baseline so "Read ch. N+1" doesn't inflate stats on the way past). Invalidates the same queries
 * as {@link useSetChaptersState} plus `['anime-resume']`: read state, the series row and Home's
 * reading rails all depend on it, and the callout itself needs to disappear or re-render.
 */
export function useApplyAnimeResume(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: { markWatched: boolean; coveredTo?: number }) =>
      api<ApplyAnimeResumeResult>(`/series/${seriesId}/anime-resume/apply`, {
        method: 'POST',
        body: JSON.stringify(body),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['reader-progress', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['reader-continue', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId, 'summary'] })
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['home'] })
      void queryClient.invalidateQueries({ queryKey: ['anime-resume'] })
    },
  })
}

/**
 * {@link useApplyAnimeResume} for a series id only known at call time: the Discover modal's Add
 * ticks the anime off on the series it has just created. Nothing on the new series is cached yet,
 * so only Home and the callouts need refreshing.
 */
export function useApplyAnimeResumeAfterAdd() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, coveredTo }: { seriesId: number; coveredTo?: number }) =>
      api<ApplyAnimeResumeResult>(`/series/${seriesId}/anime-resume/apply`, {
        method: 'POST',
        body: JSON.stringify({ markWatched: true, coveredTo }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['home'] })
      void queryClient.invalidateQueries({ queryKey: ['anime-resume'] })
    },
  })
}

/**
 * Dismisses the callout ("Not this anime?"), or undoes that with the same route's DELETE. The
 * server keeps it dismissed until the covered range changes, same idea as `useHideHomeReading`.
 */
export function useDismissAnimeResume(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ undo = false }: { undo?: boolean } = {}) =>
      api<void>(`/series/${seriesId}/anime-resume/dismiss`, { method: undo ? 'DELETE' : 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['anime-resume'] })
      void queryClient.invalidateQueries({ queryKey: ['home', 'from-anime'] })
    },
    meta: { silent: true },
  })
}

/**
 * Home's "Continue from the anime" rail: series whose anime is done but the manga isn't caught up,
 * library first, then manga the reader could add.
 */
export interface HomeAnimeResumePage {
  /** Capped by the server; `total` is the real count. */
  items: HomeAnimeResumeItem[]
  total: number
}

export const HOME_FROM_ANIME_KEY = ['home', 'from-anime']

export function useHomeFromAnime(enabled = true) {
  return useQuery({
    queryKey: HOME_FROM_ANIME_KEY,
    queryFn: () => api<HomeAnimeResumePage>('/home/from-anime'),
    enabled,
    staleTime: 60_000,
  })
}

/**
 * Takes a card off the rail, or puts it back with `restore`. `coveredTo` keeps it off only until a
 * newly watched season moves the frontier past it; null keeps it off for good. Optimistic, so the
 * card leaves the rail and the "Show more" grid at once.
 */
export function useDismissFromAnimeRail() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ mangaBakaId, coveredTo, restore = false }: { mangaBakaId: number; coveredTo?: number | null; restore?: boolean }) =>
      api<void>(`/home/from-anime/${mangaBakaId}/dismiss`, restore
        ? { method: 'DELETE' }
        : { method: 'POST', body: JSON.stringify({ coveredTo: coveredTo ?? null }) }),
    onMutate: async ({ mangaBakaId, restore }) => {
      if (restore) return
      await queryClient.cancelQueries({ queryKey: ['home', 'from-anime'] })
      queryClient.setQueriesData<HomeAnimeResumePage>({ queryKey: ['home', 'from-anime'] }, (data) =>
        data && {
          items: data.items.filter((i) => i.mangaBakaId !== mangaBakaId),
          total: Math.max(0, data.total - (data.items.some((i) => i.mangaBakaId === mangaBakaId) ? 1 : 0)),
        },
      )
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['home', 'from-anime'] }),
    meta: { silent: true },
  })
}

/** The whole list behind the rail's "Show more", up to the server's own ceiling of 500. */
export function useHomeFromAnimeAll(enabled: boolean) {
  return useQuery({
    queryKey: ['home', 'from-anime', 'all'],
    queryFn: () => api<HomeAnimeResumePage>('/home/from-anime?limit=500'),
    enabled,
    staleTime: 60_000,
  })
}
