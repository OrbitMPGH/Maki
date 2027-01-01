import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { apiDelete, apiPost } from './apiHelpers'
import { api, getInitialize } from './client'

/** The first chapter of a series that is not in the library, fetched from whichever source has it. */
export interface SeriesPreview {
  providerId: number
  status: 'searching' | 'fetching' | 'ready' | 'failed'
  error: string | null
  sourceName: string | null
  sourceDisplayName: string | null
  chapterLabel: string | null
  pageCount: number | null
  /** Changes when the server switches source, so page URLs built on it never serve stale art. */
  version: string | null
  /** One entry per page, true once that page can be requested. */
  ready: boolean[]
}

const key = (providerId: string) => ['series-preview', providerId]

export function useStartSeriesPreview() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (providerId: string) => apiPost<SeriesPreview>(`/preview/${encodeURIComponent(providerId)}`),
    // The preview button shows the failure as its caption.
    meta: { silent: true },
    onSuccess: (snapshot, providerId) => {
      queryClient.setQueryData(key(providerId), snapshot)
    },
  })
}

/** Polls while the server is still finding a source or pulling pages down. */
export function useSeriesPreview(providerId: string, enabled: boolean) {
  return useQuery({
    queryKey: key(providerId),
    queryFn: () => api<SeriesPreview>(`/preview/${encodeURIComponent(providerId)}`),
    enabled,
    retry: false,
    refetchInterval: (query) => {
      const status = query.state.data?.status
      return status === 'searching' || status === 'fetching' ? 1000 : false
    },
  })
}

/** Previews being read, and whether their job was let go meanwhile. */
const reading = new Map<string, boolean>()

/**
 * Keeps a preview's pages while it is read. Adding the title takes away the button that owns the job
 * (it is in the library now), and the reader still stands on its last page. Returns the release.
 */
export function holdSeriesPreview(providerId: string): () => void {
  reading.set(providerId, reading.get(providerId) ?? false)
  return () => {
    const letGo = reading.get(providerId)
    reading.delete(providerId)
    if (letGo) releaseSeriesPreview(providerId)
  }
}

/** Tells the server nobody is looking any more, so a fetch still running can stop. */
export function releaseSeriesPreview(providerId: string) {
  if (reading.has(providerId)) {
    reading.set(providerId, true)
    return
  }
  void apiDelete(`/preview/${encodeURIComponent(providerId)}`).catch(() => {})
}

export async function previewPageUrl(providerId: string, page: number, version: string): Promise<string> {
  const init = await getInitialize()
  return `${init.apiRoot}/preview/${encodeURIComponent(providerId)}/page/${page}?v=${encodeURIComponent(version)}`
}
