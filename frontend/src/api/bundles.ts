import type { InfiniteData, QueryClient, QueryFilters, QueryKey } from '@tanstack/react-query'
import { useEffect } from 'react'
import { hashKey, matchQuery, partialMatchKey, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, currentSession, getInitialize, servedOffline, takePreload } from './client'
import { useApiQuery } from './queryHelpers'
import { ME_QUERY_KEY, type Me } from './auth'
import { noteSignedInUser } from '../lib/pageState'
import { setConnectivity } from '../lib/connectivity'
import { SERIES_LOOKUP_KEY, type SeriesLookupRow } from './seriesLookup'
import {
  ANNOUNCEMENTS_KEY, DUMP_PROGRESS_KEY, HEALTH_KEY, HOME_RAIL_LIMIT, METADATA_SETTINGS_KEY,
  QUEUE_PAUSE_KEY, QUEUE_SUMMARY_KEY, ROOT_FOLDERS_KEY, SAVED_FILTERS_KEY, SERIES_LIST_KEY,
  SETUP_STATUS_KEY, SOURCE_PRIORITY_KEY, SOURCES_KEY, SYSTEM_STATUS_KEY, TAGS_KEY,
  UI_SETTINGS_KEY, UPDATE_STATUS_KEY,
  discoverCohortKey, discoverFeedKey, discoverGenresKey, discoverRailsKey,
  discoverRecentActivityKey, discoverSideInterestsKey, homeReadingKey, homeRecentlyAddedKey,
  progressSummaryKey, readingHeatmapKey, recommendationDetailKey, recommendationsKey,
  seriesDetailKey, seriesFilesSummaryKey, seriesQueueKey, seriesRelatedKey, seriesScrobbleKey,
  seriesSimilarKey, sourceMappingsKey, sourceNearMissesKey,
  type DiscoverRail, type MangaBakaDetail, type MetadataSettings, type RecommendationsResult, type UiSettings,
} from './hooks'
import { CUSTOM_RAILS_KEY, type CustomRail } from './customRails'
import { FOLLOWED_CREATORS_KEY, followingFeedRequest, type FollowedCreators } from './following'
import { SHORTLIST_IDS_KEY, type ShortlistIdsResponse } from './shortlist'
import { SHORTCUTS_KEY } from '../lib/shortcuts'
import { INBOX_UNREAD_KEY } from './inbox'
import { type LastPagesDto, READER_USED_KEY, lastPagesKey, readerContinueKey } from './reader'
import { PENDING_REQUEST_COUNT_KEY } from './requests'
import { HOME_FROM_ANIME_KEY, seriesAnimeResumeKey } from './animeResume'
import { RATING_SETTINGS_KEY } from './ratings'
import { UPGRADE_PROFILES_KEY, sourceOrderKey, upgradeScanStatusKey } from './upgrades'
import { seriesOutlookKey } from './releases'
import { seriesReadingStatsKey } from './seriesReadingStats'
import { seriesConversionKey } from './pageConversion'
import type { SeriesDto } from './types'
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
  leadLastPages?: { seriesId: number; pages: LastPagesDto | null } | null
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
}

