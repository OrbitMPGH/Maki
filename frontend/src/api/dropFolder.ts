import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiPost, useApiQuery } from './apiHelpers'
import { useSaveSettingsRecord } from './settingsRecord'

export type DropFolderPlacement = 'move' | 'copy'

export interface DropFolderSettings {
  enabled: boolean
  path: string | null
  intervalMinutes: number
  placement: DropFolderPlacement
}

/** `unmatched`, `ambiguous`, `failed` or `nothingNew`. */
export type DropFolderPendingReason = 'unmatched' | 'ambiguous' | 'failed' | 'nothingNew'

export interface DropFolderPending {
  name: string
  path: string
  reason: DropFolderPendingReason
  seriesTitles: string[]
  detail: string | null
  seenAt: string
  isFolder: boolean
  folder: string | null
}

export interface DropFolderStatus {
  enabled: boolean
  path: string | null
  lastRunAt: string | null
  lastError: string | null
  pending: DropFolderPending[]
}

export function useDropFolderSettings() {
  return useApiQuery<DropFolderSettings>(['dropfolder', 'settings'], '/dropfolder/settings')
}

/** Takes only what changed. The card's heading says why a save failed. */
export function useSaveDropFolderSettings() {
  const queryClient = useQueryClient()
  return useSaveSettingsRecord<DropFolderSettings>(
    ['dropfolder', 'settings'],
    '/dropfolder/settings',
    () => void queryClient.invalidateQueries({ queryKey: ['dropfolder', 'status'] }),
    { meta: { silent: true } },
  )
}

/** Admin only; pass `enabled` false for anyone else, whom the endpoint answers with a 403. */
export function useDropFolderStatus(enabled = true) {
  return useApiQuery<DropFolderStatus>(['dropfolder', 'status'], '/dropfolder', {
    enabled,
    refetchInterval: 60_000,
  })
}

export function useRunDropFolder() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => apiPost<DropFolderStatus>('/dropfolder/run'),
    onSuccess: (data) => {
      queryClient.setQueryData(['dropfolder', 'status'], data)
      void queryClient.invalidateQueries({ queryKey: ['queue-history'] })
    },
  })
}
