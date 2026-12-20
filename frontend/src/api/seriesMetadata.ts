import { apiPost, apiPut, apiUpload } from './client'
import { useApiQuery, mHook } from './queryHelpers'
import type { LocalizedTitle, MetadataField } from './types'

export interface MetadataState { lockedFields: MetadataField[]; refreshed: boolean; coverRestored: boolean }
export interface EditMetadataRequest {
  fields: Exclude<MetadataField, 'cover'>[]; title?: string; overview?: string | null; status?: string; totalChapters?: number | null;
  totalVolumes?: number | null; genres?: string[]; year?: number | null; authorStory?: string | null; authorArt?: string | null;
  publisher?: string | null; altTitles?: LocalizedTitle[]; sortTitle?: string; type?: string | null; contentRating?: string | null;
}
export interface MetadataChange {
  id: number; field: MetadataField; oldValue: string | null; newValue: string | null
  source: 'refresh' | 'user'; userName: string | null; changedAt: string
}
export type CoverPick =
  | { from: 'page'; chapterId: number; page: number }
  | { from: 'source'; mappingId: number }
  | { from: 'url'; url: string }
type CoverResult = { coverUrl: string | null; lockedFields: MetadataField[] }
const seriesKeys = (_d: unknown, { seriesId }: { seriesId: number }) => [['series', seriesId], ['series']] as const
export const useSeriesMetadataHistory = (seriesId: number, enabled: boolean) =>
  useApiQuery<MetadataChange[]>(['series', seriesId, 'metadata-history'], `/series/${seriesId}/metadata/history`, { enabled })
export const useEditSeriesMetadata = mHook(({ seriesId, ...request }: EditMetadataRequest & { seriesId: number }) => apiPut<MetadataState>(`/series/${seriesId}/metadata`, request), { invalidate: seriesKeys })
export const useResetSeriesMetadata = mHook(
    ({ seriesId, fields }: { seriesId: number; fields: MetadataField[] }) => apiPost<MetadataState>(`/series/${seriesId}/metadata/reset`, { fields }),
    { invalidate: seriesKeys },
  )
export const useLinkSeriesMetadata = mHook(
    ({ seriesId, providerId }: { seriesId: number; providerId: string }) => apiPost<MetadataState>(`/series/${seriesId}/metadata/link`, { providerId }),
    { invalidate: seriesKeys },
  )
export const useCoverChapterPages = (seriesId: number, chapterId: number | null) =>
  useApiQuery<{ pageCount: number }>(['series', seriesId, 'cover-pages', chapterId], `/mediacover/${seriesId}/cover/chapter/${chapterId}/pages`, { enabled: chapterId != null })
export const usePickSeriesCover = mHook(
    ({ seriesId, pick: { from, ...body } }: { seriesId: number; pick: CoverPick }) => apiPost<CoverResult>(`/mediacover/${seriesId}/cover/from-${from}`, body),
    { invalidate: seriesKeys },
  )
export const useUploadSeriesCover = mHook(
    ({ seriesId, file }: { seriesId: number; file: File }) => {
      const form = new FormData()
      form.append('file', file)
      return apiUpload<CoverResult>(`/mediacover/${seriesId}/cover`, form)
    },
    { invalidate: seriesKeys },
  )
