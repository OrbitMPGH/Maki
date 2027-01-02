import { queryOptions, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { t } from '@lingui/core/macro'
import { apiDelete, apiPost, apiPut, invalidateKeys, useApiMutation, useApiQuery } from './apiHelpers'
import { api } from './client'

export type SeriesRequestKind = 'NewSeries' | 'Chapters'
export type SeriesRequestStatus = 'Pending' | 'Processing' | 'Approved' | 'Rejected'

/** One person who asked for something. */
export interface RequestPerson {
  id: number
  name: string
  note: string | null
  created: string
}

/**
 * `userId`, `requestedBy`, `note` and `created` are the first person's for an admin, and always your
 * own for anybody else.
 */
export interface SeriesRequest {
  id: number
  kind: SeriesRequestKind
  status: SeriesRequestStatus
  userId: number
  requestedBy: string
  metadataProviderId: string | null
  seriesId: number | null
  title: string
  coverUrl: string | null
  year: number | null
  /** Both null means "everything": the common case, and all a new-series request can mean. */
  chapterStart: number | null
  chapterEnd: number | null
  note: string | null
  created: string
  resolvedAt: string | null
  resolvedBy: string | null
  resolutionNote: string | null
  queuedCount: number | null
  /** Set when an admin adjusted the range. The flag for the two `original*` fields below. */
  editedAt: string | null
  editedBy: string | null
  /** What the requester originally asked for; null unless `editedAt` is set. */
  originalChapterStart: number | null
  originalChapterEnd: number | null
  /** When a request kept for later comes back, or came back. `resolvedBy` is who kept it, until it is back. Null for any other. */
  returnsAt: string | null
  /** This and the next four are the local catalogue's. Null without it, or when it lacks the series. */
  type: string | null
  /** Plain text, at most 400 characters. */
  synopsis: string | null
  /** As on a series: "Ongoing", "Completed" and so on. */
  publicationStatus: string | null
  chapterCount: number | null
  contentRating: string | null
  /** Chapters in the range on disk. Null, like the next three, without a series you can open. */
  have: number | null
  /** Chapters in the range on disk or still to come, queued ones included: all here once `have` reaches it. */
  wanted: number | null
  /** Of the missing ones, those in the download queue. */
  waiting: number | null
  /** The first chapter in the range that can be read. */
  firstChapterId: number | null
  /** Its number. Null for a one-shot, and like `newer` only on the list and on a request just made. */
  firstChapterNumber?: number | null
  /** Of the missing ones, those released after the answer. They are in `wanted`, and nobody asked for them. */
  newer?: number
  /** The series is in a folder you can't open. `seriesId` and `queuedCount` are null then. */
  hidden?: boolean
  /** Everybody who asked, first one first. Only yourself unless you are an admin. */
  people: RequestPerson[]
  /** How many people besides you are on it. */
  others: number
  /** You are one of its people. */
  mine: boolean
}

export interface CreateSeriesRequestBody {
  kind: SeriesRequestKind
  metadataProviderId?: string | null
  seriesId?: number | null
  chapterStart?: number | null
  chapterEnd?: number | null
  note?: string | null
}

export type RequestFilter = 'pending' | 'resolved' | 'all'

export const seriesRequestsQuery = (status: RequestFilter) =>
  queryOptions({
    queryKey: ['requests', status],
    queryFn: () => api<SeriesRequest[]>(`/requests?status=${status}`),
  })

/** Admins get every request; everyone else gets their own. The server decides which, not this. */
export function useSeriesRequests(status: RequestFilter = 'all', enabled = true) {
  return useQuery({ ...seriesRequestsQuery(status), enabled })
}

export const PENDING_REQUEST_COUNT_KEY = ['requests', 'pending-count']

/** Admin-only; used for the nav badge. Returns 0 rather than erroring for everyone else. */
export function usePendingRequestCount(enabled: boolean) {
  return useApiQuery<{ count: number }>(PENDING_REQUEST_COUNT_KEY, '/requests/pendingcount', {
    enabled,
    refetchInterval: 300_000,
  })
}

/** Files a request, or joins the one somebody else made for exactly the same. */
export const askForSeries = (body: CreateSeriesRequestBody) => apiPost<SeriesRequest>('/requests', body)

export function useCreateSeriesRequest() {
  return useApiMutation(askForSeries, { invalidates: ['requests'] })
}

/** Takes the caller off a request that is still open. Whoever else is on it keeps it. */
export const takeBackRequest = (id: number) => apiDelete<void>(`/requests/${id}`)

/**
 * Which of these catalogue series somebody else here has asked for, and when. Only what the caller's
 * rating allows, and never one they asked for themselves. Under the list's key, so whatever changes the
 * list refreshes this too.
 */
export function useAskedFor(providerIds: readonly string[], enabled = true) {
  const ids = providerIds.join()
  return useQuery({
    queryKey: ['requests', 'asked', ids],
    queryFn: () => api<{ providerId: string; asked: string }[]>(`/requests/asked?ids=${encodeURIComponent(ids)}`),
    select: askedByProvider,
    enabled: enabled && ids !== '',
    // Without an answer the form asks, and the server joins the two by itself.
    meta: { silent: true },
  })
}

const askedByProvider = (rows: { providerId: string; asked: string }[]): Record<string, string | undefined> =>
  Object.fromEntries(rows.map((row) => [row.providerId, row.asked]))

/** The lists of requests, without the count in the navigation and what others asked for. */
export const REQUEST_LISTS = {
  queryKey: ['requests'],
  predicate: ({ queryKey }: { queryKey: readonly unknown[] }) =>
    queryKey[1] === 'pending' || queryKey[1] === 'resolved' || queryKey[1] === 'all',
}

/**
 * Admin-only: narrow (or widen) what a pending request asks for. Both bounds go every time, since a
 * partial update could not express "drop the upper bound" without a tri-state.
 */
export function useEditSeriesRequest() {
  return useApiMutation(
    ({
      id,
      ...body
    }: {
      id: number
      chapterStart: number | null
      chapterEnd: number | null
    }) => apiPut<SeriesRequest>(`/requests/${id}`, body),
    { invalidates: ['requests'], meta: { silent: true } },
  )
}

export function useApproveSeriesRequest() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      id,
      ...body
    }: {
      id: number
      rootFolderId?: number | null
      monitorNewItems?: string
      note?: string | null
      /** The range on screen. The server refuses when another admin has changed it since. */
      seen: { chapterStart: number | null; chapterEnd: number | null }
    }) => apiPost<SeriesRequest>(`/requests/${id}/approve`, body),
    // The card says what went wrong, where it was pressed.
    meta: { silent: true },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['requests'] })
      // Approving adds a series and queues chapters, both of which other pages are showing.
      invalidateKeys(queryClient, ['series', 'queue', 'queue-summary', 'needs-you'])
    },
  })
}

