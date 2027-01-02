import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiPost, apiPut, invalidateKeys, useApiMutation, useApiQuery } from './apiHelpers'
import { ApiError } from './client'

export type RecycleReason = 'deleteFile' | 'removeChapter' | 'seriesDelete' | 'seriesArchive' | 'sourceRemoval'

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

/** How long the bin keeps a file, for the delete dialogs. 0 means the next cleanup takes it. */
export function useRecycleBinRetention() {
  return useApiQuery<{ days: number }>(['recycle-bin', 'retention'], '/recyclebin/retention', {
    staleTime: 60_000,
    meta: { silent: true },
  })
}

function useInvalidateLibrary() {
  const queryClient = useQueryClient()
  return () => {
    invalidateKeys(queryClient, ['recycle-bin', 'chapters', 'series-files', 'series'])
  }
}

interface RestoredFile {
  linked: boolean
  /** The file's record is back in its series: with its chapters, or unlinked in the Files tab. */
  inSeries: boolean
  chapters: number
}

export function useRestoreFromRecycleBin() {
  const invalidate = useInvalidateLibrary()
  return useMutation({
    mutationFn: (id: number) => apiPost<RestoredFile>(`/recyclebin/${id}/restore`),
    onSuccess: invalidate,
  })
}

export interface BulkResult {
  done: number
  failed: number
  /** Restored files no series has any more, which Health can import. */
  unlinked: number
  /** Restored files that are back in their series without a chapter, as their source had been removed. */
  unlinkedInSeries: number
}

/** One request per file, then one refresh: the server has no batch endpoint, and a refetch per file would redraw the list mid-run. */
async function eachEntry(ids: number[], run: (id: number) => Promise<Partial<RestoredFile>>): Promise<BulkResult> {
  const result: BulkResult = { done: 0, failed: 0, unlinked: 0, unlinkedInSeries: 0 }
  for (const id of ids) {
    try {
      const { linked, inSeries } = await run(id)
      if (linked === false) result[inSeries ? 'unlinkedInSeries' : 'unlinked']++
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
      eachEntry(ids, (id) => apiPost<RestoredFile>(`/recyclebin/${id}/restore`)),
    onSettled: invalidate,
  })
}

export function useDeleteManyFromRecycleBin() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (ids: number[]) =>
      eachEntry(ids, async (id) => {
        await apiDelete<void>(`/recyclebin/${id}`)
        return {}
      }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] }),
  })
}

export function useEmptyRecycleBin() {
  return useApiMutation(
    () => apiDelete<{ deleted: number; failed: number }>('/recyclebin'),
    { invalidates: ['recycle-bin'] },
  )
}

export function useSetRecycleBinRetention() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (days: number) => apiPut<void>('/recyclebin/retention', { days }),
    meta: { silent: true },
    onSuccess: (_, days) => {
      queryClient.setQueryData<RecycleBin>(['recycle-bin'], (old) => old && { ...old, retentionDays: days })
      invalidateKeys(queryClient, ['recycle-bin'])
    },
  })
}
