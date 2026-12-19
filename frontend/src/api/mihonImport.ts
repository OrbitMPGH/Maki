import { apiPost, apiUpload } from './client'
import type { MetadataSearchResult } from './types'

export interface MihonResolveItem {
  index: number; title: string; author: string | null; aniListId: number | null
  malId: number | null; kitsuId: number | null; mangaBakaId: string | null
}

export interface MihonParsedManga extends MihonResolveItem {
  categories: string[]; readNumbers: number[]; trackerLastRead: number | null
  chapterCount: number; readCount: number
}

export interface MihonParseResponse {
  manga: MihonParsedManga[]; skippedNonLibrary: number; categoryCount: number
}

export type MihonMatchStatus = 'matched' | 'needsReview' | 'notFound'
export type MihonMatchedBy = 'mangabaka' | 'anilist' | 'mal' | 'kitsu' | 'title'

export interface MihonResolveResult {
  index: number; status: MihonMatchStatus; matchedBy: MihonMatchedBy | null
  match: MetadataSearchResult | null; candidates: MetadataSearchResult[]
  library: 'none' | 'visible' | 'elsewhere'; seriesId: number | null
}

export interface MihonImportItem {
  providerId: string; categories: string[]; readNumbers: number[]; trackerLastRead: number | null
}

export interface MihonImportRequest {
  runId: string; rootFolderId: number | null; monitored: boolean; monitorNewItems: string | null
  applyTags: boolean; applyReadState: boolean; items: MihonImportItem[]
}

export interface MihonImportResult {
  providerId: string; outcome: 'created' | 'requested' | 'existing' | 'skipped' | 'failed'
  seriesId: number | null; reason: string | null
}

export function parseMihonBackup(file: File): Promise<MihonParseResponse> {
  const form = new FormData()
  form.append('file', file)
  return apiUpload<MihonParseResponse>('/mihonimport/parse', form)
}

export const resolveMihon = (items: MihonResolveItem[]) =>
  apiPost<{ results: MihonResolveResult[] }>('/mihonimport/resolve', { items }).then((r) => r.results)

export const importMihon = (body: MihonImportRequest) =>
  apiPost<{ results: MihonImportResult[] }>('/mihonimport/import', body).then((r) => r.results)
