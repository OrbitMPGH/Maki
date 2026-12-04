import type { InfiniteData, QueryClient } from '@tanstack/react-query'
import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, currentSession, getInitialize, servedOffline, takePreload } from './client'
import { ME_QUERY_KEY, type Me } from './auth'
import { noteSignedInUser } from '../lib/pageState'
import { SERIES_LOOKUP_KEY, type SeriesLookupRow } from './seriesLookup'
import { DUMP_PROGRESS_KEY, HOME_RAIL_LIMIT, type DiscoverRail, type MangaBakaDetail, type RecommendationsResult } from './hooks'
import type { CustomRail } from './customRails'
import { followingFeedRequest, type FollowedCreators } from './following'
import type { SeriesDto } from './types'
import { skipSpeculativeFetch } from '../lib/routePreload'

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
  shortlistIds?: number[] | null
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
  recent?: DiscoverRail | null
  sideInterests?: DiscoverRail[] | null
  cohort?: DiscoverRail | null
  rails?: DiscoverRail[] | null
  genres?: DiscoverRail[] | null
  following?: FollowedCreators | null
  followingFeed?: unknown
  shortlistIds?: number[] | null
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
  shortlistIds?: number[] | null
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

async function readJsonOk<T>(res: Response | null): Promise<T | null> {
  if (!res || !res.ok || servedOffline(res)) return null
  const text = await res.text()
  if (!text) return null
  try {
    return JSON.parse(text) as T
  } catch {
    return null
  }
}

function seedIfPresent(qc: QueryClient, queryKey: readonly unknown[], value: unknown, updatedAt: number) {
  if (value !== undefined && value !== null) {
    qc.setQueryData(queryKey, value, { updatedAt })
  }
}

function applyBootstrap(qc: QueryClient, data: BootstrapPayload): boolean {
  if (!data.me) return false
  const now = Date.now()
  noteSignedInUser(data.me.id)
  qc.setQueryData(ME_QUERY_KEY, data.me, { updatedAt: now })
  seedIfPresent(qc, ['settings', 'ui'], data.ui, now)
  seedIfPresent(qc, ['settings', 'metadata'], data.metadata, now)
  seedIfPresent(qc, ['settings', 'setup'], data.setup, now)
  seedIfPresent(qc, ['settings', 'shortcuts'], data.shortcuts, now)
  seedIfPresent(qc, ['settings', 'announcements'], data.announcements, now)
  seedIfPresent(qc, DUMP_PROGRESS_KEY, data.dumpProgress, now)
  seedIfPresent(qc, ['inbox', 'unread'], data.unreadCount, now)
  seedIfPresent(qc, ['queue-summary'], data.queueSummary, now)
  seedIfPresent(qc, ['system-status'], data.systemStatus, now)
  seedIfPresent(qc, ['system', 'update'], data.updateStatus, now)
  seedIfPresent(qc, ['progress', 'summary', 'me'], data.progressSummary, now)
  seedIfPresent(qc, ['reader-used'], data.readerUsed, now)
  seedIfPresent(qc, ['rootfolders'], data.rootFolders, now)
  seedIfPresent(qc, SERIES_LOOKUP_KEY, data.seriesLookup, now)
  if (data.customRails !== undefined && data.customRails !== null) {
    qc.setQueryData(['custom-rails', 'all'], data.customRails, { updatedAt: now })
  }
  if (data.me.isAdmin) {
    seedIfPresent(qc, ['health'], data.health, now)
    if (!data.me.singleUser) {
      seedIfPresent(qc, ['requests', 'pending-count'], data.pendingRequests, now)
    }
  }
  return true
}

function applyHomeBundle(qc: QueryClient, data: HomeBundlePayload): void {
  const now = Date.now()
  seedIfPresent(qc, ['home', 'reading', HOME_RAIL_LIMIT], data.reading, now)
  seedIfPresent(qc, ['home', 'recently-added', HOME_RAIL_LIMIT], data.recentlyAdded, now)
  seedIfPresent(qc, ['home', 'from-anime'], data.fromAnime, now)
  seedIfPresent(qc, ['discover-rails', 0, 'popular'], data.popular, now)
  if (data.recommended) {
    const infinite: InfiniteData<RecommendationsResult, { page: number; poolVersion: string | undefined; cursor: number | undefined }> = {
      pages: [data.recommended],
      pageParams: [{ page: 0, poolVersion: undefined, cursor: undefined }],
    }
    qc.setQueryData(['recommendations', {}], infinite, { updatedAt: now })
  }
  seedIfPresent(qc, ['progress', 'heatmap', 'me', 42], data.heatmap, now)
  seedIfPresent(qc, ['discover-following'], data.following, now)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 20)
    if (req) qc.setQueryData(['discover-feed', req], data.followingFeed, { updatedAt: now })
  }
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now)
  qc.setQueryData(['home-bundle'], true, { updatedAt: now })
}

