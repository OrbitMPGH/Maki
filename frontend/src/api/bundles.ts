import type { InfiniteData, QueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, currentSession, getInitialize, servedOffline, takePreload } from './client'
import { ME_QUERY_KEY, type Me } from './auth'
import { noteSignedInUser } from '../lib/pageState'
import { setConnectivity } from '../lib/connectivity'
import { SERIES_LOOKUP_KEY, type SeriesLookupRow } from './seriesLookup'
import {
  DUMP_PROGRESS_KEY,
  HOME_RAIL_LIMIT,
  type DiscoverRail,
  type MangaBakaDetail,
  type MetadataSettings,
  type RecommendationsResult,
  type UiSettings,
} from './hooks'
import type { CustomRail } from './customRails'
import { followingFeedRequest, type FollowedCreators } from './following'
import type { ShortlistIdsResponse } from './shortlist'
import type { SeriesDto } from './types'
import { heroCoverUrl } from '../lib/coverSrcSet'
import { skipSpeculativeFetch } from '../lib/routePreload'
import { isDiscoverAvailable, rememberStartPageTarget, resolveStartPageTarget } from '../lib/startPage'

export interface NextChapterInfo {
  id: number
  number: number | null
  numberRaw: string | null
  volume: number | null
  title: string | null
  isOneShot: boolean
  fileVolume: string | null
}

export interface SeriesChapterSummary {
  missingWanted: number
  totalMissingWanted: number
  wantedCount: number
  offNumberingCount: number
  lastChapterNumber: number | null
  highestReadChapter: number | null
  fileMissingCount: number
  delistedWithFileIds: number[]
  nextChapter: NextChapterInfo | null
}

interface BootstrapPayload {
  me?: Me | null
  ui?: unknown
  metadata?: unknown
  setup?: unknown
  shortcuts?: unknown
  announcements?: unknown
  dumpProgress?: unknown
  unreadCount?: unknown
  queueSummary?: unknown
  systemStatus?: unknown
  updateStatus?: unknown
  progressSummary?: unknown
  readerUsed?: unknown
  rootFolders?: unknown
  seriesLookup?: SeriesLookupRow[]
  customRails?: CustomRail[]
  health?: unknown
  pendingRequests?: unknown
}

interface HomeBundlePayload {
  reading?: unknown
  recentlyAdded?: unknown
  fromAnime?: unknown
  popular?: DiscoverRail[] | null
  recommended?: RecommendationsResult | null
  heatmap?: unknown
  following?: FollowedCreators | null
  followingFeed?: unknown
  shortlistIds?: ShortlistIdsResponse | null
}

interface LibraryBundlePayload {
  series?: SeriesDto[] | null
  filters?: unknown
  tags?: unknown
  ratings?: unknown
  sources?: unknown
  upgradeProfiles?: unknown
}

interface DiscoverBrowsePayload {
  recentIncluded?: boolean
  recent?: DiscoverRail | null
  sideInterests?: DiscoverRail[] | null
  cohortIncluded?: boolean
  cohort?: DiscoverRail | null
  rails?: DiscoverRail[] | null
  genres?: DiscoverRail[] | null
  following?: FollowedCreators | null
  followingFeed?: unknown
  shortlistIds?: ShortlistIdsResponse | null
  leadProviderId?: string | null
  leadDetail?: MangaBakaDetail | null
}

interface SeriesPagePayload {
  series?: SeriesDto | null
  continueAt?: { chapterId: number; page: number } | null
  readingStats?: unknown
  filesSummary?: unknown
  queue?: unknown
  queuePause?: unknown
  sources?: unknown
  upgradeProfiles?: unknown
  ratings?: unknown
  tags?: unknown
  scrobble?: unknown
  outlook?: unknown
  scanStatus?: unknown
  shortlistIds?: ShortlistIdsResponse | null
  sourceMappings?: unknown
  nearMisses?: unknown
  sourceQuality?: unknown
  sourcePriority?: unknown
  conversionHistory?: unknown
  animeResume?: unknown
  providerDetail?: MangaBakaDetail | null
  related?: unknown
  similar?: unknown
  chapterSummary?: SeriesChapterSummary | null
}

