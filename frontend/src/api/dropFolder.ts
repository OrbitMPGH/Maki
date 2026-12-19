import { apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type DropFolderPlacement = 'move' | 'copy'
export type DropFolderPendingReason = 'unmatched' | 'ambiguous' | 'failed' | 'nothingNew'

export interface DropFolderSettings {
  enabled: boolean; path: string | null; intervalMinutes: number; placement: DropFolderPlacement
}

export interface DropFolderPending {
  name: string; path: string; reason: DropFolderPendingReason; seriesTitles: string[]
  detail: string | null; seenAt: string; isFolder: boolean; folder: string | null
}

export interface DropFolderStatus {
  enabled: boolean; path: string | null; lastRunAt: string | null
  lastError: string | null; pending: DropFolderPending[]
}

export const useDropFolderSettings = () =>
  useApiQuery<DropFolderSettings>(['dropfolder', 'settings'], '/dropfolder/settings')

export const useSaveDropFolderSettings = () =>
  useApiMutation((body: DropFolderSettings) => apiPut<DropFolderSettings>('/dropfolder/settings', body), {
    setQuery: ['dropfolder', 'settings'],
    invalidate: [['dropfolder', 'status']],
  })

export const useDropFolderStatus = (enabled = true) =>
  useApiQuery<DropFolderStatus>(['dropfolder', 'status'], '/dropfolder', { enabled, refetchInterval: 60_000 })

export const useRunDropFolder = () =>
  useApiMutation(() => apiPost<DropFolderStatus>('/dropfolder/run'), {
    setQuery: ['dropfolder', 'status'],
    invalidate: [['queue-history']],
  })
