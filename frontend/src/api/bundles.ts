import type { InfiniteData, QueryClient, QueryFilters } from '@tanstack/react-query'
import { useEffect } from 'react'
import { hashKey, matchQuery, partialMatchKey, useQuery, useQueryClient } from '@tanstack/react-query'
import { api, currentSession, getInitialize, servedOffline, takePreload } from './client'
import { ME_QUERY_KEY, type Me } from './auth'
import { noteSignedInUser } from '../lib/pageState'
import { setConnectivity } from '../lib/connectivity'
import { SERIES_LOOKUP_KEY, type SeriesLookupRow } from './seriesLookup'
import {
  ANNOUNCEMENTS_KEY,
  DUMP_PROGRESS_KEY,
  HOME_POPULAR_KEY,
  HOME_RAIL_LIMIT,
  METADATA_SETTINGS_KEY,
  QUEUE_PAUSE_KEY,
  QUEUE_SUMMARY_KEY,
  ROOT_FOLDERS_KEY,
  SAVED_FILTERS_KEY,
  SERIES_LIST_KEY,
  SETUP_STATUS_KEY,
  SOURCE_PRIORITY_KEY,
  SOURCES_KEY,
  SYSTEM_STATUS_KEY,
  TAGS_KEY,
  UI_SETTINGS_KEY,
  UPDATE_STATUS_KEY,
  discoverCohortKey,
  discoverFeedKey,
  discoverGenresKey,
  discoverRailsKey,
  discoverRecentActivityKey,
  discoverSideInterestsKey,
  homeReadingKey,
  homeRecentlyAddedKey,
  progressSummaryKey,
  readingHeatmapKey,
  recommendationDetailKey,
  recommendationsKey,
  seriesDetailKey,
  seriesFilesSummaryKey,
  seriesQueueKey,
  type SeriesAfter,
  seriesAfterKey,
  seriesScrobbleKey,
  seriesSimilarKey,
  sourceMappingsKey,
  sourceNearMissesKey,
  type DiscoverRail,
  type MangaBakaDetail,
  type MetadataSettings,
  type RecommendationsResult,
  type UiSettings,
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
import { seriesStoryKey } from './seriesStory'
import { UPGRADE_PROFILES_KEY, sourceOrderKey, upgradeScanStatusKey } from './upgrades'
import { seriesOutlookKey } from './releases'
import { REWIND_CARD_KEY, type RewindCardDto } from './rewind'
import { seriesReadingStatsKey } from './seriesReadingStats'
import { seriesConversionKey } from './pageConversion'
import type { SeriesDto } from './types'
import { skipSpeculativeFetch } from '../lib/routePreload'
import { recordBootPayload, trackBootInFlight } from '../lib/pwa/serviceWorker'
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
  pendingRequests?: unknown
}

interface HomeBundlePayload {
  reading?: unknown
  /** The lead Continue card's Last pages; `pages` null when there are none (the endpoint's 204). */
  leadLastPages?: { seriesId: number; pages: LastPagesDto | null } | null
  recentlyAdded?: unknown
  fromAnime?: unknown
  popular?: DiscoverRail[] | null
  recommended?: RecommendationsResult | null
  heatmap?: unknown
  following?: FollowedCreators | null
  followingFeed?: unknown
  shortlistIds?: ShortlistIdsResponse | null
  rewindCard?: RewindCardDto | null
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
  /** Null when nothing in the series has been read or none of it is on disk (the endpoint's 204). */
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
  story?: unknown
  similar?: unknown
  chapterSummary?: SeriesChapterSummary | null
  /** Null on a series that isn't finished, or with nothing to suggest after it. */
  after?: SeriesAfter | null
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

async function readJsonOkWithOffline<T>(res: Response | null): Promise<{ data: T; offline: boolean } | null> {
  if (!res || !res.ok) return null
  const offline = servedOffline(res)
  if (offline) setConnectivity('offline')
  const text = await res.text()
  if (!text) return null
  try {
    return { data: JSON.parse(text) as T, offline }
  } catch {
    return null
  }
}

async function readJsonOk<T>(res: Response | null): Promise<T | null> {
  const result = await readJsonOkWithOffline<T>(res)
  return result ? result.data : null
}

type Invalidation = { at: number; filters: QueryFilters | undefined }

const invalidations = new WeakMap<QueryClient, Invalidation[]>()
/** Longer than any bundle request stays in flight. */
const INVALIDATION_MEMORY_MS = 5 * 60_000

/**
 * Records every invalidation and removal with its filters, so a bundle that started earlier never
 * seeds a key changed since: also a key with no query yet, or one already invalidated, which emit
 * no cache event.
 */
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
    // No query to test a predicate or state filter against: assume it matched.
    if (!filters.queryKey) return true
    if (filters.exact ? hashKey(filters.queryKey) === hashKey(queryKey) : partialMatchKey(queryKey, filters.queryKey)) {
      return true
    }
  }
  return false
}