const preloadedImages = new Set<string>()

function preloadHeroImage(url: string | null | undefined) {
  if (!url || typeof document === 'undefined' || skipSpeculativeFetch() || preloadedImages.has(url)) return
  preloadedImages.add(url)
  if (preloadedImages.size > 40) {
    const oldest = preloadedImages.values().next().value
    if (oldest) preloadedImages.delete(oldest)
  }
  const link = document.createElement('link')
  link.rel = 'preload'
  link.as = 'image'
  link.href = url
  link.setAttribute('fetchpriority', 'high')
  const cleanup = () => link.remove()
  link.addEventListener('load', cleanup, { once: true })
  link.addEventListener('error', cleanup, { once: true })
  document.head.appendChild(link)
}

function findDiscoverLeadCover(data: DiscoverBrowsePayload): string | null {
  if (data.leadProviderId) {
    const pools = [
      data.recent?.items,
      ...(data.sideInterests ?? []).map((r) => r.items),
      data.cohort?.items,
      ...(data.rails ?? []).map((r) => r.items),
      ...(data.genres ?? []).map((r) => r.items),
    ]
    for (const items of pools) {
      const hit = items?.find((it) => it.providerId === data.leadProviderId)
      if (hit) return heroCoverUrl(hit)
    }
  }
  return data.leadDetail ? heroCoverUrl(data.leadDetail) : null
}

async function readJsonOk<T>(res: Response | null): Promise<T | null> {
  if (!res || !res.ok) return null
  if (servedOffline(res)) setConnectivity('offline')
  const text = await res.text()
  if (!text) return null
  try {
    return JSON.parse(text) as T
  } catch {
    return null
  }
}

const tracked = new WeakSet<QueryClient>()
const invalidatedAt = new WeakMap<object, number>()

/** Records when each query was last invalidated, so a bundle that started earlier never overwrites it. */
function trackInvalidations(qc: QueryClient) {
  if (tracked.has(qc)) return
  tracked.add(qc)
  qc.getQueryCache().subscribe((event) => {
    if (event.type === 'updated' && event.action.type === 'invalidate') {
      invalidatedAt.set(event.query, Date.now())
    }
  })
}

function seedDirect(
  qc: QueryClient,
  queryKey: readonly unknown[],
  value: unknown,
  updatedAt: number,
  startedAt: number,
) {
  const query = qc.getQueryCache().find({ queryKey, exact: true })
  if (query) {
    if (query.state.dataUpdatedAt > startedAt) return
    if ((invalidatedAt.get(query) ?? 0) >= startedAt) return
  }
  qc.setQueryData(queryKey, value, { updatedAt })
}

function seedIfPresent(
  qc: QueryClient,
  queryKey: readonly unknown[],
  value: unknown,
  updatedAt: number,
  startedAt: number,
) {
  if (value !== undefined && value !== null) {
    seedDirect(qc, queryKey, value, updatedAt, startedAt)
  }
}

function applyBootstrap(qc: QueryClient, data: BootstrapPayload, startedAt: number): boolean {
  if (!data.me) return false
  const now = Date.now()
  noteSignedInUser(data.me.id)
  seedDirect(qc, ME_QUERY_KEY, data.me, now, startedAt)
  seedIfPresent(qc, ['settings', 'ui'], data.ui, now, startedAt)
  seedIfPresent(qc, ['settings', 'metadata'], data.metadata, now, startedAt)
  seedIfPresent(qc, ['settings', 'setup'], data.setup, now, startedAt)
  seedIfPresent(qc, ['settings', 'shortcuts'], data.shortcuts, now, startedAt)
  seedIfPresent(qc, ['settings', 'announcements'], data.announcements, now, startedAt)
  seedIfPresent(qc, ['inbox', 'unread'], data.unreadCount, now, startedAt)
  seedIfPresent(qc, ['queue-summary'], data.queueSummary, now, startedAt)
  seedIfPresent(qc, ['system-status'], data.systemStatus, now, startedAt)
  seedIfPresent(qc, ['system', 'update'], data.updateStatus, now, startedAt)
  seedIfPresent(qc, ['progress', 'summary', 'me'], data.progressSummary, now, startedAt)
  seedIfPresent(qc, ['reader-used'], data.readerUsed, now, startedAt)
  seedIfPresent(qc, ['rootfolders'], data.rootFolders, now, startedAt)
  seedIfPresent(qc, SERIES_LOOKUP_KEY, data.seriesLookup, now, startedAt)
  if (data.customRails !== undefined && data.customRails !== null) {
    seedDirect(qc, ['custom-rails', 'all'], data.customRails, now, startedAt)
  }
  if (data.me.isAdmin) {
    seedIfPresent(qc, DUMP_PROGRESS_KEY, data.dumpProgress, now, startedAt)
    seedIfPresent(qc, ['health'], data.health, now, startedAt)
    if (!data.me.singleUser) {
      seedIfPresent(qc, ['requests', 'pending-count'], data.pendingRequests, now, startedAt)
    }
  }
  const ui = data.ui as UiSettings | undefined
  const meta = data.metadata as MetadataSettings | undefined
  if (ui && (ui.startPage !== 'discover' || meta !== undefined)) {
    rememberStartPageTarget(resolveStartPageTarget(ui, isDiscoverAvailable(meta)))
  }
  return true
}

