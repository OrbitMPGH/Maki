import { useEffect, useMemo, useRef } from 'react'
import {
  keepPreviousData,
  useInfiniteQuery,
  useMutation,
  useQuery,
  useQueryClient,
  type InfiniteData,
  type QueryClient,
} from '@tanstack/react-query'
import { msg, t } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { ApiError, api, apiDelete, apiPost, apiPut, getInitialize, qs, xsrfHeader } from './client'
import { invalidateAll, useApiMutation, useApiQuery, useOptimisticMutation, useSeriesMutation } from './queryHelpers'
import { STATUS_STALE_MS } from './health'
import { useSaveSettingsRecord } from './settingsRecord'
import { useAuth } from '../auth/AuthProvider'
import { useHubConnected } from './signalr'
import type { AnimeResume } from './animeResume'
import { affectedKeys } from './recommendationFeedback'
import type { RequestSummaryDto, SourceReliabilityDto } from './stats'
import type { IncognitoMode } from '../components/ui/incognito'
import type { ReadingStatus } from '../components/ui/status'
import type { ReleaseParsedDto } from './upgrades'
import type { SeriesQueueChapterDto } from './queuePatch'
import { obtainedCount } from '../lib/chapterCounts'
import { optimistic, optimisticMerge, optimisticSeries } from './optimistic'
import { refreshMintProofOn } from './auth'
import { activeSeries } from '../lib/series'
import { isProvisional, ratesProvisionally } from '../lib/rating'
import { askSoFarSync } from '../lib/soFarSyncAsk'
import type {
  AddSeriesRequest, ArchivePreview, ArchiveSeriesRequest, ArchiveSeriesResponse,
  BulkArchiveSeriesRequest, BulkArchiveSeriesResponse, RestoreSeriesRequest, RestoreSeriesResponse,
  ChapterDto, LocalizedTitle, CompareSnapshot, ImportListRunResponse, ImportListsStatusDto,
  ImportListTrackerPrefs, MetadataLink, MetadataSearchResult, NotificationDto,
  NotificationProviderDescriptor, NotificationRequest, LibraryFilterSpec, ImportDecision,
  ImportDecisionResultDto, QueueFailedAction, QueuePauseDto, QueueEtaDto, QueuePauseRequest,
  QueueFailureGroupDto, QueueHistoryDto, QueueHistoryGroupsDto, QueueHistoryStatusFilter,
  QueueItemDto, QueueSummaryDto, TorrentImportPlanDto, RootFolder, SavedFilterDto,
  SeriesDto, SeriesFileDto, SeriesFilesSummaryDto, SeriesScrobbleDto,
  SourceMappingDto, SourceNearMissDto, TagDto, UpdateSettingsDto, UpdateStatusDto, HostInfoDto,
} from './types'

const affectedKeyTuples = affectedKeys.map((k) => [k] as const)

export const SERIES_LIST_KEY = ['series'] as const
export const useSeries = (enabled = true) =>
  useApiQuery<SeriesDto[]>(SERIES_LIST_KEY, '/series', { staleTime: 30_000, enabled })

export const missingCount = (s: SeriesDto): number =>
  (s.wantedChapterCount || s.knownChapterCount || 0) - obtainedCount(s)

export interface LibraryStats {
  total: number
  monitored: number
  downloaded: number
  missing: number
  inQueue: number
  read: number | null
}

export function useLibraryStats(enabled = true): LibraryStats {
  const { data: series } = useSeries(enabled)
  return useMemo(() => {
    const list = activeSeries(series ?? [])
    let downloaded = 0, missing = 0, monitored = 0, inQueue = 0, read = 0
    let tracked = false
    for (const s of list) {
      downloaded += s.chapterFileCount
      missing += Math.max(0, missingCount(s))
      if (s.monitored) monitored++
      inQueue += s.queuedCount + s.downloadingCount
      if (s.readChapterCount != null) { tracked = true; read += s.readChapterCount }
    }
    return { total: list.length, monitored, downloaded, missing, inQueue, read: tracked ? read : null }
  }, [series])
}

export { useHasLibrary, useLibraryCoverLookup, useSeriesIdLookup } from './seriesLookup'

const pendingSince = new Map<number, number>()

function pendingPollInterval(id: number, pending: boolean): number | false {
  if (!pending) { pendingSince.delete(id); return false }
  const now = Date.now()
  const since = pendingSince.get(id) ?? now
  pendingSince.set(id, since)
  const waited = now - since
  return waited < 60_000 ? 3000 : waited < 5 * 60_000 ? 15_000 : 60_000
}

export const seriesDetailKey = (id: number) => ['series', id]

export function useSeriesDetail(id: number, enabled = true) {
  const qc = useQueryClient()
  return useApiQuery<SeriesDto>(seriesDetailKey(id), `/series/${id}`, {
    meta: { inlineNotFound: true, transitionCritical: true },
    enabled: enabled && Number.isFinite(id) && id > 0,
    placeholderData: () => qc.getQueryData<SeriesDto[]>(['series'])?.find((s) => s.id === id),
    refetchInterval: (q) => pendingPollInterval(id, Boolean(q.state.data?.sourceMatchPending || q.state.data?.importLinkPending)),
  })
}

export const useMetadataSearch = (query: string) =>
  useQuery({
    queryKey: ['metadata-search', query],
    queryFn: ({ signal }) => api<MetadataSearchResult[]>(`/search/metadata?query=${encodeURIComponent(query)}`, { signal }),
    enabled: query.trim().length > 1,
    staleTime: 5 * 60 * 1000,
  })

export interface RecommendationItem {
  providerId: string
  title: string
  coverUrl: string | null
  thumbUrl: string | null
  thumbUrlHiDpi: string | null
  thumbHash?: string | null
  year: number | null
  description: string | null
  status: string
  rating: number | null
  totalChapters: number | null
  matchedGenres: string[]
  matchedTags: string[]
  authorMatch: boolean
  relationKind: string | null
  relatedToTitle: string | null
  becauseOfTitle: string | null
  coRecommended?: boolean
  coRead?: boolean
  tasteMatch?: boolean
  coReadWithTitle?: string | null
  relatedToId?: string | null
  becauseOfId?: string | null
  coReadWithId?: string | null
  relatedToThumbUrl?: string | null
  becauseOfThumbUrl?: string | null
  coReadWithThumbUrl?: string | null
  climb?: number | null
  franchiseId?: number | null
}

export const recommendationStub = (providerId: string): RecommendationItem => ({
  providerId, title: '', coverUrl: null, thumbUrl: null, thumbUrlHiDpi: null,
  year: null, description: null, status: '', rating: null, totalChapters: null,
  matchedGenres: [], matchedTags: [], authorMatch: false,
  relationKind: null, relatedToTitle: null, becauseOfTitle: null,
})

export interface RecommendationsResult {
  related: RecommendationItem[]
  similar: RecommendationItem[]
  generatedAt: string
  page: number
  hasMore: boolean
  poolVersion?: string | null
  restartRequired?: boolean
  totalSimilar?: number
  nextCursor?: number | null
}

export interface RecommendationFilters {
  yearMin?: number | null
  yearMax?: number | null
  types?: string[]
  statuses?: string[]
  minRating?: number | null
  genres?: string[]
  minChapters?: number | null
  maxChapters?: number | null
  tags?: string[]
  contentRatings?: string[]
  rules?: CatalogueRule[]
  credits?: CatalogueCredit[]
}

export interface CatalogueCredit { name: string; role?: 'author' | 'artist' | 'studio' | null }

export interface CatalogueTerm {
  kind: 'genre' | 'tag'
  name: string
  subtags?: boolean
  central?: boolean
  level?: 'defining' | 'core' | null
}

export type RuleMode = 'all' | 'any' | 'none'
export interface CatalogueRule { mode: RuleMode; terms: CatalogueTerm[] }

export interface RecommendationRequest {
  seedIds?: number[]
  filters?: RecommendationFilters
  obscurity?: number
  diversity?: number
  refresh?: boolean
}

export interface RecommendationApplyState {
  recommendationFilters: RecommendationFilters
  seeds?: { id: number; title: string | null }[]
  source: 'taste-profile' | 'custom-rail'
  obscurity?: number
  diversity?: number
}

export interface TasteMember {
  seriesId: number
  title: string
  coverUrl: string | null
  mangaBakaId: number
}

export interface TasteGroup {
  label: string
  tags: string[]
  size: number
  share: number
  coherence: number
  examples: TasteMember[]
  seedIds: number[]
  picks: RecommendationItem[]
}

export interface TasteDriftPoint {
  bucket: string
  seriesCount: number
  similarityToStart: number
  similarityToPrevious: number
  distinctiveTags: string[]
  example: TasteMember | null
  examples: TasteMember[]
}

export interface TasteShelfPick {
  seriesId: number
  title: string
  coverUrl: string | null
  mangaBakaId: number
  fit: number
  reason: string | null
  reasonCount: number
  fromRecommendation: boolean
  onHold: boolean
  resumeAt: number | null
  ready: boolean
  nextChapterId?: number | null
}

export interface TasteSideLane {
  type: string | null
  bucket: 'action' | 'romance' | 'other'
  read: number
  owned: number
  examples: TasteMember[]
  seedIds: number[]
}

export interface TasteInsights {
  groups: TasteGroup[]
  groupsUnavailable: string | null
  oddOneOut: TasteMember | null
  oddOneOutSimilarity: number | null
  drift: TasteDriftPoint[]
  driftUnavailable: string | null
  covered: number
  total: number
  unavailable: string | null
  generatedAt: string
  shelfPicks?: TasteShelfPick[] | null
  sideLanes?: TasteSideLane[] | null
}

const refreshQ = (nonce: number, sep = '?') => (nonce > 0 ? `${sep}refresh=true` : '')

export const useTasteInsights = (view: TasteView, refreshNonce = 0, enabled = true) =>
  useApiQuery<TasteInsights>(
    ['taste-insights', view, refreshNonce],
    `/recommendations/taste-insights?view=${view}${refreshQ(refreshNonce, '&')}`,
    { enabled, staleTime: 30 * 60 * 1000, retry: false, placeholderData: keepPreviousData },
  )

export interface BehaviourSeries {
  seriesId: number
  title: string
  coverUrl: string | null
  value: string
  measure: number
}

export interface ReadingBehaviour {
  seriesStarted: number
  seriesFinished: number
  finishRate: number | null
  medianStopPoint: number | null
  medianSecondsPerChapter: number | null
  timedChapters: number
  chaptersRead: number
  readingDays: number
  medianChaptersPerReadingDay: number | null
  biggestDayCount: number | null
  biggestDay: string | null
  savoured: BehaviourSeries[]
  devoured: BehaviourSeries[]
  abandoned: BehaviourSeries[]
  stopPointHistogram: number[]
  generatedAt: string
  length?: LengthSweetSpot | null
  binge?: BingeHabit | null
  paceByFormat?: FormatPace[] | null
}

export interface LengthSweetSpot {
  finished: number
  stalled: number
  finishedCount: number
  stalledCount: number
}

export interface BingeExample {
  seriesId: number
  title: string
  coverUrl: string | null
  chapters: number
  activeDays: number
  spanDays: number
  perDay: number[]
}

export interface BingeHabit { series: number; binged: number; examples: BingeExample[] }

export interface FormatPace {
  format: 'paged' | 'strip'
  medianSeconds: number
  timedChapters: number
  savoured: BehaviourSeries[]
  devoured: BehaviourSeries[]
}

export const useReadingBehaviour = (refreshNonce = 0, enabled = true) =>
  useApiQuery<ReadingBehaviour>(
    ['reading-behaviour', refreshNonce],
    `/recommendations/reading-behaviour${refreshQ(refreshNonce)}`,
    { enabled, staleTime: 30 * 60 * 1000, retry: false },
  )

export interface TasteFacet {
  name: string
  weight: number
  share: number
  support: number
  overIndexShelf: number | null
  overIndexCatalogue: number | null
}

export interface TasteSeriesRef { seriesId: number; title: string; coverUrl: string | null }

export interface TasteUnderFacet {
  name: string
  isGenre: boolean
  owned: number
  read: number
  ratio: number
  unread: number
  examples: TasteSeriesRef[]
}

export interface TasteDeepCut extends TasteSeriesRef { rank: number }

export interface TastePopularity {
  read: number[]
  shelf: number[]
  readRanked: number
  shelfRanked: number
  deepCuts: TasteDeepCut[]
}

export interface TasteYearFacet { year: number; weight: number; share: number }

export interface TasteProfile {
  creators: TasteFacet[]
  genres: TasteFacet[]
  tags: TasteFacet[]
  types: TasteFacet[]
  years: TasteYearFacet[]
  seriesCount: number
  libraryCount: number
  catalogueBaselineAvailable: boolean
  catalogueBaselineSource: 'readers' | 'popularity' | null
  generatedAt: string
  underRead?: TasteUnderFacet[] | null
  popularity?: TastePopularity | null
}

export type TasteView = 'read' | 'shelf'
export const useTasteProfile = (view: TasteView, refreshNonce = 0, enabled = true) =>
  useApiQuery<TasteProfile>(
    ['taste-profile', view, refreshNonce],
    `/recommendations/taste-profile?view=${view}${refreshQ(refreshNonce, '&')}`,
    { enabled, staleTime: 30 * 60 * 1000, retry: false, placeholderData: keepPreviousData },
  )

const REFRESHED_REQUESTS = new Set<string>()

export const recommendationsKey = (identity: Omit<RecommendationRequest, 'refresh'>) =>
  ['recommendations', identity] as const

export function useRecommendations(request: RecommendationRequest, enabled = true, keepPrevious = false) {
  const client = useQueryClient()
  const { refresh, ...identity } = request
  const identityKey = JSON.stringify(identity)
  const queryKey = useMemo(
    () => recommendationsKey(JSON.parse(identityKey) as Omit<RecommendationRequest, 'refresh'>),
    [identityKey],
  )
  const query = useInfiniteQuery({
    queryKey,
    queryFn: ({ pageParam, signal }) => {
      const bust = pageParam.page === 0 && refresh === true && !REFRESHED_REQUESTS.has(identityKey)
      if (bust) REFRESHED_REQUESTS.add(identityKey)
      return apiPost<RecommendationsResult>(
        '/recommendations',
        { ...identity, page: pageParam.page, poolVersion: pageParam.poolVersion, cursor: pageParam.cursor, refresh: bust },
        { signal },
      )
    },
    initialPageParam: {
      page: 0,
      poolVersion: undefined as string | undefined,
      cursor: undefined as number | undefined,
    },
    getNextPageParam: (last) =>
      last?.hasMore ? { page: last.page + 1, poolVersion: last.poolVersion ?? undefined, cursor: last.nextCursor ?? undefined } : undefined,
    select: (data) => {
      const restart = data.pages.findLastIndex((page) => page?.restartRequired)
      return restart <= 0 ? data : { pages: data.pages.slice(restart), pageParams: data.pageParams.slice(restart) }
    },
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
    placeholderData: keepPrevious ? keepPreviousData : undefined,
  })

  useEffect(() => {
    const raw = client.getQueryData<
      InfiniteData<RecommendationsResult, { page: number; poolVersion: string | undefined; cursor: number | undefined }>
    >(queryKey)
    if (!raw) return
    const restart = raw.pages.findLastIndex((page) => page?.restartRequired)
    if (restart <= 0) return
    client.setQueryData(queryKey, {
      pages: raw.pages.slice(restart),
      pageParams: [{ page: 0, poolVersion: undefined, cursor: undefined }, ...raw.pageParams.slice(restart + 1)],
    })
  }, [client, queryKey, query.dataUpdatedAt])

  useEffect(() => () => {
    const entry = client.getQueryCache().find({ queryKey })
    if (!entry?.isStale()) return
    const raw = entry.state.data as InfiniteData<RecommendationsResult, unknown> | undefined
    if (!raw || !Array.isArray(raw.pages) || raw.pages.length <= 1) return
    client.setQueryData(queryKey, {
      pages: raw.pages.slice(0, 1),
      pageParams: Array.isArray(raw.pageParams) ? raw.pageParams.slice(0, 1) : raw.pageParams,
    })
  }, [client, queryKey])

  return query
}

export interface DiscoverRail {
  key: string
  title: string
  feed: string
  genre: string | null
  items: RecommendationItem[]
  subtitle?: string | null
  seedIds?: number[] | null
  filters?: RecommendationFilters | null
  seed?: DiscoverSeedState | null
  sort?: BrowseSort
  excludeOwned?: boolean
  excludeInteracted?: boolean
  releasedWithinMonths?: number
  groups?: DiscoverCohortGroup[] | null
}

export interface DiscoverCohortGroup {
  key: number
  weight: number
  seedIds: number[]
  shared: number
  members: { id: string; share: number }[]
}

export interface DiscoverSeedState {
  title: string
  chaptersRead: number
  chaptersAvailable: number
  state: 'reading' | 'caught-up' | 'finished'
}

export interface DiscoverFeedRequest {
  feed: string
  genre?: string | null
  filters?: RecommendationFilters
  limit?: number
  offset?: number
  sort?: BrowseSort
  excludeOwned?: boolean
  excludeInteracted?: boolean
  releasedWithinMonths?: number
}

export type BrowseSort = 'popular' | 'rating' | 'newest' | 'oldest'
export const BROWSE_SORTS: { value: BrowseSort; label: MessageDescriptor }[] = [
  { value: 'popular', label: msg`Most popular` },
  { value: 'rating', label: msg`Top rated` },
  { value: 'newest', label: msg`Newest` },
  { value: 'oldest', label: msg`Oldest` },
]

export const discoverRailsKey = (refreshNonce: number, rail?: string) =>
  rail ? ['discover-rails', refreshNonce, rail] : ['discover-rails', refreshNonce]