interface SeriesPagePayload {
  series?: SeriesDto | null
  continueAt?: { chapterId: number; page: number } | null
  lastPages?: LastPagesDto | null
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

async function readJsonOk<T>(res: Response | null): Promise<T | null> {
  if (!res?.ok) return null
  if (servedOffline(res)) setConnectivity('offline')
  const text = await res.text()
  if (!text) return null
  try {
    return JSON.parse(text) as T
  } catch {
    return null
  }
}

type Invalidation = { at: number; filters: QueryFilters | undefined }
const invalidations = new WeakMap<QueryClient, Invalidation[]>()
const INVALIDATION_MEMORY_MS = 5 * 60_000

/** Records invalidations/removals so an earlier-started bundle never overwrites newer changes. */
function trackInvalidations(qc: QueryClient) {
  if (invalidations.has(qc)) return
  const log: Invalidation[] = []
  invalidations.set(qc, log)
  const note = (filters: QueryFilters | undefined) => {
    const at = Date.now()
    while (log.length > 0 && log[0].at < at - INVALIDATION_MEMORY_MS) log.shift()
    log.push({ at, filters })
  }
  const invalidate = qc.invalidateQueries.bind(qc)
  const remove = qc.removeQueries.bind(qc)
  qc.invalidateQueries = ((filters, options) => {
    note(filters)
    return invalidate(filters, options)
  }) as QueryClient['invalidateQueries']
  qc.removeQueries = ((filters) => {
    note(filters)
    remove(filters)
  }) as QueryClient['removeQueries']
}

function invalidatedSince(qc: QueryClient, queryKey: readonly unknown[], startedAt: number): boolean {
  const log = invalidations.get(qc)
  if (!log) return false
  const query = qc.getQueryCache().find({ queryKey, exact: true })
  for (let i = log.length - 1; i >= 0 && log[i].at >= startedAt; i--) {
    const { filters } = log[i]
    if (!filters) return true
    if (query) {
      if (matchQuery(filters, query)) return true
      continue
    }
    if (!filters.queryKey) return true
    if (filters.exact ? hashKey(filters.queryKey) === hashKey(queryKey) : partialMatchKey(queryKey, filters.queryKey)) {
      return true
    }
  }
  return false
}

function seedDirect(qc: QueryClient, queryKey: readonly unknown[], value: unknown, updatedAt: number, startedAt: number) {
  const query = qc.getQueryCache().find({ queryKey, exact: true })
  if ((query && query.state.dataUpdatedAt > startedAt) || invalidatedSince(qc, queryKey, startedAt)) return
  qc.setQueryData(queryKey, value, { updatedAt })
}

function seedEntries(
  qc: QueryClient,
  updatedAt: number,
  startedAt: number,
  entries: readonly (readonly [QueryKey, unknown])[],
) {
  for (const [key, value] of entries) {
    if (value != null) seedDirect(qc, key, value, updatedAt, startedAt)
  }
}

function seedFollowingFeed(
  qc: QueryClient,
  following: FollowedCreators | null | undefined,
  feed: unknown,
  limit: number,
  now: number,
  startedAt: number,
) {
  if (following?.creators?.length && feed != null) {
    const req = followingFeedRequest(following.creators, limit)
    if (req) seedDirect(qc, discoverFeedKey(req), feed, now, startedAt)
  }
}

function applyBootstrap(qc: QueryClient, data: BootstrapPayload, startedAt: number): boolean {
  if (!data.me) return false
  const now = Date.now()
  noteSignedInUser(data.me.id)
  seedEntries(qc, now, startedAt, [
    [ME_QUERY_KEY, data.me],
    [UI_SETTINGS_KEY, data.ui],
    [METADATA_SETTINGS_KEY, data.metadata],
    [SETUP_STATUS_KEY, data.setup],
    [SHORTCUTS_KEY, data.shortcuts],
    [ANNOUNCEMENTS_KEY, data.announcements],
    [INBOX_UNREAD_KEY, data.unreadCount],
    [QUEUE_SUMMARY_KEY, data.queueSummary],
    [SYSTEM_STATUS_KEY, data.systemStatus],
    [UPDATE_STATUS_KEY, data.updateStatus],
    [progressSummaryKey(), data.progressSummary],
    [READER_USED_KEY, data.readerUsed],
    [ROOT_FOLDERS_KEY, data.rootFolders],
    [SERIES_LOOKUP_KEY, data.seriesLookup],
    [CUSTOM_RAILS_KEY, data.customRails],
    ...(data.me.isAdmin
      ? [
          [DUMP_PROGRESS_KEY, data.dumpProgress] as const,
          [HEALTH_KEY, data.health] as const,
          ...(!data.me.singleUser ? ([[PENDING_REQUEST_COUNT_KEY, data.pendingRequests]] as const) : []),
        ]
      : []),
  ])
  const ui = data.ui as UiSettings | undefined
  const meta = data.metadata as MetadataSettings | undefined
  if (ui && (ui.startPage !== 'discover' || meta !== undefined)) {
    rememberStartPageTarget(resolveStartPageTarget(ui, isDiscoverAvailable(meta)))
  }
  return true
}

function applyHomeBundle(qc: QueryClient, data: HomeBundlePayload, startedAt: number): void {
  const now = Date.now()
  seedEntries(qc, now, startedAt, [
    [homeReadingKey(HOME_RAIL_LIMIT), data.reading],
    [homeRecentlyAddedKey(HOME_RAIL_LIMIT), data.recentlyAdded],
    [HOME_FROM_ANIME_KEY, data.fromAnime],
    [discoverRailsKey(0, 'popular'), data.popular],
    [readingHeatmapKey(undefined, 42), data.heatmap],
    [FOLLOWED_CREATORS_KEY, data.following],
    [SHORTLIST_IDS_KEY, data.shortlistIds],
  ])
  if (data.leadLastPages) {
    seedDirect(qc, lastPagesKey(data.leadLastPages.seriesId), data.leadLastPages.pages ?? null, now, startedAt)
  }
  if (data.recommended) {
    const infinite: InfiniteData<RecommendationsResult, { page: number; poolVersion: string | undefined; cursor: number | undefined }> = {
      pages: [data.recommended],
      pageParams: [{ page: 0, poolVersion: undefined, cursor: undefined }],
    }
    seedDirect(qc, recommendationsKey({}), infinite, now, startedAt)
  }
  seedFollowingFeed(qc, data.following, data.followingFeed, 20, now, startedAt)
  qc.setQueryData(['home-bundle'], true, { updatedAt: now })
  preloadHeroImage((data.reading as { continueReading?: Array<{ coverUrl?: string | null }> } | undefined)?.continueReading?.[0]?.coverUrl)
}

function applyLibraryBundle(qc: QueryClient, data: LibraryBundlePayload, startedAt: number): void {
  const now = Date.now()
  seedEntries(qc, now, startedAt, [
    [SERIES_LIST_KEY, data.series],
    [SAVED_FILTERS_KEY, data.filters],
    [TAGS_KEY, data.tags],
    [RATING_SETTINGS_KEY, data.ratings],
    [SOURCES_KEY, data.sources],
    [UPGRADE_PROFILES_KEY, data.upgradeProfiles],
  ])
  qc.setQueryData(['library-bundle'], true, { updatedAt: now })
}

function applyDiscoverBrowse(qc: QueryClient, data: DiscoverBrowsePayload, refreshNonce: number, startedAt: number): void {
  const now = Date.now()
  if (data.recentIncluded && data.recent !== undefined) seedDirect(qc, discoverRecentActivityKey(refreshNonce), data.recent, now, startedAt)
  if (data.cohortIncluded && data.cohort !== undefined) seedDirect(qc, discoverCohortKey({}), data.cohort, now, startedAt)
  seedEntries(qc, now, startedAt, [
    [discoverSideInterestsKey(refreshNonce), data.sideInterests],
    [discoverRailsKey(refreshNonce), data.rails],
    [discoverGenresKey(refreshNonce), data.genres],
    [FOLLOWED_CREATORS_KEY, data.following],
    [SHORTLIST_IDS_KEY, data.shortlistIds],
  ])
  seedFollowingFeed(qc, data.following, data.followingFeed, 40, now, startedAt)
  qc.setQueryData(['discover-browse-bundle', refreshNonce], true, { updatedAt: now })
}

function applySeriesPage(qc: QueryClient, seriesId: number, data: SeriesPagePayload, startedAt: number): void {
  if (!data.series) return
  const now = Date.now()
  seedDirect(qc, seriesDetailKey(seriesId), data.series, now, startedAt)
  seedDirect(qc, readerContinueKey(seriesId), data.continueAt ?? null, now, startedAt)
  if (data.lastPages !== undefined) seedDirect(qc, lastPagesKey(seriesId), data.lastPages, now, startedAt)
  if (data.readingStats !== undefined) seedDirect(qc, seriesReadingStatsKey(seriesId), data.readingStats, now, startedAt)
  if (data.scanStatus !== undefined) seedDirect(qc, upgradeScanStatusKey(seriesId), data.scanStatus, now, startedAt)
  if (data.animeResume !== undefined) seedDirect(qc, seriesAnimeResumeKey(seriesId), data.animeResume, now, startedAt)
  seedEntries(qc, now, startedAt, [
    [seriesFilesSummaryKey(seriesId), data.filesSummary],
    [seriesQueueKey(seriesId), data.queue],
    [QUEUE_PAUSE_KEY, data.queuePause],
    [SOURCES_KEY, data.sources],
    [UPGRADE_PROFILES_KEY, data.upgradeProfiles],
    [RATING_SETTINGS_KEY, data.ratings],
    [TAGS_KEY, data.tags],
    [seriesScrobbleKey(seriesId), data.scrobble],
    [seriesOutlookKey(seriesId), data.outlook],
    [SHORTLIST_IDS_KEY, data.shortlistIds],
    [sourceMappingsKey(seriesId), data.sourceMappings],
    [sourceNearMissesKey(seriesId), data.nearMisses],
    [sourceOrderKey(seriesId), data.sourceQuality],
    [SOURCE_PRIORITY_KEY, data.sourcePriority],
    [seriesConversionKey(seriesId), data.conversionHistory],
    [seriesRelatedKey(seriesId), data.related],
    [seriesSimilarKey(seriesId), data.similar],
    [seriesChapterSummaryKey(seriesId), data.chapterSummary],
  ])
  if (data.series.mangaBakaId != null && data.providerDetail) {
    seedDirect(qc, recommendationDetailKey(String(data.series.mangaBakaId)), data.providerDetail, now, startedAt)
  }
  qc.setQueryData(['series-page-bundle', seriesId], true, { updatedAt: now })
  preloadHeroImage(data.series.coverUrl)
}

const inflight = new Map<string, Promise<void>>()

function startBundle<T>(key: string | null, request: Promise<T | null>, apply: (data: T) => void): Promise<void> {
  const session = currentSession()
  const task = request
    .then((data) => { if (data && session === currentSession()) apply(data) })
    .finally(() => { if (key !== null && inflight.get(key) === task) inflight.delete(key) })
  if (key !== null) inflight.set(key, task)
  return task
}

const preloaded = <T,>(promise: Promise<Response | null>): Promise<T | null> =>
  promise.then((res) => readJsonOk<T>(res)).catch(() => null)

export async function hydratePreloadedBoot(qc: QueryClient): Promise<void> {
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
    void getInitialize().catch(() => {})
    bootTask = startBundle(null, preloaded<BootstrapPayload>(bootPromise), (data) => applyBootstrap(qc, data, startedAt))
      .catch(() => {})
      .finally(() => { bootSettled = true })
  }

