import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, apiDelete, apiPost } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { RecommendationItem } from './hooks'

export interface AnimeResume {
  animeTitle: string; services: string[]; score: number | null; basis: 'allSeasons' | 'seasonCount'
  coveredTo: number; resumeAt: number; coveredLabel: string | null; nextLabel: string | null
  nextFrom: number | null; nextTo: number | null; inLibrarySeriesId?: number | null
}

export interface SeriesAnimeResume extends AnimeResume {
  readTo: number | null; resumeChapterId: number | null; resumeChapterLabel: string | null
  resumeDownloaded: boolean; unmarkedCount: number
}

export interface HomeAnimeResumeItem {
  seriesId: number | null; mangaBakaId: number; seriesTitle: string; coverUrl: string | null
  animeTitle: string; score: number | null; coveredTo: number; coveredLabel: string | null
  resumeChapterId: number | null; resumeChapterLabel: string | null; catalogue: RecommendationItem | null
}

export interface ApplyAnimeResumeResult { updated: number; resumeChapterId: number | null; coveredTo: number }
export interface HomeAnimeResumePage { items: HomeAnimeResumeItem[]; total: number }

export const seriesAnimeResumeKey = (seriesId: number) => ['anime-resume', 'series', seriesId]
export const HOME_FROM_ANIME_KEY = ['home', 'from-anime']

export function useSeriesAnimeResume(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: seriesAnimeResumeKey(seriesId),
    queryFn: () => api<SeriesAnimeResume | undefined>(`/series/${seriesId}/anime-resume`).then((r) => r ?? null),
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
  })
}

export const useApplyAnimeResume = (seriesId: number) =>
  useApiMutation(
    (body: { markWatched: boolean; coveredTo?: number }) =>
      apiPost<ApplyAnimeResumeResult>(`/series/${seriesId}/anime-resume/apply`, body),
    {
      invalidate: [
        ['reader-progress', seriesId], ['reader-continue', seriesId], ['chapters', seriesId, 'summary'],
        ['series', seriesId], ['series'], ['home'], ['anime-resume'],
      ],
    },
  )

export const useApplyAnimeResumeAfterAdd = () =>
  useApiMutation(
    ({ seriesId, coveredTo }: { seriesId: number; coveredTo?: number }) =>
      apiPost<ApplyAnimeResumeResult>(`/series/${seriesId}/anime-resume/apply`, { markWatched: true, coveredTo }),
    { invalidate: [['home'], ['anime-resume']] },
  )

export const useDismissAnimeResume = (seriesId: number) =>
  useApiMutation(
    ({ undo = false }: { undo?: boolean } = {}) =>
      (undo ? apiDelete : apiPost)<void>(`/series/${seriesId}/anime-resume/dismiss`),
    { invalidate: [['anime-resume'], HOME_FROM_ANIME_KEY], meta: { silent: true } },
  )

export const useHomeFromAnime = (enabled = true) =>
  useApiQuery<HomeAnimeResumePage>(HOME_FROM_ANIME_KEY, '/home/from-anime', { enabled, staleTime: 60_000 })

export function useDismissFromAnimeRail() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ mangaBakaId, coveredTo, restore = false }: { mangaBakaId: number; coveredTo?: number | null; restore?: boolean }) =>
      restore
        ? apiDelete<void>(`/home/from-anime/${mangaBakaId}/dismiss`)
        : apiPost<void>(`/home/from-anime/${mangaBakaId}/dismiss`, { coveredTo: coveredTo ?? null }),
    {
      onMutate: async ({ mangaBakaId, restore }) => {
        if (restore) return
        await qc.cancelQueries({ queryKey: HOME_FROM_ANIME_KEY })
        qc.setQueriesData<HomeAnimeResumePage>({ queryKey: HOME_FROM_ANIME_KEY }, (data) =>
          data && {
            items: data.items.filter((i) => i.mangaBakaId !== mangaBakaId),
            total: Math.max(0, data.total - (data.items.some((i) => i.mangaBakaId === mangaBakaId) ? 1 : 0)),
          },
        )
      },
      onSettled: () => qc.invalidateQueries({ queryKey: HOME_FROM_ANIME_KEY }),
      meta: { silent: true },
    },
  )
}

export const useHomeFromAnimeAll = (enabled: boolean) =>
  useApiQuery<HomeAnimeResumePage>(['home', 'from-anime', 'all'], '/home/from-anime?limit=500', { enabled, staleTime: 60_000 })