export const useDiscover = (refreshNonce = 0, enabled = true, rail?: string) =>
  useApiQuery<DiscoverRail[]>(
    discoverRailsKey(refreshNonce, rail),
    `/recommendations/discover${qs({ refresh: refreshNonce > 0 ? 'true' : undefined, rail })}`,
    { enabled, staleTime: 60 * 60 * 1000, retry: false },
  )

export const discoverRecentActivityKey = (refreshNonce: number) => ['discover-recent-activity', refreshNonce]
export const useDiscoverRecentActivity = (refreshNonce = 0, enabled = true) =>
  useApiQuery<DiscoverRail | null>(
    discoverRecentActivityKey(refreshNonce),
    `/recommendations/discover/recent${refreshQ(refreshNonce)}`,
    { enabled, staleTime: 60 * 60 * 1000, retry: false, meta: { silent: true } },
  )

export const discoverSideInterestsKey = (refreshNonce: number) => ['discover-side-interests', refreshNonce]
export const useDiscoverSideInterests = (refreshNonce = 0, enabled = true) =>
  useApiQuery<DiscoverRail[]>(
    discoverSideInterestsKey(refreshNonce),
    `/recommendations/discover/side-interests${refreshQ(refreshNonce)}`,
    { enabled, staleTime: 60 * 60 * 1000, retry: false, meta: { silent: true } },
  )

export const READER_COHORT_FEED = 'ReaderCohorts'

type DiscoverCohortRequest = { filters?: RecommendationFilters; limit?: number; cohort?: number | null }

export const discoverCohortKey = (request: DiscoverCohortRequest | null) => ['discover-cohort', request]
export const useDiscoverCohort = (request: DiscoverCohortRequest | null, enabled = true, keepPrevious = false) =>
  useQuery({
    queryKey: discoverCohortKey(request),
    queryFn: () => apiPost<DiscoverRail | null>('/recommendations/discover/cohort', request ?? {}),
    enabled: enabled && request != null,
    staleTime: 30 * 60 * 1000,
    retry: false,
    ...(keepPrevious ? { placeholderData: keepPreviousData } : {}),
    meta: { silent: true },
  })

export const discoverGenresKey = (refreshNonce: number) => ['discover-genres', refreshNonce]
export const useDiscoverGenres = (refreshNonce = 0, enabled = true) =>
  useApiQuery<DiscoverRail[]>(
    discoverGenresKey(refreshNonce),
    `/recommendations/discover/genres${refreshQ(refreshNonce)}`,
    { enabled, staleTime: 60 * 60 * 1000, retry: false },
  )

export const discoverFeedKey = (request: DiscoverFeedRequest | null) => ['discover-feed', request]
export const useDiscoverFeed = (request: DiscoverFeedRequest | null, keepPrevious = false, inlineError = false) =>
  useQuery({
    queryKey: discoverFeedKey(request),
    queryFn: ({ signal }) => apiPost<RecommendationItem[]>('/recommendations/discover/feed', request, { signal }),
    enabled: request != null,
    staleTime: 5 * 60 * 1000,
    retry: false,
    ...(keepPrevious ? { placeholderData: keepPreviousData } : {}),
    meta: { silent: inlineError },
  })

export type SearchEngine = 'auto' | 'semantic' | 'title'
export interface ResolvedCredit { name: string; roles: string[]; workCount: number }

export interface DiscoverSearchRequest {
  query: string
  filters?: RecommendationFilters
  limit?: number
  engine?: SearchEngine
}

export type SearchFallback = 'warming' | 'preparing' | 'off' | 'unavailable'

export interface DiscoverSearchResponse {
  mode: 'semantic' | 'title'
  items: RecommendationItem[]
  correctedQuery?: string | null
  credits?: ResolvedCredit[] | null
  fallback?: SearchFallback | null
}

function fallbackPoll(fallback: SearchFallback | null | undefined, polls: number): number | false {
  if (fallback === 'warming') return polls < 15 ? 2000 : false
  if (fallback === 'preparing') return polls < 40 ? 15000 : false
  return false
}

export function useSearchStillWarming(request: DiscoverSearchRequest | null) {
  const state = useQueryClient().getQueryState<DiscoverSearchResponse>(['discover-search', request])
  return state?.data?.fallback === 'warming' && fallbackPoll('warming', state.dataUpdateCount) !== false
}

export function useDiscoverSearch(request: DiscoverSearchRequest | null, ready = true, minChars = 3) {
  return useQuery({
    queryKey: ['discover-search', request],
    queryFn: ({ signal }) => apiPost<DiscoverSearchResponse>('/recommendations/discover/search', request, { signal }),
    enabled: ready && (request?.query.trim().length ?? 0) >= minChars,
    placeholderData: (previous, previousQuery) => {
      const before = previousQuery?.queryKey[1] as DiscoverSearchRequest | null | undefined
      return before && request && before.query === request.query && before.engine === request.engine &&
        JSON.stringify(before.filters) === JSON.stringify(request.filters)
        ? previous
        : undefined
    },
    staleTime: (q) => (q.state.data?.fallback ? 0 : 5 * 60 * 1000),
    refetchInterval: (q) => fallbackPoll(q.state.data?.fallback, q.state.dataUpdateCount),
    retry: false,
    meta: { silent: true },
  })
}

export interface CreatorRequest {
  name: string
  role?: string | null
  filters?: RecommendationFilters
  sort?: BrowseSort
  offset?: number
  limit?: number
}

export interface CreatorProfile {
  name: string
  roles: string[]
  workCount: number
  items: RecommendationItem[]
}

export const useCreator = (request: CreatorRequest | null) =>
  useQuery({
    queryKey: ['creator', request],
    queryFn: () => apiPost<CreatorProfile>('/recommendations/creator', request),
    enabled: request != null && request.name.trim().length > 0,
    placeholderData: (previous, previousQuery) => {
      const before = previousQuery?.queryKey[1] as CreatorRequest | null | undefined
      return before && request && before.name === request.name && (before.role ?? null) === (request.role ?? null)
        ? previous
        : undefined
    },
    staleTime: 5 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })

export function useCreditSuggestions(query: string, role?: string | null) {
  const trimmed = query.trim()
  return useApiQuery<ResolvedCredit[]>(
    ['credit-suggestions', trimmed, role ?? null],
    `/recommendations/credits${qs({ q: trimmed, role })}`,
    { enabled: trimmed.length >= 2, staleTime: 5 * 60 * 1000, retry: false },
  )
}

export interface HomeReadingItem {
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  chapterId: number
  chapterLabel: string
  page: number
  pageCount: number
  lastReadAt: string
  unreadChapters: number
  coverAccent: string | null
  contentRating?: string | null
}

export interface HomeReadingResponse { continueReading: HomeReadingItem[] }

export interface HomeRecentSeriesItem {
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  addedAt: string
  newChapterCount: number
  newestChapterLabel: string | null
  readChapterId: number | null
  coverAccent?: string | null
}

export const HOME_RAIL_LIMIT = 100
export const homeReadingKey = (limit: number) => ['home', 'reading', limit]
export const useHomeReading = (limit = HOME_RAIL_LIMIT, enabled = true) =>
  useApiQuery<HomeReadingResponse>(homeReadingKey(limit), `/home/reading?limit=${limit}`, {
    enabled,
    staleTime: 30_000,
    refetchOnMount: (q) => Date.now() - q.state.dataUpdatedAt > 2000,
    meta: { transitionCritical: true },
  })

export function useHideHomeReading() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, hidden }: { seriesId: number; hidden: boolean }) =>
      api(`/home/reading/${seriesId}/hide`, { method: hidden ? 'POST' : 'DELETE' }),
    onMutate: async ({ seriesId, hidden }) => {
      if (!hidden) return
      await qc.cancelQueries({ queryKey: ['home', 'reading'] })
      qc.setQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] }, (data) =>
        data && { continueReading: data.continueReading.filter((i) => i.seriesId !== seriesId) },
      )
    },
    onSettled: () => qc.invalidateQueries({ queryKey: ['home', 'reading'] }),
    meta: { silent: true },
  })
}

export const homeRecentlyAddedKey = (limit: number) => ['home', 'recently-added', limit]
export const useHomeRecentlyAdded = (limit = HOME_RAIL_LIMIT, enabled = true) =>
  useApiQuery<HomeRecentSeriesItem[]>(homeRecentlyAddedKey(limit), `/home/recently-added?limit=${limit}`, {
    enabled,
    staleTime: 60_000,
  })

export const HOME_SECTIONS = ['continue', 'recent', 'recommended', 'fromanime', 'following', 'popular'] as const
export type HomeSectionKey = (typeof HOME_SECTIONS)[number]
export const HOME_SECTION_LABELS: Record<HomeSectionKey, MessageDescriptor> = {
  continue: msg`Continue reading`,
  recent: msg`Recently added`,
  fromanime: msg`Continue from the anime`,
  following: msg`New from creators you follow`,
  recommended: msg`You might like`,
  popular: msg`Currently popular`,
}

export const HOME_HERO_DEFAULTS: Record<string, boolean> = { continue: true }
export const HOME_SECTION_OPTIONS: Record<string, Record<string, boolean>> = {
  continue: { glance: true, nextUpBeside: false },
}

export const DISCOVER_SECTIONS = [
  'weekly', 'recent', 'following', 'sideinterests', 'cohort', 'trending', 'catalogue', 'genres',
] as const
export type DiscoverSectionKey = (typeof DISCOVER_SECTIONS)[number]
export const DISCOVER_SECTION_LABELS: Record<DiscoverSectionKey, MessageDescriptor> = {
  weekly: msg`Discover Weekly`,
  recent: msg`Based on your recent activity`,
  following: msg`New from creators you follow`,
  sideinterests: msg`Another side of your library`,
  cohort: msg`Readers like you`,
  trending: msg`Trending now`,
  catalogue: msg`Browse the catalogue`,
  genres: msg`Every genre`,
}

export type RailKey = `rail:${number}`
export type HomeRailKey = RailKey
export type HomeLayoutKey = HomeSectionKey | RailKey
export const isRailKey = (key: string): key is RailKey => /^rail:\d+$/.test(key)
export const railIdOf = (key: RailKey): number => Number(key.slice('rail:'.length))
export interface LayoutPanel { key: string; enabled: boolean }

export interface PageSection<K extends string = string> {
  key: K | RailKey
  enabled: boolean
  hero?: boolean | null
  panels?: LayoutPanel[] | null
  options?: Record<string, boolean> | null
}

export type HomeSection = PageSection<HomeSectionKey>
export interface HomeLayout { enabled: boolean; sections: HomeSection[] }
export interface DiscoverLayout { sections: PageSection<DiscoverSectionKey>[] }
export interface SeriesSections { related: boolean; similar: boolean }

export interface UiSettings {
  startPage: 'home' | 'library' | 'discover'
  homeLayout: HomeLayout
  seriesSections: SeriesSections
  titleLanguage: string
  language: string
  discoverLayout?: DiscoverLayout | null
  cardProgress?: 'auto' | 'downloads' | 'reading' | null
  cardProgressAuto?: 'downloads' | 'reading' | null
}

export const UI_SETTINGS_KEY = ['settings', 'ui']
export const useUiSettings = () => useApiQuery<UiSettings>(UI_SETTINGS_KEY, '/settings/ui', { staleTime: 5 * 60 * 1000 })

export function useSaveUiSettings() {
  const qc = useQueryClient()
  const key = ['settings', 'ui']
  return useMutation({
    mutationFn: (settings: UiSettings) => apiPut<UiSettings>('/settings/ui', settings),
    onMutate: async (settings) => {
      await qc.cancelQueries({ queryKey: key })
      const previous = qc.getQueryData<UiSettings>(key)
      qc.setQueryData<UiSettings>(key, (old) => (old ? { ...old, ...settings } : settings))
      return { previous }
    },
    onError: (_err, _settings, ctx) => { if (ctx) qc.setQueryData(key, ctx.previous) },
    onSuccess: (saved, _settings, ctx) => {
      qc.setQueryData(key, saved)
      if (saved.titleLanguage !== ctx?.previous?.titleLanguage) void qc.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useSavePageLayout() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ page, sections }: { page: 'home' | 'discover'; sections: PageSection[] }) => {
      const ui = qc.getQueryData<UiSettings>(['settings', 'ui'])
      if (!ui) throw new Error(t`Settings not loaded`)
      const next: UiSettings =
        page === 'home'
          ? { ...ui, homeLayout: { ...ui.homeLayout, sections: sections as HomeSection[] }, discoverLayout: null, cardProgress: null }
          : { ...ui, discoverLayout: { sections: sections as PageSection<DiscoverSectionKey>[] }, cardProgress: null }
      return apiPut<UiSettings>('/settings/ui', next)
    },
    { setQuery: ['settings', 'ui'] },
  )
}

export interface Announcements { language: boolean; appearance: boolean }
export const ANNOUNCEMENTS_KEY = ['settings', 'announcements']
export const useAnnouncements = () => useApiQuery<Announcements>(ANNOUNCEMENTS_KEY, '/settings/announcements', { staleTime: Infinity })

const useSeenAnnouncement = (key: keyof Announcements) =>
  useApiMutation(() => apiPost(`/settings/announcements/${key}/seen`), {
    onSuccess: (_d, _v, qc) =>
      qc.setQueryData(['settings', 'announcements'], (old?: Announcements) => (old ? { ...old, [key]: false } : old)),
  })

export const useSeenLanguageAnnouncement = () => useSeenAnnouncement('language')
export const useSeenAppearanceAnnouncement = () => useSeenAnnouncement('appearance')

export interface TagOption {
  name: string
  path: string
  count: number
  hasSubtags: boolean
}

export const useRecommendationTags = () =>
  useApiQuery<TagOption[]>(['recommendation-tags-v2'], '/recommendations/tags', { staleTime: 12 * 60 * 60 * 1000 })

export interface TagLevelCounts { any: number; defining: number; core: number }
export const useTagLevels = (name: string | null, subtags: boolean) =>
  useApiQuery<{ counts: TagLevelCounts | null }>(
    ['recommendation-tag-levels', name?.toLowerCase(), subtags],
    `/recommendations/tags/levels?name=${encodeURIComponent(name!)}&subtags=${subtags}`,
    { enabled: !!name, staleTime: (q) => (q.state.data?.counts ? 60 * 60 * 1000 : 0) },
  )

export const useDiscoverCount = (request: DiscoverFeedRequest | null) =>
  useQuery({
    queryKey: ['discover-count', request],
    queryFn: ({ signal }) => apiPost<{ count: number | null }>('/recommendations/discover/count', request, { signal }),
    enabled: request != null,
    staleTime: 5 * 60 * 1000,
    placeholderData: keepPreviousData,
    retry: false,
  })

export interface HiddenContent { terms?: CatalogueTerm[] | null }
export const useHiddenContent = () =>
  useApiQuery<HiddenContent>(['discover-hidden'], '/recommendations/discover/hidden', { staleTime: 60 * 60 * 1000 })

const HIDDEN_SHAPED = new Set([
  'discover-rails', 'discover-genres', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-feed', 'discover-search', 'discover-count', 'creator',
  'recommendations', 'custom-rail-items', 'custom-rail-count', 'rabbit-hole',
])

export const useSaveHiddenContent = () =>
  useApiMutation((spec: HiddenContent) => apiPut<HiddenContent>('/recommendations/discover/hidden', spec), {
    setQuery: ['discover-hidden'],
    onSuccess: (_saved, _v, qc) => {
      for (const [key, data] of qc.getQueriesData<InfiniteData<unknown>>({ queryKey: ['recommendations'] })) {
        if (data && Array.isArray(data.pages) && data.pages.length > 1) {
          qc.setQueryData(key, {
            pages: data.pages.slice(0, 1),
            pageParams: Array.isArray(data.pageParams) ? data.pageParams.slice(0, 1) : data.pageParams,
          })
        }
      }
      void qc.invalidateQueries({ predicate: (q) => HIDDEN_SHAPED.has(String(q.queryKey[0])) })
    },
  })

export interface DiscoverPreset {
  id: number
  name: string
  spec: SearchDefaults
  sortOrder: number
}

export const useDiscoverPresets = () =>
  useApiQuery<DiscoverPreset[]>(['discover-presets'], '/discover/filters', { staleTime: 60 * 60 * 1000 })

export const useCreateDiscoverPreset = () =>
  useApiMutation((body: { name: string; spec: SearchDefaults }) => apiPost<DiscoverPreset>('/discover/filters', body), {
    invalidate: [['discover-presets']], meta: { silent: true },
  })

export const useUpdateDiscoverPreset = () =>
  useApiMutation(({ id, ...body }: { id: number; name?: string; spec?: SearchDefaults }) => apiPut<DiscoverPreset>(`/discover/filters/${id}`, body), {
    invalidate: [['discover-presets']],
  })

export const useDeleteDiscoverPreset = () =>
  useApiMutation((id: number) => apiDelete(`/discover/filters/${id}`), { invalidate: [['discover-presets']] })

export interface RecommendationSeed { id: number; title: string | null }

export interface RecommendationDefaults {
  seeds?: RecommendationSeed[] | null
  yearMin?: number | null
  yearMax?: number | null
  types?: string[] | null
  statuses?: string[] | null
  genres?: string[] | null
  tags?: string[] | null
  minChapters?: number | null
  maxChapters?: number | null
  minRating?: number | null
  obscurity: number
  diversity: number
  contentRatings?: string[] | null
  rules?: CatalogueRule[] | null
}

export const useRecommendationDefaults = () =>
  useApiQuery<RecommendationDefaults>(['recommendation-defaults'], '/recommendations/defaults', { staleTime: 60 * 60 * 1000 })