function applyHomeBundle(qc: QueryClient, data: HomeBundlePayload, startedAt: number): void {
  const now = Date.now()
  seedIfPresent(qc, ['home', 'reading', HOME_RAIL_LIMIT], data.reading, now, startedAt)
  seedIfPresent(qc, ['home', 'recently-added', HOME_RAIL_LIMIT], data.recentlyAdded, now, startedAt)
  seedIfPresent(qc, ['home', 'from-anime'], data.fromAnime, now, startedAt)
  seedIfPresent(qc, ['discover-rails', 0, 'popular'], data.popular, now, startedAt)
  if (data.recommended) {
    const infinite: InfiniteData<RecommendationsResult, { page: number; poolVersion: string | undefined; cursor: number | undefined }> = {
      pages: [data.recommended],
      pageParams: [{ page: 0, poolVersion: undefined, cursor: undefined }],
    }
    seedDirect(qc, ['recommendations', {}], infinite, now, startedAt)
  }
  seedIfPresent(qc, ['progress', 'heatmap', 'me', 42], data.heatmap, now, startedAt)
  seedIfPresent(qc, ['discover-following'], data.following, now, startedAt)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 20)
    if (req) seedDirect(qc, ['discover-feed', req], data.followingFeed, now, startedAt)
  }
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now, startedAt)
  qc.setQueryData(['home-bundle'], true, { updatedAt: now })
  const leadCover = (data.reading as { continueReading?: Array<{ coverUrl?: string | null }> } | undefined)
    ?.continueReading?.[0]?.coverUrl
  preloadHeroImage(leadCover)
}

function applyLibraryBundle(qc: QueryClient, data: LibraryBundlePayload, startedAt: number): void {
  const now = Date.now()
  seedIfPresent(qc, ['series'], data.series, now, startedAt)
  seedIfPresent(qc, ['library-filters'], data.filters, now, startedAt)
  seedIfPresent(qc, ['tags'], data.tags, now, startedAt)
  seedIfPresent(qc, ['settings', 'ratings'], data.ratings, now, startedAt)
  seedIfPresent(qc, ['sources'], data.sources, now, startedAt)
  seedIfPresent(qc, ['upgrade-profiles'], data.upgradeProfiles, now, startedAt)
  qc.setQueryData(['library-bundle'], true, { updatedAt: now })
}

