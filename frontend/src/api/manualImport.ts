import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { apiPost, qs } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'
import type { ImportDecision, ImportDecisionResultDto, ImportPlanChapterDto, ImportPlanFileDto } from './types'

export interface ManualImportFolder { name: string; path: string }

export interface ManualImportFile {
  name: string; path: string; size: number
  chapter: string | null; volume: number | null; volumeEnd: number | null
}

export interface ManualImportListing {
  path: string; parent: string | null; folders: ManualImportFolder[]; files: ManualImportFile[]
}

export interface ManualImportPlanDto {
  parsingFingerprint: string; path: string; seriesId: number; seriesTitle: string; releaseName: string
  files: ImportPlanFileDto[]; error: string | null; hasConflicts: boolean
  newChapterCount: number; replacedFileCount: number; chapters: ImportPlanChapterDto[]
}

export const useManualImportBrowse = (path: string | null) =>
  useApiQuery<ManualImportListing>(
    ['manualimport', 'browse', path ?? ''],
    `/manualimport/browse${qs({ path })}`,
    { placeholderData: keepPreviousData },
  )

export const useManualImportPlan = (path: string | null, seriesId: number | null) =>
  useQuery({
    queryKey: ['manualimport', 'plan', path, seriesId],
    queryFn: () => apiPost<ManualImportPlanDto>('/manualimport/plan', { path, seriesId }),
    enabled: path !== null && seriesId !== null,
  })

export const useManualImport = () =>
  useApiMutation(
    (body: {
      path: string; seriesId: number; mode: Exclude<ImportDecision, 'Reject'>
      skipFiles?: string[]; move: boolean; parsingFingerprint?: string
    }) => apiPost<ImportDecisionResultDto>('/manualimport/import', body),
    {
      invalidate: (_d, { seriesId }) => [
        ['manualimport'], ['queue-history'], ['series'], ['chapters', seriesId],
        ['series-files', seriesId], ['reader-continue', seriesId], ['reader-ending', seriesId],
        ['home', 'recently-added'],
      ],
    },
  )
