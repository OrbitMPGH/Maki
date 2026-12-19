import { queryOptions, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { useEffect, useRef, useState } from 'react'
import type { ReaderPrefs } from '../pages/reader/prefs'
import type { QualityTierName } from './upgrades'
import { t } from '@lingui/core/macro'
import { getConnectivity } from '../lib/connectivity'
import { avifParam, avifSupport, avifSupportNow, type AvifSupport } from '../lib/avifSupport'
import { jpegXlSupported, jpegXlSupportedNow } from '../lib/enhance/jpegXl'
import { randomUUID } from '../lib/uuid'
import { OFFLINE_HEADER } from '../pwa/contract'
import { queueOfflineWrite } from '../pwa/progressQueue'
import { api, ApiError, apiDelete, apiPost, apiPut, apiRootNow, apiWithOrigin, authHeaders, getInitialize, takePreload, trackedFetch } from './client'
import { optimistic } from './optimistic'
import { invalidateAll, useApiMutation, useApiQuery, useOptimisticMutation } from './queryHelpers'
import { whenIdle } from '../lib/routePreload'

export interface ReaderManifest {
  chapterId: number
  seriesId: number
  seriesTitle: string
  label: string
  number: number | null
  pageCount: number
  seriesChapterCount: number
  seriesReadCount: number
  seriesWantedCount: number
  finishesSeries?: boolean
  seriesFinished?: boolean
  readingPace?: ReadingPace | null
  resumePage: number
  resumeOffset?: number
  completed: boolean
  previousChapterId: number | null
  nextChapterId: number | null
  nextChapterLabel: string | null
  nextChapterNumber: number | null
  seriesCoverUrl: string | null
  prefs: ReaderPrefs
  prefsSource: PrefsSource
  profileId: number | null
  pinnedProfileId: number | null
  autoProfileId: number | null
  pageWidth?: number | null
  pageSizes?: ([number, number] | null)[] | null
  pageVersion: string
  credits?: Omit<ReaderCredits, 'pageVersion'> | null
  tier?: QualityTierName
  enhanceServer?: EnhanceServer
  noteCount?: number
  notedPages?: number[]
}

export interface ReadingPace { chapterSeconds: number; style: 'scrolling' | 'paged'; totalChapters: number }

export interface ReaderEnding {
  nextChapterId: number | null
  nextChapterLabel: string | null
  nextChapterNumber: number | null
  seriesChapterCount: number
  seriesReadCount: number
  seriesWantedCount: number
  completed: boolean
  finished: boolean
  rating: number | null
  provisionalRating: number | null
  rateHintDismissed: boolean
  leftOutToComplete: number | null
}

export interface EnhanceServer {
  enabled: boolean
  models: { id: string; ready: boolean }[]
  default?: string | null
}

export type PrefsSource = 'Global' | 'Profile' | 'Series'

export interface ResolvedReaderPrefs {
  prefs: ReaderPrefs
  source: PrefsSource
  profileId: number | null
  pinnedProfileId: number | null
  autoProfileId: number | null
}

export interface ChapterProgressDto {
  chapterId: number
  pageIndex: number
  pageCount: number
  completed: boolean
  external: boolean
  watched: boolean
  unreadAt: string | null
  updatedAt: string
}

export function pageUrlNow(chapterId: number, page: number, thumb = false, version?: string): string | null {
  const apiRoot = apiRootNow()
  const avif = thumb ? 'full' : avifSupportNow()
  return apiRoot === null || avif === null ? null : buildPageUrl(apiRoot, chapterId, page, thumb, version, avif)
}

export async function pageUrl(chapterId: number, page: number, thumb = false, version?: string): Promise<string> {
  const [init, avif] = await Promise.all([getInitialize(), thumb ? Promise.resolve<AvifSupport>('full') : avifSupport()])
  return buildPageUrl(init.apiRoot, chapterId, page, thumb, version, avif)
}

void avifSupport()

function buildPageUrl(apiRoot: string, chapterId: number, page: number, thumb: boolean, version: string | undefined, avif: AvifSupport): string {
  const params = [version ? `v=${encodeURIComponent(version)}` : null, avifParam(avif)].filter(Boolean)
  return `${apiRoot}/reader/chapter/${chapterId}/${thumb ? 'thumb' : 'page'}/${page}${params.length ? `?${params.join('&')}` : ''}`
}

/** Matches `UpscaleCache.Generation` on the server; raise both together. */
const ENHANCE_GENERATION = 'g8'

void jpegXlSupported()

const enhancedUrl = (apiRoot: string, chapterId: number, page: number, model: string, pageVersion: string, jpegXl: boolean) =>
  `${apiRoot}/reader/chapter/${chapterId}/page/${page}/enhanced?model=${encodeURIComponent(model)}&v=${encodeURIComponent(pageVersion)}&g=${ENHANCE_GENERATION}${jpegXl ? '&jxl=1' : ''}`

export async function serverEnhancedUrl(chapterId: number, page: number, model: string, pageVersion: string): Promise<string> {
  const [init, jpegXl] = await Promise.all([getInitialize(), jpegXlSupported()])
  return enhancedUrl(init.apiRoot, chapterId, page, model, pageVersion, jpegXl)
}

export function serverEnhancedUrlNow(chapterId: number, page: number, model: string, pageVersion: string): string | null {
  const apiRoot = apiRootNow()
  const jpegXl = jpegXlSupportedNow()
  return apiRoot === null || jpegXl === null ? null : enhancedUrl(apiRoot, chapterId, page, model, pageVersion, jpegXl)
}

export type ServerPageState = 'ready' | 'queued' | 'working' | 'failed' | 'skipped'

const ENHANCE_SESSION = randomUUID()
let enhanceCancels = 0

export function requestServerEnhance(
  chapterId: number,
  model: string,
  pages: number[],
  next: { chapterId: number; pages: number[] } | null = null,
  wholeChapter = false,
  notWanted: number[] = [],
  window = pages.length,
): Promise<{ pages: { page: number; state: ServerPageState }[] }> {
  const post = (jpegXl: boolean) =>
    apiPost<{ pages: { page: number; state: ServerPageState }[] }>(`/reader/chapter/${chapterId}/enhance`, {
      model,
      pages,
      ...(next && { nextChapterId: next.chapterId, nextPages: next.pages }),
      ...(wholeChapter && { wholeChapter, window }),
      ...(notWanted.length > 0 && { notWanted }),
      session: ENHANCE_SESSION,
      visible: document.visibilityState === 'visible',
      jpegXl,
    })
  const known = jpegXlSupportedNow()
  if (known !== null) return post(known)
  const cancelsBefore = enhanceCancels
  return jpegXlSupported().then((jpegXl) => (cancelsBefore === enhanceCancels ? post(jpegXl) : { pages: [] }))
}

export function cancelServerEnhance() {
  enhanceCancels++
  return apiDelete(`/reader/enhance?session=${encodeURIComponent(ENHANCE_SESSION)}`, undefined, { keepalive: true })
}

const offlineManifests = new Set<number>()
export const manifestServedOffline = (chapterId: number): boolean => offlineManifests.has(chapterId)

const recordOffline = (chapterId: number, offline: boolean) => {
  if (offline) offlineManifests.add(chapterId)
  else offlineManifests.delete(chapterId)
}

export function useReaderManifest(chapterId: number) {
  return useQuery({
    queryKey: ['reader-manifest', chapterId],
    queryFn: async () => {
      const preloaded = takePreload('reader')
      if (preloaded && preloaded.id === chapterId) {
        try {
          const res = await preloaded.promise
          if (res?.ok) {
            const data = (await res.json()) as ReaderManifest
            recordOffline(chapterId, res.headers.get(OFFLINE_HEADER) === '1')
            return data
          }
        } catch {
          // Fall through to normal fetch on error.
        }
      }
      const { data, servedOffline } = await apiWithOrigin<ReaderManifest>(`/reader/chapter/${chapterId}`)
      recordOffline(chapterId, servedOffline)
      return data
    },
    enabled: Number.isFinite(chapterId) && chapterId > 0,
    meta: { silent: true },
    staleTime: Infinity,
    refetchOnMount: 'always',
  })
}

export const useReaderEnding = (seriesId: number | undefined, chapterId: number, enabled = true) =>
  useApiQuery<ReaderEnding>(['reader-ending', seriesId, chapterId], `/reader/chapter/${chapterId}/ending`, {
    enabled: enabled && seriesId != null,
    staleTime: 0,
    retry: false,
    meta: { silent: true },
  })

export interface ReaderRecap { page: number | null; offset: number | null }
export const readerRecapQuery = (chapterId: number) =>
  queryOptions({
    queryKey: ['reader-recap', chapterId],
    queryFn: () => api<ReaderRecap>(`/reader/chapter/${chapterId}/recap`),
    staleTime: Infinity,
    retry: false,
    meta: { silent: true },
  })

export interface ReaderCredits {
  headPages: number
  headOffset: number
  tailPages: number
  tailOffset: number
  pageVersion: string
}

const readerCreditsUrl = (chapterId: number) => `/reader/chapter/${chapterId}/credits`

export const readerCreditsQuery = (chapterId: number, pageVersion: string | undefined) =>
  queryOptions({
    queryKey: ['reader-credits', chapterId, pageVersion],
    queryFn: () => api<ReaderCredits>(readerCreditsUrl(chapterId)),
    staleTime: Infinity,
    retry: false,
    meta: { silent: true },
  })

const warmed = new Set<number>()

export function warmReaderCredits(chapterId: number): void {
  if (warmed.has(chapterId)) return
  warmed.add(chapterId)
  whenIdle(() => {
    apiPost(`${readerCreditsUrl(chapterId)}/warm`).catch(() => warmed.delete(chapterId))
  })
}

export async function prefetchReaderCredits(qc: QueryClient, chapterId: number): Promise<void> {
  try {
    const found = await api<ReaderCredits>(readerCreditsUrl(chapterId))
    qc.setQueryData(readerCreditsQuery(chapterId, found.pageVersion).queryKey, found)
  } catch {
    // Chapter search runs when opened.
  }
}

export const READER_USED_KEY = ['reader-used']
export const useReaderUsed = () =>
  useApiQuery<{ used: boolean; kavita?: boolean }>(READER_USED_KEY, '/reader/used', { staleTime: 60_000 })

export function useReadTracking(): boolean {
  const { data: readerUsed } = useReaderUsed()
  return Boolean(readerUsed?.kavita) || Boolean(readerUsed?.used)
}

const validId = (id: number) => Number.isFinite(id) && id > 0

export const useSeriesReadProgress = (seriesId: number, enabled = true) =>
  useApiQuery<ChapterProgressDto[]>(['reader-progress', seriesId], `/reader/series/${seriesId}/progress`, {
    enabled: enabled && validId(seriesId),
  })

export const readerContinueKey = (seriesId: number) => ['reader-continue', seriesId]

export interface LastPageDto {
  chapterId: number
  chapterLabel: string
  page: number
  here: boolean
  first?: boolean
  clipTop?: number
  clipBottom?: number
}

export interface LastPagesDto {
  chapterId: number
  chapterLabel: string
  page: number
  pageCount: number
  finished: boolean
  contentRating: string | null
  pages: LastPageDto[]
  offset: number
  strip: boolean
}

export const lastPagesKey = (seriesId: number) => ['reader-progress', seriesId, 'last-pages']
export const useLastPages = (seriesId: number, enabled = true) =>
  useQuery({
    queryKey: lastPagesKey(seriesId),
    queryFn: async () => (await api<LastPagesDto | undefined>(`/reader/series/${seriesId}/last-pages`)) ?? null,
    enabled: enabled && validId(seriesId),
    staleTime: 60_000,
    meta: { silent: true },
  })

export interface ReadingMapCellDto {
  id: number
  label: string
  number: number | null
  volume: number | null
  read: boolean
  onDisk: boolean
}

export const useReadingMap = (seriesId: number, enabled = true) =>
  useApiQuery<{ chapters: ReadingMapCellDto[] }>(
    ['reader-progress', seriesId, 'reading-map'],
    `/reader/series/${seriesId}/reading-map`,
    { enabled: enabled && validId(seriesId), staleTime: 60_000, meta: { silent: true } },
  )

export const readerPageHref = (chapterId: number, page: number) => `/read/${chapterId}?page=${page + 1}`
export const useContinueReading = (seriesId: number, enabled = true) =>
  useQuery({
    queryKey: readerContinueKey(seriesId),
    queryFn: () => api<{ chapterId: number; page: number } | null>(`/reader/series/${seriesId}/continue`).catch(() => null),
    enabled: enabled && validId(seriesId),
    meta: { silent: true },
  })

function queuedOffline(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed: boolean | undefined,
  seconds: number | undefined,
  pageCount: number,
  pageOffset: number | undefined,
): Promise<boolean> {
  if (getConnectivity() !== 'offline') return Promise.resolve(false)
  return queueOfflineWrite(chapterId, seriesId, pageIndex, completed, seconds ?? 0, pageCount, pageOffset).catch(() => false)
}

export async function saveProgress(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed?: boolean,
  seconds?: number,
  pageCount = 0,
  pageOffset?: number,
): Promise<void> {
  if (await queuedOffline(chapterId, seriesId, pageIndex, completed, seconds, pageCount, pageOffset)) return
  await apiPut(`/reader/chapter/${chapterId}/progress`, {
    pageIndex, pageOffset, completed, seconds, opId: randomUUID(), seriesId,
  })
}

export async function flushProgress(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed?: boolean,
  seconds?: number,
  pageCount = 0,
  pageOffset?: number,
): Promise<void> {
  if (await queuedOffline(chapterId, seriesId, pageIndex, completed, seconds, pageCount, pageOffset)) return
  const init = await getInitialize()
  const res = await trackedFetch(`${init.apiRoot}/reader/chapter/${chapterId}/progress`, {
    method: 'PUT',
    keepalive: true,
    credentials: 'same-origin',
    headers: authHeaders(),
    body: JSON.stringify({ pageIndex, pageOffset, completed, seconds, final: true, opId: randomUUID(), seriesId }),
  })
  if (!res.ok) {
    const status = res.status
    throw new ApiError(status, t`The server returned an error (${status}).`)
  }
}

export interface ReaderSettings {
  defaults: ReaderPrefs
  pushToKavita: boolean
  kavitaUserId?: number | null
  pullFromKavita?: boolean
  kavitaLive?: KavitaLiveStatus
  enhanceDefault?: string | null
}

export type KavitaLiveStatus = 'Off' | 'Connecting' | 'Connected' | 'NotAdmin' | 'Unreachable'
export const readerSettingsQuery = queryOptions({
  queryKey: ['settings', 'reader'],
  queryFn: () => api<ReaderSettings>('/settings/reader'),
})

export const useReaderSettings = () => useQuery(readerSettingsQuery)

type SaveReaderSettingsVars = Pick<ReaderSettings, 'defaults' | 'pushToKavita'> & Partial<Pick<ReaderSettings, 'pullFromKavita'>>

export const useSaveReaderSettings = () =>
  useOptimisticMutation<ReaderSettings, SaveReaderSettingsVars, ReaderSettings>(
    (settings) => apiPut<ReaderSettings>('/settings/reader', settings),
    ['settings', 'reader'],
    (settings) => settings,
    { invalidate: [['settings', 'reader']] },
  )

export interface KavitaImportStatus {
  running: boolean
  finishedAt: string | null
  result: {
    seriesMatched: number
    chaptersMarked: number
    seriesUnmatched: number
    seriesFailed: number
    failedTitles: string[]
  } | null
  error: string | null
}

export function useKavitaReadImport() {
  const [polling, setPolling] = useState(false)
  const query = useApiQuery<KavitaImportStatus>(['reader-kavita-import'], '/reader/import/kavita', {
    refetchInterval: polling ? 1500 : false,
  })
  useEffect(() => { setPolling(query.data?.running ?? false) }, [query.data?.running])

  const qc = useQueryClient()
  const start = useApiMutation(() => apiPost('/reader/import/kavita'), {
    invalidate: [['reader-kavita-import']],
    onSuccess: () => setPolling(true),
  })

  const finishedAt = query.data ? (query.data.finishedAt ?? null) : undefined
  const seenFinishedAt = useRef<string | null | undefined>(undefined)
  useEffect(() => {
    if (finishedAt === undefined) return
    const previous = seenFinishedAt.current
    seenFinishedAt.current = finishedAt
    if (previous !== undefined && previous !== finishedAt) {
      invalidateAll(qc, [['series'], ['reader-progress'], ['reader-used']])
    }
  }, [finishedAt, qc])

  return { status: query.data, start }
}

export interface BookmarkDto {
  id: number
  chapterId: number
  pageIndex: number
  createdAt: string
}

export const useBookmarks = (chapterId: number) =>
  useApiQuery<BookmarkDto[]>(['reader-bookmarks', chapterId], `/reader/chapter/${chapterId}/bookmarks`, {
    enabled: validId(chapterId),
  })

export function useToggleBookmark(chapterId: number) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (page: number) => apiPut<{ bookmarked: boolean }>(`/reader/chapter/${chapterId}/bookmark/${page}`),
    ...optimistic<number>(qc, (page) => [
      {
        key: ['reader-bookmarks', chapterId],
        update: (old: BookmarkDto[]) =>
          old.some((b) => b.pageIndex === page)
            ? old.filter((b) => b.pageIndex !== page)
            : [...old, { id: -page - 1, chapterId, pageIndex: page, createdAt: new Date().toISOString() }],
      },
    ]),
  })
}

