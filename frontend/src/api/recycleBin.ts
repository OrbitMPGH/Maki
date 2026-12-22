import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiPost, apiPut, invalidateKeys, useApiMutation, useApiQuery } from './apiHelpers'
import { ApiError } from './client'

export type RecycleReason = 'deleteFile' | 'removeChapter' | 'seriesDelete' | 'seriesArchive'

export interface RecycleBinEntry {
  id: number
  seriesId: number
  seriesTitle: string
  /** False once the series was removed, or moved to another root folder: a restore then leaves the file unlinked. */
  seriesExists: boolean
  fileName: string
  relativePath: string
  size: number
  reason: RecycleReason
  deletedAt: string
  deletedBy: string | null
  expiresAt: string
  /** The entry is there but its file is gone from the bin folder. */
  missing: boolean
  chapters: { number: number | null; volume: number | null; language: string }[]
}

export interface RecycleBin {
  retentionDays: number
  totalBytes: number
  entries: RecycleBinEntry[]
}

/** True when a delete failed only because the recycle bin could not take the files. */
export function offersPermanentDelete(error: unknown): boolean {
  return error instanceof ApiError && error.permanentDeleteAvailable
}

export function useRecycleBin(enabled = true) {
  return useApiQuery<RecycleBin>(['recycle-bin'], '/recyclebin', { enabled })
}

/** What the delete dialogs quote. Falls back to the server default until it has loaded. */
export function useRecycleBinDays(enabled = true): number {
  const { data } = useApiQuery<{ days: number }>(['recycle-bin', 'retention'], '/recyclebin/retention', {
    enabled,
    staleTime: 60_000,
  })
  return data?.days ?? 14
}

function useInvalidateLibrary() {
  const queryClient = useQueryClient()
  return () => {
    invalidateKeys(queryClient, ['recycle-bin', 'chapters', 'series-files', 'series'])
  }
}

export function useRestoreFromRecycleBin() {
  const invalidate = useInvalidateLibrary()
  return useMutation({
    mutationFn: (id: number) => apiPost<{ linked: boolean; chapters: number }>(`/recyclebin/${id}/restore`),
    onSuccess: invalidate,
  })
}

export interface BulkResult {
  done: number
  failed: number
  /** Restored files that came back without a chapter to link to. */
  unlinked: number
}

/** One request per file, then one refresh: the server has no batch endpoint, and a refetch per file would redraw the list mid-run. */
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

export function useRestoreManyFromRecycleBin() {
  const invalidate = useInvalidateLibrary()
  return useMutation({
    mutationFn: (ids: number[]) =>
      eachEntry(ids, async (id) => {
        const r = await apiPost<{ linked: boolean }>(`/recyclebin/${id}/restore`)
        return r.linked
      }),
    onSettled: invalidate,
  })
}

export function useDeleteManyFromRecycleBin() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (ids: number[]) =>
      eachEntry(ids, async (id) => {
        await apiDelete<void>(`/recyclebin/${id}`)
        return true
      }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] }),
  })
}

export function useDeleteFromRecycleBin() {
  return useApiMutation(
    (id: number) => apiDelete<void>(`/recyclebin/${id}`),
    { invalidates: ['recycle-bin'] },
  )
}

export function useEmptyRecycleBin() {
  return useApiMutation(
    () => apiDelete<{ deleted: number; failed: number }>('/recyclebin'),
    { invalidates: ['recycle-bin'] },
  )
}

export function useSetRecycleBinRetention() {
  return useApiMutation(
    (days: number) => apiPut<void>('/recyclebin/retention', { days }),
    { invalidates: ['recycle-bin'] },
  )
}