export function useRejectSeriesRequest() {
  return useApiMutation(
    ({ id, note }: { id: number; note?: string | null }) =>
      apiPost<SeriesRequest>(`/requests/${id}/reject`, { note }),
    { invalidates: ['requests', 'needs-you'], meta: { silent: true } },
  )
}

export function useDeleteSeriesRequest() {
  return useApiMutation(takeBackRequest, { invalidates: ['requests', 'needs-you'] })
}

/**
 * "Ch. 12–40", "Ch. 12 onwards", "All chapters": one label for every combination of bounds.
 *
 * Called from a render path, so it relies on the calling page subscribing with `useLingui()`. This
 * `t` reads the active catalogue when it runs; it does not make the caller re-render on its own.
 */
export function chapterRangeLabel(start: number | null, end: number | null): string {
  if (start == null && end == null) return t`All chapters`
  if (start != null && end != null) return start === end ? t`Ch. ${start}` : t`Ch. ${start}–${end}`
  if (start != null) return t`Ch. ${start} onwards`
  return t`Up to ch. ${end!}`
}

/**
 * The same label mid-sentence: "asked for all chapters".
 *
 * Its own messages rather than `.toLowerCase()` on the one above, because case is not something you
 * can apply to a translation. German capitalizes every noun, so lowercasing "Alle Kapitel" spells it
 * wrong. Each language writes its own inline form.
 */
export function chapterRangeInline(start: number | null, end: number | null): string {
  if (start == null && end == null) return t`all chapters`
  if (start != null && end != null) return start === end ? t`ch. ${start}` : t`ch. ${start}–${end}`
  if (start != null) return t`ch. ${start} onwards`
  return t`up to ch. ${end!}`
}

/** Whether an admin's change of the range still stands. One can also be put back. */
export const isAdjusted = (r: SeriesRequest): boolean =>
  r.editedAt !== null && (r.originalChapterStart !== r.chapterStart || r.originalChapterEnd !== r.chapterEnd)

/* --- Deciding (admins) ----------------------------------------------------- */

/** What a no says for each ready-made reason, in the language of whoever asked first. */
export interface RequestReasons {
  onlyRaws: string
  noRoom: string
  notForUs: string
  haveIt: string
}

export function useRequestReasons(id: number, enabled: boolean) {
  return useApiQuery<RequestReasons>(['requests', 'reasons', id], `/requests/${id}/reasons`, {
    enabled,
    staleTime: 300_000,
  })
}

/** How many chapters a yes would queue, by request id. Only open requests whose series is in the library. */
export function useRequestsMissing() {
  return useApiQuery<Record<string, number>>(['requests', 'missing'], '/requests/missing')
}

/** Takes a request off the list for a month, or with `keep` false puts it back on it. */
export function useKeepSeriesRequest() {
  return useApiMutation(
    ({ id, keep }: { id: number; keep: boolean }) =>
      keep ? apiPost<SeriesRequest>(`/requests/${id}/later`) : apiDelete<SeriesRequest>(`/requests/${id}/later`),
    { invalidates: ['requests', 'needs-you'], meta: { silent: true } },
  )
}