export const useSaveRecommendationDefaults = () =>
  useApiMutation((spec: RecommendationDefaults) => apiPut<RecommendationDefaults>('/recommendations/defaults', spec), {
    setQuery: ['recommendation-defaults'], meta: { silent: true },
  })

export interface SearchDefaults {
  yearMin?: number | null
  yearMax?: number | null
  types?: string[] | null
  statuses?: string[] | null
  genres?: string[] | null
  tags?: string[] | null
  minChapters?: number | null
  maxChapters?: number | null
  minRating?: number | null
  contentRatings?: string[] | null
  rules?: CatalogueRule[] | null
  credits?: CatalogueCredit[] | null
}

export const useDiscoverSearchDefaults = () =>
  useApiQuery<SearchDefaults>(['discover-search-defaults'], '/recommendations/discover/searchdefaults', { staleTime: 60 * 60 * 1000 })

export const useSaveDiscoverSearchDefaults = () =>
  useApiMutation((spec: SearchDefaults) => apiPut<SearchDefaults>('/recommendations/discover/searchdefaults', spec), {
    setQuery: ['discover-search-defaults'], meta: { silent: true },
  })

export interface MangaBakaTag {
  name: string
  weight: string
  description: string | null
  isSpoiler: boolean
}

export interface MangaBakaSourceRating { source: string; rating: number }

export interface MangaBakaDetail {
  providerId: string
  title: string
  nativeTitle: string | null
  romanizedTitle: string | null
  altTitles: LocalizedTitle[]
  description: string | null
  coverUrl: string | null
  year: number | null
  type: string | null
  status: string
  contentRating: string | null
  rating: number | null
  sourceRatings: MangaBakaSourceRating[]
  totalChapters: number | null
  finalVolume: number | null
  authors: string[]
  artists: string[]
  publishers: string[]
  genres: string[]
  tags: MangaBakaTag[]
  links: MetadataLink[]
  malId: number | null
  aniListId: number | null
  kitsuId: number | null
  hasAnime: boolean
  animeStart: string | null
  animeEnd: string | null
  readerHint: ReaderCohortHint | null
  animeResume: AnimeResume | null
  scoreStanding?: ScoreStanding | null
}

export interface ScoreStanding {
  group: string
  groupSize: number
  percentile: number
  histogram: number[]
}

export interface ScoreShares { groupSize: number; atOrAbove: number[] }
export const useScoreShares = () =>
  useQuery({
    queryKey: ['recommendations', 'score-shares'],
    queryFn: async () => (await api<ScoreShares | undefined>('/recommendations/score-shares')) ?? null,
    staleTime: 6 * 60 * 60 * 1000,
  })

export interface ReaderCohortHint { score: number; baseline: number; readers: number }
export type ReviewSource = 'myanimelist' | 'anilist' | 'kitsu'

export interface MangaReview {
  author: string
  score: number | null
  text: string
  url: string | null
  date: string | null
  tags: string[]
  source: ReviewSource
  title: string | null
  likes: number | null
}

export interface SeriesReviews { reviews: MangaReview[]; quickTakes: MangaReview[]; unavailable: ReviewSource[] }
export interface ReviewIds { malId: number | null; aniListId: number | null; kitsuId: number | null }
export const hasReviewIds = (ids: ReviewIds) => ids.malId != null || ids.aniListId != null || ids.kitsuId != null
export const recommendationDetailKey = (id: string | null) => ['recommendation-detail', id]
export const useRecommendationDetail = (id: string | null, inlineError = false, enabled = true) =>
  useApiQuery<MangaBakaDetail>(recommendationDetailKey(id), `/recommendations/detail/${id}`, {
    enabled: enabled && id != null,
    staleTime: 30 * 60 * 1000,
    meta: { silent: inlineError },
  })

export const useSeriesReviews = (ids: ReviewIds, enabled = true) =>
  useApiQuery<SeriesReviews>(
    ['series-reviews', ids.malId, ids.aniListId, ids.kitsuId],
    `/recommendations/reviews${qs({ malId: ids.malId, aniListId: ids.aniListId, kitsuId: ids.kitsuId })}`,
    { enabled: enabled && hasReviewIds(ids), staleTime: 30 * 60 * 1000, retry: false },
  )

export const useCatalogueReviews = (id: string | null, enabled = true) =>
  useApiQuery<SeriesReviews>(['catalogue-reviews', id], `/recommendations/reviews/${id}`, {
    enabled: enabled && id != null,
    staleTime: 30 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })

export interface RecommendationIndexStatus {
  modelPresent: boolean
  dumpPresent: boolean
  vectorCount: number
  recommendableTotal: number | null
  running: boolean
  phase: string
  embedded: number
  scanned: number
  startedAt: string | null
  finishedAt: string | null
  lastEmbedded: number
  lastError: string | null
  estimatedSecondsRemaining: number | null
  prebuiltEnabled: boolean
  prebuiltInstalledAt: string | null
  embeddingModel: string
  useFullDump: boolean
  modelSwitching: boolean
  modelSwitchError: string | null
}

export interface PrebuiltIndexResult { installed: boolean; reason: string; rowCount: number | null }
export const useRecommendationIndex = (enabled = true) =>
  useApiQuery<RecommendationIndexStatus>(['recommendation-index'], '/settings/recommendations', {
    enabled,
    refetchInterval: (q) => {
      const d = q.state.data
      if (!d) return false
      const counting = d.recommendableTotal === null && d.dumpPresent && d.embeddingModel !== 'off'
      return d.running || d.modelSwitching || counting ? 2000 : false
    },
  })

export const useBuildRecommendationIndex = () =>
  useApiMutation(() => apiPost<{ started: boolean; message?: string }>('/settings/recommendations/build'), {
    invalidate: [['recommendation-index']],
  })

export const useDownloadPrebuiltIndex = () =>
  useApiMutation(() => apiPost<PrebuiltIndexResult>('/settings/recommendations/prebuilt/download'), {
    invalidate: [['recommendation-index']],
  })

export const useSetPrebuiltIndexEnabled = () =>
  useApiMutation((enabled: boolean) => apiPut<{ enabled: boolean }>('/settings/recommendations/prebuilt', { enabled }), {
    invalidate: [['recommendation-index']],
  })

export const useSetEmbeddingModel = () =>
  useApiMutation((model: string) => apiPut<{ model: string; switching: boolean; reason: string }>('/settings/recommendations/model', { model }), {
    invalidate: [['recommendation-index']],
  })

export const useSetUseFullDump = () =>
  useApiMutation((useFullDump: boolean) => apiPut<{ useFullDump: boolean }>('/settings/recommendations/fulldump', { useFullDump }), {
    invalidate: [['recommendation-index']],
  })

export const useAddSeries = () =>
  useApiMutation((request: AddSeriesRequest) => apiPost<SeriesDto>('/series', request), {
    invalidate: [['series'], ...affectedKeyTuples],
  })

export const useDeleteSeries = () =>
  useApiMutation(
    ({ id, deleteFiles, permanent = false }: { id: number; deleteFiles: boolean; permanent?: boolean }) =>
      apiDelete(`/series/${id}?deleteFiles=${deleteFiles}&permanent=${permanent}`),
    {
      invalidate: [['series'], ['recycle-bin'], ...affectedKeyTuples],
      onSuccess: (_d, { id }, qc) => qc.setQueryData<SeriesDto[]>(['series'], (list) => list?.filter((s) => s.id !== id)),
    },
  )

const archiveKeys = (seriesIds: number[]) => [
  ['series'], ['recycle-bin'], ['archive-preview'],
  ...seriesIds.flatMap((id) => [['series', id], ['chapters', id], ['series-files', id]]),
  ...affectedKeyTuples,
]

export const useArchivePreview = (id: number | null, enabled = true) =>
  useApiQuery<ArchivePreview>(['archive-preview', id], `/series/${id}/archive-preview`, {
    enabled: enabled && id !== null,
    staleTime: 0,
  })

export const useArchiveSeries = () =>
  useApiMutation(
    ({ id, removeFiles, permanent = false }: { id: number } & ArchiveSeriesRequest) =>
      apiPost<ArchiveSeriesResponse>(`/series/${id}/archive`, { removeFiles, permanent }),
    { invalidate: (_d, { id }) => archiveKeys([id]) },
  )

export const useBulkArchiveSeries = () =>
  useApiMutation(
    ({ seriesIds, removeFiles, permanent = false }: BulkArchiveSeriesRequest) =>
      apiPost<BulkArchiveSeriesResponse>('/series/archive/bulk', { seriesIds, removeFiles, permanent }),
    { invalidate: (_d, { seriesIds }) => archiveKeys(seriesIds) },
  )

export const useRestoreSeries = () =>
  useApiMutation(
    ({ id, redownloadRemoved = false }: { id: number } & Partial<RestoreSeriesRequest>) =>
      apiPost<RestoreSeriesResponse>(`/series/${id}/restore`, { redownloadRemoved }),
    { invalidate: (_d, { id }) => archiveKeys([id]) },
  )

export const useDismissArchiveHint = () =>
  useApiMutation((id: number) => apiPost(`/series/${id}/archive-hint/dismiss`), {
    invalidate: (_d, id) => [['series', id]],
  })

export const useDismissCompleteHint = () =>
  useApiMutation((id: number) => apiPost(`/series/${id}/complete-hint/dismiss`), {
    invalidate: (_d, id) => [['series', id], ['reader-ending', id]],
  })

export const useDismissRateHint = () =>
  useApiMutation((id: number) => apiPost(`/series/${id}/rate-hint/dismiss`), {
    invalidate: (_d, id) => [['series', id]],
  })

export const useRemoveArchivedFiles = () =>
  useApiMutation(
    ({ id, permanent = false }: { id: number; permanent?: boolean }) =>
      apiPost<ArchiveSeriesResponse>(`/series/${id}/archive/removefiles`, { permanent }),
    { invalidate: (_d, { id }) => archiveKeys([id]) },
  )

export const useChapters = (seriesId: number, enabled = true) =>
  useApiQuery<ChapterDto[]>(['chapters', seriesId], `/chapter?seriesId=${seriesId}`, { enabled })

export const seriesFilesSummaryKey = (seriesId: number) => ['series-files', seriesId, 'summary']

export function useSeriesFiles(seriesId: number, enabled = true) {
  const qc = useQueryClient()
  return useQuery({
    queryKey: ['series-files', seriesId],
    queryFn: async () => {
      const files = await api<SeriesFileDto[]>(`/series/${seriesId}/files`)
      qc.setQueryData<SeriesFilesSummaryDto>(seriesFilesSummaryKey(seriesId), {
        count: files.length,
        unlinkedOnDisk: files.filter((f) => f.onDisk && f.status !== 'linked').length,
      })
      return files
    },
    enabled,
    meta: { inlineNotFound: true },
  })
}

export const useSeriesFilesSummary = (seriesId: number, enabled = true) =>
  useApiQuery<SeriesFilesSummaryDto>(seriesFilesSummaryKey(seriesId), `/series/${seriesId}/files/summary`, {
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    meta: { inlineNotFound: true },
  })

export const seriesScrobbleKey = (seriesId: number) => ['series-scrobble', seriesId]
export const useSeriesScrobble = (seriesId: number) =>
  useApiQuery<SeriesScrobbleDto>(seriesScrobbleKey(seriesId), `/series/${seriesId}/scrobble`)

export const seriesRelatedKey = (seriesId: number) => ['series-related', seriesId]
export const useSeriesRelated = (seriesId: number, enabled = true) =>
  useApiQuery<RecommendationItem[]>(seriesRelatedKey(seriesId), `/series/${seriesId}/related`, { enabled })

export const seriesSimilarKey = (seriesId: number) => ['series-similar', seriesId]
export const useSeriesSimilar = (seriesId: number, enabled = true) =>
  useApiQuery<RecommendationItem[]>(seriesSimilarKey(seriesId), `/series/${seriesId}/similar`, {
    enabled,
    staleTime: 60 * 60 * 1000,
  })

const refreshSeriesKeys = (seriesId: number) => [
  ['chapters', seriesId], ['sourcemappings', seriesId], ['source-order', seriesId], ['series'],
]

export const useRefreshSeries = () =>
  useApiMutation((seriesId: number) => apiPost<{ newChapters: number }>(`/series/${seriesId}/refresh`), {
    invalidate: (_d, seriesId) => refreshSeriesKeys(seriesId),
  })

export const useRefreshSourceSnapshots = () =>
  useApiMutation(
    (body: { seriesId: number; excludeMappingId: number }) => apiPost<{ newChapters: number }>('/sourcemapping/snapshots/refresh', body),
    { invalidate: (_d, { seriesId }) => refreshSeriesKeys(seriesId) },
  )

export const useRefreshMetadata = () =>
  useApiMutation((seriesId: number) => apiPost<SeriesDto>(`/series/${seriesId}/refreshmetadata`), {
    invalidate: (_d, seriesId) => [['series', seriesId], ['series']],
  })

export const useMoveSeries = () =>
  useApiMutation(
    ({ seriesId, rootFolderId, moveFiles = true }: { seriesId: number; rootFolderId: number; moveFiles?: boolean }) =>
      apiPost<SeriesDto>(`/series/${seriesId}/move`, { rootFolderId, moveFiles }),
    { invalidate: (_d, { seriesId }) => [['series', seriesId], ['series-files', seriesId], ['series']] },
  )

export interface RelinkChapterRef { id: number; label: string }
export interface RelinkOptions { excludedPaths: string[]; pinnedChapterIds: number[] }

export interface RelinkPlanFile {
  relativePath: string
  fileName: string
  size: number
  label: string | null
  isVolume: boolean
  recognized: boolean
  confidence: string | null
  chapters: string[]
  gains: RelinkChapterRef[]
  loses: RelinkChapterRef[]
  superseded: boolean
  excluded: boolean
}

export interface RelinkPlanChapter {
  id: number
  label: string
  number: number | null
  state: string
  toLabel: string | null
}

export interface RelinkPlan {
  seriesId: number
  files: RelinkPlanFile[]
  chapters: RelinkPlanChapter[]
  moved: number
  supersededCount: number
  supersededBytes: number
  unrecognized: number
}

export interface RelinkResult {
  moved: number
  superseded: number
  deleted: number
  kept: number
  failed: number
  freedBytes: number
}

export const useRelinkPlan = (seriesId: number, options: RelinkOptions, enabled: boolean) =>
  useQuery({
    queryKey: ['relink-plan', seriesId, options],
    queryFn: () => apiPost<RelinkPlan>(`/series/${seriesId}/relink/plan`, options),
    enabled,
    staleTime: 0,
    gcTime: 0,
    placeholderData: keepPreviousData,
  })

export const useApplyRelink = (seriesId: number) =>
  useApiMutation(
    (request: RelinkOptions & { deleteSuperseded: boolean; confirmedSuperseded: string[] }) =>
      apiPost<RelinkResult>(`/series/${seriesId}/relink`, request),
    {
      invalidate: [['chapters', seriesId], ['series-files', seriesId], ['series']],
      onSuccess: (_d, _v, qc) => void qc.removeQueries({ queryKey: ['relink-plan', seriesId] }),
    },
  )

export interface RescanResult {
  newFiles: number
  relinked: number
  removed: number
  unrecognized: number
}

export const useRescanSeries = () =>
  useApiMutation((seriesId: number) => apiPost<RescanResult>(`/series/${seriesId}/rescan`), {
    invalidate: (_d, seriesId) => [['chapters', seriesId], ['series-files', seriesId], ['series']],
  })

export const useSearchChapter = () =>
  useApiMutation((chapterId: number) => apiPost<{ queueItemId: number }>(`/chapter/${chapterId}/search`), {
    invalidate: [['queue'], ['queue-summary']],
  })

interface WantedChapterFlight {
  token: symbol
  baseSnapshots: { queryKey: readonly unknown[]; prev: Pick<ChapterDto, 'wanted' | 'fileRemovedAt' | 'fileAutoRemoved'> }[]
  chain: Promise<unknown>
}
const wantedInFlight = new Map<number, WantedChapterFlight>()
let wantedPendingCount = 0
let wantedBatchHadError = false

export function useToggleChapterWanted() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterId, wanted }: { chapterId: number; wanted: boolean }) => {
      const flight = wantedInFlight.get(chapterId)
      const next = (flight?.chain ?? Promise.resolve())
        .catch(() => {})
        .then(() => apiPut(`/chapter/${chapterId}/wanted?wanted=${wanted}`))
      if (flight) flight.chain = next
      return next
    },
    onMutate: async ({ chapterId, wanted }) => {
      const token = Symbol('wanted')
      wantedPendingCount++
      await qc.cancelQueries({ queryKey: ['chapters'] })
      const existingFlight = wantedInFlight.get(chapterId)
      const baseSnapshots: WantedChapterFlight['baseSnapshots'] = existingFlight ? existingFlight.baseSnapshots : []
      for (const [queryKey, data] of qc.getQueriesData<unknown>({ queryKey: ['chapters'] })) {
        if (!Array.isArray(data)) continue
        const existing = (data as ChapterDto[]).find((c) => c.id === chapterId)
        if (!existing) continue
        if (!existingFlight) {
          baseSnapshots.push({
            queryKey,
            prev: { wanted: existing.wanted, fileRemovedAt: existing.fileRemovedAt, fileAutoRemoved: existing.fileAutoRemoved },
          })
        }
        const clearRemoved = wanted && !existing.wanted && !existing.hasFile
        qc.setQueryData<ChapterDto[]>(queryKey, (old) =>
          old?.map((c) =>
            c.id === chapterId
              ? { ...c, wanted, fileRemovedAt: clearRemoved ? null : c.fileRemovedAt, fileAutoRemoved: clearRemoved ? false : c.fileAutoRemoved }
              : c,
          ),
        )
      }
      wantedInFlight.set(chapterId, { token, baseSnapshots, chain: existingFlight?.chain ?? Promise.resolve() })
      return { token, chapterId, baseSnapshots }
    },
    onError: (_err, _vars, ctx) => {
      wantedBatchHadError = true
      if (!ctx || wantedInFlight.get(ctx.chapterId)?.token !== ctx.token) return
      for (const { queryKey, prev } of ctx.baseSnapshots) {
        qc.setQueryData<ChapterDto[]>(queryKey, (old) =>
          old?.map((c) => (c.id === ctx.chapterId ? { ...c, ...prev } : c)),
        )
      }
    },
    onSettled: (_data, _err, vars, ctx) => {
      if (ctx && wantedInFlight.get(vars.chapterId)?.token === ctx.token) wantedInFlight.delete(vars.chapterId)
      wantedPendingCount = Math.max(0, wantedPendingCount - 1)
      if (wantedPendingCount === 0) {
        const hadError = wantedBatchHadError
        wantedBatchHadError = false
        if (hadError) {
          void qc.invalidateQueries({ queryKey: ['chapters'] })
        } else {
          void qc.invalidateQueries({ queryKey: ['chapters'], predicate: (q) => q.queryKey.length === 2, refetchType: 'none' })
          void qc.invalidateQueries({ queryKey: ['chapters'], predicate: (q) => q.queryKey.length > 2 })
        }
        void qc.invalidateQueries({ queryKey: ['series'] })
      }
    },
  })
}

