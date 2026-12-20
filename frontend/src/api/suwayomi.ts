import { useQueryClient } from '@tanstack/react-query'
import { apiPost, apiPut } from './client'
import { useApiMutation, mHook, postHook, putHook, qEn } from './queryHelpers'
import { invalidateConnectionTests } from './hooks'

export type SuwayomiAuthMode = 'none' | 'basic' | 'uilogin'
export interface SuwayomiConnection { url: string | null; authMode: SuwayomiAuthMode; username: string | null; passwordSet: boolean }
export interface SuwayomiConnectionInput { url: string | null; authMode: SuwayomiAuthMode; username: string | null; password: string | null }
export interface SuwayomiTestResult { success: boolean; version: string; buildType: string | null; sourceCount: number }
export interface SuwayomiRefreshResult { reachable: boolean; error: string | null; installed: number }
const connectionKey = ['settings', 'suwayomi'] as const
const SOURCE_KEYS = [['sources'], ['settings', 'sources']] as const
export const useSuwayomiConnection = qEn<SuwayomiConnection>(connectionKey, '/settings/suwayomi', {  })
export const useSaveSuwayomiConnection = putHook<SuwayomiConnection, SuwayomiConnectionInput>('/settings/suwayomi', {
    setQuery: connectionKey, invalidate: SOURCE_KEYS, onSuccess: (_s, _v, qc) => invalidateConnectionTests(qc),
  })

export function useTestSuwayomiConnection() {
  const qc = useQueryClient()
  return useApiMutation((value: SuwayomiConnectionInput) => apiPost<SuwayomiTestResult>('/settings/suwayomi/test', value), { onSettled: () => invalidateConnectionTests(qc) })
}
export const useRefreshSuwayomiSources = postHook<SuwayomiRefreshResult>('/settings/suwayomi/sources/refresh', { invalidate: SOURCE_KEYS })
export const useSetSuwayomiSourceLanguage = mHook(
    ({ id, chapterLanguage }: { id: string; chapterLanguage: string }) => apiPut(`/settings/suwayomi/sources/${encodeURIComponent(id)}`, { chapterLanguage }),
    { invalidate: SOURCE_KEYS },
  )