function applyLibraryBundle(qc: QueryClient, data: LibraryBundlePayload): void {
  const now = Date.now()
  seedIfPresent(qc, ['series'], data.series, now)
  seedIfPresent(qc, ['library-filters'], data.filters, now)
  seedIfPresent(qc, ['tags'], data.tags, now)
  seedIfPresent(qc, ['settings', 'ratings'], data.ratings, now)
  seedIfPresent(qc, ['sources'], data.sources, now)
  seedIfPresent(qc, ['upgrade-profiles'], data.upgradeProfiles, now)
  qc.setQueryData(['library-bundle'], true, { updatedAt: now })
}

function applyDiscoverBrowse(qc: QueryClient, data: DiscoverBrowsePayload, refreshNonce: number): void {
  const now = Date.now()
  if (data.recent !== undefined) qc.setQueryData(['discover-recent-activity', refreshNonce], data.recent, { updatedAt: now })
  if (data.sideInterests !== undefined && data.sideInterests !== null) {
    qc.setQueryData(['discover-side-interests', refreshNonce], data.sideInterests, { updatedAt: now })
  }
  if (data.cohort !== undefined) qc.setQueryData(['discover-cohort', {}], data.cohort, { updatedAt: now })
  seedIfPresent(qc, ['discover-rails', refreshNonce], data.rails, now)
  seedIfPresent(qc, ['discover-genres', refreshNonce], data.genres, now)
  seedIfPresent(qc, ['discover-following'], data.following, now)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 40)
    if (req) qc.setQueryData(['discover-feed', req], data.followingFeed, { updatedAt: now })
  }
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now)
  if (data.leadProviderId && data.leadDetail) {
    qc.setQueryData(['recommendation-detail', data.leadProviderId], data.leadDetail, { updatedAt: now })
  }
  qc.setQueryData(['discover-browse-bundle', refreshNonce], true, { updatedAt: now })
}

function applySeriesPage(qc: QueryClient, seriesId: number, data: SeriesPagePayload): void {
  const now = Date.now()
  if (!data.series) return
  qc.setQueryData(['series', seriesId], data.series, { updatedAt: now })
  qc.setQueryData(['reader-continue', seriesId], data.continueAt ?? null, { updatedAt: now })
  if (data.readingStats !== undefined) qc.setQueryData(['series', seriesId, 'reading-stats'], data.readingStats, { updatedAt: now })
  seedIfPresent(qc, ['series-files', seriesId, 'summary'], data.filesSummary, now)
  seedIfPresent(qc, ['queue', 'series', seriesId], data.queue, now)
  seedIfPresent(qc, ['queue-pause'], data.queuePause, now)
  seedIfPresent(qc, ['sources'], data.sources, now)
  seedIfPresent(qc, ['upgrade-profiles'], data.upgradeProfiles, now)
  seedIfPresent(qc, ['settings', 'ratings'], data.ratings, now)
  seedIfPresent(qc, ['tags'], data.tags, now)
  seedIfPresent(qc, ['series-scrobble', seriesId], data.scrobble, now)
  seedIfPresent(qc, ['series', seriesId, 'outlook'], data.outlook, now)
  if (data.scanStatus !== undefined) qc.setQueryData(['upgrade-scan-status', seriesId], data.scanStatus, { updatedAt: now })
  seedIfPresent(qc, ['shortlist-ids'], data.shortlistIds, now)
  seedIfPresent(qc, ['sourcemappings', seriesId], data.sourceMappings, now)
  seedIfPresent(qc, ['sourcenearmisses', seriesId], data.nearMisses, now)
  seedIfPresent(qc, ['source-order', seriesId], data.sourceQuality, now)
  seedIfPresent(qc, ['settings', 'sources', 'priority'], data.sourcePriority, now)
  if (data.conversionHistory !== undefined && data.conversionHistory !== null) {
    qc.setQueryData(['page-conversion', 'series', seriesId], data.conversionHistory, { updatedAt: now })
  }
  if (data.animeResume !== undefined) qc.setQueryData(['anime-resume', 'series', seriesId], data.animeResume, { updatedAt: now })
  if (data.series.mangaBakaId != null && data.providerDetail) {
    qc.setQueryData(['recommendation-detail', String(data.series.mangaBakaId)], data.providerDetail, { updatedAt: now })
  }
  seedIfPresent(qc, ['series-related', seriesId], data.related, now)
  seedIfPresent(qc, ['series-similar', seriesId], data.similar, now)
  seedIfPresent(qc, ['series-chapter-summary', seriesId], data.chapterSummary, now)
  qc.setQueryData(['series-page-bundle', seriesId], true, { updatedAt: now })
}