export const useSetChaptersWanted = () =>
  useApiMutation((body: { chapterIds: number[]; wanted: boolean }) => apiPut<{ updated: number }>('/chapter/wanted', body), {
    invalidate: [['chapters'], ['series']],
  })

export const useClearDelisted = () =>
  useApiMutation((chapterIds: number[]) => apiPost<{ cleared: number }>('/chapter/delisted/clear', { chapterIds }), {
    invalidate: [['chapters']],
  })

const CHAPTER_QUEUE_KEYS = [['chapters'], ['queue'], ['queue-summary'], ['series']] as const
const CHAPTER_FILE_KEYS = [['chapters'], ['series-files'], ['series']] as const
const CHAPTER_DELETE_KEYS = [['recycle-bin'], ['chapters'], ['series-files'], ['series']] as const

export const useDownloadChapters = () =>
  useApiMutation((chapterIds: number[]) => apiPost<{ queued: number; error: string | null }>('/chapter/download', { chapterIds }), {
    invalidate: CHAPTER_QUEUE_KEYS,
  })

export const useDownloadChapterFrom = () =>
  useApiMutation(
    ({ chapterId, sourceMappingId }: { chapterId: number; sourceMappingId: number }) =>
      apiPost<{ queueItemId: number }>(`/chapter/${chapterId}/download-from`, { sourceMappingId }),
    { invalidate: CHAPTER_QUEUE_KEYS },
  )

export const useDownloadNext = () =>
  useApiMutation(
    ({ seriesId, count }: { seriesId: number; count: number }) => apiPost<{ queued: number }>(`/series/${seriesId}/download/next`, { count }),
    { invalidate: CHAPTER_QUEUE_KEYS },
  )

export const useLinkChapters = () =>
  useApiMutation(
    (body: { chapterIds: number[]; relativePath: string }) => apiPut<{ fileId: number; linked: number }>('/chapter/link', body),
    { invalidate: CHAPTER_FILE_KEYS },
  )

export const useAddChapter = () =>
  useApiMutation(
    (body: { seriesId: number; number: number | null; volume: number | null; title: string | null; relativePath: string | null }) =>
      apiPost<{ id: number }>('/chapter', body),
    { invalidate: CHAPTER_FILE_KEYS },
  )

export const useEditChapter = () =>
  useApiMutation(
    ({ id, ...body }: { id: number; number: number | null; volume: number | null; title: string | null }) =>
      apiPut<{ edited: number }>(`/chapter/${id}`, body),
    { invalidate: CHAPTER_FILE_KEYS, meta: { silent: true } },
  )

export const useRenumberChapters = () =>
  useApiMutation(
    (body: { chapterIds: number[]; shift: number | null; setVolume: boolean; volume: number | null }) =>
      apiPut<{ edited: number }>('/chapter/renumber', body),
    { invalidate: CHAPTER_FILE_KEYS, meta: { silent: true } },
  )

export const useUnlinkChapters = () =>
  useApiMutation((chapterIds: number[]) => apiPut<{ unlinked: number }>('/chapter/unlink', chapterIds), {
    invalidate: CHAPTER_FILE_KEYS,
  })

export const useDeleteChapters = () =>
  useApiMutation(
    ({ chapterIds, permanent = false }: { chapterIds: number[]; permanent?: boolean }) =>
      apiDelete<{ deleted: number }>(`/chapter?permanent=${permanent}`, chapterIds),
    { invalidate: CHAPTER_DELETE_KEYS },
  )

export const useDeleteChapterFiles = () =>
  useApiMutation(
    ({ chapterIds, permanent = false }: { chapterIds: number[]; permanent?: boolean }) =>
      apiPost<{ deleted: number; kept: number; failed: number; chaptersRemoved: number }>(`/chapter/deletefiles?permanent=${permanent}`, chapterIds),
    { invalidate: CHAPTER_DELETE_KEYS },
  )

export const useDeleteSeriesFiles = (seriesId: number) =>
  useApiMutation(
    ({ relativePaths, permanent = false }: { relativePaths: string[]; permanent?: boolean }) =>
      apiDelete<{ deleted: number; failed: number }>(`/series/${seriesId}/files?permanent=${permanent}`, relativePaths),
    { invalidate: [['recycle-bin'], ['series-files', seriesId], ['chapters', seriesId], ['series']] },
  )

function useQueuePushed() {
  const pushed = useAuth().can('Admin')
  const connected = useHubConnected()
  return { pushed, connected, live: pushed && connected }
}

function useQueuePollInterval(enabled: boolean): number | false {
  const { live } = useQueuePushed()
  const { data: summary } = useQueueSummary(enabled)
  const idle = summary !== undefined && summary.active === 0 && summary.awaitingImport === 0 && summary.failed === 0 && (summary.waiting ?? 0) === 0
  if (live) return idle ? false : 120_000
  return idle ? 60_000 : 10_000
}

export function useQueue(page = 1, pageSize = 200, enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: ['queue', page, pageSize],
    queryFn: ({ signal }) => api<QueueHistoryDto>(`/queue?page=${page}&pageSize=${pageSize}`, { signal }),
    enabled,
    refetchInterval,
  })
}

export const seriesQueueKey = (seriesId: number) => ['queue', 'series', seriesId]

export function useSeriesQueue(seriesId: number, enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: seriesQueueKey(seriesId),
    queryFn: ({ signal }) => api<QueueHistoryDto>(`/queue?page=1&pageSize=200&seriesId=${seriesId}`, { signal }),
    enabled,
    refetchInterval,
  })
}

export const seriesQueueChaptersKey = (seriesId: number) => ['queue', 'series', seriesId, 'chapters']

export function useSeriesQueueChapters(seriesId: number, enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: seriesQueueChaptersKey(seriesId),
    queryFn: ({ signal }) => api<SeriesQueueChapterDto[]>(`/queue/series/${seriesId}/chapters`, { signal }),
    enabled,
    refetchInterval,
  })
}

export const QUEUE_SUMMARY_KEY = ['queue-summary']

export function useQueueSummary(enabled = true) {
  const { pushed, connected } = useQueuePushed()
  return useApiQuery<QueueSummaryDto>(QUEUE_SUMMARY_KEY, '/queue/summary', {
    refetchInterval: !pushed ? 30_000 : connected ? 300_000 : 60_000,
    enabled,
  })
}

const queueHistoryParams = (page: number, pageSize: number, status: QueueHistoryStatusFilter, search: string) =>
  qs({ page, pageSize, status: status === 'all' ? undefined : status, search: search.trim() || undefined })

export function useQueueHistory(page: number, pageSize = 25, status: QueueHistoryStatusFilter = 'all', search = '', enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: ['queue-history', 'flat', page, pageSize, status, search.trim()],
    queryFn: ({ signal }) => api<QueueHistoryDto>(`/queue/history${queueHistoryParams(page, pageSize, status, search)}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval,
    enabled,
  })
}

export function useGroupedQueueHistory(page: number, pageSize = 25, status: QueueHistoryStatusFilter = 'all', search = '', enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: ['queue-history', 'grouped', page, pageSize, status, search.trim()],
    queryFn: ({ signal }) => api<QueueHistoryGroupsDto>(`/queue/history/grouped${queueHistoryParams(page, pageSize, status, search)}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval,
    enabled,
  })
}

const QUEUE_MUTATION_KEYS = [['queue'], ['queue-summary'], ['queue-failed']] as const

export const useRetryQueueItem = () =>
  useApiMutation((id: number) => apiPost(`/queue/${id}/retry`), { invalidate: QUEUE_MUTATION_KEYS })

export const useImportPlan = (id: number | null) =>
  useApiQuery<TorrentImportPlanDto>(['import-plan', id], `/queue/${id}/import-plan`, {
    enabled: id !== null,
    meta: { silent: true },
  })

export const useSettleImport = () =>
  useApiMutation(
    ({ id, ...body }: { id: number; mode: ImportDecision; skipFiles?: string[]; parsingFingerprint?: string }) =>
      apiPost<ImportDecisionResultDto | void>(`/queue/${id}/import`, body),
    {
      invalidate: [
        ['queue'], ['queue-summary'], ['queue-history'], ['series'], ['chapters'],
        ['series-files'], ['reader-continue'], ['reader-ending'], ['home', 'recently-added'],
      ],
    },
  )

const pendingQueueRemovals = new Set<number>()
let activeQueueRemovals = 0
export const isQueueRemovalPending = (id: number): boolean => pendingQueueRemovals.has(id)

export function useRemoveQueueItem() {
  const qc = useQueryClient()
  const isQueueList = (q: { queryKey: readonly unknown[] }) => typeof q.queryKey[1] === 'number' || q.queryKey[1] === 'series'
  const adjustSummary = (field: 'active' | 'awaitingImport' | 'failed' | 'waiting', delta: 1 | -1) =>
    qc.setQueryData<QueueSummaryDto>(['queue-summary'], (curr) => {
      if (!curr) return curr
      if (field === 'waiting') return curr.waiting != null ? { ...curr, waiting: Math.max(0, curr.waiting + delta) } : curr
      return { ...curr, [field]: Math.max(0, curr[field] + delta) }
    })
  return useMutation({
    mutationKey: ['queue', 'remove'],
    mutationFn: ({ id, blockRelease = true }: { id: number; blockRelease?: boolean }) =>
      apiDelete(`/queue/${id}?blockRelease=${blockRelease}`),
    onMutate: async ({ id }) => {
      activeQueueRemovals++
      pendingQueueRemovals.add(id)
      await Promise.all([qc.cancelQueries({ queryKey: ['queue'] }), qc.cancelQueries({ queryKey: ['queue-summary'] })])
      const snapshots = qc.getQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: isQueueList })
      let removedItem: QueueItemDto | undefined
      const removedFrom: Array<{ key: readonly unknown[]; index: number; item: QueueItemDto }> = []
      for (const [key, data] of snapshots) {
        if (!data || !Array.isArray(data.items)) continue
        const index = data.items.findIndex((q) => q.id === id)
        if (index === -1) continue
        const item = data.items[index]
        removedItem ??= item
        removedFrom.push({ key, index, item })
        qc.setQueryData<QueueHistoryDto>(key, {
          ...data,
          items: [...data.items.slice(0, index), ...data.items.slice(index + 1)],
          total: Math.max(0, data.total - 1),
        })
      }
      const status = removedItem?.status
      const summaryField: 'active' | 'awaitingImport' | 'failed' | 'waiting' | null =
        status === 'AwaitingImport' ? 'awaitingImport'
          : status === 'Failed' ? 'failed'
            : status === 'Waiting' ? 'waiting'
              : status && status !== 'Completed' && status !== 'Cancelled' ? 'active'
                : null
      if (summaryField) adjustSummary(summaryField, -1)
      return { removedFrom, summaryField }
    },
    onError: (_err, { id }, ctx) => {
      pendingQueueRemovals.delete(id)
      if (!ctx) return
      for (const { key, index, item } of ctx.removedFrom) {
        qc.setQueryData<QueueHistoryDto>(key, (curr) => {
          if (!curr || !Array.isArray(curr.items) || curr.items.some((q) => q.id === item.id)) return curr
          const next = [...curr.items]
          next.splice(Math.min(index, next.length), 0, item)
          return { ...curr, items: next, total: curr.total + 1 }
        })
      }
      if (ctx.summaryField) adjustSummary(ctx.summaryField, 1)
    },
    onSettled: (_data, _err, { id }) => {
      pendingQueueRemovals.delete(id)
      activeQueueRemovals = Math.max(0, activeQueueRemovals - 1)
      if (activeQueueRemovals === 0) invalidateAll(qc, QUEUE_MUTATION_KEYS)
    },
  })
}

export function useRestoreQueueItem() {
  const qc = useQueryClient()
  return useApiMutation((id: number) => apiPost(`/queue/${id}/restore`), {
    meta: { silent: true },
    onSettled: () => invalidateAll(qc, QUEUE_MUTATION_KEYS),
  })
}

export const useFailedQueueGroups = (enabled = true) =>
  useApiQuery<QueueFailureGroupDto[]>(['queue-failed'], '/queue/failed', { enabled, refetchInterval: 10_000 })

export const useRetryFailedQueue = () =>
  useApiMutation((filter: QueueFailedAction) => apiPost<{ affected: number }>('/queue/retry-failed', filter), {
    invalidate: QUEUE_MUTATION_KEYS,
  })

export const useRemoveFailedQueue = () =>
  useApiMutation((filter: QueueFailedAction) => apiPost<{ affected: number }>('/queue/remove-failed', filter), {
    invalidate: QUEUE_MUTATION_KEYS,
  })

export const QUEUE_PAUSE_KEY = ['queue-pause']

export function useQueuePause() {
  const pushed = useAuth().can('ManageDownloadQueue')
  const connected = useHubConnected()
  return useQuery({
    queryKey: QUEUE_PAUSE_KEY,
    queryFn: ({ signal }) => api<QueuePauseDto>('/queue/pause', { signal }),
    refetchInterval: !pushed ? 30_000 : connected ? false : 60_000,
  })
}

export const usePauseQueue = () =>
  useApiMutation((request: QueuePauseRequest) => apiPut<QueuePauseDto>('/queue/pause', request), { setQuery: ['queue-pause'] })

export const useResumeQueue = () =>
  useApiMutation(
    (source?: string) => apiDelete<QueuePauseDto>(`/queue/pause${source ? `?source=${encodeURIComponent(source)}` : ''}`),
    { setQuery: ['queue-pause'] },
  )

export const usePauseSeriesQueue = () =>
  useApiMutation(
    (body: { seriesId: number; resumeAt?: string }) => apiPut<QueuePauseDto>('/queue/pause/series', body),
    { setQuery: ['queue-pause'], invalidate: [['queue-eta']] },
  )

export const useResumeSeriesQueue = () =>
  useApiMutation((seriesId: number) => apiDelete<QueuePauseDto>(`/queue/pause/series/${seriesId}`), {
    setQuery: ['queue-pause'], invalidate: [['queue-eta']],
  })

export const useQueueEta = (enabled = true) =>
  useQuery({
    queryKey: ['queue-eta'],
    queryFn: ({ signal }) => api<QueueEtaDto>('/queue/eta', { signal }),
    enabled,
    refetchInterval: 30_000,
    meta: { silent: true },
  })

export const useClearQueue = () =>
  useApiMutation(() => apiDelete<{ cleared: number }>('/queue'), {
    invalidate: [['queue'], ['queue-summary'], ['queue-history']],
  })

export function useReorderQueue() {
  const qc = useQueryClient()
  const isQueuePage = (q: { queryKey: readonly unknown[] }) => typeof q.queryKey[1] === 'number'
  return useMutation({
    mutationFn: (body: { orderedIds: number[]; movedId?: number }) => apiPut('/queue/reorder', body),
    onMutate: async ({ orderedIds }) => {
      await qc.cancelQueries({ queryKey: ['queue'] })
      const previous = qc.getQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: isQueuePage })
      const rank = new Map(orderedIds.map((id, index) => [id, index]))
      qc.setQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: isQueuePage }, (data) =>
        data && Array.isArray(data.items)
          ? { ...data, items: [...data.items].sort((a, b) => (rank.get(a.id) ?? 0) - (rank.get(b.id) ?? 0)) }
          : data,
      )
      return { previous }
    },
    onError: (_err, _vars, ctx) => ctx?.previous.forEach(([key, data]) => qc.setQueryData(key, data)),
    onSuccess: () => void qc.invalidateQueries({ queryKey: ['queue'] }),
  })
}

export const sourceMappingsKey = (seriesId: number) => ['sourcemappings', seriesId]
export const useSourceMappings = (seriesId: number, enabled = true) =>
  useApiQuery<SourceMappingDto[]>(sourceMappingsKey(seriesId), `/sourcemapping?seriesId=${seriesId}`, { enabled })

export const sourceNearMissesKey = (seriesId: number) => ['sourcenearmisses', seriesId]
export const useSourceNearMisses = (seriesId: number, enabled = true) =>
  useApiQuery<SourceNearMissDto[]>(sourceNearMissesKey(seriesId), `/sourcemapping/nearmisses?seriesId=${seriesId}`, { enabled })