function applyDiscoverBrowse(qc: QueryClient, data: DiscoverBrowsePayload, refreshNonce: number, startedAt: number): void {
  const now = Date.now()
  if (data.recentIncluded && data.recent !== undefined) {
    seedDirect(qc, ['discover-recent-activity', refreshNonce], data.recent, now, startedAt)
  }
  if (data.sideInterests !== undefined && data.sideInterests !== null) {
    seedDirect(qc, ['discover-side-interests', refreshNonce], data.sideInterests, now, startedAt)
  }
  if (data.cohortIncluded && data.cohort !== undefined) {
    seedDirect(qc, ['discover-cohort', {}], data.cohort, now, startedAt)
  }
  seedIfPresent(qc, ['discover-rails', refreshNonce], data.rails, now, startedAt)
  seedIfPresent(qc, ['discover-genres', refreshNonce], data.genres, now, startedAt)
  seedIfPresent(qc, ['discover-following'], data.following, now, startedAt)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 40)
    if (req) seedDirect(qc, ['discover-feed', req], data.followingFeed, now, startedAt)
  }
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now, startedAt)
  if (data.leadProviderId && data.leadDetail) {
    seedDirect(qc, ['recommendation-detail', data.leadProviderId], data.leadDetail, now, startedAt)
  }
  qc.setQueryData(['discover-browse-bundle', refreshNonce], true, { updatedAt: now })
  preloadHeroImage(findDiscoverLeadCover(data))
}

function applySeriesPage(qc: QueryClient, seriesId: number, data: SeriesPagePayload, startedAt: number): void {
  const now = Date.now()
  if (!data.series) return
  seedDirect(qc, ['series', seriesId], data.series, now, startedAt)
  seedDirect(qc, ['reader-continue', seriesId], data.continueAt ?? null, now, startedAt)
  if (data.readingStats !== undefined) seedDirect(qc, ['series', seriesId, 'reading-stats'], data.readingStats, now, startedAt)
  seedIfPresent(qc, ['series-files', seriesId, 'summary'], data.filesSummary, now, startedAt)
  seedIfPresent(qc, ['queue', 'series', seriesId], data.queue, now, startedAt)
  seedIfPresent(qc, ['queue-pause'], data.queuePause, now, startedAt)
  seedIfPresent(qc, ['sources'], data.sources, now, startedAt)
  seedIfPresent(qc, ['upgrade-profiles'], data.upgradeProfiles, now, startedAt)
  seedIfPresent(qc, ['settings', 'ratings'], data.ratings, now, startedAt)
  seedIfPresent(qc, ['tags'], data.tags, now, startedAt)
  seedIfPresent(qc, ['series-scrobble', seriesId], data.scrobble, now, startedAt)
  seedIfPresent(qc, ['series', seriesId, 'outlook'], data.outlook, now, startedAt)
  if (data.scanStatus !== undefined) seedDirect(qc, ['upgrade-scan-status', seriesId], data.scanStatus, now, startedAt)
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now, startedAt)
  seedIfPresent(qc, ['sourcemappings', seriesId], data.sourceMappings, now, startedAt)
  seedIfPresent(qc, ['sourcenearmisses', seriesId], data.nearMisses, now, startedAt)
  seedIfPresent(qc, ['source-order', seriesId], data.sourceQuality, now, startedAt)
  seedIfPresent(qc, ['settings', 'sources', 'priority'], data.sourcePriority, now, startedAt)
  if (data.conversionHistory !== undefined && data.conversionHistory !== null) {
    seedDirect(qc, ['page-conversion', 'series', seriesId], data.conversionHistory, now, startedAt)
  }
  if (data.animeResume !== undefined) seedDirect(qc, ['anime-resume', 'series', seriesId], data.animeResume, now, startedAt)
  if (data.series.mangaBakaId != null && data.providerDetail) {
    seedDirect(qc, ['recommendation-detail', String(data.series.mangaBakaId)], data.providerDetail, now, startedAt)
  }
  seedIfPresent(qc, ['series-related', seriesId], data.related, now, startedAt)
  seedIfPresent(qc, ['series-similar', seriesId], data.similar, now, startedAt)
  seedIfPresent(qc, ['chapters', seriesId, 'summary'], data.chapterSummary, now, startedAt)
  qc.setQueryData(['series-page-bundle', seriesId], true, { updatedAt: now })
  preloadHeroImage(data.series.coverUrl)
}

const inflightSeries = new Map<number, Promise<void>>()
let inflightDiscover: Promise<void> | null = null
let inflightHome: Promise<void> | null = null
let inflightLibrary: Promise<void> | null = null

/**
 * Consumes preloaded boot requests started by `theme-init.js` (before main JS finished loading)
 * and hydrates the React Query cache so the first render skips the serial boot waterfall.
 * Bounded so a slow server or proxy never leaves the app on a blank screen before React mounts.
 */