const inflightSeries = new Map<number, Promise<void>>()
let inflightDiscover: Promise<void> | null = null
let inflightHome: Promise<void> | null = null
let inflightLibrary: Promise<void> | null = null

/**
 * Consumes preloaded boot requests started by `theme-init.js` (before main JS finished loading)
 * and hydrates the React Query cache so the first render skips the serial boot waterfall.
 */
export async function hydratePreloadedBoot(qc: QueryClient): Promise<void> {
  const session = currentSession()
  const bootPromise = takePreload('bootstrap')
  const homePromise = takePreload('home')
  const libraryPromise = takePreload('library')
  const discoverPromise = takePreload('discover')
  const seriesPreload = takePreload('series')

  if (bootPromise) {
    // Consume the preloaded /initialize.json in parallel so the first post-boot api() call does not wait on it.
    void getInitialize().catch(() => {})
    try {
      const data = await readJsonOk<BootstrapPayload>(await bootPromise)
      if (data && session === currentSession()) applyBootstrap(qc, data)
    } catch {
      // Fall back to individual queries on offline or auth error.
    }
  }

  // Route bundles run in parallel and seed the cache as soon as they land.
  // Register them as the active inflight tasks so mounting hooks deduplicate against them.
  const routeTasks: Promise<void>[] = []
  if (homePromise) {
    const task = homePromise
      .then((res) => readJsonOk<HomeBundlePayload>(res))
      .then((data) => {
        if (data && session === currentSession()) applyHomeBundle(qc, data)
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
        if (data && session === currentSession()) applyLibraryBundle(qc, data)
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
        if (data && session === currentSession()) applyDiscoverBrowse(qc, data, 0)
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
        if (data && session === currentSession()) applySeriesPage(qc, id, data)
      })
      .catch(() => {})
      .finally(() => {
        if (inflightSeries.get(id) === task) inflightSeries.delete(id)
      })
    inflightSeries.set(id, task)
    routeTasks.push(task)
  }

  if (routeTasks.length > 0) {
    // Wait briefly so a fast local/LAN response lands before first render without stalling on slow networks.
    await Promise.race([Promise.all(routeTasks), new Promise<void>((r) => setTimeout(r, 80))])
  }
}

function loadSeriesPage(qc: QueryClient, seriesId: number): Promise<void> {
  const active = inflightSeries.get(seriesId)
  if (active) return active
  const session = currentSession()
  const task = api<SeriesPagePayload>(`/series/${seriesId}/page`)
    .then((data) => {
      if (data && session === currentSession()) applySeriesPage(qc, seriesId, data)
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
  const task = api<DiscoverBrowsePayload>(
    `/recommendations/discover/browse${refreshNonce > 0 ? '?refresh=true' : ''}`,
  )
    .then((data) => {
      if (data && session === currentSession()) applyDiscoverBrowse(qc, data, refreshNonce)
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
  const task = api<HomeBundlePayload>('/home/bundle')
    .then((data) => {
      if (data && session === currentSession()) applyHomeBundle(qc, data)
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
  const task = api<LibraryBundlePayload>('/library/bundle')
    .then((data) => {
      if (data && session === currentSession()) applyLibraryBundle(qc, data)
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

export function useSeriesChapterSummary(seriesId: number) {
  return useQuery<SeriesChapterSummary | null>({
    queryKey: ['series-chapter-summary', seriesId],
    queryFn: () => null,
    enabled: false,
    staleTime: Infinity,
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