export const useDismissNearMiss = (seriesId: number) =>
  useApiMutation((id: number) => apiPost(`/sourcemapping/nearmisses/${id}/dismiss`), {
    invalidate: [['sourcenearmisses', seriesId]],
  })

export interface MonitorModeResult { mode: string }
export const useSetMonitorMode = () =>
  useSeriesMutation<MonitorModeResult, { seriesId: number; mode: string }, SeriesDto>(
    ({ seriesId, mode }) => apiPost<MonitorModeResult>(`/series/${seriesId}/monitormode`, { mode }),
    ({ mode }) => ({ monitorNewItems: mode, monitored: mode !== 'None' }),
    { invalidate: [['series']] },
  )

export interface SetUpgradeProfileResult { upgradeProfileId: number | null }
export const useSetReadFileCleanup = () =>
  useApiMutation(
    ({ seriesId, mode }: { seriesId: number; mode: string }) => apiPost<{ readFileCleanup: string }>(`/series/${seriesId}/readcleanup`, { mode }),
    { invalidate: [['series'], ['chapters']] },
  )

export const useSetSeriesPageConversion = () =>
  useApiMutation(
    ({ seriesId, mode }: { seriesId: number; mode: string }) => apiPost<{ pageConversion: string }>(`/series/${seriesId}/pageconversion`, { mode }),
    {
      invalidate: [['series']],
      onSuccess: (_d, _v, qc) => void qc.invalidateQueries({ queryKey: ['page-conversion'], exact: true }),
    },
  )

export interface ReadFileCleanupSettings { enabled: boolean; days: number; keepLast: boolean }
export const useReadFileCleanupSettings = () =>
  useApiQuery<ReadFileCleanupSettings>(['settings', 'readcleanup'], '/settings/readcleanup')

export const useSaveReadFileCleanupSettings = () =>
  useOptimisticMutation<ReadFileCleanupSettings, ReadFileCleanupSettings, ReadFileCleanupSettings>(
    (body) => apiPut<ReadFileCleanupSettings>('/settings/readcleanup', body),
    ['settings', 'readcleanup'],
    (body) => body,
    { invalidate: [['settings', 'readcleanup'], ['series'], ['chapters']] },
  )

export const useSetUpgradeProfile = () =>
  useApiMutation(
    ({ seriesId, upgradeProfileId }: { seriesId: number; upgradeProfileId: number | null }) =>
      apiPost<SetUpgradeProfileResult>(`/series/${seriesId}/upgradeprofile`, { upgradeProfileId }),
    { invalidate: [['series'], ['chapters'], ['upgrades'], ['series-files'], ['source-order']] },
  )

export interface SetIncognitoResult { incognito: string }

export function invalidateActivityVisibility(qc: QueryClient) {
  invalidateAll(qc, [['stats'], ['progress'], ['reading-behaviour'], ['taste-insights'], ['taste-profile'], ['recommendations']])
}

export const useSetIncognito = () =>
  useApiMutation(
    ({ seriesId, mode }: { seriesId: number; mode: string }) => apiPost<SetIncognitoResult>(`/series/${seriesId}/incognito`, { mode }),
    {
      invalidate: (_d, { seriesId }) => [['series', seriesId], ['series']],
      onSuccess: (_d, _v, qc) => invalidateActivityVisibility(qc),
    },
  )

export interface SetSeriesNotificationsResult { notificationMode: string }
export const useSetSeriesNotificationMode = () =>
  useSeriesMutation<SetSeriesNotificationsResult, { seriesId: number; mode: string }, SeriesDto>(
    ({ seriesId, mode }) => apiPost<SetSeriesNotificationsResult>(`/series/${seriesId}/notifications`, { mode }),
    ({ mode }) => ({ notificationMode: mode }),
    { invalidate: (_d, { seriesId }) => [['series', seriesId], ['series']] },
  )

export function useSetSeriesPrepareAhead() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, chapters }: { seriesId: number; chapters: number | null }) =>
      apiPost<{ prepareChapters: number | null }>(`/series/${seriesId}/prepare-ahead`, { chapters }),
    ...optimistic<{ seriesId: number; chapters: number | null }>(qc, ({ seriesId, chapters }) => [
      {
        key: ['series', seriesId],
        update: (old: SeriesDto) => (old.prepareAhead ? { ...old, prepareAhead: { ...old.prepareAhead, chapters } } : old),
      },
    ]),
  })
}

export interface SetReadingStatusResult { readingStatus: string }

const readingStatusVersions = new Map<number, number>()
export const readingStatusVersion = (seriesId: number): number => readingStatusVersions.get(seriesId) ?? 0

export function useSetReadingStatus() {
  const qc = useQueryClient()
  const series = optimisticSeries<{ seriesId: number; status: ReadingStatus }, SeriesDto>(qc, ({ status }) => ({
    readingStatus: status,
    readingStatusAuto: false,
  }))
  return useMutation({
    mutationFn: ({ seriesId, status }: { seriesId: number; status: ReadingStatus }) =>
      apiPut<SetReadingStatusResult>(`/series/${seriesId}/reading-status`, { status }),
    meta: { silent: true },
    onMutate: async (vars) => {
      readingStatusVersions.set(vars.seriesId, (readingStatusVersions.get(vars.seriesId) ?? 0) + 1)
      let removedHomeReading: { key: readonly unknown[]; item: HomeReadingItem; index: number }[] | null = null
      if (vars.status === 'OnHold' || vars.status === 'Dropped') {
        await qc.cancelQueries({ queryKey: ['home', 'reading'] })
        removedHomeReading = []
        for (const [key, data] of qc.getQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] })) {
          if (!data) continue
          const index = data.continueReading.findIndex((i) => i.seriesId === vars.seriesId)
          if (index < 0) continue
          removedHomeReading.push({ key, item: data.continueReading[index], index })
          qc.setQueryData<HomeReadingResponse>(key, { continueReading: data.continueReading.filter((i) => i.seriesId !== vars.seriesId) })
        }
      }
      return { seriesCtx: await series.onMutate(vars), removedHomeReading }
    },
    onError: (err, vars, ctx) => {
      for (const { key, item, index } of ctx?.removedHomeReading ?? []) {
        qc.setQueryData<HomeReadingResponse>(key, (cur) => {
          if (!cur || cur.continueReading.some((i) => i.seriesId === item.seriesId)) return cur
          const next = [...cur.continueReading]
          next.splice(Math.min(index, next.length), 0, item)
          return { continueReading: next }
        })
      }
      series.onError(err, vars, ctx?.seriesCtx)
    },
    onSettled: (data, err, vars) => {
      series.onSettled(data, err, vars)
      void qc.invalidateQueries({ queryKey: ['home', 'reading'] })
    },
    onSuccess: (_d, { seriesId }) => invalidateAll(qc, [['series', seriesId], ['series'], ['reader-ending', seriesId]]),
  })
}

export const useBulkSetReadingStatus = () =>
  useApiMutation(
    (body: { seriesIds: number[]; status: ReadingStatus }) => apiPost<{ updated: number }>('/series/reading-status/bulk', body),
    {
      invalidate: [['series'], ['home', 'reading']],
      meta: { silent: true },
      onSuccess: (_d, { seriesIds }) => {
        for (const id of seriesIds) readingStatusVersions.set(id, (readingStatusVersions.get(id) ?? 0) + 1)
      },
    },
  )

export const useBulkSetUpgradeProfile = () =>
  useApiMutation(
    (body: { seriesIds: number[]; upgradeProfileId: number | null }) => apiPost<{ updated: number }>('/series/upgradeprofile/bulk', body),
    { invalidate: [['series'], ['upgrades'], ['source-order']], meta: { silent: true } },
  )

export const useBulkSetSeriesNotificationMode = () =>
  useApiMutation(
    (body: { seriesIds: number[]; mode: string }) => apiPost<{ updated: number }>('/series/notifications/bulk', body),
    { invalidate: [['series']], meta: { silent: true } },
  )

export interface SetRatingResult {
  rating: number | null
  provisionalRating?: number | null
  provisionalAtChapter?: number | null
  soFarSyncAsk?: { service: string; label: string }[]
}

export const useSetRating = ({ silent = false }: { silent?: boolean } = {}) =>
  useSeriesMutation<SetRatingResult, { seriesId: number; rating: number | null }, SeriesDto>(
    ({ seriesId, rating }) => apiPut<SetRatingResult>(`/series/${seriesId}/rating`, { rating }),
    ({ rating }) => ({ rating, ...(rating !== null ? { provisionalRating: null } : {}) }),
    { meta: { silent }, invalidate: affectedKeyTuples },
  )

function useRatingMutation<V extends { seriesId: number }>(
  mutationFn: (vars: V) => Promise<SetRatingResult>,
  after?: (data: SetRatingResult, vars: V) => void,
  toPatch?: (vars: V) => Partial<SeriesDto>,
) {
  const qc = useQueryClient()
  return useApiMutation(mutationFn, {
    ...(toPatch ? optimisticSeries<V, SeriesDto>(qc, toPatch) : {}),
    invalidate: (_d, { seriesId }) => [
      ...(!toPatch ? [['series', seriesId], ['series']] : []),
      ['rating-checkpoint', seriesId],
      ['rating-history', seriesId],
      ...affectedKeyTuples,
    ],
    onSuccess: (data, vars) => after?.(data, vars),
  })
}

export type RatingCheckpoint = 'hooked' | 'caughtUp' | 'volumeEnd'

export interface RatingHistoryEntry {
  rating: number
  final: boolean
  atChapter: number | null
  origin: 'Manual' | 'Checkpoint' | 'Finish' | 'Import'
  createdAt: string
}

export const useRatingHistory = (seriesId: number) =>
  useApiQuery<RatingHistoryEntry[]>(['rating-history', seriesId], `/series/${seriesId}/rating-history`)

export interface RatingCheckpointState { checkpoint: RatingCheckpoint | null; provisionalRating: number | null }
export const useRatingCheckpoint = (seriesId: number | undefined, chapterId: number, enabled: boolean) =>
  useApiQuery<RatingCheckpointState>(
    ['rating-checkpoint', seriesId, chapterId],
    `/series/${seriesId}/rating-checkpoint`,
    {
      enabled: enabled && seriesId != null,
      staleTime: 0,
      refetchInterval: (q) => (q.state.data?.checkpoint == null && q.state.dataUpdateCount < 4 ? 1500 : false),
    },
  )

export const useDismissRatingCheckpoint = () =>
  useApiMutation((seriesId: number) => apiPost(`/series/${seriesId}/rating-checkpoint/dismiss`), {
    invalidate: (_d, seriesId) => [['series', seriesId]],
    onSuccess: (_d, seriesId, qc) =>
      qc.setQueriesData<RatingCheckpointState>({ queryKey: ['rating-checkpoint', seriesId] }, (old) =>
        old ? { ...old, checkpoint: null } : old,
      ),
  })

export interface RatingPromptsSettings { enabled: boolean; volumes: boolean }
export const useRatingPromptsSettings = () =>
  useApiQuery<RatingPromptsSettings>(['settings', 'rating-prompts'], '/settings/rating-prompts')

export const useSaveRatingPromptsSettings = () =>
  useOptimisticMutation<RatingPromptsSettings, RatingPromptsSettings, RatingPromptsSettings>(
    (settings) => apiPut<RatingPromptsSettings>('/settings/rating-prompts', settings),
    ['settings', 'rating-prompts'],
    (settings) => settings,
    { seededBySave: true, setQuery: ['settings', 'rating-prompts'] },
  )

export interface ReadingStatusSettings { autoHoldDays: number | null; autoDropDays: number | null }
export const useReadingStatusSettings = () =>
  useApiQuery<ReadingStatusSettings>(['settings', 'reading-status'], '/settings/reading-status')

export const useSaveReadingStatusSettings = () =>
  useOptimisticMutation<ReadingStatusSettings, ReadingStatusSettings, ReadingStatusSettings>(
    (settings) => apiPut<ReadingStatusSettings>('/settings/reading-status', settings),
    ['settings', 'reading-status'],
    (settings) => settings,
    { seededBySave: true, setQuery: ['settings', 'reading-status'] },
  )

export const useSetProvisionalRating = () =>
  useRatingMutation(
    ({ seriesId, rating }: { seriesId: number; rating: number | null }) =>
      apiPut<SetRatingResult>(`/series/${seriesId}/rating/provisional`, { rating }),
    (data, { seriesId }) => { if (data.soFarSyncAsk?.length) askSoFarSync({ trackers: data.soFarSyncAsk, seriesId }) },
    ({ rating }) => ({ provisionalRating: rating }),
  )

export const useSetSoFarSync = () =>
  useApiMutation(
    (body: { services: string[]; enabled: boolean; seriesId?: number }) =>
      apiPut<{ services: string[]; enabled: boolean }>('/scrobble/sofar', body),
    { invalidate: [['scrobble', 'status']] },
  )

export const useFinalizeRating = () =>
  useRatingMutation(({ seriesId }: { seriesId: number }) => apiPost<SetRatingResult>(`/series/${seriesId}/rating/finalize`))

export function useRateSeries() {
  const final = useSetRating()
  const provisional = useSetProvisionalRating()
  const saved = useRef(new Map<string, number | null>())
  return {
    isPending: final.isPending || provisional.isPending,
    rate: (
      series: Pick<SeriesDto, 'id' | 'rating' | 'provisionalRating' | 'finished' | 'readChapterCount'>,
      rating: number | null,
      onSuccess?: (soFar: boolean, undo: (() => void) | null) => void,
    ) => {
      const soFar = rating === null ? isProvisional(series) : ratesProvisionally(series)
      const mutation = soFar ? provisional : final
      const key = `${series.id}:${soFar ? 'so-far' : 'final'}`
      const before = saved.current.has(key)
        ? (saved.current.get(key) ?? null)
        : ((soFar ? series.provisionalRating : series.rating) ?? null)
      const replacesSoFar = !soFar && rating !== null && before === null && series.provisionalRating != null
      const send = (value: number | null, after?: () => void) =>
        mutation.mutate({ seriesId: series.id, rating: value }, {
          onSuccess: () => { saved.current.set(key, value); after?.() },
        })
      send(rating, () => onSuccess?.(soFar, replacesSoFar ? null : () => send(before)))
    },
  }
}

export const TAGS_KEY = ['tags']
export const useTags = (enabled = true) => useApiQuery<TagDto[]>(TAGS_KEY, '/tags', { staleTime: 60 * 1000, enabled })
export const useCreateTag = ({ silent = false }: { silent?: boolean } = {}) =>
  useApiMutation((body: { label: string; color?: string }) => apiPost<TagDto>('/tags', body), {
    meta: { silent }, invalidate: [['tags']],
  })

export const useUpdateTag = () =>
  useApiMutation(({ id, ...body }: { id: number; label?: string; color?: string }) => apiPut<TagDto>(`/tags/${id}`, body), {
    invalidate: [['tags'], ['series']],
  })

export const useDeleteTag = () =>
  useApiMutation((id: number) => apiDelete(`/tags/${id}`), { invalidate: [['tags'], ['series']] })

export const useSetSeriesTags = () =>
  useApiMutation(
    ({ seriesId, tagIds }: { seriesId: number; tagIds: number[] }) => apiPut<{ tagIds: number[] }>(`/series/${seriesId}/tags`, { tagIds }),
    {
      meta: { silent: true },
      invalidate: (_d, { seriesId }) => [['series', seriesId], ['series'], ['tags']],
      onSuccess: (data, { seriesId }, qc) =>
        qc.setQueryData<SeriesDto>(seriesDetailKey(seriesId), (series) => series && { ...series, tagIds: data.tagIds }),
    },
  )

export const useBulkTag = () =>
  useApiMutation(
    (body: { seriesIds: number[]; add: number[]; remove: number[] }) => apiPost<{ updated: number }>('/tags/bulk', body),
    { invalidate: [['series'], ['tags']], meta: { silent: true } },
  )

export const SAVED_FILTERS_KEY = ['library-filters']
export const useSavedFilters = (enabled = true) =>
  useApiQuery<SavedFilterDto[]>(SAVED_FILTERS_KEY, '/library/filters', { staleTime: 60 * 1000, enabled })

export const useSaveFilter = () =>
  useApiMutation(
    ({ id, name, spec }: { id?: number; name: string; spec: LibraryFilterSpec }) =>
      id ? apiPut<SavedFilterDto>(`/library/filters/${id}`, { name, spec }) : apiPost<SavedFilterDto>('/library/filters', { name, spec }),
    { invalidate: [['library-filters']], meta: { silent: true } },
  )

export const useSetDefaultSavedFilter = () =>
  useApiMutation(
    ({ id, isDefault }: { id: number; isDefault: boolean }) => apiPut<SavedFilterDto>(`/library/filters/${id}/default`, { isDefault }),
    { invalidate: [['library-filters']] },
  )

export function useReorderSavedFilters() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (ids: number[]) => apiPut<SavedFilterDto[]>('/library/filters/order', { ids }),
    onMutate: async (ids) => {
      await qc.cancelQueries({ queryKey: ['library-filters'] })
      qc.setQueryData<SavedFilterDto[]>(['library-filters'], (cur) =>
        cur ? ids.map((id) => cur.find((f) => f.id === id)).filter((f) => f != null) : cur,
      )
    },
    onSettled: () => void qc.invalidateQueries({ queryKey: ['library-filters'] }),
  })
}

export const useRestoreSavedFilter = () =>
  useApiMutation((filter: SavedFilterDto) => apiPost<SavedFilterDto>('/library/filters/restore', filter), {
    invalidate: [['library-filters'], ['custom-rail-items']],
  })

export const useDeleteSavedFilter = () =>
  useApiMutation((id: number) => apiDelete(`/library/filters/${id}`), { invalidate: [['library-filters']] })