export async function hydratePreloadedBoot(qc: QueryClient): Promise<void> {
  const session = currentSession()
  trackInvalidations(qc)
  const startedAt = Date.now()
  const bootPromise = takePreload('bootstrap')
  const homePromise = takePreload('home')
  const libraryPromise = takePreload('library')
  const discoverPromise = takePreload('discover')
  const seriesPreload = takePreload('series')

  let bootSettled = false
  let bootTask: Promise<void> | null = null
  if (bootPromise) {
    // Consume the preloaded /initialize.json in parallel so the first post-boot api() call does not wait on it.
    void getInitialize().catch(() => {})
    bootTask = bootPromise
      .then((res) => readJsonOk<BootstrapPayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applyBootstrap(qc, data, startedAt)
      })
      .catch(() => {
        // Fall back to individual queries on offline or auth error.
      })
      .finally(() => {
        bootSettled = true
      })
  }

  // Route bundles run in parallel and seed the cache as soon as they land.
  // Register them as the active inflight tasks so mounting hooks deduplicate against them.
  const routeTasks: Promise<void>[] = []
  if (homePromise) {
    const task = homePromise
      .then((res) => readJsonOk<HomeBundlePayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applyHomeBundle(qc, data, startedAt)
      })
      .catch(() => {})
      .finally(() => {
        if (inflightHome === task) inflightHome = null
      })
    inflightHome = task
    routeTasks.push(task)
  }
  if (libraryPromise) {
    const task = libraryPromise
      .then((res) => readJsonOk<LibraryBundlePayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applyLibraryBundle(qc, data, startedAt)
      })
      .catch(() => {})
      .finally(() => {
        if (inflightLibrary === task) inflightLibrary = null
      })
    inflightLibrary = task
    routeTasks.push(task)
  }
  if (discoverPromise) {
    const task = discoverPromise
      .then((res) => readJsonOk<DiscoverBrowsePayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applyDiscoverBrowse(qc, data, 0, startedAt)
      })
      .catch(() => {})
      .finally(() => {
        if (inflightDiscover === task) inflightDiscover = null
      })
    inflightDiscover = task
    routeTasks.push(task)
  }
  if (seriesPreload) {
    const { id, promise } = seriesPreload
    const task = promise
      .then((res) => readJsonOk<SeriesPagePayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applySeriesPage(qc, id, data, startedAt)
      })
      .catch(() => {})
      .finally(() => {
        if (inflightSeries.get(id) === task) inflightSeries.delete(id)
      })
    inflightSeries.set(id, task)
    routeTasks.push(task)
  }

  if (bootTask) {
    await Promise.race([bootTask, new Promise<void>((r) => setTimeout(r, 250))])
  }
  if (bootSettled && routeTasks.length > 0) {
    // Wait briefly so a fast local/LAN response lands before first render without stalling on slow networks.
    await Promise.race([Promise.all(routeTasks), new Promise<void>((r) => setTimeout(r, 150))])
  }
}

function loadSeriesPage(qc: QueryClient, seriesId: number): Promise<void> {
  const active = inflightSeries.get(seriesId)
  if (active) return active
  const session = currentSession()
  trackInvalidations(qc)
  const startedAt = Date.now()
  const task = api<SeriesPagePayload>(`/series/${seriesId}/page`)
    .then((data) => {
      if (data && session === currentSession()) applySeriesPage(qc, seriesId, data, startedAt)
    })
    .finally(() => {
      if (inflightSeries.get(seriesId) === task) inflightSeries.delete(seriesId)
    })
  inflightSeries.set(seriesId, task)
  return task
}

function loadDiscoverBrowse(qc: QueryClient, refreshNonce: number): Promise<void> {
  if (refreshNonce === 0 && inflightDiscover) return inflightDiscover
  const session = currentSession()
  trackInvalidations(qc)
  const startedAt = Date.now()
  const task = api<DiscoverBrowsePayload>(
    `/recommendations/discover/browse${refreshNonce > 0 ? '?refresh=true' : ''}`,
  )
    .then((data) => {
      if (data && session === currentSession()) applyDiscoverBrowse(qc, data, refreshNonce, startedAt)
    })
    .finally(() => {
      if (inflightDiscover === task) inflightDiscover = null
    })
  if (refreshNonce === 0) inflightDiscover = task
  return task
}