function seedDirect(
  qc: QueryClient,
  queryKey: readonly unknown[],
  value: unknown,
  updatedAt: number,
  startedAt: number,
) {
  const query = qc.getQueryCache().find({ queryKey, exact: true })
  if (query && query.state.dataUpdatedAt > startedAt) return
  if (invalidatedSince(qc, queryKey, startedAt)) return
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
  seedIfPresent(qc, UI_SETTINGS_KEY, data.ui, now, startedAt)
  seedIfPresent(qc, METADATA_SETTINGS_KEY, data.metadata, now, startedAt)
  seedIfPresent(qc, SETUP_STATUS_KEY, data.setup, now, startedAt)
  seedIfPresent(qc, SHORTCUTS_KEY, data.shortcuts, now, startedAt)
  seedIfPresent(qc, ANNOUNCEMENTS_KEY, data.announcements, now, startedAt)
  seedIfPresent(qc, INBOX_UNREAD_KEY, data.unreadCount, now, startedAt)
  seedIfPresent(qc, QUEUE_SUMMARY_KEY, data.queueSummary, now, startedAt)
  seedIfPresent(qc, SYSTEM_STATUS_KEY, data.systemStatus, now, startedAt)
  seedIfPresent(qc, UPDATE_STATUS_KEY, data.updateStatus, now, startedAt)
  seedIfPresent(qc, progressSummaryKey(), data.progressSummary, now, startedAt)
  seedIfPresent(qc, READER_USED_KEY, data.readerUsed, now, startedAt)
  seedIfPresent(qc, ROOT_FOLDERS_KEY, data.rootFolders, now, startedAt)
  seedIfPresent(qc, SERIES_LOOKUP_KEY, data.seriesLookup, now, startedAt)
  if (data.customRails !== undefined && data.customRails !== null) {
    seedDirect(qc, CUSTOM_RAILS_KEY, data.customRails, now, startedAt)
  }
  if (data.me.isAdmin) {
    seedIfPresent(qc, DUMP_PROGRESS_KEY, data.dumpProgress, now, startedAt)
    if (!data.me.singleUser) {
      seedIfPresent(qc, PENDING_REQUEST_COUNT_KEY, data.pendingRequests, now, startedAt)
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
  seedIfPresent(qc, homeReadingKey(HOME_RAIL_LIMIT), data.reading, now, startedAt)
  if (data.leadLastPages) {
    seedDirect(qc, lastPagesKey(data.leadLastPages.seriesId), data.leadLastPages.pages ?? null, now, startedAt)
  }
  seedIfPresent(qc, homeRecentlyAddedKey(HOME_RAIL_LIMIT), data.recentlyAdded, now, startedAt)
  seedIfPresent(qc, HOME_FROM_ANIME_KEY, data.fromAnime, now, startedAt)
  seedIfPresent(qc, HOME_POPULAR_KEY, data.popular, now, startedAt)
  if (data.recommended) {
    const infinite: InfiniteData<RecommendationsResult, { page: number; poolVersion: string | undefined; cursor: number | undefined }> = {
      pages: [data.recommended],
      pageParams: [{ page: 0, poolVersion: undefined, cursor: undefined }],
    }
    seedDirect(qc, recommendationsKey({}), infinite, now, startedAt)
  }
  seedIfPresent(qc, readingHeatmapKey(undefined, 42), data.heatmap, now, startedAt)
  seedIfPresent(qc, FOLLOWED_CREATORS_KEY, data.following, now, startedAt)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 20)
    if (req) seedDirect(qc, discoverFeedKey(req), data.followingFeed, now, startedAt)
  }
  seedIfPresent(qc, SHORTLIST_IDS_KEY, data.shortlistIds, now, startedAt)
  seedIfPresent(qc, REWIND_CARD_KEY, data.rewindCard, now, startedAt)
  qc.setQueryData(['home-bundle'], true, { updatedAt: now })
  const leadCover = (data.reading as { continueReading?: Array<{ coverUrl?: string | null }> } | undefined)
    ?.continueReading?.[0]?.coverUrl
  preloadHeroImage(leadCover)
}