export const useSearchMissing = () =>
  useApiMutation((seriesId: number) => apiPost<{ queued: number }>(`/series/${seriesId}/searchmissing`), {
    invalidate: [['queue'], ['queue-summary'], ['series']],
  })

export interface HealthIssue { type: string; severity: string; message: string }
export const HEALTH_KEY = ['health']
export const useHealth = (enabled = true) =>
  useApiQuery<HealthIssue[]>(HEALTH_KEY, '/system/health', { staleTime: STATUS_STALE_MS, refetchInterval: 180_000, enabled })

export const UPDATE_STATUS_KEY = ['system', 'update']
export const useUpdateStatus = (enabled = true) =>
  useApiQuery<UpdateStatusDto>(UPDATE_STATUS_KEY, '/system/update', { enabled })

export interface OpdsSettings {
  enabled: boolean
  trackProgress: boolean
  hasToken: boolean
  tokenPrefix: string | null
  feedUrl: string | null
  komga: boolean
}

export const useOpdsSettings = () => useApiQuery<OpdsSettings>(['settings', 'opds'], '/settings/opds')

export function useSaveOpdsSettings() {
  const qc = useQueryClient()
  const merge = optimisticMerge(
    qc,
    ['settings', 'opds'],
    ({ enabled, trackProgress, komga }: { enabled: boolean; trackProgress: boolean; komga?: boolean }) => ({
      enabled, trackProgress, ...(komga !== undefined && { komga }),
    }),
    { seededBySave: true },
  )
  return useMutation({
    mutationFn: (settings: { enabled: boolean; trackProgress: boolean; komga?: boolean; password?: string }) =>
      apiPut<OpdsSettings>('/settings/opds', settings),
    ...merge,
    onError: (error, vars, snapshot) => {
      merge.onError(error, vars, snapshot)
      refreshMintProofOn(qc, error)
    },
    onSuccess: (data) => qc.setQueryData(['settings', 'opds'], data),
  })
}

export function useRotateOpdsToken() {
  const qc = useQueryClient()
  return useApiMutation(
    (password?: string) => apiPost<OpdsSettings>('/settings/opds/token', { password: password || undefined }),
    { setQuery: ['settings', 'opds'], onError: (error) => refreshMintProofOn(qc, error) },
  )
}

export const useUpdateSettings = () => useApiQuery<UpdateSettingsDto>(['settings', 'updates'], '/settings/updates')
export const useSaveUpdateSettings = () =>
  useOptimisticMutation<UpdateSettingsDto, boolean, UpdateSettingsDto>(
    (checkForUpdates) => apiPut<UpdateSettingsDto>('/settings/updates', { checkForUpdates }),
    ['settings', 'updates'],
    (checkForUpdates) => ({ checkForUpdates }),
    { invalidate: [['settings', 'updates']] },
  )

export const useHostInfo = (enabled = true) => useApiQuery<HostInfoDto>(['system', 'host'], '/system/host', { enabled })
export const useSetNetworkAccess = () =>
  useApiMutation((allowNetwork: boolean) => apiPut<HostInfoDto>('/system/host/network', { allowNetwork }), {
    setQuery: ['system', 'host'],
  })

export const useRestartMaki = () => useApiMutation(() => apiPost('/system/restart'))
export const useApplyUpdate = () => useApiMutation(() => apiPost('/system/update/apply'))
export const useCheckForUpdatesNow = () =>
  useApiMutation(() => apiPost<UpdateStatusDto>('/settings/updates/check'), { setQuery: ['system', 'update'] })

export type SourceMatchState = 'Searching' | 'Matched' | 'NoMatch' | 'Failed'
export type SourceMatchProgress = Record<string, SourceMatchState>

export interface SourceInfo {
  name: string
  displayName: string
  baseUrl: string
  provider?: 'suwayomi' | 'custom' | null
  suwayomi?: SuwayomiSourceState | null
  custom?: CustomSourceState | null
  needsFlareSolverr: boolean
  supportsLanguageFilter: boolean
  scanlationGroups?: boolean
  supportedLanguages: string[]
  enabled: boolean
  kind?: SourceKind
  content?: SourceContent[]
  rating?: SourceRating
  defaultEnabled?: boolean
  defaultRank?: number
  quality?: SourceQualitySummary | null
}

export interface CustomSourceState {
  id: string
  hasSearch: boolean
  invalid: boolean
  problem: string | null
  failing?: boolean
  origin?: {
    repository: string | null
    repositoryName: string | null
    version: number
    updateAvailable: boolean
    latestVersion: number | null
  } | null
  detached?: boolean
  canRevert?: boolean
}

export interface SuwayomiSourceState {
  sourceId: string
  siteName: string
  lang: string
  mixedLanguage: boolean
  chapterLanguage: string | null
  needsSetup: boolean
  missing: boolean
}

export interface SourceQualitySummary {
  rating: 'high' | 'good' | 'fair' | 'low'
  bitsPerPixel: number
  basis: 'library' | 'baseline'
  samples: number
  series: number
}

export type SourceKind = 'official' | 'scanlator' | 'aggregator'
export type SourceContent = 'manga' | 'manhwa' | 'manhua' | 'webtoon' | 'doujinshi'
export type SourceRating = 'general' | 'mature' | 'adult'
export const SOURCES_KEY = ['sources']
export const useSources = (enabled = true) =>
  useApiQuery<SourceInfo[]>(SOURCES_KEY, '/search/sources', { staleTime: Infinity, enabled })

export const useSourceMatchFailures = (seriesId: number) =>
  useQuery<string[]>({ queryKey: ['sourcematch-failed', seriesId], queryFn: () => [], enabled: false, initialData: [], staleTime: Infinity })

export const useSourceMatchProgress = (seriesId: number) =>
  useQuery<SourceMatchProgress>({ queryKey: ['sourcematch-progress', seriesId], queryFn: () => ({}), enabled: false, initialData: {}, staleTime: Infinity })

export interface SourceSearchResult {
  sourceSeriesId: string
  title: string
  url: string
  coverUrl: string | null
  description: string | null
}

export const useSourceSearch = (sourceName: string, query: string) =>
  useQuery({
    queryKey: ['source-search', sourceName, query],
    queryFn: ({ signal }) => api<SourceSearchResult[]>(`/search/source${qs({ sourceName, query })}`, { signal }),
    enabled: sourceName.length > 0 && query.trim().length > 1,
    staleTime: 5 * 60 * 1000,
  })

export interface ResolvedSourceUrl {
  sourceName: string
  displayName: string
  sourceSeriesId: string
  title: string
  url: string
  coverUrl: string | null
}

export const useResolveSourceUrl = (url: string) =>
  useApiQuery<ResolvedSourceUrl>(['resolve-source', url], `/search/resolvesource?url=${encodeURIComponent(url)}`, {
    enabled: url.length > 0, retry: false, staleTime: 5 * 60 * 1000,
  })

export const useCreateMapping = () =>
  useApiMutation(
    (mapping: { seriesId: number; sourceName: string; sourceSeriesId: string; url: string; priority?: number }) =>
      apiPost<SourceMappingDto>('/sourcemapping', mapping),
    {
      invalidate: (_d, v) => [
        ['sourcemappings', v.seriesId], ['sourcenearmisses', v.seriesId],
        ['source-order', v.seriesId], ['chapters', v.seriesId], ['series', v.seriesId],
      ],
    },
  )

export const useAutoMatchSources = () =>
  useApiMutation((seriesIds: number[]) => apiPost<{ queued: number }>('/sourcemapping/automatch', { seriesIds }), {
    invalidate: [['series']],
  })

export function useUpdateMapping() {
  const qc = useQueryClient()
  const mutationKey = ['sourcemapping', 'update']
  return useMutation({
    mutationKey,
    scope: { id: 'sourcemapping-update' },
    mutationFn: (mapping: SourceMappingDto) => apiPut<SourceMappingDto>(`/sourcemapping/${mapping.id}`, mapping),
    onMutate: async (mapping) => {
      const key = sourceMappingsKey(mapping.seriesId)
      await qc.cancelQueries({ queryKey: key })
      qc.setQueryData<SourceMappingDto[]>(key, (list) => list?.map((m) => (m.id === mapping.id ? { ...m, ...mapping } : m)))
    },
    onSettled: (_d, _e, v) => {
      if (qc.isMutating({ mutationKey }) === 1) {
        invalidateAll(qc, [['sourcemappings', v.seriesId], ['source-order', v.seriesId], ['series', v.seriesId]])
      }
    },
  })
}

export const useReorderMappings = () =>
  useApiMutation(
    (value: { seriesId: number; orderedMappingIds: number[] }) => apiPut<SourceMappingDto[]>('/sourcemapping/priority', value),
    { invalidate: (_d, v) => [['sourcemappings', v.seriesId], ['source-order', v.seriesId]] },
  )

export const useStartSourceCompare = () =>
  useApiMutation(
    (value: { seriesId: number; chapterNumber?: number }) => apiPost<CompareSnapshot>('/sourcemapping/compare', value),
    { setQuery: (_d, v) => ['source-compare', v.seriesId] },
  )

export const useSourceCompare = (seriesId: number, enabled: boolean) =>
  useApiQuery<CompareSnapshot>(['source-compare', seriesId], `/sourcemapping/compare?seriesId=${seriesId}`, {
    enabled, retry: false, refetchInterval: (q) => (q.state.data?.running ? 1500 : false),
  })

export const useRedownloadFromSource = () =>
  useApiMutation(
    (value: { seriesId: number; sourceName: string }) => apiPost<{ queued: number; unavailable: number }>('/chapter/redownload', value),
    { invalidate: (_d, v) => [['chapters', v.seriesId], ['queue'], ['queue-summary']] },
  )

export const useDeleteMapping = () =>
  useApiMutation(({ id }: { id: number; seriesId: number }) => apiDelete(`/sourcemapping/${id}`), {
    invalidate: (_d, v) => [['sourcemappings', v.seriesId], ['source-order', v.seriesId], ['series', v.seriesId]],
  })

export interface SourceMappingRemovalResult {
  removedChapters: number
  retainedChapters: number
  detachedFiles: number
  deletedFiles: number
  failedFileDeletions: number
  failedFileDeletionPaths: string[]
}

export const useRemoveMapping = () =>
  useApiMutation(
    ({ id, deleteFiles }: { id: number; seriesId: number; deleteFiles: boolean }) =>
      apiPost<SourceMappingRemovalResult>(`/sourcemapping/${id}/remove`, { deleteFiles }),
    {
      invalidate: (_d, v) => [
        ['sourcemappings', v.seriesId], ['source-order', v.seriesId], ['chapters', v.seriesId],
        ['series-files', v.seriesId], ['reader-progress', v.seriesId], ['series'],
        ['queue'], ['queue-summary'], ['queue-history'],
      ],
    },
  )

export type IndexerBackend = 'prowlarr' | 'jackett'
export interface IndexerSettings { backend: IndexerBackend; url: string | null; apiKey: string | null }
export type DownloadClientKind = 'qbittorrent' | 'transmission' | 'deluge'

export interface DownloadClientSettings {
  kind: string | null
  url: string | null
  username: string | null
  password: string | null
  label: string | null
  pathMapFrom: string | null
  pathMapTo: string | null
}

export interface DownloadClientKindInfo {
  kind: DownloadClientKind
  name: string
  usesUsername: boolean
  defaultUrl: string
}

export const useDownloadClientKinds = () =>
  useApiQuery<DownloadClientKindInfo[]>(['downloadclient-kinds'], '/settings/downloadclient/kinds', { staleTime: Infinity })

export type ConnectionName = 'indexer' | 'downloadclient' | 'kavita' | 'flaresolverr'
export type ConnectionTestKey = Exclude<ConnectionName, 'indexer'> | 'suwayomi' | 'sourceproxy' | `indexer:${IndexerBackend}`

export interface ConnectionTestStatus {
  key: ConnectionTestKey
  ok: boolean
  message: string | null
  testedAt: string
}

export const CONNECTION_TESTS_KEY = ['settings', 'connection-tests'] as const
export const useConnectionTests = () => useApiQuery<ConnectionTestStatus[]>(CONNECTION_TESTS_KEY, '/settings/connection-tests')

export function useConnectionTest(key: ConnectionTestKey | undefined) {
  const { data, isSuccess } = useConnectionTests()
  return { status: data?.find((s) => s.key === key) ?? null, loaded: isSuccess }
}

export const invalidateConnectionTests = (qc: QueryClient) => void qc.invalidateQueries({ queryKey: CONNECTION_TESTS_KEY })
export const useConnectionSettings = <T,>(name: ConnectionName) =>
  useApiQuery<T>(['settings', name], `/settings/${name}`)

export const useSaveConnectionSettings = <T,>(name: ConnectionName) =>
  useApiMutation((value: T) => apiPut<T>(`/settings/${name}`, value), {
    invalidate: [
      ['settings', name],
      CONNECTION_TESTS_KEY,
      ...(name === 'kavita' ? ([['kavita-libraries'], ['reader-used']] as const) : []),
    ],
  })

export function useTestConnectionSettings<T>(name: ConnectionName) {
  const qc = useQueryClient()
  return useApiMutation((value: T) => apiPost<{ success: boolean }>(`/settings/${name}/test`, value), {
    onSettled: () => invalidateConnectionTests(qc),
  })
}

export interface SourceProxySettings { url: string | null; sources: string[] }

export interface SourceProxyTestResult {
  success: boolean
  status: number | null
  allowsPrivate: boolean | null
  flareSolverr: boolean | null
}

const SOURCE_PROXY_KEY = ['settings', 'source-proxy'] as const

export const useSourceProxy = (enabled = true) =>
  useApiQuery<SourceProxySettings>(SOURCE_PROXY_KEY, '/settings/source-proxy', { enabled })

export const useSaveSourceProxy = () =>
  useApiMutation((value: SourceProxySettings) => apiPut<SourceProxySettings>('/settings/source-proxy', value), {
    setQuery: SOURCE_PROXY_KEY,
    invalidate: [CONNECTION_TESTS_KEY],
  })

export function useTestSourceProxy() {
  const qc = useQueryClient()
  return useApiMutation(
    (value: { url: string | null; source: string }) => apiPost<SourceProxyTestResult>('/settings/source-proxy/test', value),
    { onSettled: () => invalidateConnectionTests(qc) },
  )
}

export interface IndexerOptions { indexerIds: string | null; categories: string | null }

export interface IndexerEntry {
  id: string
  name: string
  enabled: boolean
  protocol: string | null
  categories: { id: number; name: string }[]
}

export const useIndexerSettings = (backend?: IndexerBackend) =>
  useApiQuery<IndexerSettings>(
    backend ? ['settings', 'indexer', backend] : ['settings', 'indexer'],
    backend ? `/settings/indexer?backend=${backend}` : '/settings/indexer',
  )

export const useSaveIndexerSettings = () =>
  useApiMutation((value: IndexerSettings) => apiPut<IndexerSettings>('/settings/indexer', value), {
    invalidate: [['settings', 'indexer'], ['settings', 'indexer-options'], ['indexer-indexers'], CONNECTION_TESTS_KEY],
  })

export function useTestIndexerSettings() {
  const qc = useQueryClient()
  return useApiMutation((value: Partial<IndexerSettings>) => apiPost<{ success: boolean }>('/settings/indexer/test', value), {
    onSettled: () => invalidateConnectionTests(qc),
  })
}

export const useIndexerOptions = (backend: IndexerBackend | undefined) =>
  useApiQuery<IndexerOptions>(['settings', 'indexer-options', backend], `/settings/indexer/options?backend=${backend}`, {
    enabled: backend !== undefined,
  })

export const useSaveIndexerOptions = () =>
  useApiMutation((value: IndexerOptions & { backend: IndexerBackend }) => apiPut<IndexerOptions>('/settings/indexer/options', value), {
    invalidate: [['settings', 'indexer-options']],
  })

export interface KavitaLibrary { id: number; name: string | null }
export const useKavitaLibraries = (enabled: boolean) =>
  useApiQuery<KavitaLibrary[]>(['kavita-libraries'], '/settings/kavita/libraries', { enabled, retry: false, staleTime: 5 * 60 * 1000 })

export const useIndexerList = (backend: IndexerBackend | undefined, enabled: boolean) =>
  useApiQuery<IndexerEntry[]>(['indexer-indexers', backend], `/settings/indexer/indexers?backend=${backend}`, {
    enabled: enabled && backend !== undefined, retry: false, staleTime: 5 * 60 * 1000,
  })

export interface ReleaseDto {
  guid: string
  title: string
  size: number
  indexer: string
  seeders: number | null
  leechers: number | null
  protocol: string
  infoUrl: string | null
}

export interface ReleaseRowDto extends ReleaseDto { parsed: ReleaseParsedDto | null }

export interface ReleaseSearchResult {
  query: string
  tried?: string[]
  releases: ReleaseRowDto[]
  minSeeders?: number
}

export const useReleaseSearch = (seriesId: number, enabled: boolean, query?: string) =>
  useApiQuery<ReleaseSearchResult>(
    ['releases', seriesId, query ?? ''],
    `/release${qs({ seriesId, query })}`,
    { enabled, staleTime: 5 * 60 * 1000, retry: false, meta: { silent: true } },
  )

export function useGrabRelease() {
  const qc = useQueryClient()
  return useApiMutation(
    (payload: { seriesId: number; release: Pick<ReleaseDto, 'guid'> }) =>
      apiPost<{ queueItemId: number }>('/release/grab', { seriesId: payload.seriesId, release: { guid: payload.release.guid } }),
    {
      invalidate: [['queue'], ['queue-summary']],
      onError: (error, { seriesId }) => {
        if (error instanceof ApiError && error.code === 'error.release.searchExpired') {
          void qc.invalidateQueries({ queryKey: ['releases', seriesId] })
        }
      },
    },
  )
}

