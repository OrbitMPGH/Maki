import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { ReaderPrefs } from '../pages/reader/prefs'
import { apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export const SERIES_TYPES = ['manga', 'manhwa', 'manhua', 'oel', 'other'] as const

export const SERIES_TYPE_LABELS: Record<string, MessageDescriptor> = {
  manga: msg`Manga`,
  manhwa: msg`Manhwa`,
  manhua: msg`Manhua`,
  oel: msg`Western (OEL)`,
  other: msg`Other`,
}

export interface ReadingProfile { id: number; name: string; prefs: ReaderPrefs; seriesTypes: string[] }
export type ReadingProfileInput = Pick<ReadingProfile, 'name' | 'prefs' | 'seriesTypes'>

const PROFILE_KEYS = [['reading-profiles'], ['reader-manifest']] as const

export const useReadingProfiles = () =>
  useApiQuery<ReadingProfile[]>(['reading-profiles'], '/readingprofiles', { staleTime: 60_000 })

export const useCreateReadingProfile = () =>
  useApiMutation((input: ReadingProfileInput) => apiPost<ReadingProfile>('/readingprofiles', input), {
    invalidate: PROFILE_KEYS,
  })

export const useUpdateReadingProfile = () =>
  useApiMutation(({ id, ...input }: ReadingProfileInput & { id: number }) => apiPut<ReadingProfile>(`/readingprofiles/${id}`, input), {
    invalidate: PROFILE_KEYS,
  })

export const useDeleteReadingProfile = () =>
  useApiMutation((id: number) => apiDelete(`/readingprofiles/${id}`), { invalidate: PROFILE_KEYS })
