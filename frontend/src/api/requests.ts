import { queryOptions, useQuery } from '@tanstack/react-query'
import { t } from '@lingui/core/macro'
import { api, apiDelete, apiPost, apiPut } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export type SeriesRequestKind = 'NewSeries' | 'Chapters'
export type SeriesRequestStatus = 'Pending' | 'Processing' | 'Approved' | 'Rejected'
export type RequestFilter = 'pending' | 'resolved' | 'all'

export interface SeriesRequest {
  id: number; kind: SeriesRequestKind; status: SeriesRequestStatus; userId: number; requestedBy: string
  metadataProviderId: string | null; seriesId: number | null; title: string; coverUrl: string | null
  year: number | null; chapterStart: number | null; chapterEnd: number | null; note: string | null
  created: string; resolvedAt: string | null; resolvedBy: string | null; resolutionNote: string | null
  queuedCount: number | null; editedAt: string | null; editedBy: string | null
  originalChapterStart: number | null; originalChapterEnd: number | null
}

export interface CreateSeriesRequestBody {
  kind: SeriesRequestKind; metadataProviderId?: string | null; seriesId?: number | null
  chapterStart?: number | null; chapterEnd?: number | null; note?: string | null
}

export const PENDING_REQUEST_COUNT_KEY = ['requests', 'pending-count']
const REQUESTS_KEY = [['requests']] as const

export const seriesRequestsQuery = (status: RequestFilter) =>
  queryOptions({ queryKey: ['requests', status], queryFn: () => api<SeriesRequest[]>(`/requests?status=${status}`) })

export const useSeriesRequests = (status: RequestFilter = 'all', enabled = true) =>
  useQuery({ ...seriesRequestsQuery(status), enabled })

export const usePendingRequestCount = (enabled: boolean) =>
  useApiQuery<{ count: number }>(PENDING_REQUEST_COUNT_KEY, '/requests/pendingcount', { enabled, refetchInterval: 300_000 })

export const useCreateSeriesRequest = () =>
  useApiMutation((body: CreateSeriesRequestBody) => apiPost<SeriesRequest>('/requests', body), { invalidate: REQUESTS_KEY })

export const useEditSeriesRequest = () =>
  useApiMutation(
    ({ id, ...body }: { id: number; chapterStart: number | null; chapterEnd: number | null }) =>
      apiPut<SeriesRequest>(`/requests/${id}`, body),
    { invalidate: REQUESTS_KEY },
  )

export const useApproveSeriesRequest = () =>
  useApiMutation(
    ({ id, ...body }: { id: number; rootFolderId?: number | null; monitorNewItems?: string; note?: string | null }) =>
      apiPost<SeriesRequest>(`/requests/${id}/approve`, body),
    { invalidate: [['requests'], ['series'], ['queue'], ['queue-summary']] },
  )

export const useRejectSeriesRequest = () =>
  useApiMutation(
    ({ id, note }: { id: number; note?: string | null }) => apiPost<SeriesRequest>(`/requests/${id}/reject`, { note }),
    { invalidate: REQUESTS_KEY },
  )

export const useDeleteSeriesRequest = () =>
  useApiMutation((id: number) => apiDelete(`/requests/${id}`), { invalidate: REQUESTS_KEY })

export function chapterRangeLabel(start: number | null, end: number | null): string {
  if (start == null && end == null) return t`All chapters`
  if (start != null && end != null) return start === end ? t`Ch. ${start}` : t`Ch. ${start}–${end}`
  if (start != null) return t`Ch. ${start} onwards`
  return t`Up to ch. ${end!}`
}

export function chapterRangeInline(start: number | null, end: number | null): string {
  if (start == null && end == null) return t`all chapters`
  if (start != null && end != null) return start === end ? t`ch. ${start}` : t`ch. ${start}–${end}`
  if (start != null) return t`ch. ${start} onwards`
  return t`up to ch. ${end!}`
}