  const routeTasks: Promise<void>[] = []
  if (homePromise) routeTasks.push(startBundle('home', preloaded<HomeBundlePayload>(homePromise), (d) => applyHomeBundle(qc, d, startedAt)))
  if (libraryPromise) routeTasks.push(startBundle('library', preloaded<LibraryBundlePayload>(libraryPromise), (d) => applyLibraryBundle(qc, d, startedAt)))
  if (discoverPromise) routeTasks.push(startBundle('discover', preloaded<DiscoverBrowsePayload>(discoverPromise), (d) => applyDiscoverBrowse(qc, d, 0, startedAt)))
  if (seriesPreload) {
    const { id, promise } = seriesPreload
    routeTasks.push(startBundle(`series:${id}`, preloaded<SeriesPagePayload>(promise), (d) => applySeriesPage(qc, id, d, startedAt)))
  }

  if (bootTask) await Promise.race([bootTask, new Promise<void>((r) => setTimeout(r, 250))])
  if (bootSettled && routeTasks.length > 0) {
    await Promise.race([Promise.all(routeTasks).catch(() => {}), new Promise<void>((r) => setTimeout(r, 150))])
  }
}

function loadBundle<T>(qc: QueryClient, key: string | null, path: string, apply: (data: T, startedAt: number) => void): Promise<void> {
  const active = key === null ? undefined : inflight.get(key)
  if (active) return active
  trackInvalidations(qc)
  const startedAt = Date.now()
  return startBundle(key, api<T>(path), (data) => apply(data, startedAt))
}