export interface MetadataSettings {
  dumpPresent: boolean
  dumpSizeBytes: number | null
  dumpRefreshedAt: string | null
  dumpDownloadFailed: boolean
}

export const METADATA_SETTINGS_KEY = ['settings', 'metadata']
export const useMetadataSettings = () =>
  useApiQuery<MetadataSettings>(METADATA_SETTINGS_KEY, '/settings/metadata', {
    refetchOnWindowFocus: (q) => q.state.status === 'error',
    refetchInterval: (q) => (q.state.data?.dumpPresent === false ? 5000 : false),
  })

export interface DumpProgress {
  running: boolean
  phase: string
  downloadedBytes: number
  totalBytes: number | null
  indexProgress: number | null
  bytesPerSecond: number | null
  estimatedSecondsRemaining: number | null
  startedAt: string | null
  finishedAt: string | null
  lastInstalled: boolean
  lastError: string | null
}

export const DUMP_PROGRESS_KEY = ['settings', 'metadata', 'dump-progress']
export const useDumpProgress = (enabled = true) =>
  useApiQuery<DumpProgress>(DUMP_PROGRESS_KEY, '/settings/metadata/dump-progress', {
    enabled, staleTime: STATUS_STALE_MS, refetchInterval: (q) => (q.state.data?.running ? 5000 : false),
  })

export interface MonitoringSettings { unmonitorSpecials: boolean; defaultMode: string; skipChapterZero: boolean }
export const useMonitoringSettings = () => useApiQuery<MonitoringSettings>(['settings', 'monitoring'], '/settings/monitoring')
export const useSaveMonitoringSettings = () =>
  useOptimisticMutation<MonitoringSettings, Partial<MonitoringSettings>, MonitoringSettings>(
    (patch) => apiPut<MonitoringSettings>('/settings/monitoring', patch),
    ['settings', 'monitoring'],
    (patch) => patch,
    { invalidate: [['settings', 'monitoring']] },
  )

export type ContentRating = 'safe' | 'suggestive' | 'erotica' | 'pornographic'
export const CONTENT_RATINGS: ContentRating[] = ['safe', 'suggestive', 'erotica', 'pornographic']

export function allowedContentRatings(max: ContentRating | string | undefined | null): ContentRating[] {
  const index = CONTENT_RATINGS.indexOf(max as ContentRating)
  return CONTENT_RATINGS.slice(0, index < 0 ? 1 : index + 1)
}

export const CONTENT_RATING_LABELS: Record<string, MessageDescriptor> = {
  safe: msg`Safe`,
  suggestive: msg`Suggestive`,
  erotica: msg`Erotica`,
  pornographic: msg`Pornographic`,
}

export interface DiscoverSettings { maxContentRating: ContentRating }
export const useDiscoverSettings = () => useApiQuery<DiscoverSettings>(['settings', 'discover'], '/settings/discover')
export const useSaveDiscoverSettings = () =>
  useOptimisticMutation<DiscoverSettings, ContentRating, DiscoverSettings>(
    (maxContentRating) => apiPut<DiscoverSettings>('/settings/discover', { maxContentRating }),
    ['settings', 'discover'],
    (maxContentRating) => ({ maxContentRating }),
    { invalidate: [['settings', 'discover']] },
  )

export type FolderNamingMode = 'rename' | 'keep-new-standard' | 'keep-original'

export interface LibrarySettings {
  writeComicInfo: boolean
  folderNamingMode: FolderNamingMode
  incognitoByRating?: Record<string, IncognitoMode>
  writeCoverToFolder?: boolean
  seriesFolderFormat?: string
  chapterFormat?: string
  chapterTitleFormat?: string
  renameImportedFiles?: boolean
  newSeriesMonitorMode?: string
}

export const useLibrarySettings = () => useApiQuery<LibrarySettings>(['settings', 'library'], '/settings/library')

function useOptimisticSettingsPut<TData, TVars extends object>(
  key: readonly unknown[],
  path: string,
  extraInvalidate: readonly (readonly unknown[])[] = [],
  merge: (old: TData | undefined, vars: TVars) => TData | undefined = (old, vars) => (old ? { ...old, ...vars } : (vars as unknown as TData)),
) {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (vars: TVars) => apiPut<TData>(path, vars),
    onMutate: async (vars) => {
      await qc.cancelQueries({ queryKey: key })
      const previous = qc.getQueryData<TData>(key)
      const next = merge(previous, vars)
      if (next !== undefined) qc.setQueryData<TData>(key, next)
      return { previous }
    },
    onError: (_err, _vars, ctx) => { if (ctx) qc.setQueryData(key, ctx.previous) },
    onSettled: () => invalidateAll(qc, [key, ...extraInvalidate]),
  })
}

export const useSaveLibrarySettings = () => useOptimisticSettingsPut<LibrarySettings, LibrarySettings>(['settings', 'library'], '/settings/library')

export interface WatermarkWorking {
  series: string
  phase: 'learning' | 'searching'
  file: number
  files: number
  holding: boolean
}

export interface WatermarkSettings {
  enabled: boolean
  series: number
  files: number
  searched: number
  total: number
  working: WatermarkWorking | null
  idle: boolean
}

export const useWatermarkSettings = () =>
  useApiQuery<WatermarkSettings>(['settings', 'watermarks'], '/settings/watermarks', {
    refetchInterval: (q) => {
      const data = q.state.data
      if (!data?.enabled) return false
      return data.working || (!data.idle && data.searched < data.total) ? 5_000 : 30_000
    },
  })

export const useSaveWatermarkSettings = () =>
  useOptimisticSettingsPut<WatermarkSettings, { enabled: boolean }>(
    ['settings', 'watermarks'],
    '/settings/watermarks',
    [['health-workspace', '/running']],
    (prev, vars) => (prev ? { ...prev, enabled: vars.enabled } : undefined),
  )

export interface CreditScanSettings { enabled: boolean }
export const useCreditScanSettings = () => useApiQuery<CreditScanSettings>(['settings', 'creditscan'], '/settings/creditscan')
export const useSaveCreditScanSettings = () =>
  useOptimisticSettingsPut<CreditScanSettings, CreditScanSettings>(
    ['settings', 'creditscan'],
    '/settings/creditscan',
    [['health-workspace', '/running']],
    (_prev, vars) => vars,
  )

export interface NameParsingLanguage { code: string; volumeWords: string[]; chapterWords: string[] }
export interface NameParsingSettings { languages: string[]; available: NameParsingLanguage[] }
export const useNameParsingSettings = () => useApiQuery<NameParsingSettings>(['settings', 'nameparsing'], '/settings/nameparsing')
export const useSaveNameParsingSettings = () =>
  useOptimisticMutation<NameParsingSettings, string[], NameParsingSettings>(
    (languages) => apiPut<NameParsingSettings>('/settings/nameparsing', { languages }),
    ['settings', 'nameparsing'],
    (languages) => ({ languages }),
    { seededBySave: true, setQuery: ['settings', 'nameparsing'] },
  )

export interface NamingToken {
  token: string
  category: string
  description: string
  example: string
  allowInDisplay?: boolean
  displayExample?: string | null
}

export interface NamingPreview {
  seriesFolder: string
  chapterFile: string
  seriesFolderErrors: string[]
  chapterErrors: string[]
  chapterTitleTitled?: string
  chapterTitleUntitled?: string
  chapterTitleOneShot?: string
  chapterTitleErrors?: string[]
}

export const useNamingTokens = () =>
  useApiQuery<NamingToken[]>(['settings', 'naming', 'tokens'], '/settings/naming/tokens', { staleTime: Infinity })

export const useNamingPreview = (seriesFolderFormat: string, chapterFormat: string, chapterTitleFormat?: string) =>
  useQuery({
    queryKey: ['settings', 'naming', 'preview', seriesFolderFormat, chapterFormat, chapterTitleFormat ?? ''],
    queryFn: () =>
      apiPost<NamingPreview>('/settings/naming/preview', {
        seriesFolderFormat,
        chapterFormat,
        ...(chapterTitleFormat !== undefined ? { chapterTitleFormat } : {}),
      }),
    enabled: seriesFolderFormat.length > 0 && chapterFormat.length > 0,
    placeholderData: (previous) => previous,
  })

export interface UpdateComicInfoResult { updated: number; total: number; skippedHardlinks: number }
export const useUpdateComicInfo = () =>
  useApiMutation(({ seriesId, replaceTitles = false }: { seriesId: number; replaceTitles?: boolean }) =>
    apiPost<UpdateComicInfoResult>(`/series/${seriesId}/updatecomicinfo`, { replaceTitles }),
  )

export interface SeriesRenameFile { chapterFileId: number; from: string; to: string }

export interface SeriesRenamePlan {
  seriesId: number
  title: string
  folderFrom: string
  folderTo: string
  files: SeriesRenameFile[]
  conflicts: string[]
  folderChanged: boolean
  hasChanges: boolean
  fingerprint: string
}

export interface SeriesRenameResult {
  plan: SeriesRenamePlan | null
  applied: boolean
  error: string | null
  warnings: string[]
}

export const useSeriesRenamePreview = (seriesId: number, enabled: boolean) =>
  useApiQuery<SeriesRenamePlan>(['series', seriesId, 'rename-preview'], `/series/${seriesId}/rename/preview`, { enabled })

export const useRenameSeries = (seriesId: number) =>
  useApiMutation((fingerprint: string) => apiPost<SeriesRenameResult>(`/series/${seriesId}/rename`, { fingerprint }), {
    meta: { silent: true },
    invalidate: [['series'], ['chapters', seriesId], ['series-files', seriesId]],
  })

export const useRenameManySeries = () =>
  useApiMutation((seriesIds: number[]) => apiPost<SeriesRenameResult[]>('/series/rename', { seriesIds }), {
    invalidate: [['series'], ['chapters'], ['series-files']],
  })

export interface SetupStatus { completed: boolean }
export const SETUP_STATUS_KEY = ['settings', 'setup']
export const useSetupStatus = () => useApiQuery<SetupStatus>(SETUP_STATUS_KEY, '/settings/setup', { staleTime: Infinity })
export const useCompleteSetup = () =>
  useApiMutation((completed: boolean) => apiPut<SetupStatus>('/settings/setup', { completed }), {
    invalidate: [['settings', 'setup']],
  })

export interface DownloadSettings {
  concurrentChapters: number
  retryEnabled: boolean
  retryMaxAttempts: number
  smartDownloadChaptersLeft: number
  smartDownloadChapters: number
  itemTimeoutMinutes: number
  useHardlinks: boolean
  bulkHoldThreshold: number
  sourceOrder: SourceOrderMode
  scoutOnMatch: boolean
  adaptiveRefresh: boolean
  removeCompleted: TorrentRemovalMode
  removeData: boolean
  volumeFirst: boolean
}

export type TorrentRemovalMode = 'never' | 'afterimport' | 'afterseeding'
export type SourceOrderMode = 'manual' | 'quality'
export const useDownloadSettings = () => useApiQuery<DownloadSettings>(['settings', 'download'], '/settings/download')

export function useSaveDownloadSettings(silentCodes?: string[]) {
  const qc = useQueryClient()
  return useSaveSettingsRecord<DownloadSettings>(
    ['settings', 'download'],
    '/settings/download',
    () => void qc.invalidateQueries({ queryKey: ['source-order'] }),
    { meta: silentCodes && { silentCodes } },
  )
}

export interface SourcePrioritySettings { order: string[]; disabled: string[] }
export const SOURCE_PRIORITY_KEY = ['settings', 'sources', 'priority']
export const useSourcePriority = (enabled = true) =>
  useApiQuery<SourcePrioritySettings>(SOURCE_PRIORITY_KEY, '/settings/sources/priority', { enabled, staleTime: 5 * 60 * 1000 })

export const useSaveSourcePriority = () =>
  useApiMutation((value: SourcePrioritySettings) => apiPut<SourcePrioritySettings>('/settings/sources/priority', value), {
    setQuery: SOURCE_PRIORITY_KEY,
    invalidate: [SOURCE_PRIORITY_KEY, ['sources'], ['settings', 'sources', 'languages']],
  })

export interface SourceLanguageSettings { order: string[]; disabled: string[]; available: string[] }
export const useSourceLanguages = (enabled = true) =>
  useApiQuery<SourceLanguageSettings>(['settings', 'sources', 'languages'], '/settings/sources/languages', { enabled })

export const useSaveSourceLanguages = () =>
  useApiMutation((value: SourceLanguageSettings) => apiPut<SourceLanguageSettings>('/settings/sources/languages', value), {
    invalidate: [['settings', 'sources', 'languages'], ['sources']],
  })

export const useRefreshMetadataDump = () =>
  useApiMutation(() => apiPost<{ started: boolean; alreadyRunning: boolean }>('/settings/metadata/refresh'))

export const ROOT_FOLDERS_KEY = ['rootfolders']

export function useRootFolders() {
  const { can } = useAuth()
  return useApiQuery<RootFolder[]>(ROOT_FOLDERS_KEY, '/rootfolder', { enabled: can('AddSeries'), staleTime: 2 * 60 * 1000 })
}

export const useSetRootFolderMinFree = () =>
  useApiMutation(
    ({ id, minFreeBytes }: { id: number; minFreeBytes: number | null }) => apiPut<RootFolder>(`/rootfolder/${id}/minfree`, { minFreeBytes }),
    { invalidate: [['rootfolders'], ['queue-pause']] },
  )

export const useAddRootFolder = () =>
  useApiMutation((path: string) => apiPost<RootFolder>('/rootfolder', { path }), {
    meta: { silent: true }, invalidate: [['rootfolders']],
  })

export interface FolderListing {
  path: string
  parent: string | null
  folders: { name: string; path: string }[]
}

export const useBrowseFolders = (path: string | null) =>
  useApiQuery<FolderListing>(
    ['rootfolders', 'browse', path],
    `/rootfolder/browse${path ? `?path=${encodeURIComponent(path)}` : ''}`,
    { enabled: path !== null, placeholderData: keepPreviousData, staleTime: 0, meta: { silent: true } },
  )

export interface RootFolderPathCheck {
  id: number
  oldPath: string
  path: string
  series: number
  foldersFound: number
  foldersMissing: number
  missingFolders: string[]
  busy: ('downloads' | 'imports' | 'moves' | 'scans' | 'conversions')[]
  warnings: ('kavitaPathMap' | 'downloadPathMap' | 'overlapsRoot')[]
}

export const useCheckRootFolderPath = () =>
  useApiMutation(({ id, path }: { id: number; path: string }) => apiPost<RootFolderPathCheck>(`/rootfolder/${id}/path/check`, { path }), {
    meta: { silent: true },
  })

export const useChangeRootFolderPath = () =>
  useApiMutation(({ id, path }: { id: number; path: string }) => apiPut<RootFolder>(`/rootfolder/${id}/path`, { path }), {
    meta: { silent: true }, invalidate: [['rootfolders'], ['series']],
  })

export const useDeleteRootFolder = () =>
  useApiMutation((id: number) => apiDelete(`/rootfolder/${id}`), { invalidate: [['rootfolders']] })

export interface ScrobbleConnection {
  service: string
  label: string
  configured: boolean
  connected: boolean
  username: string | null
  oAuth: boolean
  syncReading: boolean
  syncRatings: boolean
  syncSoFar?: boolean
  animeList: boolean
  animeSignals: boolean
  savedDetails?: boolean | null
  backOffUntil?: string | null
}

export interface ScrobbleCandidate { id: string; title: string; url: string }

export interface ScrobbleUnmatchedItem {
  kavitaSeriesId: number
  service: string
  title: string
  reason: string
  candidates: ScrobbleCandidate[]
  seriesId: number | null
  coverUrl: string | null
}

export interface ScrobbleSyncRow {
  title: string
  service: string
  chapter: number
  volume: number
  status: string | null
  at: string
  error: string | null
  seriesId: number | null
  coverUrl: string | null
}

export interface ScrobbleLogRow {
  timestamp: string
  level: string
  service: string
  title: string
  message: string
}

export interface ScrobbleStatus {
  connections: ScrobbleConnection[]
  running: boolean
  lastSyncAt: string | null
  nextSyncAt: string | null
  intervalMinutes: number
  planToRead: boolean
  recent: ScrobbleSyncRow[]
  unmatched: ScrobbleUnmatchedItem[]
  log: ScrobbleLogRow[]
}

export interface SystemStatus { version: string; isDevBuild?: boolean; upgradedFrom?: string | null }
export const SYSTEM_STATUS_KEY = ['system-status']
const systemStatusQuery = { queryKey: SYSTEM_STATUS_KEY, queryFn: () => api<SystemStatus>('/system/status'), staleTime: Infinity }
export const useSystemStatus = () => useQuery(systemStatusQuery)
export const useAppVersion = () => useQuery({ ...systemStatusQuery, select: (s: SystemStatus) => s.version })
export const useScrobbleStatus = (refetchInterval = 5000) =>
  useApiQuery<ScrobbleStatus>(['scrobble', 'status'], '/scrobble/status', { refetchInterval })

const SCROBBLE_KEYS = [['scrobble'], ['series-scrobble']] as const

export const useScrobbleSyncNow = () =>
  useApiMutation(() => apiPost<{ message: string }>('/scrobble/sync'), { invalidate: SCROBBLE_KEYS })

export const useScrobbleMatch = () =>
  useApiMutation((req: { kavitaSeriesId: number; service: string; remoteId: string }) => apiPost<{ message: string }>('/scrobble/match', req), {
    invalidate: SCROBBLE_KEYS,
  })

