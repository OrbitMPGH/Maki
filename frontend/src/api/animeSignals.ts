import { apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import { affectedKeys } from './recommendationFeedback'

export type AnimeSignalRole = 'positive' | 'avoided' | 'neutral' | 'superseded' | 'unmatched'
export type AnimeSupersededBy = 'library' | 'feedback' | 'ignored'
export type AnimeSignalStatus = 'Watching' | 'Completed' | 'OnHold' | 'Dropped' | 'Planning'
export type AnimeSignalStrength = 'subtle' | 'balanced' | 'full'

export interface AnimeSignalStrengthInfo {
  value: AnimeSignalStrength; ratingShare: number; topSeedWeight: number
}

export interface AnimeSignalEntry {
  key: string; services: string[]; animeCount: number; title: string; score: number | null
  status: AnimeSignalStatus; mangaBakaId: number | null; mangaTitle: string | null
  mangaCoverUrl: string | null; role: AnimeSignalRole; supersededBy: AnimeSupersededBy | null
}

export interface AnimeSignalCounts {
  total: number; matched: number; positive: number; avoided: number
  neutral: number; superseded: number; unmatched: number
}

export interface AnimeSignalSyncProgress { looked: number; total: number }
export interface AnimeGenrePull { genre: string; anime: number; read: number; animeCount: number }

export interface AnimeSignalsData {
  enabled: boolean; instanceEnabled: boolean; lastSyncAtUtc: string | null; syncing: boolean
  progress: AnimeSignalSyncProgress | null; services: string[]; strength: AnimeSignalStrength
  strengths: AnimeSignalStrengthInfo[]; counts: AnimeSignalCounts
  entries: AnimeSignalEntry[]; pull?: AnimeGenrePull[]
}

const ANIME_SIGNAL_KEYS = [['anime-signals'], ...affectedKeys.map((k) => [k] as const)]

export const useAnimeSignals = () =>
  useApiQuery<AnimeSignalsData>(['anime-signals'], '/recommendations/anime-signals', {
    refetchInterval: (q) => (q.state.data?.syncing ? 2000 : false),
  })

type SettingsRes = { enabled: boolean; strength: AnimeSignalStrength }

export const useSetAnimeSignalsEnabled = () =>
  useApiMutation((enabled: boolean) => apiPut<SettingsRes>('/recommendations/anime-signals/settings', { enabled }), {
    invalidate: ANIME_SIGNAL_KEYS,
    meta: { silent: true },
  })

export const useSetAnimeSignalsStrength = () =>
  useApiMutation(
    (body: { enabled: boolean; strength: AnimeSignalStrength }) =>
      apiPut<SettingsRes>('/recommendations/anime-signals/settings', body),
    { invalidate: ANIME_SIGNAL_KEYS, meta: { silent: true } },
  )

export const useSyncAnimeSignals = () =>
  useApiMutation(() => apiPost('/recommendations/anime-signals/sync'), {
    invalidate: ANIME_SIGNAL_KEYS,
    meta: { silent: true },
  })
