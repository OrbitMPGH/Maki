import { useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiPost, apiPut, ApiError } from './client'
import { invalidateAll, useApiMutation, useApiQuery } from './queryHelpers'

export type RecycleReason = 'deleteFile' | 'removeChapter' | 'seriesDelete' | 'seriesArchive'

export interface RecycleBinEntry {
  id: number; seriesId: number; seriesTitle: string; seriesExists: boolean; fileName: string
  relativePath: string; size: number; reason: RecycleReason; deletedAt: string
  deletedBy: string | null; expiresAt: string; missing: boolean
  chapters: { number: number | null; volume: number | null; language: string }[]
}

export interface RecycleBin { retentionDays: number; totalBytes: number; entries: RecycleBinEntry[] }
export interface BulkResult { done: number; failed: number; unlinked: number }

const BIN_KEY = ['recycle-bin'] as const
const LIB_KEYS = [BIN_KEY, ['chapters'], ['series-files'], ['series']] as const

export const offersPermanentDelete = (error: unknown): boolean =>
  error instanceof ApiError && error.permanentDeleteAvailable

export const useRecycleBin = (enabled = true) => useApiQuery<RecycleBin>(BIN_KEY, '/recyclebin', { enabled })

export function useRecycleBinDays(enabled = true): number {
  const { data } = useApiQuery<{ days: number }>([...BIN_KEY, 'retention'], '/recyclebin/retention', {
    enabled,
    staleTime: 60_000,
  })
  return data?.days ?? 14
}

async function eachEntry(ids: number[], run: (id: number) => Promise<boolean>): Promise<BulkResult> {
  const result: BulkResult = { done: 0, failed: 0, unlinked: 0 }
  for (const id of ids) {
    try {
      if (!(await run(id))) result.unlinked++
      result.done++
    } catch {
      result.failed++
    }
  }
  return result
}

export const useRestoreFromRecycleBin = () =>
  useApiMutation((id: number) => apiPost<{ linked: boolean; chapters: number }>(`/recyclebin/${id}/restore`), {
    invalidate: LIB_KEYS,
  })

export function useRestoreManyFromRecycleBin() {
  const qc = useQueryClient()
  return useApiMutation(
    (ids: number[]) => eachEntry(ids, async (id) => (await apiPost<{ linked: boolean }>(`/recyclebin/${id}/restore`)).linked),
    { onSettled: () => invalidateAll(qc, LIB_KEYS) },
  )
}

export function useDeleteManyFromRecycleBin() {
  const qc = useQueryClient()
  return useApiMutation(
    (ids: number[]) =>
      eachEntry(ids, async (id) => {
        await apiDelete(`/recyclebin/${id}`)
        return true
      }),
    { onSettled: () => void qc.invalidateQueries({ queryKey: BIN_KEY }) },
  )
}

export const useDeleteFromRecycleBin = () =>
  useApiMutation((id: number) => apiDelete(`/recyclebin/${id}`), { invalidate: [BIN_KEY] })

export const useEmptyRecycleBin = () =>
  useApiMutation(() => apiDelete<{ deleted: number; failed: number }>('/recyclebin'), { invalidate: [BIN_KEY] })

export const useSetRecycleBinRetention = () =>
  useApiMutation((days: number) => apiPut('/recyclebin/retention', { days }), { invalidate: [BIN_KEY] })