function loadHomeBundle(qc: QueryClient): Promise<void> {
  if (inflightHome) return inflightHome
  const session = currentSession()
  trackInvalidations(qc)
  const startedAt = Date.now()
  const task = api<HomeBundlePayload>('/home/bundle')
    .then((data) => {
      if (data && session === currentSession()) applyHomeBundle(qc, data, startedAt)
    })
    .finally(() => {
      if (inflightHome === task) inflightHome = null
    })
  inflightHome = task
  return task
}

function loadLibraryBundle(qc: QueryClient): Promise<void> {
  if (inflightLibrary) return inflightLibrary
  const session = currentSession()
  trackInvalidations(qc)
  const startedAt = Date.now()
  const task = api<LibraryBundlePayload>('/library/bundle')
    .then((data) => {
      if (data && session === currentSession()) applyLibraryBundle(qc, data, startedAt)
    })
    .finally(() => {
      if (inflightLibrary === task) inflightLibrary = null
    })
  inflightLibrary = task
  return task
}

export function prefetchSeriesPage(qc: QueryClient, seriesId: number): Promise<void> {
  if (!Number.isFinite(seriesId) || seriesId <= 0 || skipSpeculativeFetch()) return Promise.resolve()
  const existing = qc.getQueryState(['series-page-bundle', seriesId])
  if (existing?.data !== undefined && Date.now() - existing.dataUpdatedAt < 30_000) return Promise.resolve()
  return loadSeriesPage(qc, seriesId).catch(() => {})
}

export function prefetchDiscoverBrowse(qc: QueryClient, refreshNonce = 0): Promise<void> {
  if (skipSpeculativeFetch()) return Promise.resolve()
  if (refreshNonce === 0) {
    const existing = qc.getQueryState(['discover-browse-bundle', 0])
    if (existing?.data !== undefined && Date.now() - existing.dataUpdatedAt < 60_000) return Promise.resolve()
  }
  return loadDiscoverBrowse(qc, refreshNonce).catch(() => {})
}

export function prefetchHomeBundle(qc: QueryClient): Promise<void> {
  if (skipSpeculativeFetch()) return Promise.resolve()
  const existing = qc.getQueryState(['home-bundle'])
  if (existing?.data !== undefined && Date.now() - existing.dataUpdatedAt < 15_000) return Promise.resolve()
  return loadHomeBundle(qc).catch(() => {})
}

export function prefetchLibraryBundle(qc: QueryClient): Promise<void> {
  if (skipSpeculativeFetch()) return Promise.resolve()
  const existing = qc.getQueryState(['library-bundle'])
  if (existing?.data !== undefined && Date.now() - existing.dataUpdatedAt < 30_000) return Promise.resolve()
  return loadLibraryBundle(qc).catch(() => {})
}

/** Triggers the single-request Series page bundle on mount when not already prefetched. */
export function useSeriesPageBundle(seriesId: number): boolean {
  const qc = useQueryClient()
  const valid = Number.isFinite(seriesId) && seriesId > 0
  // If the series row is already in cache (e.g. clicking from Library or Home), SeriesHero can
  // paint immediately via placeholderData without freezing the page transition on the bundle.
  const hasPlaceholder =
    valid &&
    (qc.getQueryData(['series', seriesId]) !== undefined ||
      (qc.getQueryData<SeriesDto[]>(['series'])?.some((s) => s.id === seriesId) ?? false))
  const query = useQuery({
    queryKey: ['series-page-bundle', seriesId],
    queryFn: async () => {
      await loadSeriesPage(qc, seriesId)
      return true
    },
    enabled: valid,
    staleTime: 30_000,
    retry: false,
    meta: { silent: true, inlineNotFound: true, transitionCritical: !hasPlaceholder },
  })
  return valid && query.isPending
}