function applyLibraryBundle(qc: QueryClient, data: LibraryBundlePayload, startedAt: number): void {
  const now = Date.now()
  seedIfPresent(qc, SERIES_LIST_KEY, data.series, now, startedAt)
  seedIfPresent(qc, SAVED_FILTERS_KEY, data.filters, now, startedAt)
  seedIfPresent(qc, TAGS_KEY, data.tags, now, startedAt)
  seedIfPresent(qc, RATING_SETTINGS_KEY, data.ratings, now, startedAt)
  seedIfPresent(qc, SOURCES_KEY, data.sources, now, startedAt)
  seedIfPresent(qc, UPGRADE_PROFILES_KEY, data.upgradeProfiles, now, startedAt)
  qc.setQueryData(['library-bundle'], true, { updatedAt: now })
}

function applyDiscoverBrowse(qc: QueryClient, data: DiscoverBrowsePayload, refreshNonce: number, startedAt: number): void {
  const now = Date.now()
  if (data.recentIncluded && data.recent !== undefined) {
    seedDirect(qc, discoverRecentActivityKey(refreshNonce), data.recent, now, startedAt)
  }
  if (data.sideInterests !== undefined && data.sideInterests !== null) {
    seedDirect(qc, discoverSideInterestsKey(refreshNonce), data.sideInterests, now, startedAt)
  }
  if (data.cohortIncluded && data.cohort !== undefined) {
    seedDirect(qc, discoverCohortKey({}), data.cohort, now, startedAt)
  }
  seedIfPresent(qc, discoverRailsKey(refreshNonce), data.rails, now, startedAt)
  seedIfPresent(qc, discoverGenresKey(refreshNonce), data.genres, now, startedAt)
  seedIfPresent(qc, FOLLOWED_CREATORS_KEY, data.following, now, startedAt)
  if (data.following?.creators?.length && data.followingFeed !== undefined && data.followingFeed !== null) {
    const req = followingFeedRequest(data.following.creators, 40)
    if (req) seedDirect(qc, discoverFeedKey(req), data.followingFeed, now, startedAt)
  }
  seedIfPresent(qc, SHORTLIST_IDS_KEY, data.shortlistIds, now, startedAt)
  qc.setQueryData(['discover-browse-bundle', refreshNonce], true, { updatedAt: now })
}

