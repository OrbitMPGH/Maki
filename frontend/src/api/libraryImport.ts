import { useQuery, useQueryClient } from '@tanstack/react-query'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { apiDelete, apiPost } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export const IMPORT_SKIP_REASONS: Record<string, MessageDescriptor> = {
  unreadable: msg`could not be read, the archive is corrupt or truncated`,
  noMatchingChapter: msg`no chapter with this number in the series`,
  unrecognized: msg`no chapter or volume number in the name`,
  duplicate: msg`a second copy of another comic in the folder, which is used instead`,
  leftBehind: msg`stays in the folder, the series folder already has a file with this name`,
}

export type ImportCandidateKind = 'new' | 'inLibrary' | 'restore'

export interface ImportRequestItem {
  folderName: string; metadataProviderId: string; looseFiles?: string[] | null; localTitle?: string | null
}

export interface ImportPlanFile {
  name: string; source: string; entry: string | null
  kind: 'cbz' | 'zip' | 'repack' | 'looseImages' | 'pdf'
  action: 'register' | 'build' | 'rebuildInPlace' | 'useExisting'
  aside: string | null; size: number; number: string | null; volume: number | null
  volumeEnd: number | null; chapters: string[] | null; unlinked: string | null; loneFile: boolean
}

export interface ImportPlan {
  folderName: string; error: string | null; seriesTitle: string | null; existingSeriesId: number | null
  folderAction: 'keep' | 'rename' | 'merge'; targetFolderName: string | null; seriesFolderName: string | null
  linkDeferred: boolean; files: ImportPlanFile[] | null; skipped: { name: string; reason: string }[] | null
  writesCover: boolean; kind: ImportCandidateKind; gatheredFileCount?: number
}

/** Must not exceed LibraryImportController.MaxItemsPerRequest. */
export const IMPORT_BATCH_SIZE = 50

export function useImportPlan(rootFolderId: number, items: ImportRequestItem[]) {
  return useQuery({
    queryKey: ['libraryimport', 'plan', rootFolderId, items],
    queryFn: async () => {
      const plans: ImportPlan[] = []
      for (let i = 0; i < items.length; i += IMPORT_BATCH_SIZE) {
        plans.push(...(await apiPost<ImportPlan[]>('/libraryimport/plan', { rootFolderId, items: items.slice(i, i + IMPORT_BATCH_SIZE) })))
      }
      return plans
    },
    staleTime: 0,
    gcTime: 0,
  })
}

export interface IgnoredImportFolder { id: number; folderName: string; createdAt: string }

const ignoredKey = (rootFolderId: number | null) => ['libraryimport', 'ignored', rootFolderId] as const
const batchesKey = ['libraryimport', 'batches'] as const

export const useIgnoredImportFolders = (rootFolderId: number | null) =>
  useApiQuery<IgnoredImportFolder[]>(ignoredKey(rootFolderId), `/libraryimport/ignored?rootFolderId=${rootFolderId}`, {
    enabled: rootFolderId !== null,
  })

export const useIgnoreImportFolder = () =>
  useApiMutation((body: { rootFolderId: number; folderName: string }) => apiPost('/libraryimport/ignored', body), {
    invalidate: (_d, body) => [ignoredKey(body.rootFolderId)],
  })

export const useUnignoreImportFolder = (rootFolderId: number | null) =>
  useApiMutation((id: number) => apiDelete(`/libraryimport/ignored/${id}`), {
    invalidate: [ignoredKey(rootFolderId)],
  })

export interface ImportBatchFolder {
  id: number; originalFolderName: string; folderName: string; seriesId: number | null; seriesTitle: string
  createdSeries: boolean; folderAction: 'keep' | 'rename' | 'merge'; fileCount: number; builtCount: number
  undoneAt: string | null; linkPending: boolean; seriesGone: boolean; diskPending: boolean
}

export interface ImportBatch { batchId: string; rootFolderId: number; createdAt: string; folders: ImportBatchFolder[] }
export interface ImportUndoOutcome { id: number; folderName: string; undone: boolean; error: string | null; warnings: string[] | null }

export const useImportBatches = (rootFolderId: number | null) =>
  useApiQuery<ImportBatch[]>(
    [...batchesKey, rootFolderId],
    `/libraryimport/batches${rootFolderId === null ? '' : `?rootFolderId=${rootFolderId}`}`,
  )

export function useUndoImport() {
  const qc = useQueryClient()
  return useApiMutation(
    async (target: { batchId: string } | { folderId: number }) =>
      'batchId' in target
        ? apiPost<ImportUndoOutcome[]>(`/libraryimport/batches/${encodeURIComponent(target.batchId)}/undo`)
        : [await apiPost<ImportUndoOutcome>(`/libraryimport/batches/folders/${target.folderId}/undo`)],
    {
      onSettled: () =>
        Promise.all([batchesKey, ['series'], ['chapters'], ['series-files']].map((queryKey) => qc.invalidateQueries({ queryKey }))),
    },
  )
}