const loadSeriesPage = (qc: QueryClient, id: number) =>
  loadBundle<SeriesPagePayload>(qc, `series:${id}`, `/series/${id}/page`, (d, t) => applySeriesPage(qc, id, d, t))
const loadDiscoverBrowse = (qc: QueryClient, nonce: number) =>
  loadBundle<DiscoverBrowsePayload>(qc, nonce > 0 ? null : 'discover', `/recommendations/discover/browse${nonce > 0 ? '?refresh=true' : ''}`, (d, t) => applyDiscoverBrowse(qc, d, nonce, t))
const loadHomeBundle = (qc: QueryClient) =>
  loadBundle<HomeBundlePayload>(qc, 'home', '/home/bundle', (d, t) => applyHomeBundle(qc, d, t))
const loadLibraryBundle = (qc: QueryClient) =>
  loadBundle<LibraryBundlePayload>(qc, 'library', '/library/bundle', (d, t) => applyLibraryBundle(qc, d, t))

function prefetchIfStale(qc: QueryClient, queryKey: QueryKey | null, maxAgeMs: number, load: () => Promise<void>): Promise<void> {
  if (skipSpeculativeFetch()) return Promise.resolve()
  if (queryKey) {
    const existing = qc.getQueryState(queryKey)
    if (existing?.data !== undefined && Date.now() - existing.dataUpdatedAt < maxAgeMs) return Promise.resolve()
  }
  return load().catch(() => {})
}

export const prefetchSeriesPage = (qc: QueryClient, seriesId: number): Promise<void> =>
  !Number.isFinite(seriesId) || seriesId <= 0
    ? Promise.resolve()
    : prefetchIfStale(qc, ['series-page-bundle', seriesId], 30_000, () => loadSeriesPage(qc, seriesId))

export const prefetchDiscoverBrowse = (qc: QueryClient, refreshNonce = 0): Promise<void> =>
  prefetchIfStale(qc, refreshNonce === 0 ? ['discover-browse-bundle', 0] : null, 60_000, () => loadDiscoverBrowse(qc, refreshNonce))