function applySeriesPage(qc: QueryClient, seriesId: number, data: SeriesPagePayload, startedAt: number): void {
  const now = Date.now()
  if (!data.series) return
  seedDirect(qc, seriesDetailKey(seriesId), data.series, now, startedAt)
  seedDirect(qc, readerContinueKey(seriesId), data.continueAt ?? null, now, startedAt)
  if (data.lastPages !== undefined) seedDirect(qc, lastPagesKey(seriesId), data.lastPages, now, startedAt)
  if (data.readingStats !== undefined) seedDirect(qc, seriesReadingStatsKey(seriesId), data.readingStats, now, startedAt)
  seedIfPresent(qc, seriesFilesSummaryKey(seriesId), data.filesSummary, now, startedAt)
  seedIfPresent(qc, seriesQueueKey(seriesId), data.queue, now, startedAt)
  seedIfPresent(qc, QUEUE_PAUSE_KEY, data.queuePause, now, startedAt)
  seedIfPresent(qc, SOURCES_KEY, data.sources, now, startedAt)
  seedIfPresent(qc, UPGRADE_PROFILES_KEY, data.upgradeProfiles, now, startedAt)
  seedIfPresent(qc, RATING_SETTINGS_KEY, data.ratings, now, startedAt)
  seedIfPresent(qc, TAGS_KEY, data.tags, now, startedAt)
  seedIfPresent(qc, seriesScrobbleKey(seriesId), data.scrobble, now, startedAt)
  seedIfPresent(qc, seriesOutlookKey(seriesId), data.outlook, now, startedAt)
  if (data.scanStatus !== undefined) seedDirect(qc, upgradeScanStatusKey(seriesId), data.scanStatus, now, startedAt)
  seedIfPresent(qc, SHORTLIST_IDS_KEY, data.shortlistIds, now, startedAt)
  seedIfPresent(qc, sourceMappingsKey(seriesId), data.sourceMappings, now, startedAt)
  seedIfPresent(qc, sourceNearMissesKey(seriesId), data.nearMisses, now, startedAt)
  seedIfPresent(qc, sourceOrderKey(seriesId), data.sourceQuality, now, startedAt)
  seedIfPresent(qc, SOURCE_PRIORITY_KEY, data.sourcePriority, now, startedAt)
  if (data.conversionHistory !== undefined && data.conversionHistory !== null) {
    seedDirect(qc, seriesConversionKey(seriesId), data.conversionHistory, now, startedAt)
  }
  if (data.animeResume !== undefined) seedDirect(qc, seriesAnimeResumeKey(seriesId), data.animeResume, now, startedAt)
  if (data.series.mangaBakaId != null && data.providerDetail) {
    seedDirect(qc, recommendationDetailKey(String(data.series.mangaBakaId)), data.providerDetail, now, startedAt)
  }
  seedIfPresent(qc, seriesStoryKey(seriesId), data.story, now, startedAt)
  seedIfPresent(qc, seriesSimilarKey(seriesId), data.similar, now, startedAt)
  seedIfPresent(qc, seriesChapterSummaryKey(seriesId), data.chapterSummary, now, startedAt)
  if (data.after !== undefined) seedDirect(qc, seriesAfterKey(seriesId), data.after, now, startedAt)
  qc.setQueryData(['series-page-bundle', seriesId], true, { updatedAt: now })
  preloadHeroImage(data.series.coverUrl)
}

const inflight = new Map<string, Promise<void>>()

/**
 * Seeds the cache from one bundle request, only for the session that asked, and registers it under
 * `key` so a mounting hook joins it instead of asking again. A null key runs without registering.
 */
function startBundle<T>(key: string | null, request: Promise<T | null>, apply: (data: T) => void): Promise<void> {
  const session = currentSession()
  const task: Promise<void> = request
    .then((data) => {
      if (data && session === currentSession()) apply(data)
    })
    .finally(() => {
      if (key !== null && inflight.get(key) === task) inflight.delete(key)
    })
  if (key !== null) inflight.set(key, task)
  return task
}

function preloaded<T>(promise: Promise<Response | null>): Promise<T | null> {
  return promise.then((res) => readJsonOk<T>(res)).catch(() => null)
}