export const useScrobbleIgnore = () =>
  useApiMutation((req: { kavitaSeriesId: number; service: string }) => apiPost<{ message: string }>('/scrobble/ignore', req), {
    invalidate: SCROBBLE_KEYS,
  })

export const useScrobbleAuthStart = () =>
  useApiMutation((service: string) => api<{ url: string }>(`/scrobble/auth/${service}/start?origin=${encodeURIComponent(window.location.origin)}`))

export const useScrobbleDisconnect = () =>
  useApiMutation((service: string) => apiPost<{ message: string }>(`/scrobble/auth/${service}/disconnect`), { invalidate: [['scrobble']] })

export const useScrobblePreferences = () =>
  useApiMutation(
    ({ service, ...body }: { service: string; reading: boolean; ratings: boolean; anime?: boolean; soFar?: boolean }) =>
      apiPut<{ service: string; reading: boolean; ratings: boolean; anime: boolean | null; soFar: boolean | null }>(`/scrobble/preferences/${service}`, body),
    { invalidate: [['scrobble', 'status']] },
  )

export interface RatingImportItem {
  seriesId: number
  title: string
  localRating: number | null
  remoteScore: number
}

export interface RatingImportState {
  running: boolean
  computedAt: string | null
  error: string | null
  items: RatingImportItem[]
}

export const useStartRatingImport = () =>
  useApiMutation((service: string) => apiPost<{ started: boolean }>(`/scrobble/import-ratings/${service}/preview`), {
    meta: { silent: true },
    invalidate: (_d, service) => [['rating-import', service]],
  })

export const useRatingImport = (service: string, enabled: boolean) =>
  useApiQuery<RatingImportState>(['rating-import', service], `/scrobble/import-ratings/${service}`, {
    enabled, refetchInterval: (q) => (q.state.data?.running ? 1500 : false),
  })

export const useApplyRatingImport = () =>
  useApiMutation(
    ({ service, seriesIds }: { service: string; seriesIds: number[] }) =>
      apiPost<{ applied: number }>(`/scrobble/import-ratings/${service}/apply`, { seriesIds }),
    { invalidate: [['series'], ['recommendations']] },
  )

export interface ScrobbleSettings {
  aniListClientId: string | null
  aniListClientSecret: string | null
  malClientId: string | null
  malClientSecret: string | null
  mangaBakaToken: string | null
  kitsuClientId: string | null
  kitsuClientSecret: string | null
  kitsuEmail: string | null
  kitsuPassword: string | null
  mangaUpdatesUsername: string | null
  mangaUpdatesPassword: string | null
  kitsuPasswordSet: boolean
  mangaUpdatesPasswordSet: boolean
  mangaBakaTokenSet: boolean
  aniListClientSecretSet: boolean
  malClientSecretSet: boolean
  intervalMinutes: number
  planToRead: boolean
  libraryIds: string | null
  isAdmin: boolean
  clearSecrets?: ScrobbleSecret[]
}

export type ScrobbleSecret = 'mangaBakaToken' | 'kitsuPassword' | 'mangaUpdatesPassword' | 'aniListClientSecret' | 'malClientSecret'
export const useScrobbleSettings = () => useApiQuery<ScrobbleSettings>(['settings', 'scrobble'], '/settings/scrobble')

export function useSaveScrobbleSettings() {
  const qc = useQueryClient()
  return useSaveSettingsRecord<ScrobbleSettings>(['settings', 'scrobble'], '/settings/scrobble', () => {
    void qc.invalidateQueries({ queryKey: ['scrobble'] })
  })
}

export interface ImportListSettings { enabled: boolean; intervalMinutes: number }
export const useImportListSettings = () => useApiQuery<ImportListSettings>(['settings', 'importlists'], '/settings/importlists')
export const useSaveImportListSettings = () =>
  useApiMutation((value: ImportListSettings) => apiPut<ImportListSettings>('/settings/importlists', value), {
    setQuery: ['settings', 'importlists'], invalidate: [['importlists']],
  })

export const useImportLists = () => useApiQuery<ImportListsStatusDto>(['importlists'], '/importlists')

export function useSaveImportListPrefs() {
  const qc = useQueryClient()
  const key = ['importlists']
  const mutationKey = ['importlists', 'prefs']
  return useMutation({
    mutationKey,
    scope: { id: 'importlists-prefs' },
    mutationFn: ({ service, patch }: { service: string; patch: Partial<ImportListTrackerPrefs> }) => {
      const current = qc.getQueryData<ImportListsStatusDto>(key)?.trackers.find((t) => t.service === service)?.prefs
      return apiPut('/importlists/prefs', { service, ...current, ...patch })
    },
    onMutate: async ({ service, patch }) => {
      await qc.cancelQueries({ queryKey: key })
      qc.setQueryData<ImportListsStatusDto>(key, (data) =>
        data && {
          ...data,
          trackers: data.trackers.map((t) => (t.service === service ? { ...t, prefs: { ...t.prefs, ...patch } } : t)),
        },
      )
    },
    onSettled: () => { if (qc.isMutating({ mutationKey }) === 1) void qc.invalidateQueries({ queryKey: key }) },
  })
}

export const useRunImportList = () =>
  useApiMutation((value: { service?: string; full: boolean }) => apiPost<ImportListRunResponse>('/importlists/run', value), {
    invalidate: [['importlists']],
  })

export const useRetryImportListSkip = () =>
  useApiMutation((id: number) => apiDelete(`/importlists/skipped/${id}`), { invalidate: [['importlists']] })

export const useIgnoreImportListSkip = () =>
  useApiMutation((id: number) => apiPost(`/importlists/skipped/${id}/ignore`), { invalidate: [['importlists']] })

export interface BackupManifest {
  appVersion: string
  createdUtc: string
  lastMigration: string | null
  kind: string
}

export interface BackupInfo { name: string; sizeBytes: number; manifest: BackupManifest }
export const useBackups = () => useApiQuery<BackupInfo[]>(['backups'], '/system/backups')
export const useCreateBackup = () => useApiMutation(() => apiPost<BackupInfo>('/system/backups'), { invalidate: [['backups']] })
export const useDeleteBackup = () =>
  useApiMutation((name: string) => apiDelete(`/system/backups/${encodeURIComponent(name)}`), { invalidate: [['backups']] })
export const useRestoreBackup = () =>
  useApiMutation((name: string) => apiPost<{ message: string }>(`/system/backups/${encodeURIComponent(name)}/restore`), {
    meta: { silent: true },
  })

export async function downloadBackup(name: string): Promise<void> {
  const init = await getInitialize()
  const res = await fetch(`${init.apiRoot}/system/backups/${encodeURIComponent(name)}`, { credentials: 'same-origin' })
  if (!res.ok) throw new Error(`Download failed: ${res.status}`)
  const url = URL.createObjectURL(await res.blob())
  const a = document.createElement('a')
  a.href = url
  a.download = name
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

export const useUploadRestore = () =>
  useApiMutation(
    async (file: File) => {
      const init = await getInitialize()
      const form = new FormData()
      form.append('file', file)
      const res = await fetch(`${init.apiRoot}/system/backups/restore-upload`, {
        method: 'POST', credentials: 'same-origin', headers: xsrfHeader(), body: form,
      })
      if (!res.ok) {
        const body = await res.text()
        const status = res.status
        throw new Error(body || t`Upload failed: ${status}`)
      }
      return (await res.json()) as { message: string }
    },
    { meta: { silent: true } },
  )

export interface BackupRetentionSettings { retention: number; scheduled: boolean }
export const useBackupSettings = () => useApiQuery<BackupRetentionSettings>(['settings', 'backup'], '/settings/backup')
export const useSaveBackupSettings = () =>
  useOptimisticMutation<BackupRetentionSettings, BackupRetentionSettings, BackupRetentionSettings>(
    (value) => apiPut<BackupRetentionSettings>('/settings/backup', value),
    ['settings', 'backup'],
    (value) => value,
    { invalidate: [['settings', 'backup']] },
  )

export interface ImageCacheStatus {
  running: boolean
  phase: string
  force: boolean
  processed: number
  total: number
  downloaded: number
  failed: number
  skipped: number
  thumbnailsCleared: number
  startedAt: string | null
  finishedAt: string | null
  lastError: string | null
}

export interface ImageCacheUsage {
  coverFiles: number
  coverBytes: number
  thumbnailFiles: number
  thumbnailBytes: number
  seriesTotal: number
  coversMissing: number
}

export interface ImageCacheInfo { status: ImageCacheStatus; usage: ImageCacheUsage }
export const useImageCache = (awaitingStart = false) =>
  useApiQuery<ImageCacheInfo>(['image-cache'], '/system/image-cache', {
    refetchInterval: (q) => (q.state.data?.status.running || awaitingStart ? 1500 : false),
  })

export const useRebuildImageCache = () =>
  useApiMutation((force: boolean) => apiPost<{ started: boolean; message?: string }>('/system/image-cache/rebuild', { force }), {
    invalidate: [['image-cache']],
  })

const forUser = (userId?: number) => (userId ? `?userId=${userId}` : '')

export interface ActivityTotals {
  chaptersRead: number
  volumesRead: number
  chaptersDownloaded: number
  seriesAdded: number
  seriesRemoved: number
  seriesFinished: number
  seriesDropped: number
  readingSeconds: number
  daysActive: number
  pagesRead: number
  seriesStarted: number
}

export interface ActivityTimelinePoint {
  bucket: string
  chaptersRead: number
  chaptersDownloaded: number
  seriesAdded: number
  readingSeconds: number
}

export interface ActivitySeriesStat {
  seriesId: number | null
  title: string
  count: number
  coverUrl: string | null
}

export interface ActivitySeriesTime {
  seriesId: number | null
  title: string
  seconds: number
  coverUrl: string | null
}

export interface ActivityWeightedName { name: string; weight: number }

export interface ActivitySeriesEvent {
  seriesId: number | null
  title: string
  at: string
  coverUrl: string | null
  providerId: string | null
}

export interface ActivityDroppedSeries {
  seriesId: number | null
  title: string
  droppedAt: string
  lastProgressAt: string
  maxChapter: number
  coverUrl: string | null
}

export interface ActivityStats {
  from: string
  to: string
  readTrackingAvailable: boolean
  totals: ActivityTotals
  timeline: ActivityTimelinePoint[]
  topRead: ActivitySeriesStat[]
  leastRead: ActivitySeriesStat[]
  topGenres: ActivityWeightedName[]
  topTags: ActivityWeightedName[]
  finished: ActivitySeriesEvent[]
  added: ActivitySeriesEvent[]
  removed: ActivitySeriesEvent[]
  dropped: ActivityDroppedSeries[]
  topByTime: ActivitySeriesTime[]
}

export const useActivityYears = (userId?: number) =>
  useApiQuery<number[]>(
    ['stats', 'years', userId ?? 'me'],
    `/stats/years${qs({ utcOffsetMinutes: new Date().getTimezoneOffset(), userId })}`,
  )

export const useActivityStats = (from: string, to: string, userId?: number, enabled = true) =>
  useApiQuery<ActivityStats>(
    ['stats', 'activity', from, to, userId ?? 'me'],
    `/stats/activity${qs({ from, to, utcOffsetMinutes: new Date().getTimezoneOffset(), userId })}`,
    { enabled, placeholderData: keepPreviousData },
  )

export interface LibraryCompositionTotals {
  seriesCount: number
  monitoredCount: number
  completedCount: number
  chapterCount: number
  downloadedChapterCount: number
  fileCount: number
  totalBytes: number
}

export interface NamedCount { name: string; count: number }
export interface SourceUsage { name: string; files: number; bytes: number }

export interface LibraryGrowth {
  bucket: string
  seriesAdded: number
  cumulative: number
  bytesAdded: number
  cumulativeBytes: number
}

export interface SeriesSize {
  seriesId: number
  title: string
  coverUrl: string | null
  files: number
  bytes: number
}

export interface LibraryComposition {
  totals: LibraryCompositionTotals
  byType: NamedCount[]
  byStatus: NamedCount[]
  bySource: SourceUsage[]
  topGenres: NamedCount[]
  largest: SeriesSize[]
  byContentRating: NamedCount[]
  sourceReliability: SourceReliabilityDto[]
  requests: RequestSummaryDto
  monitorCatches: number
}

export const useLibraryComposition = (enabled = true) =>
  useApiQuery<LibraryComposition>(['stats', 'library'], '/stats/library', { enabled, staleTime: 60_000 })

export const useLibraryGrowth = (from: string, to: string, enabled = true) =>
  useApiQuery<LibraryGrowth[]>(
    ['stats', 'library', 'growth', from, to],
    `/stats/library/growth?from=${from}&to=${to}&utcOffsetMinutes=${new Date().getTimezoneOffset()}`,
    { enabled, staleTime: 60_000, placeholderData: keepPreviousData },
  )

export interface Achievement {
  key: string
  name: string
  description: string
  track: 'Reader' | 'Library'
  icon: string
  graded: boolean
  hidden: boolean
  tier: number
  tierName: string | null
  value: number
  nextThreshold: number | null
  tiers: number[]
  unlockedAt: string | null
  unlockId: number | null
}

export interface LevelInfo {
  level: number
  xp: number
  intoLevel: number
  levelSpan: number
  nextLevelXp: number
  progress: number
}

export interface ReadingGoal {
  id: number
  period: 'Day' | 'Week' | 'Month' | 'Year'
  metric: 'Chapters' | 'Minutes' | 'SeriesFinished'
  target: number
  progress: number
}

export interface ProgressSummary {
  enabled: boolean
  showStreaks: boolean
  level: LevelInfo
  chaptersRead: number
  readingSeconds: number
  seriesFinished: number
  daysRead: number
  currentStreak: number
  longestStreak: number
  earned: number
  total: number
  recent: Achievement[]
  goals: ReadingGoal[]
}

export interface HeatmapDay { date: string; chapters: number; seconds: number }

export interface LeaderboardRow {
  userId: number
  name: string | null
  level: number
  chaptersRead: number
  currentStreak: number | null
}

export interface ProgressSettings {
  enabled: boolean
  showStreaks: boolean
  showOnLeaderboard: boolean
  timeZone: string
}

export const progressSummaryKey = (userId?: number) => ['progress', 'summary', userId ?? 'me']
export const useProgressSummary = (userId?: number, enabled = true) =>
  useApiQuery<ProgressSummary>(progressSummaryKey(userId), `/progress/summary${forUser(userId)}`, { enabled, staleTime: 30_000 })

export const useAchievements = (userId?: number, enabled = true) =>
  useApiQuery<Achievement[]>(['progress', 'achievements', userId ?? 'me'], `/progress/achievements${forUser(userId)}`, {
    enabled, placeholderData: keepPreviousData,
  })

export const readingHeatmapKey = (userId?: number, days?: number) =>
  days != null ? ['progress', 'heatmap', userId ?? 'me', days] : ['progress', 'heatmap', userId ?? 'me']

export const useReadingHeatmap = (userId?: number, enabled = true, days?: number) =>
  useApiQuery<HeatmapDay[]>(
    readingHeatmapKey(userId, days),
    `/progress/heatmap${qs({ userId, days })}`,
    { enabled, placeholderData: keepPreviousData },
  )

export const useLeaderboard = (enabled = true) =>
  useApiQuery<LeaderboardRow[]>(['progress', 'leaderboard'], '/progress/leaderboard', { enabled, staleTime: 60_000 })

export const useProgressSettings = () =>
  useApiQuery<ProgressSettings>(['progress', 'settings'], '/progress/settings', { staleTime: 5 * 60_000 })

export function useSaveProgressSettings() {
  const qc = useQueryClient()
  return useSaveSettingsRecord<ProgressSettings>(
    ['progress', 'settings'],
    '/progress/settings',
    () => void qc.invalidateQueries({ queryKey: ['progress'] }),
    { optimistic: true },
  )
}

export const useSaveReadingGoal = () =>
  useApiMutation((goal: { period: string; metric: string; target: number }) => apiPut<ReadingGoal[]>('/progress/goals', goal), {
    invalidate: [['progress']],
  })

export const useDeleteReadingGoal = () =>
  useApiMutation((id: number) => apiDelete(`/progress/goals/${id}`), { invalidate: [['progress']] })

export const useNotifications = () => useApiQuery<NotificationDto[]>(['notifications'], '/notifications')
export const useNotificationProviders = () =>
  useApiQuery<NotificationProviderDescriptor[]>(['notifications', 'providers'], '/notifications/providers', { staleTime: Infinity })

export const useCreateNotification = () =>
  useApiMutation((value: NotificationRequest) => apiPost<NotificationDto>('/notifications', value), {
    meta: { silent: true },
    onSuccess: (_d, _v, qc) => void qc.invalidateQueries({ queryKey: ['notifications'], exact: true }),
  })

export const useUpdateNotification = () =>
  useApiMutation(({ id, value }: { id: number; value: NotificationRequest }) => apiPut<NotificationDto>(`/notifications/${id}`, value), {
    meta: { silent: true },
    onSuccess: (_d, _v, qc) => void qc.invalidateQueries({ queryKey: ['notifications'], exact: true }),
  })

export const useDeleteNotification = () =>
  useApiMutation((id: number) => apiDelete(`/notifications/${id}`), {
    onSuccess: (_d, _v, qc) => void qc.invalidateQueries({ queryKey: ['notifications'], exact: true }),
  })

export function useTestNotification() {
  const qc = useQueryClient()
  return useApiMutation(
    ({ value, id }: { value: NotificationRequest; id?: number | null }) =>
      apiPost<{ success: boolean }>(`/notifications/test${id != null ? `?id=${id}` : ''}`, value),
    {
      meta: { silent: true },
      onSettled: () => void qc.invalidateQueries({ queryKey: ['notifications'], exact: true }),
    },
  )
}