export type ChapterReadState = 'read' | 'watched' | 'unread'

const readChangeKeys = (seriesId: number) => [
  ['reader-progress', seriesId],
  ['reader-continue', seriesId],
  ['chapters', seriesId, 'summary'],
  ['series', seriesId],
  ['series'],
  ['home'],
  ['progress'],
] as const

export const useSetChaptersState = (seriesId: number) =>
  useApiMutation(
    ({ chapterIds, state }: { chapterIds: number[]; state: ChapterReadState }) =>
      apiPost<{ updated: number }>('/reader/chapters/state', { chapterIds, state }),
    { invalidate: [...readChangeKeys(seriesId), ['anime-resume', 'series', seriesId]] },
  )

interface ChapterReadFlight { token: symbol; baseRow: ChapterProgressDto | undefined; chain: Promise<unknown> }
const chapterReadInFlight = new Map<number, ChapterReadFlight>()
const seriesReadPendingCount = new Map<number, number>()

export function useSetChapterRead(seriesId: number) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterId, read }: { chapterId: number; read: boolean }) => {
      const flight = chapterReadInFlight.get(chapterId)
      const next = (flight?.chain ?? Promise.resolve())
        .catch(() => {})
        .then(() => apiPost(`/reader/chapter/${chapterId}/${read ? 'read' : 'unread'}`))
      if (flight) flight.chain = next
      return next
    },
    onMutate: async ({ chapterId, read }) => {
      const token = Symbol('read')
      seriesReadPendingCount.set(seriesId, (seriesReadPendingCount.get(seriesId) ?? 0) + 1)
      const key = ['reader-progress', seriesId] as const
      await qc.cancelQueries({ queryKey: key, exact: true })
      const current = qc.getQueryData<ChapterProgressDto[]>(key)
      const existingFlight = chapterReadInFlight.get(chapterId)
      const baseRow = existingFlight ? existingFlight.baseRow : current?.find((p) => p.chapterId === chapterId)
      chapterReadInFlight.set(chapterId, { token, baseRow, chain: existingFlight?.chain ?? Promise.resolve() })
      const nowIso = new Date().toISOString()
      if (current) {
        qc.setQueryData<ChapterProgressDto[]>(key, (old) => {
          if (!old) return old
          const idx = old.findIndex((p) => p.chapterId === chapterId)
          if (read) {
            const nextRow: ChapterProgressDto = idx >= 0
              ? { ...old[idx], completed: true, watched: false, unreadAt: null, updatedAt: nowIso }
              : { chapterId, pageIndex: 0, pageCount: 0, completed: true, external: false, watched: false, unreadAt: null, updatedAt: nowIso }
            return idx >= 0 ? old.map((p, i) => (i === idx ? nextRow : p)) : [...old, nextRow]
          }
          if (idx < 0) return old
          const nextRow: ChapterProgressDto = { ...old[idx], pageIndex: 0, completed: false, watched: false, unreadAt: nowIso, updatedAt: nowIso }
          return old.map((p, i) => (i === idx ? nextRow : p))
        })
      }
      return { token, chapterId, baseRow }
    },
    onError: (_err, _vars, ctx) => {
      if (!ctx || chapterReadInFlight.get(ctx.chapterId)?.token !== ctx.token) return
      qc.setQueryData<ChapterProgressDto[]>(['reader-progress', seriesId], (old) => {
        if (!old) return old
        if (ctx.baseRow) {
          return old.some((p) => p.chapterId === ctx.chapterId)
            ? old.map((p) => (p.chapterId === ctx.chapterId ? ctx.baseRow! : p))
            : [...old, ctx.baseRow]
        }
        return old.filter((p) => p.chapterId !== ctx.chapterId)
      })
    },
    onSettled: (_data, _err, vars, ctx) => {
      if (ctx && chapterReadInFlight.get(vars.chapterId)?.token === ctx.token) chapterReadInFlight.delete(vars.chapterId)
      const left = Math.max(0, (seriesReadPendingCount.get(seriesId) ?? 1) - 1)
      if (left > 0) {
        seriesReadPendingCount.set(seriesId, left)
        return
      }
      seriesReadPendingCount.delete(seriesId)
      invalidateAll(qc, readChangeKeys(seriesId))
    },
  })
}