export function useSeriesChapterSummary(seriesId: number, enabled = true) {
  const valid = Number.isFinite(seriesId) && seriesId > 0
  return useQuery<SeriesChapterSummary>({
    queryKey: ['chapters', seriesId, 'summary'],
    queryFn: () => api<SeriesChapterSummary>(`/series/${seriesId}/chapter-summary`),
    enabled: valid && enabled,
    staleTime: 30_000,
    retry: false,
    meta: { silent: true },
  })
}

/** Triggers the single-request Discover Browse bundle when entering Discover without warm cache. */
export function useDiscoverBrowseBundle(refreshNonce: number, enabled: boolean): boolean {
  const qc = useQueryClient()
  const query = useQuery({
    queryKey: ['discover-browse-bundle', refreshNonce],
    queryFn: async () => {
      await loadDiscoverBrowse(qc, refreshNonce)
      return true
    },
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })
  return enabled && query.isPending
}

/** Triggers the single-request Home bundle on mount when Home cache is cold. */
export function useHomeBundle(enabled: boolean): boolean {
  const qc = useQueryClient()
  const query = useQuery({
    queryKey: ['home-bundle'],
    queryFn: async () => {
      await loadHomeBundle(qc)
      return true
    },
    enabled,
    staleTime: 30_000,
    retry: false,
    meta: { silent: true, transitionCritical: true },
  })
  return enabled && query.isPending
}

/** Triggers the single-request Library bundle on mount when Library cache is cold. */
export function useLibraryBundle(enabled: boolean): boolean {
  const qc = useQueryClient()
  const hasSeries = qc.getQueryData(['series']) !== undefined
  const query = useQuery({
    queryKey: ['library-bundle'],
    queryFn: async () => {
      await loadLibraryBundle(qc)
      return true
    },
    enabled: enabled && !hasSeries,
    staleTime: 30_000,
    retry: false,
    meta: { silent: true, transitionCritical: true },
  })
  return enabled && !hasSeries && query.isPending
}

/**
 * Prefetches page bundles when the pointer settles on (or presses) links to series pages,
 * Discover, or Home, so the destination opens with warm data in memory.
 */
export function usePrefetchRoutesDataOnHover() {
  const queryClient = useQueryClient()
  useEffect(() => {
    let timer = 0
    const targetOf = (target: EventTarget | null) => {
      const link = target instanceof Element ? target.closest('a[href]') : null
      if (!link) return null
      const href = link.getAttribute('href') ?? ''
      const seriesMatch = /^\/series\/(\d+)$/.exec(href)
      if (seriesMatch) return { link, kind: 'series' as const, id: Number(seriesMatch[1]) }
      if (href === '/discover' || href === '/discover/') return { link, kind: 'discover' as const, id: 0 }
      if (href === '/home' || href === '/home/') return { link, kind: 'home' as const, id: 0 }
      if (href === '/library' || href === '/library/') return { link, kind: 'library' as const, id: 0 }
      return null
    }
    const run = (hit: NonNullable<ReturnType<typeof targetOf>>) => {
      if (hit.kind === 'series') void prefetchSeriesPage(queryClient, hit.id)
      else if (hit.kind === 'discover') void prefetchDiscoverBrowse(queryClient)
      else if (hit.kind === 'home') void prefetchHomeBundle(queryClient)
      else void prefetchLibraryBundle(queryClient)
    }
    const onOver = (e: PointerEvent) => {
      const hit = targetOf(e.target)
      if (!hit || (e.relatedTarget instanceof Node && hit.link.contains(e.relatedTarget))) return
      window.clearTimeout(timer)
      timer = window.setTimeout(() => run(hit), 80)
    }
    const onOut = (e: PointerEvent) => {
      const hit = targetOf(e.target)
      if (hit && !(e.relatedTarget instanceof Node && hit.link.contains(e.relatedTarget))) {
        window.clearTimeout(timer)
      }
    }
    const onDown = (e: PointerEvent) => {
      const hit = targetOf(e.target)
      if (hit) run(hit)
    }
    document.addEventListener('pointerover', onOver, { passive: true })
    document.addEventListener('pointerout', onOut, { passive: true })
    document.addEventListener('pointerdown', onDown, { passive: true })
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('pointerover', onOver)
      document.removeEventListener('pointerout', onOut)
      document.removeEventListener('pointerdown', onDown)
    }
  }, [queryClient])
}
