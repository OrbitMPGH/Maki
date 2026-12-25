import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiPost, apiPut, invalidateKeys, useApiQuery } from './apiHelpers'
import { invalidateConnectionTests } from './hooks'

export type SuwayomiAuthMode = 'none' | 'basic' | 'uilogin'

/** The password never comes back; `passwordSet` says whether one is stored. */
export interface SuwayomiConnection {
  url: string | null
  authMode: SuwayomiAuthMode
  username: string | null
  passwordSet: boolean
}

/** On save, a null password leaves the stored one alone and an empty string clears it. */
export interface SuwayomiConnectionInput {
  url: string | null
  authMode: SuwayomiAuthMode
  username: string | null
  password: string | null
}

export interface SuwayomiTestResult {
  success: boolean
  version: string
  buildType: string | null
  sourceCount: number
}

export interface SuwayomiRefreshResult {
  reachable: boolean
  /** Why Suwayomi could not be asked, already localized. The stored list is left as it was. */
  error: string | null
  installed: number
}

const connectionKey = ['settings', 'suwayomi'] as const

export function useSuwayomiConnection(enabled = true) {
  return useApiQuery<SuwayomiConnection>(connectionKey, '/settings/suwayomi', { enabled })
}

/** Saving reloads the source list server-side, so every cached view of the sources goes stale. */
function invalidateSources(queryClient: ReturnType<typeof useQueryClient>) {
  invalidateKeys(queryClient, ['sources', ['settings', 'sources']])
}

export function useSaveSuwayomiConnection() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: SuwayomiConnectionInput) => apiPut<SuwayomiConnection>('/settings/suwayomi', value),
    onSuccess: (saved) => {
      queryClient.setQueryData(connectionKey, saved)
      invalidateSources(queryClient)
      invalidateConnectionTests(queryClient)
    },
  })
}

export function useTestSuwayomiConnection() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: SuwayomiConnectionInput) =>
      apiPost<SuwayomiTestResult>('/settings/suwayomi/test', value),
    onSettled: () => invalidateConnectionTests(queryClient),
  })
}

/** Reads Suwayomi's installed sources into Maki's list, where new ones arrive switched off. */
export function useRefreshSuwayomiSources() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiPost<SuwayomiRefreshResult>('/settings/suwayomi/sources/refresh'),
    onSuccess: () => invalidateSources(queryClient),
  })
}

/** The one language a mixed-language source's chapters are filed under. */
export function useSetSuwayomiSourceLanguage() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, chapterLanguage }: { id: string; chapterLanguage: string }) =>
      apiPut<void>(`/settings/suwayomi/sources/${encodeURIComponent(id)}`, { chapterLanguage }),
    onSuccess: () => invalidateSources(queryClient),
  })
}
