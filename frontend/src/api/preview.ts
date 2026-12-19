import { apiDelete, apiPost, getInitialize } from './client'
import { useApiMutation, useApiQuery } from './queryHelpers'

export interface SeriesPreview {
  providerId: number; status: 'searching' | 'fetching' | 'ready' | 'failed'
  error: string | null; sourceName: string | null; sourceDisplayName: string | null
  chapterLabel: string | null; pageCount: number | null; version: string | null; ready: boolean[]
}

const key = (providerId: string) => ['series-preview', providerId]

export const useStartSeriesPreview = () =>
  useApiMutation((providerId: string) => apiPost<SeriesPreview>(`/preview/${encodeURIComponent(providerId)}`), {
    meta: { silent: true },
    setQuery: (_snapshot, providerId) => key(providerId),
  })

export const useSeriesPreview = (providerId: string, enabled: boolean) =>
  useApiQuery<SeriesPreview>(key(providerId), `/preview/${encodeURIComponent(providerId)}`, {
    enabled,
    retry: false,
    refetchInterval: (q) => (q.state.data?.status === 'searching' || q.state.data?.status === 'fetching' ? 1000 : false),
  })

export function releaseSeriesPreview(providerId: string) {
  void apiDelete(`/preview/${encodeURIComponent(providerId)}`).catch(() => {})
}

export async function previewPageUrl(providerId: string, page: number, version: string): Promise<string> {
  const init = await getInitialize()
  return `${init.apiRoot}/preview/${encodeURIComponent(providerId)}/page/${page}?v=${encodeURIComponent(version)}`
}