/**
 * Consumes preloaded boot requests started by `theme-init.js` (before main JS finished loading)
 * and hydrates the React Query cache so the first render skips the serial boot waterfall.
 * Bounded so a slow server or proxy never leaves the app on a blank screen before React mounts.
 */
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
    // Consume the preloaded /initialize.json in parallel so the first post-boot api() call does not wait on it.
    const initTask = getInitialize().catch(() => {})
    // A failed bootstrap falls back to individual queries on offline or auth error.
    bootTask = startBundle(
      null,
      bootPromise.then((res) => readJsonOkWithOffline<BootstrapPayload>(res)).catch(() => null),
      ({ data, offline }) => {
        if (applyBootstrap(qc, data, startedAt) && !offline && data.me) {
          recordBootPayload(data.me.id, data.me, data)
        }
      },
    )
      .catch(() => {})
      .finally(() => {
        bootSettled = true
      })
    trackBootInFlight(Promise.all([initTask, bootTask]))
  }

  // Route bundles run in parallel and seed the cache as soon as they land; registered so mounting
  // hooks join them.
  const routeTasks: Promise<void>[] = []
  if (homePromise) {
    routeTasks.push(startBundle('home', preloaded<HomeBundlePayload>(homePromise), (data) => applyHomeBundle(qc, data, startedAt)))
  }
  if (libraryPromise) {
    routeTasks.push(
      startBundle('library', preloaded<LibraryBundlePayload>(libraryPromise), (data) => applyLibraryBundle(qc, data, startedAt)),
    )
  }
  if (discoverPromise) {
    routeTasks.push(
      startBundle('discover', preloaded<DiscoverBrowsePayload>(discoverPromise), (data) =>
        applyDiscoverBrowse(qc, data, 0, startedAt),
      ),
    )
  }
  if (seriesPreload) {
    const { id, promise } = seriesPreload
    routeTasks.push(
      startBundle(`series:${id}`, preloaded<SeriesPagePayload>(promise), (data) => applySeriesPage(qc, id, data, startedAt)),
    )
  }

  if (bootTask) {
    await Promise.race([bootTask, new Promise<void>((r) => setTimeout(r, 250))])
  }
  if (bootSettled && routeTasks.length > 0) {
    // Wait briefly so a fast local/LAN response lands before first render without stalling on slow networks.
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

function loadSeriesPage(qc: QueryClient, seriesId: number): Promise<void> {
  return loadBundle<SeriesPagePayload>(qc, `series:${seriesId}`, `/series/${seriesId}/page`, (data, startedAt) =>
    applySeriesPage(qc, seriesId, data, startedAt),
  )
}

function loadDiscoverBrowse(qc: QueryClient, refreshNonce: number): Promise<void> {
  const refresh = refreshNonce > 0
  return loadBundle<DiscoverBrowsePayload>(
    qc,
    refresh ? null : 'discover',
    `/recommendations/discover/browse${refresh ? '?refresh=true' : ''}`,
    (data, startedAt) => applyDiscoverBrowse(qc, data, refreshNonce, startedAt),
  )
}

function loadHomeBundle(qc: QueryClient): Promise<void> {
  return loadBundle<HomeBundlePayload>(qc, 'home', '/home/bundle', (data, startedAt) => applyHomeBundle(qc, data, startedAt))
}

function loadLibraryBundle(qc: QueryClient): Promise<void> {
  return loadBundle<LibraryBundlePayload>(qc, 'library', '/library/bundle', (data, startedAt) =>
    applyLibraryBundle(qc, data, startedAt),
  )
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
    (qc.getQueryData(seriesDetailKey(seriesId)) !== undefined ||
      (qc.getQueryData<SeriesDto[]>(SERIES_LIST_KEY)?.some((s) => s.id === seriesId) ?? false))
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

export const seriesChapterSummaryKey = (seriesId: number) => ['chapters', seriesId, 'summary']

export function useSeriesChapterSummary(seriesId: number, enabled = true) {
  const valid = Number.isFinite(seriesId) && seriesId > 0
  return useQuery<SeriesChapterSummary>({
    queryKey: seriesChapterSummaryKey(seriesId),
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
  const hasSeries = qc.getQueryData(SERIES_LIST_KEY) !== undefined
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
