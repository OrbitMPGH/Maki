import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import type { ReaderPrefs } from '../pages/reader/prefs'
import { apiDelete, apiPost, apiPut, useApiMutation, useApiQuery } from './apiHelpers'

/** The MangaBaka type vocabulary a profile can claim. Mirrors `SeriesTypes.All` on the server. */
export const SERIES_TYPES = ['manga', 'manhwa', 'manhua', 'oel', 'other'] as const

/**
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
export const SERIES_TYPE_LABELS: Record<string, MessageDescriptor> = {
  manga: msg`Manga`,
  manhwa: msg`Manhwa`,
  manhua: msg`Manhua`,
  oel: msg`Western (OEL)`,
  other: msg`Other`,
}

export interface ReadingProfile {
  id: number
  name: string
  prefs: ReaderPrefs
  /** Series types this profile is picked for automatically. Empty means "only when I pin it". */
  seriesTypes: string[]
}

export type ReadingProfileInput = Pick<ReadingProfile, 'name' | 'prefs' | 'seriesTypes'>

export function useReadingProfiles() {
  return useApiQuery<ReadingProfile[]>(['reading-profiles'], '/readingprofiles', { staleTime: 60_000 })
}

/**
 * Every write invalidates the reader manifest as well as the list: a profile is what the reader is
 * currently rendering with, so retuning one from the settings page has to reach an open reader.
 */
function useProfileMutation<TArgs>(fn: (args: TArgs) => Promise<unknown>) {
  return useApiMutation(fn, { invalidates: ['reading-profiles', 'reader-manifest'] })
}

export function useCreateReadingProfile() {
  return useProfileMutation((input: ReadingProfileInput) =>
    apiPost<ReadingProfile>('/readingprofiles', input),
  )
}

export function useUpdateReadingProfile() {
  return useProfileMutation(({ id, ...input }: ReadingProfileInput & { id: number }) =>
    apiPut<ReadingProfile>(`/readingprofiles/${id}`, input),
  )
}

export function useDeleteReadingProfile() {
  return useProfileMutation((id: number) => apiDelete(`/readingprofiles/${id}`))
}