export const prefetchHomeBundle = (qc: QueryClient): Promise<void> =>
  prefetchIfStale(qc, ['home-bundle'], 15_000, () => loadHomeBundle(qc))

export const prefetchLibraryBundle = (qc: QueryClient): Promise<void> =>
  prefetchIfStale(qc, ['library-bundle'], 30_000, () => loadLibraryBundle(qc))

function useBundleQuery(queryKey: QueryKey, load: () => Promise<void>, enabled: boolean, staleTime: number, meta: Record<string, unknown>): boolean {
  const query = useQuery({
    queryKey,
    queryFn: async () => { await load(); return true },
    enabled,
    staleTime,
    retry: false,
    meta,
  })
  return enabled && query.isPending
}

export function useSeriesPageBundle(seriesId: number): boolean {
  const qc = useQueryClient()
  const valid = Number.isFinite(seriesId) && seriesId > 0
  const hasPlaceholder = valid && (
    qc.getQueryData(seriesDetailKey(seriesId)) !== undefined ||
    (qc.getQueryData<SeriesDto[]>(SERIES_LIST_KEY)?.some((s) => s.id === seriesId) ?? false)
  )
  return useBundleQuery(['series-page-bundle', seriesId], () => loadSeriesPage(qc, seriesId), valid, 30_000, {
    silent: true, inlineNotFound: true, transitionCritical: !hasPlaceholder,
  })
}

export const seriesChapterSummaryKey = (seriesId: number) => ['chapters', seriesId, 'summary']
export const useSeriesChapterSummary = (seriesId: number, enabled = true) =>
  useApiQuery<SeriesChapterSummary>(seriesChapterSummaryKey(seriesId), `/series/${seriesId}/chapter-summary`, {
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    staleTime: 30_000,
    retry: false,
    meta: { silent: true },
  })

export function useDiscoverBrowseBundle(refreshNonce: number, enabled: boolean): boolean {
  const qc = useQueryClient()
  return useBundleQuery(['discover-browse-bundle', refreshNonce], () => loadDiscoverBrowse(qc, refreshNonce), enabled, 60 * 60 * 1000, { silent: true })
}

export function useHomeBundle(enabled: boolean): boolean {
  const qc = useQueryClient()
  return useBundleQuery(['home-bundle'], () => loadHomeBundle(qc), enabled, 30_000, { silent: true, transitionCritical: true })
}

export function useLibraryBundle(enabled: boolean): boolean {
  const qc = useQueryClient()
  const active = enabled && qc.getQueryData(SERIES_LIST_KEY) === undefined
  return useBundleQuery(['library-bundle'], () => loadLibraryBundle(qc), active, 30_000, { silent: true, transitionCritical: true })
}

export function usePrefetchRoutesDataOnHover() {
  const qc = useQueryClient()
  useEffect(() => {
    let timer = 0
    const targetOf = (target: EventTarget | null) => {
      const link = target instanceof Element ? target.closest('a[href]') : null
      if (!link) return null
      const href = link.getAttribute('href') ?? ''
      const m = /^\/series\/(\d+)$/.exec(href)
      if (m) return { link, run: () => void prefetchSeriesPage(qc, Number(m[1])) }
      if (href === '/discover' || href === '/discover/') return { link, run: () => void prefetchDiscoverBrowse(qc) }
      if (href === '/home' || href === '/home/') return { link, run: () => void prefetchHomeBundle(qc) }
      if (href === '/library' || href === '/library/') return { link, run: () => void prefetchLibraryBundle(qc) }
      return null
    }
    const isInternal = (e: PointerEvent, link: Element) => e.relatedTarget instanceof Node && link.contains(e.relatedTarget)
    const onOver = (e: PointerEvent) => {
      const hit = targetOf(e.target)
      if (!hit || isInternal(e, hit.link)) return
      window.clearTimeout(timer)
      timer = window.setTimeout(hit.run, 80)
    }
    const onOut = (e: PointerEvent) => {
      const hit = targetOf(e.target)
      if (hit && !isInternal(e, hit.link)) window.clearTimeout(timer)
    }
    const onDown = (e: PointerEvent) => { targetOf(e.target)?.run() }
    document.addEventListener('pointerover', onOver, { passive: true })
    document.addEventListener('pointerout', onOut, { passive: true })
    document.addEventListener('pointerdown', onDown, { passive: true })
    return () => {
      window.clearTimeout(timer)
      document.removeEventListener('pointerover', onOver)
      document.removeEventListener('pointerout', onOut)
      document.removeEventListener('pointerdown', onDown)
    }
  }, [qc])
}
