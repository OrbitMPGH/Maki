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
import { ApiError, api, getInitialize, xsrfHeader } from './client'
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
  AddSeriesRequest,
  ArchivePreview,
  ArchiveSeriesRequest,
  ArchiveSeriesResponse,
  BulkArchiveSeriesRequest,
  BulkArchiveSeriesResponse,
  RestoreSeriesRequest,
  RestoreSeriesResponse,
  ChapterDto,
  LocalizedTitle,
  CompareSnapshot,
  ImportListRunResponse,
  ImportListsStatusDto,
  ImportListTrackerPrefs,
  MetadataLink,
  MetadataSearchResult,
  NotificationDto,
  NotificationProviderDescriptor,
  NotificationRequest,
  LibraryFilterSpec,
  ImportDecision,
  ImportDecisionResultDto,
  QueueFailedAction,
  QueuePauseDto,
  QueueEtaDto,
  QueuePauseRequest,
  QueueFailureGroupDto,
  QueueHistoryDto,
  QueueHistoryGroupsDto,
  QueueHistoryStatusFilter,
  QueueItemDto,
  QueueSummaryDto,
  TorrentImportPlanDto,
  RootFolder,
  SavedFilterDto,
  SeriesDto,
  SeriesFileDto,
  SeriesFilesSummaryDto,
  SeriesScrobbleDto,
  SourceMappingDto,
  SourceNearMissDto,
  TagDto,
  UpdateSettingsDto,
  UpdateStatusDto,
  HostInfoDto,
} from './types'

export const SERIES_LIST_KEY = ['series'] as const

const seriesListQuery = {
  queryKey: SERIES_LIST_KEY,
  queryFn: () => api<SeriesDto[]>('/series'),
  // Mounted by the palette, Home, Library, Discover and the rails on a series page, so with the
  // default of 0 every navigation refetched the whole list. Mutations and the live import events
  // invalidate it, and invalidation ignores staleTime, so this only skips redundant remounts.
  staleTime: 30_000,
} as const

export function useSeries(enabled = true) {
  return useQuery({ ...seriesListQuery, enabled })
}

/**
 * Chapters a series still shows as missing. Uses the same denominator `CoverCard` renders
 * (`wantedChapterCount || knownChapterCount`): a series that wants nothing scores 0 while its card
 * reads "0/147", which made sorting and filtering on this a no-op for those series.
 */
export function missingCount(s: SeriesDto): number {
  return (s.wantedChapterCount || s.knownChapterCount || 0) - obtainedCount(s)
}

export interface LibraryStats {
  total: number
  monitored: number
  downloaded: number
  missing: number
  inQueue: number
  /** Null when nothing has ever reported read progress, so the tile can be hidden. */
  read: number | null
}

/**
 * Library-wide tallies, derived client-side from the series list every page already holds.
 * Shared by the Library page and the Home dashboard so the two can't quote different numbers:
 * a server-side copy would be a second implementation free to drift.
 */
export function useLibraryStats(enabled = true): LibraryStats {
  const { data: series } = useSeries(enabled)
  return useMemo(() => {
    const list = activeSeries(series ?? [])
    let downloaded = 0
    let missing = 0
    let monitored = 0
    let inQueue = 0
    let read = 0
    let tracked = false
    for (const s of list) {
      downloaded += s.chapterFileCount
      missing += Math.max(0, missingCount(s))
      if (s.monitored) monitored++
      inQueue += s.queuedCount + s.downloadingCount
      // null means "never tracked" and must not read as zero, see SeriesDto.readChapterCount.
      if (s.readChapterCount != null) {
        tracked = true
        read += s.readChapterCount
      }
    }
    return { total: list.length, monitored, downloaded, missing, inQueue, read: tracked ? read : null }
  }, [series])
}

export { useHasLibrary, useLibraryCoverLookup, useSeriesIdLookup } from './seriesLookup'

// When each series was first seen waiting on its match or link, for the polling backoff below.
const pendingSince = new Map<number, number>()

/**
 * Every 3 s for the first minute, then every 15 s, then every minute. A link waiting on an
 * unmounted share can stay pending for hours, and the hub push still ends the wait the moment
 * anything finishes.
 */
function pendingPollInterval(id: number, pending: boolean): number | false {
  if (!pending) {
    pendingSince.delete(id)
    return false
  }
  const now = Date.now()
  const since = pendingSince.get(id) ?? now
  pendingSince.set(id, since)
  const waited = now - since
  return waited < 60_000 ? 3000 : waited < 5 * 60_000 ? 15_000 : 60_000
}

export const seriesDetailKey = (id: number) => ['series', id]

const seriesDetailQuery = (id: number) => ({
  queryKey: seriesDetailKey(id),
  queryFn: () => api<SeriesDto>(`/series/${id}`),
  meta: { inlineNotFound: true, transitionCritical: true },
})

export function useSeriesDetail(id: number, enabled = true) {
  const queryClient = useQueryClient()
  return useQuery({
    ...seriesDetailQuery(id),
    enabled: enabled && Number.isFinite(id) && id > 0,
    // Seed hero instantly from the cached library list when navigating from Library while the full
    // series detail loads in the background.
    placeholderData: () => {
      const list = queryClient.getQueryData<SeriesDto[]>(['series'])
      return list?.find((s) => s.id === id)
    },
    // Background source matching ends with a `sourceMatchFinished` push. A dropped hub connection
    // would otherwise leave the Sources card spinning with nothing to end it, so poll while, and
    // only while, there is something to wait for.
    refetchInterval: (query) =>
      pendingPollInterval(
        id,
        Boolean(query.state.data?.sourceMatchPending || query.state.data?.importLinkPending),
      ),
  })
}

export function useMetadataSearch(query: string) {
  return useQuery({
    queryKey: ['metadata-search', query],
    queryFn: ({ signal }) => api<MetadataSearchResult[]>(`/search/metadata?query=${encodeURIComponent(query)}`, { signal }),
    enabled: query.trim().length > 1,
    staleTime: 5 * 60 * 1000,
  })
}

export interface RecommendationItem {
  providerId: string
  title: string
  /** Full-size cover art (~460x690). For the detail card only, poster cards use `thumbUrl`. */
  coverUrl: string | null
  /** 167x250 cover for poster cards, with `thumbUrlHiDpi` (334x500) as the preferred card source.
   * Null on the title-search fallback path, which has no thumbnail; fall back to `coverUrl` there. */
  thumbUrl: string | null
  thumbUrlHiDpi: string | null
  /** The cover's ThumbHash (base64), drawn as a blurred placeholder while the cover loads. */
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
  /**
   * The three "why" flavours, and deliberately three rather than one: co-recommended is what
   * readers *said* (submitted "if you liked X try Y" pairs), co-read is what they *did* (finished
   * both), and taste-match is neither, it is proximity in the behavioural space learned from
   * reading lists, which is what lets a pick that reads as unrelated on paper be explained.
   *
   * All three are false on the catalogue and cohort rails, which hydrate straight from the dump.
   * Only recommender output carries them, so only recommender-sourced surfaces may show them.
   */
  coRecommended?: boolean
  coRead?: boolean
  tasteMatch?: boolean
  /** The reader's own title the co-read crowd paired this with. Only set alongside `coRead`. */
  coReadWithTitle?: string | null
  /** MangaBaka ids of the seeds `relatedToTitle`, `becauseOfTitle` and `coReadWithTitle` name. */
  relatedToId?: string | null
  becauseOfId?: string | null
  coReadWithId?: string | null
  /** The catalogue's covers for those seeds, for one the reader picked rather than owns. */
  relatedToThumbUrl?: string | null
  becauseOfThumbUrl?: string | null
  coReadWithThumbUrl?: string | null
  /** Set on Trending picks only: places climbed up the popularity ranking over the last month. */
  climb?: number | null
  /**
   * The same-work component this pick belongs to, or null when it is in no franchise, which is
   * most of the catalogue. Two nulls are unrelated, not siblings. The server already spaces a
   * franchise out so it cannot own a run of a rail; this is here for a surface that wants to say
   * so on the card.
   */
  franchiseId?: number | null
}

/** Enough of a card for the detail modal, which loads everything else by id. */
export function recommendationStub(providerId: string): RecommendationItem {
  return {
    providerId,
    title: '',
    coverUrl: null,
    thumbUrl: null,
    thumbUrlHiDpi: null,
    year: null,
    description: null,
    status: '',
    rating: null,
    totalChapters: null,
    matchedGenres: [],
    matchedTags: [],
    authorMatch: false,
    relationKind: null,
    relatedToTitle: null,
    becauseOfTitle: null,
  }
}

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
  /** tags_v2 vocabulary names; all must be present on a candidate. */
  tags?: string[]
  /**
   * `ContentRating` vocabulary values to include, gated by the signed-in user's ceiling. Empty/null
   * means no constraint beyond the ceiling rails/search already apply structurally (Pornographic
   * never appears there regardless of this list).
   */
  contentRatings?: string[]
  /** Genre and tag rules, ANDed together. See {@link CatalogueRule}. */
  rules?: CatalogueRule[]
  /** Creators and studios; a series credited to any one of them passes. */
  credits?: CatalogueCredit[]
}

/** A creator or studio by name. `role` narrows it to one credit; omitted means any. */
export interface CatalogueCredit {
  name: string
  role?: 'author' | 'artist' | 'studio' | null
}

/**
 * One genre or tag in a rule. `subtags` widens a tag to everything under it in MangaBaka's tag
 * tree ("School" covers "College"); `level` only counts it where MangaBaka grades it defining or
 * above, or core. `central` is the older form of `level: 'defining'`. All are ignored on a genre.
 */
export interface CatalogueTerm {
  kind: 'genre' | 'tag'
  name: string
  subtags?: boolean
  central?: boolean
  level?: 'defining' | 'core' | null
}

export type RuleMode = 'all' | 'any' | 'none'

/** A series must carry every term (`all`), at least one (`any`), or none of them (`none`). */
export interface CatalogueRule {
  mode: RuleMode
  terms: CatalogueTerm[]
}

export interface RecommendationRequest {
  /** MangaBaka ids to base picks on. Omit/empty = the whole library. */
  seedIds?: number[]
  filters?: RecommendationFilters
  /** -1 (mainstream) … 0 (neutral) … +1 (hidden gems). */
  obscurity?: number
  /** 0 (closest matches) … 1 (spread the picks out). Drives the server's MMR re-rank. */
  diversity?: number
  refresh?: boolean
}

/**
 * What the Recommended tab picks up from another Discover surface. Router state, not a saved
 * default: following a "More like this" action is a one-off look and must not overwrite the user's
 * stored default.
 */
export interface RecommendationApplyState {
  recommendationFilters: RecommendationFilters
  /** Seeds to recommend from, for "more like this group". Their titles ride along as labels. */
  seeds?: { id: number; title: string | null }[]
  source: 'taste-profile' | 'custom-rail'
  /** Carried by a custom rail's "Show more", so the tab ranks exactly as the rail did. */
  obscurity?: number
  diversity?: number
}

/** One of the reader's own series, as a group or a drift bucket shows it. */
export interface TasteMember {
  seriesId: number
  title: string
  coverUrl: string | null
  /** So the page can recommend from this one series. */
  mangaBakaId: number
}

/**
 * One of the specific, recurring things a reader reads. Groups overlap: a book can be in
 * "Fake Relationship" and in "Romance + Comedy" at once, so these never add up to the library.
 */
export interface TasteGroup {
  /** The facets joined, which is the card's name. */
  label: string
  /** The same facets unjoined, for a caller that needs them apart from the label. */
  tags: string[]
  size: number
  share: number
  /** Mean cosine of members to the group's centre. Tight vs sprawling. */
  coherence: number
  examples: TasteMember[]
  seedIds: number[]
  /** What the catalogue has in this group that the reader does not own. */
  picks: RecommendationItem[]
}

export interface TasteDriftPoint {
  bucket: string
  seriesCount: number
  similarityToStart: number
  similarityToPrevious: number
  distinctiveTags: string[]
  example: TasteMember | null
  /** Up to five series of the quarter, nearest its centre first. */
  examples: TasteMember[]
}

/** An unread or paused series the reader owns, and how well it fits what they read. */
export interface TasteShelfPick {
  seriesId: number
  title: string
  coverUrl: string | null
  mangaBakaId: number
  /** 0..1 over the shelf's candidates: the best fit is 1, the furthest 0. Not a percentage. */
  fit: number
  /** The tag or genre it shares with the most read series, when at least three do. */
  reason: string | null
  reasonCount: number
  fromRecommendation: boolean
  onHold: boolean
  /** For a paused series, the highest chapter number read. */
  resumeAt: number | null
  /** A chapter is on disk. */
  ready: boolean
  /** The chapter "Start reading" opens. */
  nextChapterId?: number | null
}

/** A side taste: read series of one type and one of Action, Romance or neither. */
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
  /** Why nothing recurred often enough to name, when nothing did. Drift is still populated then. */
  groupsUnavailable: string | null
  oddOneOut: TasteMember | null
  oddOneOutSimilarity: number | null
  drift: TasteDriftPoint[]
  driftUnavailable: string | null
  covered: number
  total: number
  /** Why there is nothing to show. Null on success; every value is an ordinary state, not an error. */
  unavailable: string | null
  generatedAt: string
  /** Absent with no index; empty under three read or three unread series. */
  shelfPicks?: TasteShelfPick[] | null
  sideLanes?: TasteSideLane[] | null
}

/**
 * What the vectors say about the caller, as opposed to what counting their genres says. Never
 * errors on a missing index or a thin library; those come back as `unavailable` with a reason.
 */
export function useTasteInsights(view: TasteView, refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: ['taste-insights', view, refreshNonce],
    queryFn: () =>
      api<TasteInsights>(
        `/recommendations/taste-insights?view=${view}${refreshNonce > 0 ? '&refresh=true' : ''}`,
      ),
    enabled,
    staleTime: 30 * 60 * 1000,
    retry: false,
    // Switching between the read and shelf views keeps the last answer up while the other loads.
    placeholderData: keepPreviousData,
  })
}

export interface BehaviourSeries {
  seriesId: number
  title: string
  coverUrl: string | null
  /** Pre-formatted server-side, because the three lists measure different things. */
  value: string
  /** The number behind `value`, for pages that format it themselves. */
  measure: number
}

/**
 * How somebody reads rather than what. Nulls mean "not enough to say", never zero: a reader with
 * no timed chapters has not read infinitely fast.
 */
export interface ReadingBehaviour {
  seriesStarted: number
  seriesFinished: number
  finishRate: number | null
  medianStopPoint: number | null
  medianSecondsPerChapter: number | null
  /** How many chapters the pace rests on. Only the native reader records time. */
  timedChapters: number
  chaptersRead: number
  readingDays: number
  medianChaptersPerReadingDay: number | null
  biggestDayCount: number | null
  biggestDay: string | null
  savoured: BehaviourSeries[]
  devoured: BehaviourSeries[]
  abandoned: BehaviourSeries[]
  /** Ten buckets of where stalled series stopped, 0-10% through 90-100%. */
  stopPointHistogram: number[]
  generatedAt: string
  /** Median length of finished against stalled series. Null under two of either. */
  length?: LengthSweetSpot | null
  binge?: BingeHabit | null
  /** Paged against long-strip pace. Null unless both have ten timed chapters. */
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
  /** Chapters finished on each day the series was read, in order; days without reading left out. */
  perDay: number[]
}

export interface BingeHabit {
  /** Series with five or more dated chapters. */
  series: number
  /** Of those, read in one or two days. */
  binged: number
  examples: BingeExample[]
}

export interface FormatPace {
  format: 'paged' | 'strip'
  medianSeconds: number
  timedChapters: number
  savoured: BehaviourSeries[]
  devoured: BehaviourSeries[]
}

/** Needs no catalogue, so this one answers even on an install with no MangaBaka database. */
export function useReadingBehaviour(refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: ['reading-behaviour', refreshNonce],
    queryFn: () =>
      api<ReadingBehaviour>(
        `/recommendations/reading-behaviour${refreshNonce > 0 ? '?refresh=true' : ''}`,
      ),
    enabled,
    staleTime: 30 * 60 * 1000,
    retry: false,
  })
}

/** One thing a reader is into, and how much. */
export interface TasteFacet {
  name: string
  weight: number
  /** This facet's slice of the view's total weight, 0..1. */
  share: number
  /** Distinct series carrying it. Under the server's floor, both ratios come back null. */
  support: number
  /** Share here against the facet's flat share of the whole library. Above 1 is over-indexed. */
  overIndexShelf: number | null
  /**
   * The same against the MangaBaka catalogue, weighted toward titles more people read. Null when
   * the vector index is not built. This is catalogue popularity, not other readers' libraries.
   */
  overIndexCatalogue: number | null
}

export interface TasteSeriesRef {
  seriesId: number
  title: string
  coverUrl: string | null
}

/** A genre or story tag the shelf holds far more of than the reading does. */
export interface TasteUnderFacet {
  name: string
  isGenre: boolean
  owned: number
  read: number
  /** Read share over shelf share, below 1. */
  ratio: number
  unread: number
  examples: TasteSeriesRef[]
}

export interface TasteDeepCut extends TasteSeriesRef {
  rank: number
}

/**
 * Shares of the reading and the shelf in four catalogue popularity bands: top 100, top 1,000,
 * top 10,000, deeper. MangaBaka's ranking, not other readers of this instance.
 */
export interface TastePopularity {
  read: number[]
  shelf: number[]
  readRanked: number
  shelfRanked: number
  deepCuts: TasteDeepCut[]
}

export interface TasteYearFacet {
  year: number
  weight: number
  share: number
}

export interface TasteProfile {
  creators: TasteFacet[]
  genres: TasteFacet[]
  tags: TasteFacet[]
  types: TasteFacet[]
  years: TasteYearFacet[]
  /** Series the view was built from. The honest caveat on everything else here. */
  seriesCount: number
  libraryCount: number
  catalogueBaselineAvailable: boolean
  /**
   * Which population the catalogue badges were weighted by: `readers` once the reader-cohort
   * artifact is installed, `popularity` while only the rank proxy is available, null when there is
   * no baseline at all. Separate from the boolean because the two fail independently, the index
   * can be built while the artifact is absent.
   */
  catalogueBaselineSource: 'readers' | 'popularity' | null
  generatedAt: string
  underRead?: TasteUnderFacet[] | null
  popularity?: TastePopularity | null
}

/** Which population a profile describes. Both weight a series the same way. */
export type TasteView = 'read' | 'shelf'

/**
 * The signed-in user's own taste profile. There is no user parameter: the endpoint only ever
 * answers for whoever asked.
 *
 * Pass `enabled: false` where the local MangaBaka database may be absent, for the same reason
 * `useRecommendations` does.
 */
export function useTasteProfile(view: TasteView, refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: ['taste-profile', view, refreshNonce],
    queryFn: () =>
      api<TasteProfile>(
        `/recommendations/taste-profile?view=${view}${refreshNonce > 0 ? '&refresh=true' : ''}`,
      ),
    enabled,
    staleTime: 30 * 60 * 1000,
    retry: false,
    placeholderData: keepPreviousData,
  })
}

/** Requests whose `refresh` has already been sent, so it is not re-sent on a refetch. */
const REFRESHED_REQUESTS = new Set<string>()

export const recommendationsKey = (identity: Omit<RecommendationRequest, 'refresh'>) =>
  ['recommendations', identity] as const

/**
 * Pages through the server's cached recommendation pool ("Show more" = fetchNextPage).
 *
 * Pass `enabled: false` where the local MangaBaka database may be absent: the endpoint 400s
 * without it, and with `retry: false` and no `meta.silent` that surfaces as an error toast on
 * every page load.
 */
export function useRecommendations(
  request: RecommendationRequest,
  enabled = true,
  /** Keeps the previous answer up while a changed request loads, for a request that follows live filters. */
  keepPrevious = false,
) {
  const client = useQueryClient()
  const { refresh, ...identity } = request
  const identityKey = JSON.stringify(identity)
  const queryKey = useMemo(
    () => recommendationsKey(JSON.parse(identityKey) as Omit<RecommendationRequest, 'refresh'>),
    [identityKey],
  )
  const query = useInfiniteQuery({
    queryKey,
    // The signal lets a superseded live-apply request go: the server drops a queued pool build once
    // nobody waits on it.
    queryFn: ({ pageParam, signal }) => {
      // A refresh recomputes the pool: only bust the cache on the first page, so deeper pages
      // read from the pool that page 0 just rebuilt, and only once per applied request so a
      // later invalidation refetch reads the rebuilt pool instead of rebuilding it again.
      const bust = pageParam.page === 0 && refresh === true && !REFRESHED_REQUESTS.has(identityKey)
      if (bust) REFRESHED_REQUESTS.add(identityKey)
      return api<RecommendationsResult>('/recommendations', {
        method: 'POST',
        signal,
        body: JSON.stringify({
          ...identity,
          page: pageParam.page,
          poolVersion: pageParam.poolVersion,
          cursor: pageParam.cursor,
          refresh: bust,
        }),
      })
    },
    initialPageParam: {
      page: 0,
      poolVersion: undefined as string | undefined,
      cursor: undefined as number | undefined,
    },
    getNextPageParam: (last) => (last?.hasMore
      ? {
          page: last.page + 1,
          poolVersion: last.poolVersion ?? undefined,
          cursor: last.nextCursor ?? undefined,
        }
      : undefined),
    // A restart page is the server saying the pool changed under us and handing back the new one
    // from the top. Everything loaded before it came from a pool that no longer exists, so keeping
    // it would show titles this reader hid or repeat ones the new pool ordered differently. Drop
    // those pages here rather than stopping at the restart: paging carries on from the new page 0.
    select: (data) => {
      const restart = data.pages.findLastIndex((page) => page?.restartRequired)
      return restart <= 0
        ? data
        : { pages: data.pages.slice(restart), pageParams: data.pageParams.slice(restart) }
    },
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
    placeholderData: keepPrevious ? keepPreviousData : undefined,
  })

  // Prune superseded pre-restart pages from the raw cache as well (not only in `select`), so
  // feedback mutations do not retain or decrement stale pages and a later refetch starts at page 0.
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

  // If this multi-page feed was invalidated lazily while mounted (e.g. after a hide/dismiss),
  // trim it back to page 0 on unmount so returning to Discover refetches 1 page instead of up to 25.
  useEffect(() => {
    return () => {
      const entry = client.getQueryCache().find({ queryKey })
      if (!entry?.isStale()) return
      const raw = entry.state.data as InfiniteData<RecommendationsResult, unknown> | undefined
      if (!raw || !Array.isArray(raw.pages) || raw.pages.length <= 1) return
      client.setQueryData(queryKey, {
        pages: raw.pages.slice(0, 1),
        pageParams: Array.isArray(raw.pageParams) ? raw.pageParams.slice(0, 1) : raw.pageParams,
      })
    }
  }, [client, queryKey])

  return query
}

/** One catalogue-browse rail on the Discover tab (Popular / New / Trending / …). */
export interface DiscoverRail {
  key: string
  title: string
  /** BrowseFeed name identifying the rail's source, for the "Show more" re-query. */
  feed: string
  /** Set for per-genre rails; the genre to re-query with. */
  genre: string | null
  items: RecommendationItem[]
  /** A line under the heading saying where the rail came from. Null on the catalogue rails. */
  subtitle?: string | null
  /**
   * Set on personalised rails: the MangaBaka seeds they were built from. Its presence is what tells
   * "Show more" to page the recommender instead of {@link useDiscoverFeed}, whose `feed` vocabulary
   * those rails are not part of.
   */
  seedIds?: number[] | null
  /** Filters that must remain attached when a personalised rail is expanded. */
  filters?: RecommendationFilters | null
  /**
   * Set only on a per-seed rail from `GET recommendations/discover/recent/grouped`: the one library
   * series this rail's picks were attributed to, and how far through it the reader is. Nothing in
   * the app renders that route today; the flat rail is what Discover shows.
   */
  seed?: DiscoverSeedState | null
  /** Set on a custom catalogue rail, so "Show more" keeps its order and owned-series setting. */
  sort?: BrowseSort
  excludeOwned?: boolean
  /** Set on the follow rail, so "Show more" also leaves out what the reader liked, disliked or marked seen. */
  excludeInteracted?: boolean
  /** Set on the follow rail, so "Show more" keeps its release window. */
  releasedWithinMonths?: number
  /** Set on the reader-cohort rail: its picks sorted into the groups of readers they came from, strongest first. */
  groups?: DiscoverCohortGroup[] | null
}

/** One group of readers the reader was placed with, on the "Readers like you also finished" rail. */
export interface DiscoverCohortGroup {
  /** The group's id in the installed artifact; sent back to draw from it alone. */
  key: number
  /** Its share of the reader's placement, 0 to 1. */
  weight: number
  /** Up to three of the reader's own finished series that tie them to it (MangaBaka ids). */
  seedIds: number[]
  /** How many of the reader's finished series count towards it. */
  shared: number
  /** Its picks, by MangaBaka id as on the rail's items, with how many of the group finished each (0 to 1). */
  members: { id: string; share: number }[]
}

/** A seed series as the Discover page draws it: the title, the position, and which state that is. */
export interface DiscoverSeedState {
  title: string
  chaptersRead: number
  /** Chapters on disk, the denominator the reader can actually reach, not the provider's count. */
  chaptersAvailable: number
  /** `reading`, `caught-up` (nothing left but the series continues), or `finished`. */
  state: 'reading' | 'caught-up' | 'finished'
}

/** Expanded ("Show more") request for a single rail: same feed, user filters, higher limit. */
export interface DiscoverFeedRequest {
  feed: string
  genre?: string | null
  filters?: RecommendationFilters
  limit?: number
  /** Rows to skip. Honoured on the in-memory path only, which is the only one that pages coherently. */
  offset?: number
  sort?: BrowseSort
  /** Leave out series already in the library. */
  excludeOwned?: boolean
  /** Leave out owned series and anything thumbed up or down, on top of the hidden, dismissed and seen ones every feed drops. */
  excludeInteracted?: boolean
  /** Only titles first published this many months back or later. */
  releasedWithinMonths?: number
}

export type BrowseSort = 'popular' | 'rating' | 'newest' | 'oldest'

/** Descriptors, rendered with `useLabel()`: see {@link HOME_SECTION_LABELS} for why. */
export const BROWSE_SORTS: { value: BrowseSort; label: MessageDescriptor }[] = [
  { value: 'popular', label: msg`Most popular` },
  { value: 'rating', label: msg`Top rated` },
  { value: 'newest', label: msg`Newest` },
  { value: 'oldest', label: msg`Oldest` },
]

export const discoverRailsKey = (refreshNonce: number, rail?: string) =>
  rail ? ['discover-rails', refreshNonce, rail] : ['discover-rails', refreshNonce]

/**
 * Catalogue-browse rails for the Discover tab (independent of the library). Bump `refreshNonce`
 * (e.g. from a Refresh button) to recompute the server-side cache; nonce 0 reads the cache.
 *
 * Pass `enabled: false` where the local MangaBaka database may be absent, see
 * {@link useRecommendations} for why that matters.
 */
export function useDiscover(refreshNonce = 0, enabled = true, rail?: string) {
  return useQuery({
    queryKey: discoverRailsKey(refreshNonce, rail),
    queryFn: () => {
      const params = new URLSearchParams()
      if (refreshNonce > 0) params.set('refresh', 'true')
      if (rail) params.set('rail', rail)
      const q = params.toString()
      return api<DiscoverRail[]>(`/recommendations/discover${q ? `?${q}` : ''}`)
    },
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
  })
}

export const discoverRecentActivityKey = (refreshNonce: number) => ['discover-recent-activity', refreshNonce]

/**
 * The one personalised Discover rail: picks seeded from the series the signed-in user read most
 * recently. Separate from {@link useDiscover} because that endpoint is cached once for the whole
 * instance and has no viewer in scope.
 *
 * Resolves to `null` when there is no reading history to seed with, an ordinary state for a new
 * account, and the caller just leaves the row out. `meta.silent` because the row is an extra on a
 * page that works without it: the local MangaBaka database being absent already raises one toast
 * from the rails query, and a second saying the same thing helps nobody.
 */
export function useDiscoverRecentActivity(refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: discoverRecentActivityKey(refreshNonce),
    queryFn: () =>
      api<DiscoverRail | null>(
        `/recommendations/discover/recent${refreshNonce > 0 ? '?refresh=true' : ''}`,
      ),
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })
}

export const discoverSideInterestsKey = (refreshNonce: number) => ['discover-side-interests', refreshNonce]

/** Small personalised rows for recurring minority themes in the visible library. */
export function useDiscoverSideInterests(refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: discoverSideInterestsKey(refreshNonce),
    queryFn: () => api<DiscoverRail[]>(
      `/recommendations/discover/side-interests${refreshNonce > 0 ? '?refresh=true' : ''}`,
    ),
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })
}

/**
 * The `feed` name the reader-cohort rail carries. Deliberately not a BrowseFeed, so the server's
 * catalogue-browse path rejects it; the "Show more" view pages {@link useDiscoverCohort} instead,
 * because this rail's ordering exists nowhere else. Must match `ReaderCohortRailService.RailFeed`.
 */
export const READER_COHORT_FEED = 'ReaderCohorts'

type DiscoverCohortRequest = { filters?: RecommendationFilters; limit?: number; cohort?: number | null }

export const discoverCohortKey = (request: DiscoverCohortRequest | null) => ['discover-cohort', request]

/**
 * "Readers like you also finished": the second per-user rail on Discover, fetched separately from
 * the catalogue rails for the same reason the recent-activity one is.
 *
 * A POST because the same endpoint serves the rail and its filtered "Show more" view. Resolves to
 * `null` when there is nothing to show, no artifact, an empty library, or a reader whose finished
 * series no cohort has enough of, and the caller leaves the row out. `meta.silent` for the same
 * reason as the recent-activity rail: it is an extra on a page that works without it.
 */
export function useDiscoverCohort(
  request: DiscoverCohortRequest | null,
  enabled = true,
  /** Keeps the previous answer up while a wider or refiltered request loads. */
  keepPrevious = false,
) {
  return useQuery({
    queryKey: discoverCohortKey(request),
    queryFn: () =>
      api<DiscoverRail | null>('/recommendations/discover/cohort', {
        method: 'POST',
        body: JSON.stringify(request ?? {}),
      }),
    enabled: enabled && request != null,
    staleTime: 30 * 60 * 1000,
    retry: false,
    ...(keepPrevious ? { placeholderData: keepPreviousData } : {}),
    meta: { silent: true },
  })
}

export const discoverGenresKey = (refreshNonce: number) => ['discover-genres', refreshNonce]

/**
 * One "Popular in {genre}" rail per genre, for the Discover Genres tab. Bump `refreshNonce` to
 * recompute the server-side cache; nonce 0 reads the cache.
 */
export function useDiscoverGenres(refreshNonce = 0, enabled = true) {
  return useQuery({
    queryKey: discoverGenresKey(refreshNonce),
    queryFn: () =>
      api<DiscoverRail[]>(
        `/recommendations/discover/genres${refreshNonce > 0 ? '?refresh=true' : ''}`,
      ),
    enabled,
    staleTime: 60 * 60 * 1000,
    retry: false,
  })
}

export const discoverFeedKey = (request: DiscoverFeedRequest | null) => ['discover-feed', request]

/**
 * Expanded, filtered view of one rail. Disabled while `request` is null (modal closed).
 *
 * `keepPrevious` is for callers that page by raising `limit`: without it the wider request is a
 * new key with no data, the grid unmounts back to skeletons, and the document collapses far enough
 * that the browser clamps the scroll position to the top. Callers that swap between unrelated
 * feeds leave it off, since holding the previous feed's rows would flash the wrong rail.
 */
export function useDiscoverFeed(request: DiscoverFeedRequest | null, keepPrevious = false, inlineError = false) {
  return useQuery({
    queryKey: discoverFeedKey(request),
    queryFn: ({ signal }) =>
      api<RecommendationItem[]>('/recommendations/discover/feed', {
        method: 'POST',
        body: JSON.stringify(request),
        signal,
      }),
    enabled: request != null,
    staleTime: 5 * 60 * 1000,
    retry: false,
    ...(keepPrevious ? { placeholderData: keepPreviousData } : {}),
    meta: { silent: inlineError },
  })
}

/**
 * Which engine to ask. `auto` is the historical behaviour (meaning first, title index as a
 * fallback); `title` is the plain FTS5 title search the "Title" toggle selects. Deliberately not
 * called `mode`, because the *response* has a `mode` saying which engine actually answered.
 */
export type SearchEngine = 'auto' | 'semantic' | 'title'

/** A specific trope or theme tag inferred from a clause of a description. */
export interface InferredTrope {
  tagId: number
  name: string
  seriesCount: number
}

/** A creator the query named, or was recognised as naming. */
export interface ResolvedCredit {
  name: string
  /** `author`, `artist`, `studio`. */
  roles: string[]
  workCount: number
}

/** Free-text Discover search: a plot description, a mood, or just a title. */
export interface DiscoverSearchRequest {
  query: string
  filters?: RecommendationFilters
  limit?: number
  engine?: SearchEngine
  /** Re-read the best matches of a description, which takes seconds. Ask once a quick answer says `canRefine`. */
  refine?: boolean
}

/**
 * Why a meaning search was answered by titles: `warming` is a built index loading back in after an
 * idle unload, `preparing` one being built or downloaded, `off` switched off by an admin, and
 * `unavailable` no index and nothing producing one.
 */
export type SearchFallback = 'warming' | 'preparing' | 'off' | 'unavailable'

export interface DiscoverSearchResponse {
  /** `semantic` = the query named a title or creator; `describe` = it was read as a description; `title` = title index. */
  mode: 'semantic' | 'title' | 'describe'
  items: RecommendationItem[]
  /** The spelling that actually found something, when what was typed found next to nothing. */
  correctedQuery?: string | null
  credits?: ResolvedCredit[] | null
  fallback?: SearchFallback | null
  tropes?: InferredTrope[] | null
  excludedTerms?: string[] | null
  canRefine?: boolean
}

/**
 * How often to ask again while titles stand in for a meaning search, and for how long. A cold index
 * loads in seconds; a download or a build takes minutes, so that one is only checked now and then.
 */
function fallbackPoll(fallback: SearchFallback | null | undefined, polls: number): number | false {
  if (fallback === 'warming') return polls < 15 ? 2000 : false
  if (fallback === 'preparing') return polls < 40 ? 15000 : false
  return false
}

/**
 * True while a cold index is still being waited on for this request, which is when an empty title
 * answer means "not yet" rather than "nothing". Turns false once the polling gives up.
 */
export function useSearchStillWarming(request: DiscoverSearchRequest | null) {
  const state = useQueryClient().getQueryState<DiscoverSearchResponse>(['discover-search', request])
  return state?.data?.fallback === 'warming' && fallbackPoll('warming', state.dataUpdateCount) !== false
}

/**
 * Searches the catalogue. Disabled until the query has some substance: in `semantic`/`auto` a one-
 * or two-character query is noise to the embedding model and would just scan for nothing, while
 * plain title matching is useful from two characters, so the caller passes its own floor.
 */
export function useDiscoverSearch(
  request: DiscoverSearchRequest | null,
  ready = true,
  minChars = 3,
) {
  // `ready` is how the caller holds the query until its saved filter defaults have hydrated:
  // firing earlier searches unfiltered and then immediately replaces the results, which reads as
  // the page flickering to the wrong answer.
  const enabled = ready && (request?.query.trim().length ?? 0) >= minChars
  return useQuery({
    queryKey: ['discover-search', request],
    queryFn: ({ signal }) =>
      api<DiscoverSearchResponse>('/recommendations/discover/search', {
        method: 'POST',
        body: JSON.stringify(request),
        signal,
      }),
    enabled,
    // Paging raises `limit`; keep the shorter page on screen while the wider one loads, but never
    // carry results over to a different query. A refined search keeps the quick answer up, and the last
    // one across a filter change, since it takes a second or two and a blank grid reads as no matches.
    placeholderData: (previous, previousQuery) => {
      const before = previousQuery?.queryKey[1] as DiscoverSearchRequest | null | undefined
      return before &&
        request &&
        before.query === request.query &&
        before.engine === request.engine &&
        (request.refine || JSON.stringify(before.filters) === JSON.stringify(request.filters))
        ? previous
        : undefined
    },
    // A title answer standing in for a meaning search is provisional, so it is never served from cache.
    staleTime: (q) => (q.state.data?.fallback ? 0 : 5 * 60 * 1000),
    refetchInterval: (q) => fallbackPoll(q.state.data?.fallback, q.state.dataUpdateCount),
    retry: false,
    meta: { silent: true },
  })
}

/** One creator, artist or studio and the works credited to them. */
export interface CreatorRequest {
  name: string
  /** `author`, `artist`, `studio`, or omitted for any. */
  role?: string | null
  filters?: RecommendationFilters
  sort?: BrowseSort
  offset?: number
  limit?: number
}

export interface CreatorProfile {
  name: string
  roles: string[]
  /** Everything credited to them, before filters and paging. */
  workCount: number
  items: RecommendationItem[]
}

export function useCreator(request: CreatorRequest | null) {
  return useQuery({
    queryKey: ['creator', request],
    queryFn: () =>
      api<CreatorProfile>('/recommendations/creator', {
        method: 'POST',
        body: JSON.stringify(request),
      }),
    enabled: request != null && request.name.trim().length > 0,
    // Paging, sorting and filtering keep the grid on screen while the next set loads; another
    // creator does not inherit the previous one's works.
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
}

/** Name suggestions for a partly typed creator or studio. */
export function useCreditSuggestions(query: string, role?: string | null) {
  const trimmed = query.trim()
  return useQuery({
    queryKey: ['credit-suggestions', trimmed, role ?? null],
    queryFn: () =>
      api<ResolvedCredit[]>(
        `/recommendations/credits?q=${encodeURIComponent(trimmed)}` +
          (role ? `&role=${encodeURIComponent(role)}` : ''),
      ),
    enabled: trimmed.length >= 2,
    staleTime: 5 * 60 * 1000,
    retry: false,
  })
}

/** One poster on Home's Continue reading list. */
export interface HomeReadingItem {
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  chapterId: number
  /** Rendered server-side: the client holds no chapter list to resolve it from. */
  chapterLabel: string
  /** Resume position inside the chapter; 0 means start from the beginning. */
  page: number
  /** Slice length. 0 on Kavita-imported rows, which is how the resume bar knows to hide. */
  pageCount: number
  /** When anything in the series was last read, which is what orders the list. */
  lastReadAt: string
  unreadChapters: number
  /** The colour the cover lends to the card's bar and button, `#rrggbb`; null keeps the theme accent. */
  coverAccent: string | null
  /** The series' content rating, so the card can hide mature pages. */
  contentRating?: string | null
}

export interface HomeReadingResponse {
  /** Most recently read first, whether part-way through a chapter (`page` > 0) or between two. */
  continueReading: HomeReadingItem[]
}

/** A series that recently gained chapter files it still has unread. */
export interface HomeRecentSeriesItem {
  seriesId: number
  seriesTitle: string
  coverUrl: string | null
  addedAt: string
  /** Unread files in the series' latest batch of downloads. */
  newChapterCount: number
  newestChapterLabel: string | null
  /** Next unread downloaded chapter. The server drops fully read series, so null is only defensive. */
  readChapterId: number | null
  /** The colour the cover lends to the card's foot, as #rrggbb, or null when the art has no hue. */
  coverAccent?: string | null
}

/** Most cards a Home rail asks for: the server's `HomeController.MaxRailItems`. The rails scroll. */
export const HOME_RAIL_LIMIT = 100

export const homeReadingKey = (limit: number) => ['home', 'reading', limit]

/**
 * Home's reading list.
 *
 * `refetchOnMount: 'always'` because reader position writes are fire-and-forget and invalidate
 * nothing; without it, coming back from `/read/:id` shows the resume page the list was built with
 * rather than where you actually stopped.
 */
export function useHomeReading(limit = HOME_RAIL_LIMIT, enabled = true) {
  return useQuery({
    queryKey: homeReadingKey(limit),
    queryFn: () => api<HomeReadingResponse>(`/home/reading?limit=${limit}`),
    enabled,
    staleTime: 30_000,
    // Refetch on return from the reader without duplicating a bundle fetch that just landed.
    refetchOnMount: (query) => Date.now() - query.state.dataUpdatedAt > 2000,
    meta: { transitionCritical: true },
  })
}

/**
 * Takes a series off the reading list (or puts it back, for Undo). The server keeps it off until
 * the series is next read. Removal is applied to the cached list straight away so the card leaves
 * on click rather than after a round trip.
 */
export function useHideHomeReading() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, hidden }: { seriesId: number; hidden: boolean }) =>
      api(`/home/reading/${seriesId}/hide`, { method: hidden ? 'POST' : 'DELETE' }),
    onMutate: async ({ seriesId, hidden }) => {
      if (!hidden) return
      await queryClient.cancelQueries({ queryKey: ['home', 'reading'] })
      queryClient.setQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] }, (data) =>
        data && { continueReading: data.continueReading.filter((i) => i.seriesId !== seriesId) },
      )
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: ['home', 'reading'] }),
    meta: { silent: true },
  })
}

export const homeRecentlyAddedKey = (limit: number) => ['home', 'recently-added', limit]

/** Series that recently gained chapter files. Invalidated live by the `chapterImported` event. */
export function useHomeRecentlyAdded(limit = HOME_RAIL_LIMIT, enabled = true) {
  return useQuery({
    queryKey: homeRecentlyAddedKey(limit),
    queryFn: () => api<HomeRecentSeriesItem[]>(`/home/recently-added?limit=${limit}`),
    enabled,
    staleTime: 60_000,
  })
}

/** Home section keys, in the order they ship. Mirrors `HomeSections.All` on the server exactly. */
export const HOME_SECTIONS = [
  'continue',
  'recent',
  'recommended',
  'fromanime',
  'following',
  'popular',
] as const

export type HomeSectionKey = (typeof HOME_SECTIONS)[number]

/**
 * Human labels for the layout editor. Home renders its own headings from its own icons.
 *
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
export const HOME_SECTION_LABELS: Record<HomeSectionKey, MessageDescriptor> = {
  continue: msg`Continue reading`,
  recent: msg`Recently added`,
  fromanime: msg`Continue from the anime`,
  following: msg`New from creators you follow`,
  recommended: msg`You might like`,
  popular: msg`Currently popular`,
}

/** Sections that can lead with a hero, and whether they do by default. Mirrors the server. */
export const HOME_HERO_DEFAULTS: Record<string, boolean> = { continue: true }

/**
 * The reading sections' own switches and their defaults. Mirrors `HomeHeroOptions` on the server.
 * `glance` is the last five weeks as a card in the Continue hero; `nextUpBeside` puts the rest of
 * the section in a list beside the hero instead of a tray of posters under it.
 */
export const HOME_SECTION_OPTIONS: Record<string, Record<string, boolean>> = {
  continue: { glance: true, nextUpBeside: false },
}

/** Discover Browse tab section keys, in the order they ship. Mirrors `DiscoverSections.All`. */
export const DISCOVER_SECTIONS = [
  'weekly',
  'recent',
  'following',
  'sideinterests',
  'cohort',
  'trending',
  'catalogue',
  'genres',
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

/** A custom rail's key in a page layout. Not in the section lists: which ones exist is per user. */
export type RailKey = `rail:${number}`
export type HomeRailKey = RailKey

export type HomeLayoutKey = HomeSectionKey | RailKey

export function isRailKey(key: string): key is RailKey {
  return /^rail:\d+$/.test(key)
}

export function railIdOf(key: RailKey): number {
  return Number(key.slice('rail:'.length))
}

export interface LayoutPanel {
  key: string
  enabled: boolean
}

/** One section of a user-arranged page. Mirrors `PageSection` on the server. */
export interface PageSection<K extends string = string> {
  key: K | RailKey
  enabled: boolean
  /** Leads with a hero. Set on sections that support it, null elsewhere. */
  hero?: boolean | null
  /** The parts of a multi-panel section, in order. Null elsewhere. */
  panels?: LayoutPanel[] | null
  /** The section's own switches, keyed by option name. Set on sections that have any, null elsewhere. */
  options?: Record<string, boolean> | null
}

export type HomeSection = PageSection<HomeSectionKey>

export interface HomeLayout {
  /** False turns Home off entirely: no tab, no route, and "/" can't resolve there. */
  enabled: boolean
  /** Always every known key, in the user's order; the server merges before sending. */
  sections: HomeSection[]
}

export interface DiscoverLayout {
  sections: PageSection<DiscoverSectionKey>[]
}

/** Which supplementary rails the series page shows. Both default on. */
export interface SeriesSections {
  related: boolean
  similar: boolean
}

export interface UiSettings {
  startPage: 'home' | 'library' | 'discover'
  homeLayout: HomeLayout
  seriesSections: SeriesSections
  /**
   * Ordered comma-separated language codes for series titles ("ja,en"), or "" for the provider's
   * English title. "native" selects the original-script title. Resolved server-side into
   * `SeriesDto.displayTitle`; `SeriesDto.title` stays the canonical name the files are named after.
   */
  titleLanguage: string
  /**
   * Which language the interface itself is drawn in, as one supported code, or "" to follow the
   * browser. Not the same question as `titleLanguage` above: that one is the language of the
   * metadata, this one is the language of the app, and wanting Japanese titles in a Swedish
   * interface is ordinary rather than an edge case.
   */
  language: string
  /** How Discover's Browse tab is arranged. Leaving it out of a save keeps the stored one. */
  discoverLayout?: DiscoverLayout | null
  /** What a library cover's progress bar leads with. Leaving it out of a save keeps the stored one. */
  cardProgress?: 'auto' | 'downloads' | 'reading' | null
  /** Read-only: what "auto" resolves to for this user, from their use of Maki's own reader. */
  cardProgressAuto?: 'downloads' | 'reading' | null
}

export const UI_SETTINGS_KEY = ['settings', 'ui']

/** Which page "/" resolves to, and how Home is laid out. Server-stored, so it follows the user. */
export function useUiSettings() {
  return useQuery({
    queryKey: UI_SETTINGS_KEY,
    queryFn: () => api<UiSettings>('/settings/ui'),
    staleTime: 5 * 60 * 1000,
  })
}

/**
 * Optimistic so consecutive patches compose: two saves fired before the first response lands must
 * not have the second one revert the first. `settings` is merged over whatever is in the cache at
 * mutate time (not a render-captured snapshot), and rolled back on error.
 */
export function useSaveUiSettings() {
  const queryClient = useQueryClient()
  const key = ['settings', 'ui']
  return useMutation({
    mutationFn: (settings: UiSettings) =>
      api<UiSettings>('/settings/ui', { method: 'PUT', body: JSON.stringify(settings) }),
    onMutate: async (settings) => {
      await queryClient.cancelQueries({ queryKey: key })
      const previous = queryClient.getQueryData<UiSettings>(key)
      queryClient.setQueryData<UiSettings>(key, (old) => (old ? { ...old, ...settings } : settings))
      return { previous }
    },
    onError: (_err, _settings, context) => {
      if (context) queryClient.setQueryData(key, context.previous)
    },
    onSuccess: (saved, _settings, context) => {
      queryClient.setQueryData(key, saved)
      // Titles are resolved server-side, so a language change only shows up on the next fetch.
      // Only then: reloading the whole library on every layout save is a lot of work for nothing.
      if (saved.titleLanguage !== context?.previous?.titleLanguage) {
        void queryClient.invalidateQueries({ queryKey: ['series'] })
      }
    },
  })
}

/** Saves one page's section layout, and nothing else, in a single request. */
export function useSavePageLayout() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ page, sections }: { page: 'home' | 'discover'; sections: PageSection[] }) => {
      const ui = queryClient.getQueryData<UiSettings>(['settings', 'ui'])
      if (!ui) throw new Error(t`Settings not loaded`)
      // `cardProgress: null` keeps the stored choice, so a tab with an older copy cannot undo it.
      const next: UiSettings =
        page === 'home'
          ? {
              ...ui,
              homeLayout: { ...ui.homeLayout, sections: sections as HomeSection[] },
              discoverLayout: null,
              cardProgress: null,
            }
          : { ...ui, discoverLayout: { sections: sections as PageSection<DiscoverSectionKey>[] }, cardProgress: null }
      return api<UiSettings>('/settings/ui', { method: 'PUT', body: JSON.stringify(next) })
    },
    onSuccess: (saved) => queryClient.setQueryData(['settings', 'ui'], saved),
  })
}

/** The one-off notices this user has not been shown yet. */
export interface Announcements {
  /**
   * The notice telling someone Maki ships translations now. True only for an account that existed
   * before they did, and only until it is dismissed.
   */
  language: boolean
  /** Same, for the notice about separate background and accent choices. */
  appearance: boolean
}

export const ANNOUNCEMENTS_KEY = ['settings', 'announcements']

export function useAnnouncements() {
  return useQuery({
    queryKey: ANNOUNCEMENTS_KEY,
    queryFn: () => api<Announcements>('/settings/announcements'),
    // Nothing but this client ever flips one of these, and it writes the answer into the cache
    // itself. Refetching would only risk re-opening a modal somebody has already closed.
    staleTime: Infinity,
  })
}

function useSeenAnnouncement(key: keyof Announcements) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<void>(`/settings/announcements/${key}/seen`, { method: 'POST' }),
    // Written straight into the cache rather than invalidated: the modal closes on the click, and
    // a refetch that lost the race would put it back.
    onSuccess: () =>
      queryClient.setQueryData(['settings', 'announcements'], (old?: Announcements) =>
        old ? { ...old, [key]: false } : old,
      ),
  })
}

export const useSeenLanguageAnnouncement = () => useSeenAnnouncement('language')
export const useSeenAppearanceAnnouncement = () => useSeenAnnouncement('appearance')

/** One tag in the Discover tag filter, with where it sits in MangaBaka's tag tree. */
export interface TagOption {
  name: string
  /** Its ancestors, "Locations > School" for College. Empty at a root. */
  path: string
  count: number
  hasSubtags: boolean
}

/** The Discover tag vocabulary, most used first (empty until the embedding index is built). */
export function useRecommendationTags() {
  return useQuery({
    queryKey: ['recommendation-tags-v2'],
    queryFn: () => api<TagOption[]>('/recommendations/tags'),
    staleTime: 12 * 60 * 60 * 1000,
  })
}

/** Series counts for one tag at each filter level; each count includes the next. */
export interface TagLevelCounts {
  any: number
  defining: number
  core: number
}

/** How many series carry a tag at each level, for the tag page. Null while the index is not built. */
export function useTagLevels(name: string | null, subtags: boolean) {
  return useQuery({
    queryKey: ['recommendation-tag-levels', name?.toLowerCase(), subtags],
    queryFn: () =>
      api<{ counts: TagLevelCounts | null }>(
        `/recommendations/tags/levels?name=${encodeURIComponent(name!)}&subtags=${subtags}`,
      ),
    enabled: !!name,
    // A null answer means the index is still building; ask again next time rather than for an hour.
    staleTime: (query) => (query.state.data?.counts ? 60 * 60 * 1000 : 0),
  })
}

/**
 * How many catalogue series a feed and its filters leave. `count` is null when the search index
 * is not built. Callers debounce the request; every edit is otherwise a full index pass.
 */
export function useDiscoverCount(request: DiscoverFeedRequest | null) {
  return useQuery({
    queryKey: ['discover-count', request],
    queryFn: ({ signal }) =>
      api<{ count: number | null }>('/recommendations/discover/count', {
        method: 'POST',
        body: JSON.stringify(request),
        signal,
      }),
    enabled: request != null,
    staleTime: 5 * 60 * 1000,
    placeholderData: keepPreviousData,
    retry: false,
  })
}

/** The caller's never-show list: genres and tags removed from every Discover surface. */
export interface HiddenContent {
  terms?: CatalogueTerm[] | null
}

export function useHiddenContent() {
  return useQuery({
    queryKey: ['discover-hidden'],
    queryFn: () => api<HiddenContent>('/recommendations/discover/hidden'),
    staleTime: 60 * 60 * 1000,
  })
}

/** Every query whose answer the never-show list shapes. */
const HIDDEN_SHAPED = new Set([
  'discover-rails', 'discover-genres', 'discover-recent-activity', 'discover-side-interests',
  'discover-cohort', 'discover-feed', 'discover-search', 'discover-count', 'creator',
  'recommendations', 'custom-rail-items', 'custom-rail-count', 'rabbit-hole',
])

export function useSaveHiddenContent() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (spec: HiddenContent) =>
      api<HiddenContent>('/recommendations/discover/hidden', {
        method: 'PUT',
        body: JSON.stringify(spec),
      }),
    onSuccess: (saved) => {
      queryClient.setQueryData(['discover-hidden'], saved)
      // Changing the never-show list rebuilds the pool, so trim multi-page recommendation feeds
      // back to page 0 before invalidating rather than refetching up to 25 pages in sequence.
      for (const [key, data] of queryClient.getQueriesData<InfiniteData<unknown>>({ queryKey: ['recommendations'] })) {
        if (data && Array.isArray(data.pages) && data.pages.length > 1) {
          queryClient.setQueryData(key, {
            pages: data.pages.slice(0, 1),
            pageParams: Array.isArray(data.pageParams) ? data.pageParams.slice(0, 1) : data.pageParams,
          })
        }
      }
      void queryClient.invalidateQueries({
        predicate: (q) => HIDDEN_SHAPED.has(String(q.queryKey[0])),
      })
    },
  })
}

/** A named Discover filter. Drawing one as a row is a custom rail's job (`api/customRails`). */
export interface DiscoverPreset {
  id: number
  name: string
  spec: SearchDefaults
  sortOrder: number
}

export function useDiscoverPresets() {
  return useQuery({
    queryKey: ['discover-presets'],
    queryFn: () => api<DiscoverPreset[]>('/discover/filters'),
    staleTime: 60 * 60 * 1000,
  })
}

export function useCreateDiscoverPreset() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: { name: string; spec: SearchDefaults }) =>
      api<DiscoverPreset>('/discover/filters', { method: 'POST', body: JSON.stringify(body) }),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['discover-presets'] }),
    meta: { silent: true },
  })
}

export function useUpdateDiscoverPreset() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, ...body }: { id: number; name?: string; spec?: SearchDefaults }) =>
      api<DiscoverPreset>(`/discover/filters/${id}`, { method: 'PUT', body: JSON.stringify(body) }),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['discover-presets'] }),
  })
}

export function useDeleteDiscoverPreset() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/discover/filters/${id}`, { method: 'DELETE' }),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['discover-presets'] }),
  })
}

/** A saved seed, with its title snapshotted so a restored seed has a label without a lookup. */
export interface RecommendationSeed {
  id: number
  title: string | null
}

/**
 * The Recommended panel as the user saved it. `minRating` is on the dump's 0–100 scale (the wire
 * filter's units), not the slider's 0–10. Never rename a field: the server reads the stored blob
 * case-insensitively and silently falls back to the default, so a rename forgets the saved panel
 * rather than erroring.
 */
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

/** The caller's saved Recommended defaults; an all-empty spec means they have none. */
export function useRecommendationDefaults() {
  return useQuery({
    queryKey: ['recommendation-defaults'],
    queryFn: () => api<RecommendationDefaults>('/recommendations/defaults'),
    staleTime: 60 * 60 * 1000,
  })
}

/** Saves the panel as the default. An all-empty spec clears it. */
export function useSaveRecommendationDefaults() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (spec: RecommendationDefaults) =>
      api<RecommendationDefaults>('/recommendations/defaults', {
        method: 'PUT',
        body: JSON.stringify(spec),
      }),
    onSuccess: (saved) => {
      queryClient.setQueryData(['recommendation-defaults'], saved)
    },
    meta: { silent: true },
  })
}

/**
 * The Discover search tab's saved filter panel. The catalogue-filter half of the Recommended
 * defaults and nothing else, no seeds, no obscurity, no diversity, and a separate setting, so
 * saving one panel never rewrites the other.
 */
export interface SearchDefaults {
  yearMin?: number | null
  yearMax?: number | null
  types?: string[] | null
  statuses?: string[] | null
  genres?: string[] | null
  tags?: string[] | null
  minChapters?: number | null
  maxChapters?: number | null
  /** The dump's 0–100 scale, not the slider's 0–10. */
  minRating?: number | null
  contentRatings?: string[] | null
  rules?: CatalogueRule[] | null
  credits?: CatalogueCredit[] | null
}

/** The caller's saved Discover-search filters; an all-empty spec means they have none. */
export function useDiscoverSearchDefaults() {
  return useQuery({
    queryKey: ['discover-search-defaults'],
    queryFn: () => api<SearchDefaults>('/recommendations/discover/searchdefaults'),
    staleTime: 60 * 60 * 1000,
  })
}

/** Saves the search filter panel as the default. An all-empty spec clears it. */
export function useSaveDiscoverSearchDefaults() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (spec: SearchDefaults) =>
      api<SearchDefaults>('/recommendations/discover/searchdefaults', {
        method: 'PUT',
        body: JSON.stringify(spec),
      }),
    onSuccess: (saved) => {
      queryClient.setQueryData(['discover-search-defaults'], saved)
    },
    meta: { silent: true },
  })
}

export interface MangaBakaTag {
  name: string
  weight: string
  description: string | null
  /** MangaBaka flags these as story spoilers; the UI blurs them until hover. */
  isSpoiler: boolean
}

export interface MangaBakaSourceRating {
  source: string
  rating: number
}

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
  /** Free text from MangaBaka, e.g. "Vol 1, Chap 1 (S1) / Vol 31, Chap 270 (Film + OVA)". */
  animeStart: string | null
  animeEnd: string | null
  readerHint: ReaderCohortHint | null
  /** Where to pick the manga back up, when the reader finished this one's anime. Null otherwise. */
  animeResume: AnimeResume | null
  /** Where the score sits among popular series of its type. Null on an unrated series. */
  scoreStanding?: ScoreStanding | null
}

/**
 * Where a series' score sits among the most popular fifth of its type (`group` is the dump's type,
 * or "all" for a type too small to stand alone). `percentile` is the share of that group it scores
 * above, 0 to 100; `histogram` counts the group in half-point bins from 5.0 to 10.0.
 */
export interface ScoreStanding {
  group: string
  groupSize: number
  percentile: number
  histogram: number[]
}

/**
 * `atOrAbove[n]` is the percentage of all popular series (the detail card's "all" group) scoring
 * n or more on the 0-100 scale, so `atOrAbove[74]` is the share rated 7.4 or better.
 */
export interface ScoreShares {
  groupSize: number
  atOrAbove: number[]
}

/** Changes only with the dump, which installs every few hours at most. */
export function useScoreShares() {
  return useQuery({
    queryKey: ['recommendations', 'score-shares'],
    queryFn: async () => (await api<ScoreShares | undefined>('/recommendations/score-shares')) ?? null,
    staleTime: 6 * 60 * 60 * 1000,
  })
}

/**
 * What readers with your reading habits scored a series, when that differs enough from what the
 * same crowd scored it overall to be worth saying. Null on most series: only about one in nine
 * clears the gap, which is exactly why this is a hint and not a second rating.
 *
 * `baseline` is the all-readers mean from the same population, not the catalogue rating shown
 * beside it. Both are 0-100, like `rating`.
 */
export interface ReaderCohortHint {
  score: number
  baseline: number
  readers: number
}

export type ReviewSource = 'myanimelist' | 'anilist' | 'kitsu'

/**
 * One reader review. `score` is out of 10 whatever the site uses, `source` matches the
 * `MetadataLink` site keys, `title` is the review's own headline (AniList has one) and `likes`
 * its upvotes where the site counts them.
 */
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

/**
 * Reviews from every site the series has an id for. `reviews` alternates MyAnimeList and AniList,
 * `quickTakes` are Kitsu's one-line reactions, and `unavailable` names the sites that didn't
 * answer, so a failure reads differently from a series nobody reviewed.
 */
export interface SeriesReviews {
  reviews: MangaReview[]
  quickTakes: MangaReview[]
  unavailable: ReviewSource[]
}

export interface ReviewIds {
  malId: number | null
  aniListId: number | null
  kitsuId: number | null
}

export const hasReviewIds = (ids: ReviewIds) => ids.malId != null || ids.aniListId != null || ids.kitsuId != null

export const recommendationDetailKey = (id: string | null) => ['recommendation-detail', id]

/** Rich detail for a Discover recommendation. `id` is a MangaBaka id; null disables the query. */
export function useRecommendationDetail(id: string | null, inlineError = false, enabled = true) {
  return useQuery({
    queryKey: recommendationDetailKey(id),
    queryFn: () => api<MangaBakaDetail>(`/recommendations/detail/${id}`),
    enabled: enabled && id != null,
    staleTime: 30 * 60 * 1000,
    meta: { silent: inlineError },
  })
}

/** Reviews for a series, fetched lazily when the card or drawer opens. */
export function useSeriesReviews(ids: ReviewIds, enabled = true) {
  const { malId, aniListId, kitsuId } = ids
  return useQuery({
    queryKey: ['series-reviews', malId, aniListId, kitsuId],
    queryFn: () => {
      const query = new URLSearchParams()
      if (malId != null) query.set('malId', String(malId))
      if (aniListId != null) query.set('aniListId', String(aniListId))
      if (kitsuId != null) query.set('kitsuId', String(kitsuId))
      return api<SeriesReviews>(`/recommendations/reviews?${query}`)
    },
    enabled: enabled && hasReviewIds(ids),
    staleTime: 30 * 60 * 1000,
    retry: false,
  })
}

/**
 * Reviews for a catalogue series by its MangaBaka id. The server reads the external ids itself, so
 * the detail card can start this beside `useRecommendationDetail` instead of after it.
 */
export function useCatalogueReviews(id: string | null, enabled = true) {
  return useQuery({
    queryKey: ['catalogue-reviews', id],
    queryFn: () => api<SeriesReviews>(`/recommendations/reviews/${id}`),
    enabled: enabled && id != null,
    staleTime: 30 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })
}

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
  /** Seconds left at the recent throughput; null when there isn't enough to estimate yet. */
  estimatedSecondsRemaining: number | null
  /** Whether the published prebuilt index may be downloaded instead of built locally. */
  prebuiltEnabled: boolean
  /** `generatedAt` of the installed prebuilt index, or null if it was built locally. */
  prebuiltInstalledAt: string | null
  /** Active embedding model: "base" (the only selectable tier) or "off". */
  embeddingModel: string
  /** Whether the larger "full" MangaBaka dump (with MangaUpdates descriptions) is downloaded. */
  useFullDump: boolean
  /** True while a live model switch is downloading the new model + index in the background. */
  modelSwitching: boolean
  /** Why the last model switch didn't fully complete (e.g. no prebuilt index yet), or null. */
  modelSwitchError: string | null
}

export interface PrebuiltIndexResult {
  installed: boolean
  reason: string
  rowCount: number | null
}

export function useRecommendationIndex(enabled = true) {
  return useQuery({
    queryKey: ['recommendation-index'],
    queryFn: () => api<RecommendationIndexStatus>('/settings/recommendations'),
    enabled,
    // Poll quickly while an index pass or a live model switch is running, or while the server is
    // still counting the catalogue in the background; back off when idle.
    refetchInterval: (query) => {
      const d = query.state.data
      if (!d) return false
      const counting = d.recommendableTotal === null && d.dumpPresent && d.embeddingModel !== 'off'
      return d.running || d.modelSwitching || counting ? 2000 : false
    },
  })
}

export function useBuildRecommendationIndex() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () =>
      api<{ started: boolean; message?: string }>('/settings/recommendations/build', {
        method: 'POST',
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['recommendation-index'] }),
  })
}

/** Downloads the published index now (skips the freshness check, not the compatibility ones). */
export function useDownloadPrebuiltIndex() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () =>
      api<PrebuiltIndexResult>('/settings/recommendations/prebuilt/download', { method: 'POST' }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['recommendation-index'] }),
  })
}

export function useSetPrebuiltIndexEnabled() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (enabled: boolean) =>
      api<{ enabled: boolean }>('/settings/recommendations/prebuilt', {
        method: 'PUT',
        body: JSON.stringify({ enabled }),
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['recommendation-index'] }),
  })
}

/** Switches the embedding model ("base"/"off") live: downloads the model + index, no restart. */
export function useSetEmbeddingModel() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (model: string) =>
      api<{ model: string; switching: boolean; reason: string }>('/settings/recommendations/model', {
        method: 'PUT',
        body: JSON.stringify({ model }),
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['recommendation-index'] }),
  })
}

/** Toggles downloading the larger "full" MangaBaka dump (local index builders only). */
export function useSetUseFullDump() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (useFullDump: boolean) =>
      api<{ useFullDump: boolean }>('/settings/recommendations/fulldump', {
        method: 'PUT',
        body: JSON.stringify({ useFullDump }),
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['recommendation-index'] }),
  })
}

export function useAddSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: AddSeriesRequest) =>
      api<SeriesDto>('/series', { method: 'POST', body: JSON.stringify(request) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      for (const key of affectedKeys) void queryClient.invalidateQueries({ queryKey: [key] })
    },
  })
}

export function useDeleteSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, deleteFiles, permanent = false }: { id: number; deleteFiles: boolean; permanent?: boolean }) =>
      api<void>(`/series/${id}?deleteFiles=${deleteFiles}&permanent=${permanent}`, { method: 'DELETE' }),
    onSuccess: (_, { id }) => {
      // The series page navigates to the Library right after this, before the refetch lands. A stale
      // card there would still be on screen and the poster would fly back into it.
      queryClient.setQueryData<SeriesDto[]>(['series'], (list) => list?.filter((s) => s.id !== id))
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] })
      for (const key of affectedKeys) void queryClient.invalidateQueries({ queryKey: [key] })
    },
  })
}

/** What an archive, restore or file removal changes: the lists, the one series, its chapters and the recycle bin. */
function invalidateArchiveQueries(queryClient: ReturnType<typeof useQueryClient>, seriesIds: number[]) {
  void queryClient.invalidateQueries({ queryKey: ['series'] })
  void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] })
  void queryClient.invalidateQueries({ queryKey: ['archive-preview'] })
  for (const id of seriesIds) {
    void queryClient.invalidateQueries({ queryKey: ['series', id] })
    void queryClient.invalidateQueries({ queryKey: ['chapters', id] })
    void queryClient.invalidateQueries({ queryKey: ['series-files', id] })
  }
  for (const key of affectedKeys) void queryClient.invalidateQueries({ queryKey: [key] })
}

/** The archive and restore dialogs' figures. Fetched only while a dialog is open: the size stats every file. */
export function useArchivePreview(id: number | null, enabled = true) {
  return useQuery({
    queryKey: ['archive-preview', id],
    queryFn: () => api<ArchivePreview>(`/series/${id}/archive-preview`),
    enabled: enabled && id !== null,
    staleTime: 0,
  })
}

export function useArchiveSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, removeFiles, permanent = false }: { id: number } & ArchiveSeriesRequest) =>
      api<ArchiveSeriesResponse>(`/series/${id}/archive`, {
        method: 'POST',
        body: JSON.stringify({ removeFiles, permanent }),
      }),
    onSuccess: (_, { id }) => invalidateArchiveQueries(queryClient, [id]),
  })
}

export function useBulkArchiveSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesIds, removeFiles, permanent = false }: BulkArchiveSeriesRequest) =>
      api<BulkArchiveSeriesResponse>('/series/archive/bulk', {
        method: 'POST',
        body: JSON.stringify({ seriesIds, removeFiles, permanent }),
      }),
    onSuccess: (_, { seriesIds }) => invalidateArchiveQueries(queryClient, seriesIds),
  })
}

export function useRestoreSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, redownloadRemoved = false }: { id: number } & Partial<RestoreSeriesRequest>) =>
      api<RestoreSeriesResponse>(`/series/${id}/restore`, {
        method: 'POST',
        body: JSON.stringify({ redownloadRemoved }),
      }),
    onSuccess: (_, { id }) => invalidateArchiveQueries(queryClient, [id]),
  })
}

export function useDismissArchiveHint() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/series/${id}/archive-hint/dismiss`, { method: 'POST' }),
    onSuccess: (_, id) => void queryClient.invalidateQueries({ queryKey: ['series', id] }),
  })
}

export function useDismissCompleteHint() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/series/${id}/complete-hint/dismiss`, { method: 'POST' }),
    onSuccess: (_, id) => {
      void queryClient.invalidateQueries({ queryKey: ['series', id] })
      void queryClient.invalidateQueries({ queryKey: ['reader-ending', id] })
    },
  })
}

export function useDismissRateHint() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/series/${id}/rate-hint/dismiss`, { method: 'POST' }),
    onSuccess: (_, id) => void queryClient.invalidateQueries({ queryKey: ['series', id] }),
  })
}

export function useRemoveArchivedFiles() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, permanent = false }: { id: number; permanent?: boolean }) =>
      api<ArchiveSeriesResponse>(`/series/${id}/archive/removefiles`, {
        method: 'POST',
        body: JSON.stringify({ permanent }),
      }),
    onSuccess: (_, { id }) => invalidateArchiveQueries(queryClient, [id]),
  })
}

export function useChapters(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: ['chapters', seriesId],
    queryFn: () => api<ChapterDto[]>(`/chapter?seriesId=${seriesId}`),
    enabled,
  })
}

export function useSeriesFiles(seriesId: number, enabled = true) {
  const queryClient = useQueryClient()
  return useQuery({
    queryKey: ['series-files', seriesId],
    queryFn: async () => {
      const files = await api<SeriesFileDto[]>(`/series/${seriesId}/files`)
      // The full listing just walked the folder, so the tab count and banner follow it.
      queryClient.setQueryData<SeriesFilesSummaryDto>(seriesFilesSummaryKey(seriesId), {
        count: files.length,
        unlinkedOnDisk: files.filter((f) => f.onDisk && f.status !== 'linked').length,
      })
      return files
    },
    enabled,
    meta: { inlineNotFound: true },
  })
}

export const seriesFilesSummaryKey = (seriesId: number) => ['series-files', seriesId, 'summary']

/**
 * Keyed under ['series-files', seriesId] so every invalidation of the listing refreshes it too.
 * Opening a series reads this instead of the listing, which walks the folder on disk.
 */
export function useSeriesFilesSummary(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: seriesFilesSummaryKey(seriesId),
    queryFn: () => api<SeriesFilesSummaryDto>(`/series/${seriesId}/files/summary`),
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    meta: { inlineNotFound: true },
  })
}

export const seriesScrobbleKey = (seriesId: number) => ['series-scrobble', seriesId]

export function useSeriesScrobble(seriesId: number) {
  return useQuery({
    queryKey: seriesScrobbleKey(seriesId),
    queryFn: () => api<SeriesScrobbleDto>(`/series/${seriesId}/scrobble`),
  })
}

export const seriesRelatedKey = (seriesId: number) => ['series-related', seriesId]

/**
 * MangaBaka relations of this series (sequels/prequels/spin-offs/side stories/main story) not
 * already in the library. Empty (never an error) when the series has no MangaBaka id or the
 * local dump isn't available; a supplementary "Related" rail, not a core feature.
 */
export function useSeriesRelated(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: seriesRelatedKey(seriesId),
    queryFn: () => api<RecommendationItem[]>(`/series/${seriesId}/related`),
    enabled,
  })
}

export const seriesSimilarKey = (seriesId: number) => ['series-similar', seriesId]

/**
 * Series that feel like this one, for the "More like this" rail. Empty rather than an error when the
 * series has no MangaBaka id or the embedding index isn't built, so the caller just renders nothing.
 *
 * `staleTime` is an hour because the server holds its own pool for twelve: refetching on every
 * remount would only re-download the same list.
 */
export function useSeriesSimilar(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: seriesSimilarKey(seriesId),
    queryFn: () => api<RecommendationItem[]>(`/series/${seriesId}/similar`),
    enabled,
    staleTime: 60 * 60 * 1000,
  })
}

export function useRefreshSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) =>
      api<{ newChapters: number }>(`/series/${seriesId}/refresh`, { method: 'POST' }),
    onSuccess: (_data, seriesId) => {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** Refreshes chapter listings and cleanup snapshots under the ManageSources permission. */
export function useRefreshSourceSnapshots() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, excludeMappingId }: { seriesId: number; excludeMappingId: number }) =>
      api<{ newChapters: number }>('/sourcemapping/snapshots/refresh', {
        method: 'POST',
        body: JSON.stringify({ seriesId, excludeMappingId }),
      }),
    onSuccess: (_data, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useRefreshMetadata() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) =>
      api<SeriesDto>(`/series/${seriesId}/refreshmetadata`, { method: 'POST' }),
    onSuccess: (_data, seriesId) => {
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useMoveSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      seriesId,
      rootFolderId,
      moveFiles = true,
    }: {
      seriesId: number
      rootFolderId: number
      moveFiles?: boolean
    }) =>
      api<SeriesDto>(`/series/${seriesId}/move`, {
        method: 'POST',
        body: JSON.stringify({ rootFolderId, moveFiles }),
      }),
    onSuccess: (_data, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export interface RelinkChapterRef {
  id: number
  label: string
}

export interface RelinkOptions {
  /** Files left exactly as they are: they neither gain nor lose chapters. */
  excludedPaths: string[]
  /** Chapters that stay on whatever file backs them today. */
  pinnedChapterIds: number[]
}

export interface RelinkPlanFile {
  relativePath: string
  fileName: string
  size: number
  label: string | null
  isVolume: boolean
  recognized: boolean
  /** pageMarkers | volumeRange | fileName | estimated, or null when the file backs nothing. */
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
  /** movesToVolume | becomesReadable | unchanged | kept | availableNotLinked | missing */
  state: string
  /** Parsed label of the file it ends up on, when that changes. */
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

export function useRelinkPlan(seriesId: number, options: RelinkOptions, enabled: boolean) {
  return useQuery({
    queryKey: ['relink-plan', seriesId, options],
    queryFn: () =>
      api<RelinkPlan>(`/series/${seriesId}/relink/plan`, {
        method: 'POST',
        body: JSON.stringify(options),
      }),
    enabled,
    // Every open should reflect the folder as it is now, not a plan from a previous visit. The
    // previous plan stays on screen while an exclusion re-plans, so the table does not blank.
    staleTime: 0,
    gcTime: 0,
    placeholderData: keepPreviousData,
  })
}

export function useApplyRelink(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: RelinkOptions & { deleteSuperseded: boolean; confirmedSuperseded: string[] }) =>
      api<RelinkResult>(`/series/${seriesId}/relink`, {
        method: 'POST',
        body: JSON.stringify(request),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.removeQueries({ queryKey: ['relink-plan', seriesId] })
    },
  })
}

export interface RescanResult {
  newFiles: number
  relinked: number
  removed: number
  unrecognized: number
}

export function useRescanSeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) =>
      api<RescanResult>(`/series/${seriesId}/rescan`, { method: 'POST' }),
    onSuccess: (_data, seriesId) => {
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useSearchChapter() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (chapterId: number) =>
      api<{ queueItemId: number }>(`/chapter/${chapterId}/search`, { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
    },
  })
}

interface WantedChapterFlight {
  token: symbol
  /** Original server state before the first overlapping click on this chapter. */
  baseSnapshots: { queryKey: readonly unknown[]; prev: Pick<ChapterDto, 'wanted' | 'fileRemovedAt' | 'fileAutoRemoved'> }[]
  chain: Promise<unknown>
}
const wantedInFlight = new Map<number, WantedChapterFlight>()
let wantedPendingCount = 0
let wantedBatchHadError = false

/**
 * Both wanted mutations invalidate `['series']` as well as `['chapters']`: the flag is the series'
 * chapter-total denominator, and the detail page reads that total from the series DTO rather than
 * recounting the chapter list, so skipping it leaves the progress bar showing the old figure.
 */
export function useToggleChapterWanted() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterId, wanted }: { chapterId: number; wanted: boolean }) => {
      const flight = wantedInFlight.get(chapterId)
      const prevChain = flight?.chain ?? Promise.resolve()
      const next = prevChain
        .catch(() => {})
        .then(() => api<void>(`/chapter/${chapterId}/wanted?wanted=${wanted}`, { method: 'PUT' }))
      if (flight) flight.chain = next
      return next
    },
    onMutate: async ({ chapterId, wanted }) => {
      const token = Symbol('wanted')
      wantedPendingCount++
      await queryClient.cancelQueries({ queryKey: ['chapters'] })
      const existingFlight = wantedInFlight.get(chapterId)
      const baseSnapshots: { queryKey: readonly unknown[]; prev: Pick<ChapterDto, 'wanted' | 'fileRemovedAt' | 'fileAutoRemoved'> }[] =
        existingFlight ? existingFlight.baseSnapshots : []
      for (const [queryKey, data] of queryClient.getQueriesData<unknown>({ queryKey: ['chapters'] })) {
        if (!Array.isArray(data)) continue
        const list = data as ChapterDto[]
        const existing = list.find((c) => c.id === chapterId)
        if (!existing) continue
        if (!existingFlight) {
          baseSnapshots.push({
            queryKey,
            prev: {
              wanted: existing.wanted,
              fileRemovedAt: existing.fileRemovedAt,
              fileAutoRemoved: existing.fileAutoRemoved,
            },
          })
        }
        const clearRemoved = wanted && !existing.wanted && !existing.hasFile
        queryClient.setQueryData<ChapterDto[]>(queryKey, (old) =>
          old?.map((c) =>
            c.id === chapterId
              ? {
                  ...c,
                  wanted,
                  fileRemovedAt: clearRemoved ? null : c.fileRemovedAt,
                  fileAutoRemoved: clearRemoved ? false : c.fileAutoRemoved,
                }
              : c,
          ),
        )
      }
      wantedInFlight.set(chapterId, {
        token,
        baseSnapshots,
        chain: existingFlight?.chain ?? Promise.resolve(),
      })
      return { token, chapterId, baseSnapshots }
    },
    onError: (_err, _vars, ctx) => {
      wantedBatchHadError = true
      if (!ctx || wantedInFlight.get(ctx.chapterId)?.token !== ctx.token) return
      for (const { queryKey, prev } of ctx.baseSnapshots) {
        queryClient.setQueryData<ChapterDto[]>(queryKey, (old) =>
          old?.map((c) =>
            c.id === ctx.chapterId
              ? {
                  ...c,
                  wanted: prev.wanted,
                  fileRemovedAt: prev.fileRemovedAt,
                  fileAutoRemoved: prev.fileAutoRemoved,
                }
              : c,
          ),
        )
      }
    },
    onSettled: (_data, _err, vars, ctx) => {
      if (ctx && wantedInFlight.get(vars.chapterId)?.token === ctx.token) {
        wantedInFlight.delete(vars.chapterId)
      }
      wantedPendingCount = Math.max(0, wantedPendingCount - 1)
      if (wantedPendingCount === 0) {
        const hadError = wantedBatchHadError
        wantedBatchHadError = false
        if (hadError) {
          void queryClient.invalidateQueries({ queryKey: ['chapters'] })
        } else {
          // The optimistic write matches ChapterController.SetWanted exactly, so mark chapter lists
          // stale without refetching 600+ rows while the user is clicking through the table.
          void queryClient.invalidateQueries({
            queryKey: ['chapters'],
            predicate: (q) => q.queryKey.length === 2,
            refetchType: 'none',
          })
          void queryClient.invalidateQueries({
            queryKey: ['chapters'],
            predicate: (q) => q.queryKey.length > 2,
          })
        }
        void queryClient.invalidateQueries({ queryKey: ['series'] })
      }
    },
  })
}

export function useSetChaptersWanted() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterIds, wanted }: { chapterIds: number[]; wanted: boolean }) =>
      api<{ updated: number }>('/chapter/wanted', {
        method: 'PUT',
        body: JSON.stringify({ chapterIds, wanted }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** Keeps chapters flagged as delisted: clears the flag, which no sync sets again unless a source lists them anew. */
export function useClearDelisted() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (chapterIds: number[]) =>
      api<{ cleared: number }>('/chapter/delisted/clear', {
        method: 'POST',
        body: JSON.stringify({ chapterIds }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
    },
  })
}

/** Queues a hand-picked set of chapters, ignoring their wanted flag, see ChapterController. */
export function useDownloadChapters() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (chapterIds: number[]) =>
      api<{ queued: number; error: string | null }>('/chapter/download', {
        method: 'POST',
        body: JSON.stringify({ chapterIds }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/**
 * Re-downloads one chapter from a specific source mapping, overwriting the file on disk. Used by
 * the "find better copy" pick, where the user has looked at every source's scan of that chapter.
 */
export function useDownloadChapterFrom() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterId, sourceMappingId }: { chapterId: number; sourceMappingId: number }) =>
      api<{ queueItemId: number }>(`/chapter/${chapterId}/download-from`, {
        method: 'POST',
        body: JSON.stringify({ sourceMappingId }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** Queues the next N wanted, undownloaded chapters of a series, lowest number first. */
export function useDownloadNext() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, count }: { seriesId: number; count: number }) =>
      api<{ queued: number }>(`/series/${seriesId}/download/next`, {
        method: 'POST',
        body: JSON.stringify({ count }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useLinkChapters() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterIds, relativePath }: { chapterIds: number[]; relativePath: string }) =>
      api<{ fileId: number; linked: number }>('/chapter/link', {
        method: 'PUT',
        body: JSON.stringify({ chapterIds, relativePath }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

function useChapterEdit<TVars, TResult>(mutationFn: (vars: TVars) => Promise<TResult>, meta?: { silent: true }) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn,
    meta,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** A chapter no source lists, optionally linked to a file in the series folder. */
export function useAddChapter() {
  return useChapterEdit(
    (body: {
      seriesId: number
      number: number | null
      volume: number | null
      title: string | null
      relativePath: string | null
    }) => api<{ id: number }>('/chapter', { method: 'POST', body: JSON.stringify(body) }),
  )
}

/** Sets one chapter's number, volume and title; sync leaves them alone from then on. */
export function useEditChapter() {
  return useChapterEdit(
    ({ id, ...body }: { id: number; number: number | null; volume: number | null; title: string | null }) =>
      api<{ edited: number }>(`/chapter/${id}`, { method: 'PUT', body: JSON.stringify(body) }),
    // EditChaptersModal says why in the dialog, where the fields to change are.
    { silent: true },
  )
}

/** Shifts several chapters' numbers and optionally sets (or clears) their volume. */
export function useRenumberChapters() {
  return useChapterEdit(
    (body: { chapterIds: number[]; shift: number | null; setVolume: boolean; volume: number | null }) =>
      api<{ edited: number }>('/chapter/renumber', { method: 'PUT', body: JSON.stringify(body) }),
    { silent: true },
  )
}

export function useUnlinkChapters() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (chapterIds: number[]) =>
      api<{ unlinked: number }>('/chapter/unlink', {
        method: 'PUT',
        body: JSON.stringify(chapterIds),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useDeleteChapters() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterIds, permanent = false }: { chapterIds: number[]; permanent?: boolean }) =>
      api<{ deleted: number }>(`/chapter?permanent=${permanent}`, {
        method: 'DELETE',
        body: JSON.stringify(chapterIds),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/**
 * Deletes the files behind these chapters and keeps the chapters, marked removed. A volume file
 * takes every chapter on it along. `kept` counts files left on disk because another series' record
 * still points at them.
 */
export function useDeleteChapterFiles() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterIds, permanent = false }: { chapterIds: number[]; permanent?: boolean }) =>
      api<{ deleted: number; kept: number; failed: number; chaptersRemoved: number }>(`/chapter/deletefiles?permanent=${permanent}`, {
        method: 'POST',
        body: JSON.stringify(chapterIds),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useDeleteSeriesFiles(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ relativePaths, permanent = false }: { relativePaths: string[]; permanent?: boolean }) =>
      api<{ deleted: number; failed: number }>(`/series/${seriesId}/files?permanent=${permanent}`, {
        method: 'DELETE',
        body: JSON.stringify(relativePaths),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['recycle-bin'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/**
 * Whether queue changes reach this client over the socket: only admins get `queueUpdated` and
 * `queueReordered`, and only while the hub is connected.
 */
function useQueuePushed() {
  const pushed = useAuth().can('Admin')
  const connected = useHubConnected()
  return { pushed, connected, live: pushed && connected }
}

/**
 * How often a queue list or the history polls. Idle means nothing active, failed, awaiting import or
 * waiting, since the summary leaves the last three out of `active`. With pushes live an idle queue does not
 * poll and a busy one polls slowly for what sends no event (bulk removes); everyone else polls at
 * 10 s while busy and 60 s while idle.
 */
function useQueuePollInterval(enabled: boolean): number | false {
  const { live } = useQueuePushed()
  const { data: summary } = useQueueSummary(enabled)
  const idle =
    summary !== undefined &&
    summary.active === 0 &&
    summary.awaitingImport === 0 &&
    summary.failed === 0 &&
    (summary.waiting ?? 0) === 0
  if (live) return idle ? false : 120_000
  return idle ? 60_000 : 10_000
}

/** The active queue. Paginated server-side; `total` tells you if the page is truncated. */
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

/** One series' active queue items, so its page does not depend on them landing in the global first page. */
export function useSeriesQueue(seriesId: number, enabled = true) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: seriesQueueKey(seriesId),
    queryFn: ({ signal }) =>
      api<QueueHistoryDto>(`/queue?page=1&pageSize=200&seriesId=${seriesId}`, { signal }),
    enabled,
    refetchInterval,
  })
}

export const seriesQueueChaptersKey = (seriesId: number) => ['queue', 'series', seriesId, 'chapters']

/**
 * Every active queue row of one series, unpaged, as id, chapter and status only. The series page
 * reads its queue state from this, since `useSeriesQueue` stops at the first 200 rows.
 */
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

/**
 * Per-status counts for the shell badge, so it doesn't poll a whole queue page. Admins get item
 * changes over the socket, which refetch this, so they poll slowly. Bulk removes (clear, remove
 * failed, a single remove) send no event, so the slow poll still catches those.
 */
export function useQueueSummary(enabled = true) {
  const { pushed, connected } = useQueuePushed()
  return useQuery({
    queryKey: QUEUE_SUMMARY_KEY,
    queryFn: () => api<QueueSummaryDto>('/queue/summary'),
    refetchInterval: !pushed ? 30_000 : connected ? 300_000 : 60_000,
    enabled,
  })
}

function queueHistoryParams(page: number, pageSize: number, status: QueueHistoryStatusFilter, search: string) {
  const params = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (status !== 'all') params.set('status', status)
  if (search.trim()) params.set('search', search.trim())
  return params.toString()
}

export function useQueueHistory(
  page: number,
  pageSize = 25,
  status: QueueHistoryStatusFilter = 'all',
  search = '',
  enabled = true,
) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: ['queue-history', 'flat', page, pageSize, status, search.trim()],
    queryFn: ({ signal }) =>
      api<QueueHistoryDto>(`/queue/history?${queueHistoryParams(page, pageSize, status, search)}`, { signal }),
    placeholderData: keepPreviousData,
    refetchInterval,
    enabled,
  })
}

/** The history with each series' bursts folded into one entry, paged by entry. */
export function useGroupedQueueHistory(
  page: number,
  pageSize = 25,
  status: QueueHistoryStatusFilter = 'all',
  search = '',
  enabled = true,
) {
  const refetchInterval = useQueuePollInterval(enabled)
  return useQuery({
    queryKey: ['queue-history', 'grouped', page, pageSize, status, search.trim()],
    queryFn: ({ signal }) =>
      api<QueueHistoryGroupsDto>(`/queue/history/grouped?${queueHistoryParams(page, pageSize, status, search)}`, {
        signal,
      }),
    placeholderData: keepPreviousData,
    refetchInterval,
    enabled,
  })
}

export function useRetryQueueItem() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/queue/${id}/retry`, { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-failed'] })
    },
  })
}

/**
 * What a finished torrent would do to the library. Only fetched when the review modal opens: it
 * reads the download folder and every archive's page names on the server.
 */
export function useImportPlan(id: number | null) {
  return useQuery({
    queryKey: ['import-plan', id],
    queryFn: () => api<TorrentImportPlanDto>(`/queue/${id}/import-plan`),
    enabled: id !== null,
    meta: { silent: true },
  })
}

export function useSettleImport() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      id,
      mode,
      skipFiles,
      parsingFingerprint,
    }: {
      id: number
      mode: ImportDecision
      skipFiles?: string[]
      parsingFingerprint?: string
    }) =>
      api<ImportDecisionResultDto | void>(`/queue/${id}/import`, {
        method: 'POST',
        body: JSON.stringify({ mode, skipFiles, parsingFingerprint }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-history'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['reader-continue'] })
      void queryClient.invalidateQueries({ queryKey: ['reader-ending'] })
      void queryClient.invalidateQueries({ queryKey: ['home', 'recently-added'] })
    },
  })
}

const pendingQueueRemovals = new Set<number>()
let activeQueueRemovals = 0

/** True while a DELETE /queue/{id} mutation is in flight, so SignalR progress pushes don't re-add it. */
export function isQueueRemovalPending(id: number): boolean {
  return pendingQueueRemovals.has(id)
}

/** `blockRelease` only matters for a torrent row: it keeps the volume search from grabbing that release again. */
export function useRemoveQueueItem() {
  const queryClient = useQueryClient()
  const isQueueList = (q: { queryKey: readonly unknown[] }) =>
    typeof q.queryKey[1] === 'number' || q.queryKey[1] === 'series'
  return useMutation({
    mutationKey: ['queue', 'remove'],
    mutationFn: ({ id, blockRelease = true }: { id: number; blockRelease?: boolean }) =>
      api<void>(`/queue/${id}?blockRelease=${blockRelease}`, { method: 'DELETE' }),
    onMutate: async ({ id }) => {
      activeQueueRemovals++
      pendingQueueRemovals.add(id)
      await Promise.all([
        queryClient.cancelQueries({ queryKey: ['queue'] }),
        queryClient.cancelQueries({ queryKey: ['queue-summary'] }),
      ])
      const queueSnapshots = queryClient.getQueriesData<QueueHistoryDto>({
        queryKey: ['queue'],
        predicate: isQueueList,
      })
      let removedItem: QueueItemDto | undefined
      const removedFrom: Array<{ key: readonly unknown[]; index: number; item: QueueItemDto }> = []
      for (const [key, data] of queueSnapshots) {
        if (!data || !Array.isArray(data.items)) continue
        const index = data.items.findIndex((q) => q.id === id)
        if (index === -1) continue
        const item = data.items[index]
        removedItem ??= item
        removedFrom.push({ key, index, item })
        queryClient.setQueryData<QueueHistoryDto>(key, {
          ...data,
          items: [...data.items.slice(0, index), ...data.items.slice(index + 1)],
          total: Math.max(0, data.total - 1),
        })
      }
      let summaryField: 'active' | 'awaitingImport' | 'failed' | 'waiting' | null = null
      if (removedItem) {
        if (removedItem.status === 'AwaitingImport') summaryField = 'awaitingImport'
        else if (removedItem.status === 'Failed') summaryField = 'failed'
        else if (removedItem.status === 'Waiting') summaryField = 'waiting'
        else if (removedItem.status !== 'Completed' && removedItem.status !== 'Cancelled') summaryField = 'active'
      }
      if (summaryField) {
        queryClient.setQueryData<QueueSummaryDto>(['queue-summary'], (curr) => {
          if (!curr) return curr
          if (summaryField === 'waiting') {
            return curr.waiting != null ? { ...curr, waiting: Math.max(0, curr.waiting - 1) } : curr
          }
          return { ...curr, [summaryField]: Math.max(0, curr[summaryField] - 1) }
        })
      }
      return { removedFrom, summaryField }
    },
    onError: (_err, { id }, context) => {
      pendingQueueRemovals.delete(id)
      if (!context) return
      // Targeted rollback: restore only this item without clobbering concurrent SignalR updates to other rows.
      for (const { key, index, item } of context.removedFrom) {
        queryClient.setQueryData<QueueHistoryDto>(key, (curr) => {
          if (!curr || !Array.isArray(curr.items)) return curr
          if (curr.items.some((q) => q.id === item.id)) return curr
          const next = [...curr.items]
          next.splice(Math.min(index, next.length), 0, item)
          return { ...curr, items: next, total: curr.total + 1 }
        })
      }
      const field = context.summaryField
      if (field) {
        queryClient.setQueryData<QueueSummaryDto>(['queue-summary'], (curr) => {
          if (!curr) return curr
          if (field === 'waiting') {
            return curr.waiting != null ? { ...curr, waiting: curr.waiting + 1 } : curr
          }
          return { ...curr, [field]: curr[field] + 1 }
        })
      }
    },
    onSettled: (_data, _err, { id }) => {
      pendingQueueRemovals.delete(id)
      activeQueueRemovals = Math.max(0, activeQueueRemovals - 1)
      if (activeQueueRemovals > 0) return
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-failed'] })
    },
  })
}

/**
 * Undo for removing one chapter row: the server puts it back with its source, origin, priority and
 * place. Only for a few minutes after the remove, and only once.
 */
export function useRestoreQueueItem() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/queue/${id}/restore`, { method: 'POST' }),
    // The Undo shows its own failure.
    meta: { silent: true },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-failed'] })
    },
  })
}

/** Failed rows bucketed by failure key and source, for picking what a bulk retry or remove acts on. */
export function useFailedQueueGroups(enabled = true) {
  return useQuery({
    queryKey: ['queue-failed'],
    queryFn: () => api<QueueFailureGroupDto[]>('/queue/failed'),
    enabled,
    refetchInterval: 10_000,
  })
}

export function useRetryFailedQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (filter: QueueFailedAction) =>
      api<{ affected: number }>('/queue/retry-failed', { method: 'POST', body: JSON.stringify(filter) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-failed'] })
    },
  })
}

export function useRemoveFailedQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (filter: QueueFailedAction) =>
      api<{ affected: number }>('/queue/remove-failed', { method: 'POST', body: JSON.stringify(filter) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-failed'] })
    },
  })
}

export const QUEUE_PAUSE_KEY = ['queue-pause']

/**
 * Pushed by `queuePauseChanged` (see `signalr.ts`) to everyone who may pause, so they only poll
 * while the socket is down; a reconnect refetches it.
 */
export function useQueuePause() {
  const pushed = useAuth().can('ManageDownloadQueue')
  const connected = useHubConnected()
  return useQuery({
    queryKey: QUEUE_PAUSE_KEY,
    queryFn: ({ signal }) => api<QueuePauseDto>('/queue/pause', { signal }),
    refetchInterval: !pushed ? 30_000 : connected ? false : 60_000,
  })
}

export function usePauseQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: QueuePauseRequest) =>
      api<QueuePauseDto>('/queue/pause', { method: 'PUT', body: JSON.stringify(request) }),
    onSuccess: (pause) => queryClient.setQueryData(['queue-pause'], pause),
  })
}

/** Lifts the pause on one source, or the global one when no source is given. */
export function useResumeQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (source?: string) =>
      api<QueuePauseDto>(`/queue/pause${source ? `?source=${encodeURIComponent(source)}` : ''}`, { method: 'DELETE' }),
    onSuccess: (pause) => queryClient.setQueryData(['queue-pause'], pause),
  })
}

/** Holds one series' queued rows; `resumeAt` unset holds them until resumed. */
export function usePauseSeriesQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, resumeAt }: { seriesId: number; resumeAt?: string }) =>
      api<QueuePauseDto>('/queue/pause/series', { method: 'PUT', body: JSON.stringify({ seriesId, resumeAt }) }),
    onSuccess: (pause) => {
      queryClient.setQueryData(['queue-pause'], pause)
      void queryClient.invalidateQueries({ queryKey: ['queue-eta'] })
    },
  })
}

export function useResumeSeriesQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) => api<QueuePauseDto>(`/queue/pause/series/${seriesId}`, { method: 'DELETE' }),
    onSuccess: (pause) => {
      queryClient.setQueryData(['queue-pause'], pause)
      void queryClient.invalidateQueries({ queryKey: ['queue-eta'] })
    },
  })
}

/**
 * The queue's rough time left, per series and overall. Polled rather than pushed: it moves with every
 * page downloaded, and nobody needs it to the second.
 */
export function useQueueEta(enabled = true) {
  return useQuery({
    queryKey: ['queue-eta'],
    queryFn: ({ signal }) => api<QueueEtaDto>('/queue/eta', { signal }),
    enabled,
    refetchInterval: 30_000,
    meta: { silent: true },
  })
}

export function useClearQueue() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<{ cleared: number }>('/queue', { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-history'] })
    },
  })
}

/** Sets the active queue's dispatch order, applied optimistically against every cached queue page. */
export function useReorderQueue() {
  const queryClient = useQueryClient()
  // Queue list pages are keyed ['queue', page, pageSize]; this predicate keeps the reorder off
  // the per-series ['queue', 'series', id] lists. The import plan, ['import-plan', id], sits outside
  // the ['queue'] prefix and has no `items`.
  const isQueuePage = (q: { queryKey: readonly unknown[] }) => typeof q.queryKey[1] === 'number'
  return useMutation({
    // `movedId` is the row the person moved; it takes the claim class of its new neighbour.
    mutationFn: ({ orderedIds, movedId }: { orderedIds: number[]; movedId?: number }) =>
      api<void>('/queue/reorder', { method: 'PUT', body: JSON.stringify({ orderedIds, movedId }) }),
    onMutate: async ({ orderedIds }) => {
      await queryClient.cancelQueries({ queryKey: ['queue'] })
      const previous = queryClient.getQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: isQueuePage })
      const rank = new Map(orderedIds.map((id, index) => [id, index]))
      queryClient.setQueriesData<QueueHistoryDto>({ queryKey: ['queue'], predicate: isQueuePage }, (data) => {
        if (!data || !Array.isArray(data.items)) return data
        const items = [...data.items].sort(
          (a, b) => (rank.get(a.id) ?? 0) - (rank.get(b.id) ?? 0),
        )
        return { ...data, items }
      })
      return { previous }
    },
    onError: (_err, _orderedIds, context) => {
      context?.previous.forEach(([key, data]) => queryClient.setQueryData(key, data))
    },
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['queue'] }),
  })
}

export const sourceMappingsKey = (seriesId: number) => ['sourcemappings', seriesId]

/** `enabled` is false for a user without ManageSources, whom the endpoint answers with a 403. */
export function useSourceMappings(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: sourceMappingsKey(seriesId),
    queryFn: () => api<SourceMappingDto[]>(`/sourcemapping?seriesId=${seriesId}`),
    enabled,
  })
}

export const sourceNearMissesKey = (seriesId: number) => ['sourcenearmisses', seriesId]

/** Suggestions auto-matching left for sources it could not match: "Is this it?" candidates. */
export function useSourceNearMisses(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: sourceNearMissesKey(seriesId),
    queryFn: () => api<SourceNearMissDto[]>(`/sourcemapping/nearmisses?seriesId=${seriesId}`),
    enabled,
  })
}

export function useDismissNearMiss(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/sourcemapping/nearmisses/${id}/dismiss`, { method: 'POST' }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['sourcenearmisses', seriesId] }),
  })
}

export interface MonitorModeResult {
  mode: string
}

/** Sets what happens to chapters released later. Existing chapters' wanted flags are untouched. */
export function useSetMonitorMode() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, mode }: { seriesId: number; mode: string }) =>
      api<MonitorModeResult>(`/series/${seriesId}/monitormode`, {
        method: 'POST',
        body: JSON.stringify({ mode }),
      }),
    ...optimisticSeries<{ seriesId: number; mode: string }, SeriesDto>(queryClient, ({ mode }) => ({
      monitorNewItems: mode,
      monitored: mode !== 'None',
    })),
    onSuccess: () => {
      // No ['chapters'] invalidation: a mode change governs chapters released later and leaves
      // every existing row alone, so there is nothing there to refetch.
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export interface SetUpgradeProfileResult {
  upgradeProfileId: number | null
}

/** Pins (or clears, with null) which upgrade profile a series resolves to instead of the instance default. */
export function useSetReadFileCleanup() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, mode }: { seriesId: number; mode: string }) =>
      api<{ readFileCleanup: string }>(`/series/${seriesId}/readcleanup`, {
        method: 'POST',
        body: JSON.stringify({ mode }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
    },
  })
}

/** Pins how this series' files are converted: follow the rules, never, or a fixed quality. */
export function useSetSeriesPageConversion() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, mode }: { seriesId: number; mode: string }) =>
      api<{ pageConversion: string }>(`/series/${seriesId}/pageconversion`, {
        method: 'POST',
        body: JSON.stringify({ mode }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['page-conversion'], exact: true })
    },
  })
}

export interface ReadFileCleanupSettings {
  enabled: boolean
  days: number
  keepLast: boolean
}

export function useReadFileCleanupSettings() {
  return useQuery({
    queryKey: ['settings', 'readcleanup'],
    queryFn: () => api<ReadFileCleanupSettings>('/settings/readcleanup'),
  })
}

export function useSaveReadFileCleanupSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: ReadFileCleanupSettings) =>
      api<ReadFileCleanupSettings>('/settings/readcleanup', { method: 'PUT', body: JSON.stringify(body) }),
    ...optimisticMerge(queryClient, ['settings', 'readcleanup'], (body: ReadFileCleanupSettings) => body),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'readcleanup'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
    },
  })
}

export function useSetUpgradeProfile() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, upgradeProfileId }: { seriesId: number; upgradeProfileId: number | null }) =>
      api<SetUpgradeProfileResult>(`/series/${seriesId}/upgradeprofile`, {
        method: 'POST',
        body: JSON.stringify({ upgradeProfileId }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['upgrades'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
      void queryClient.invalidateQueries({ queryKey: ['source-order'] })
    },
  })
}

export interface SetIncognitoResult {
  incognito: string
}

/** "Off" | "ScrobbleOnly" | "Full", see SeriesDto.incognito. */
export function useSetIncognito() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, mode }: { seriesId: number; mode: string }) =>
      api<SetIncognitoResult>(`/series/${seriesId}/incognito`, {
        method: 'POST',
        body: JSON.stringify({ mode }),
      }),
    onSuccess: (_data, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      invalidateActivityVisibility(queryClient)
    },
  })
}

/** Queries whose answer depends on which series are fully incognito. */
export function invalidateActivityVisibility(queryClient: QueryClient) {
  for (const key of ['stats', 'progress', 'reading-behaviour', 'taste-insights', 'taste-profile', 'recommendations']) {
    void queryClient.invalidateQueries({ queryKey: [key] })
  }
}

export interface SetSeriesNotificationsResult {
  notificationMode: string
}

/** "Default" | "All" | "Reading" | "Muted", see SeriesDto.notificationMode. */
export function useSetSeriesNotificationMode() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, mode }: { seriesId: number; mode: string }) =>
      api<SetSeriesNotificationsResult>(`/series/${seriesId}/notifications`, {
        method: 'POST',
        body: JSON.stringify({ mode }),
      }),
    ...optimisticSeries<{ seriesId: number; mode: string }, SeriesDto>(queryClient, ({ mode }) => ({
      notificationMode: mode,
    })),
    onSuccess: (_data, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** Sets how many chapters of a series are prepared ahead for you: null follows Settings, 0 never. */
export function useSetSeriesPrepareAhead() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, chapters }: { seriesId: number; chapters: number | null }) =>
      api<{ prepareChapters: number | null }>(`/series/${seriesId}/prepare-ahead`, {
        method: 'POST',
        body: JSON.stringify({ chapters }),
      }),
    ...optimistic<{ seriesId: number; chapters: number | null }>(queryClient, ({ seriesId, chapters }) => [
      {
        key: ['series', seriesId],
        update: (old: SeriesDto) =>
          old.prepareAhead ? { ...old, prepareAhead: { ...old.prepareAhead, chapters } } : old,
      },
    ]),
  })
}

export interface SetReadingStatusResult {
  readingStatus: string
}

/**
 * Sets the user's own reading status on a series; trackers are updated in the background. A manual choice clears the "set automatically"
 * flag. On hold and Dropped also leave Home's continue-reading rail, which is dropped from the cache
 * here so the card goes at once.
 */
const readingStatusVersions = new Map<number, number>()

/** Monotonic counter per series incremented whenever a reading-status change starts. */
export function readingStatusVersion(seriesId: number): number {
  return readingStatusVersions.get(seriesId) ?? 0
}

export function useSetReadingStatus() {
  const queryClient = useQueryClient()
  const series = optimisticSeries<{ seriesId: number; status: ReadingStatus }, SeriesDto>(queryClient, ({ status }) => ({
    readingStatus: status,
    readingStatusAuto: false,
  }))
  return useMutation({
    mutationFn: ({ seriesId, status }: { seriesId: number; status: ReadingStatus }) =>
      api<SetReadingStatusResult>(`/series/${seriesId}/reading-status`, {
        method: 'PUT',
        body: JSON.stringify({ status }),
      }),
    meta: { silent: true },
    onMutate: async (vars) => {
      readingStatusVersions.set(vars.seriesId, (readingStatusVersions.get(vars.seriesId) ?? 0) + 1)
      let removedHomeReading: { key: readonly unknown[]; item: HomeReadingItem; index: number }[] | null = null
      if (vars.status === 'OnHold' || vars.status === 'Dropped') {
        await queryClient.cancelQueries({ queryKey: ['home', 'reading'] })
        removedHomeReading = []
        for (const [key, data] of queryClient.getQueriesData<HomeReadingResponse>({ queryKey: ['home', 'reading'] })) {
          if (!data) continue
          const index = data.continueReading.findIndex((i) => i.seriesId === vars.seriesId)
          if (index < 0) continue
          removedHomeReading.push({ key, item: data.continueReading[index], index })
          queryClient.setQueryData<HomeReadingResponse>(key, {
            continueReading: data.continueReading.filter((i) => i.seriesId !== vars.seriesId),
          })
        }
      }
      const seriesCtx = await series.onMutate(vars)
      return { seriesCtx, removedHomeReading }
    },
    onError: (err, vars, ctx) => {
      if (ctx?.removedHomeReading) {
        for (const { key, item, index } of ctx.removedHomeReading) {
          queryClient.setQueryData<HomeReadingResponse>(key, (cur) => {
            if (!cur || cur.continueReading.some((i) => i.seriesId === item.seriesId)) return cur
            const next = [...cur.continueReading]
            next.splice(Math.min(index, next.length), 0, item)
            return { continueReading: next }
          })
        }
      }
      series.onError(err, vars, ctx?.seriesCtx)
    },
    onSettled: (data, err, vars) => {
      series.onSettled(data, err, vars)
      void queryClient.invalidateQueries({ queryKey: ['home', 'reading'] })
    },
    onSuccess: (_data, { seriesId }) => {
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['reader-ending', seriesId] })
    },
  })
}

/** Applies one reading status across many series in one request (Library bulk bar). */
export function useBulkSetReadingStatus() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesIds, status }: { seriesIds: number[]; status: ReadingStatus }) =>
      api<{ updated: number }>('/series/reading-status/bulk', {
        method: 'POST',
        body: JSON.stringify({ seriesIds, status }),
      }),
    onSuccess: (_data, { seriesIds }) => {
      for (const id of seriesIds) {
        readingStatusVersions.set(id, (readingStatusVersions.get(id) ?? 0) + 1)
      }
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['home', 'reading'] })
    },
    meta: { silent: true },
  })
}

/** Pins every given series to a quality profile, or clears the pin with null. */
export function useBulkSetUpgradeProfile() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesIds, upgradeProfileId }: { seriesIds: number[]; upgradeProfileId: number | null }) =>
      api<{ updated: number }>('/series/upgradeprofile/bulk', {
        method: 'POST',
        body: JSON.stringify({ seriesIds, upgradeProfileId }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['upgrades'] })
      void queryClient.invalidateQueries({ queryKey: ['source-order'] })
    },
    meta: { silent: true },
  })
}

/**
 * Applies one notification mode across many series in one request (Library bulk bar). A real
 * endpoint rather than a loop over the per-series one: the selection can run to hundreds.
 */
export function useBulkSetSeriesNotificationMode() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesIds, mode }: { seriesIds: number[]; mode: string }) =>
      api<{ updated: number }>('/series/notifications/bulk', {
        method: 'POST',
        body: JSON.stringify({ seriesIds, mode }),
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['series'] }),
    meta: { silent: true },
  })
}

export interface SetRatingResult {
  rating: number | null
  provisionalRating?: number | null
  provisionalAtChapter?: number | null
  /** Trackers to ask once whether "so far" scores should go to them too. "So far" writes only. */
  soFarSyncAsk?: { service: string; label: string }[]
}

/**
 * Sets the user's 1–10 rating (null clears it). Returns immediately; the score push to connected
 * trackers runs in the background on the server (outcome lands in the scrobble log).
 * `silent` is for a caller that words the failure itself.
 */
export function useSetRating({ silent = false }: { silent?: boolean } = {}) {
  const queryClient = useQueryClient()
  return useMutation({
    meta: { silent },
    mutationFn: ({ seriesId, rating }: { seriesId: number; rating: number | null }) =>
      api<SetRatingResult>(`/series/${seriesId}/rating`, {
        method: 'PUT',
        body: JSON.stringify({ rating }),
      }),
    ...optimisticSeries<{ seriesId: number; rating: number | null }, SeriesDto>(queryClient, ({ rating }) => ({
      rating,
      ...(rating !== null ? { provisionalRating: null } : {}),
    })),
    onSuccess: () => {
      // Every recommendation surface, not just the Recommended tab: a rating of 4 or under now
      // moves the avoided set, which changes Home's rail and the taste surfaces too.
      for (const key of affectedKeys) void queryClient.invalidateQueries({ queryKey: [key] })
    },
  })
}

function useRatingMutation<V extends { seriesId: number }>(
  mutationFn: (vars: V) => Promise<SetRatingResult>,
  after?: (data: SetRatingResult, vars: V) => void,
  toPatch?: (vars: V) => Partial<SeriesDto>,
) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn,
    ...(toPatch ? optimisticSeries<V, SeriesDto>(queryClient, toPatch) : {}),
    onSuccess: (data, vars) => {
      const { seriesId } = vars
      after?.(data, vars)
      if (!toPatch) {
        void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
        void queryClient.invalidateQueries({ queryKey: ['series'] })
      }
      void queryClient.invalidateQueries({ queryKey: ['rating-checkpoint', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['rating-history', seriesId] })
      for (const key of affectedKeys) void queryClient.invalidateQueries({ queryKey: [key] })
    },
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

/** The reader's score on a series over time, oldest first. */
export function useRatingHistory(seriesId: number) {
  return useQuery({
    queryKey: ['rating-history', seriesId],
    queryFn: () => api<RatingHistoryEntry[]>(`/series/${seriesId}/rating-history`),
  })
}

export interface RatingCheckpointState {
  checkpoint: RatingCheckpoint | null
  provisionalRating: number | null
}

/**
 * The "how is it so far?" prompt waiting on a series. The completing progress write arms it and may
 * still be in flight when the reader's end screen opens, so an empty answer is asked again a few times.
 * Keyed by chapter as well, so every chapter's end screen gets its own retries rather than sharing the
 * first one's.
 */
export function useRatingCheckpoint(seriesId: number | undefined, chapterId: number, enabled: boolean) {
  return useQuery({
    queryKey: ['rating-checkpoint', seriesId, chapterId],
    queryFn: () => api<RatingCheckpointState>(`/series/${seriesId}/rating-checkpoint`),
    enabled: enabled && seriesId != null,
    staleTime: 0,
    refetchInterval: (query) =>
      query.state.data?.checkpoint == null && query.state.dataUpdateCount < 4 ? 1500 : false,
  })
}

export function useDismissRatingCheckpoint() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) => api<void>(`/series/${seriesId}/rating-checkpoint/dismiss`, { method: 'POST' }),
    onSuccess: (_, seriesId) => {
      queryClient.setQueriesData<RatingCheckpointState>({ queryKey: ['rating-checkpoint', seriesId] }, (old) =>
        old ? { ...old, checkpoint: null } : old,
      )
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
    },
  })
}

export interface RatingPromptsSettings {
  enabled: boolean
  /** Also ask at the end of each volume. Off unless chosen. */
  volumes: boolean
}

export function useRatingPromptsSettings() {
  return useQuery({
    queryKey: ['settings', 'rating-prompts'],
    queryFn: () => api<RatingPromptsSettings>('/settings/rating-prompts'),
  })
}

export function useSaveRatingPromptsSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (settings: RatingPromptsSettings) =>
      api<RatingPromptsSettings>('/settings/rating-prompts', { method: 'PUT', body: JSON.stringify(settings) }),
    ...optimisticMerge(queryClient, ['settings', 'rating-prompts'], (settings: RatingPromptsSettings) => settings, { seededBySave: true }),
    onSuccess: (saved) => queryClient.setQueryData(['settings', 'rating-prompts'], saved),
  })
}

export interface ReadingStatusSettings {
  /** Days without reading before a series is put on hold; null when the rule is off. */
  autoHoldDays: number | null
  /** Days without reading before a series is dropped; null when the rule is off. */
  autoDropDays: number | null
}

export function useReadingStatusSettings() {
  return useQuery({
    queryKey: ['settings', 'reading-status'],
    queryFn: () => api<ReadingStatusSettings>('/settings/reading-status'),
  })
}

export function useSaveReadingStatusSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (settings: ReadingStatusSettings) =>
      api<ReadingStatusSettings>('/settings/reading-status', { method: 'PUT', body: JSON.stringify(settings) }),
    ...optimisticMerge(queryClient, ['settings', 'reading-status'], (settings: ReadingStatusSettings) => settings, { seededBySave: true }),
    onSuccess: (saved) => queryClient.setQueryData(['settings', 'reading-status'], saved),
  })
}

/** A "so far" score: never pushed to a tracker, and ignored by the server while a final rating exists. */
export function useSetProvisionalRating() {
  return useRatingMutation(
    ({ seriesId, rating }: { seriesId: number; rating: number | null }) =>
      api<SetRatingResult>(`/series/${seriesId}/rating/provisional`, {
        method: 'PUT',
        body: JSON.stringify({ rating }),
      }),
    (data, { seriesId }) => {
      if (data.soFarSyncAsk?.length) askSoFarSync({ trackers: data.soFarSyncAsk, seriesId })
    },
    ({ rating }) => ({ provisionalRating: rating }),
  )
}

/** The answer to the one-time question, stored for each tracker it named. */
export function useSetSoFarSync() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (body: { services: string[]; enabled: boolean; seriesId?: number }) =>
      api<{ services: string[]; enabled: boolean }>('/scrobble/sofar', { method: 'PUT', body: JSON.stringify(body) }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['scrobble', 'status'] }),
  })
}

/** Makes the "so far" score the rating, which pushes it to trackers like any other rating. */
export function useFinalizeRating() {
  return useRatingMutation(({ seriesId }: { seriesId: number }) =>
    api<SetRatingResult>(`/series/${seriesId}/rating/finalize`, { method: 'POST' }),
  )
}

/**
 * The one way a star control rates a series. Part-read with no final rating sets a "so far" score;
 * anything else sets the rating. Clearing clears whichever score is showing.
 */
export function useRateSeries() {
  const final = useSetRating()
  const provisional = useSetProvisionalRating()
  // What each endpoint last saved per series, so Undo after two quick picks goes back one step
  // rather than to the score the page loaded with.
  const saved = useRef(new Map<string, number | null>())
  return {
    isPending: final.isPending || provisional.isPending,
    rate: (
      series: Pick<SeriesDto, 'id' | 'rating' | 'provisionalRating' | 'finished' | 'readChapterCount'>,
      rating: number | null,
      /**
       * `undo` puts back the score this replaced, through the same endpoint. It is null when that
       * score cannot come back: a final rating clears the "so far" one, and a finished series
       * refuses a new "so far" score.
       */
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
        mutation.mutate(
          { seriesId: series.id, rating: value },
          {
            onSuccess: () => {
              saved.current.set(key, value)
              after?.()
            },
          },
        )
      send(rating, () => onSuccess?.(soFar, replacesSoFar ? null : () => send(before)))
    },
  }
}

export const TAGS_KEY = ['tags']

export function useTags(enabled = true) {
  return useQuery({
    queryKey: TAGS_KEY,
    queryFn: () => api<TagDto[]>('/tags'),
    staleTime: 60 * 1000,
    enabled,
  })
}

/** Creating an existing label is a no-op server-side: it hands back the tag that's already there. */
/** `silent` for a caller that shows the failure itself. */
export function useCreateTag({ silent = false }: { silent?: boolean } = {}) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ label, color }: { label: string; color?: string }) =>
      api<TagDto>('/tags', { method: 'POST', body: JSON.stringify({ label, color }) }),
    meta: { silent },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['tags'] })
    },
  })
}

export function useUpdateTag() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, label, color }: { id: number; label?: string; color?: string }) =>
      api<TagDto>(`/tags/${id}`, { method: 'PUT', body: JSON.stringify({ label, color }) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['tags'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useDeleteTag() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/tags/${id}`, { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['tags'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

/** Replaces a series' tags with exactly the ids given. */
export function useSetSeriesTags() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesId, tagIds }: { seriesId: number; tagIds: number[] }) =>
      api<{ tagIds: number[] }>(`/series/${seriesId}/tags`, {
        method: 'PUT',
        body: JSON.stringify({ tagIds }),
      }),
    // The series tag editor shows the failure under its input.
    meta: { silent: true },
    onSuccess: (data, { seriesId }) => {
      // The editor builds the next change from these ids: waiting for the refetch let a quick
      // second edit start from the old set and undo the first.
      queryClient.setQueryData<SeriesDto>(seriesDetailKey(seriesId), (series) => series && { ...series, tagIds: data.tagIds })
      void queryClient.invalidateQueries({ queryKey: ['series', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['tags'] })
    },
  })
}

/** Adds and/or removes tags across many series in one request (Library bulk bar). */
export function useBulkTag() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ seriesIds, add, remove }: { seriesIds: number[]; add: number[]; remove: number[] }) =>
      api<{ updated: number }>('/tags/bulk', {
        method: 'POST',
        body: JSON.stringify({ seriesIds, add, remove }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['tags'] })
    },
    meta: { silent: true },
  })
}

export const SAVED_FILTERS_KEY = ['library-filters']

export function useSavedFilters(enabled = true) {
  return useQuery({
    queryKey: SAVED_FILTERS_KEY,
    queryFn: () => api<SavedFilterDto[]>('/library/filters'),
    staleTime: 60 * 1000,
    enabled,
  })
}

export function useSaveFilter() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, name, spec }: { id?: number; name: string; spec: LibraryFilterSpec }) =>
      api<SavedFilterDto>(id ? `/library/filters/${id}` : '/library/filters', {
        method: id ? 'PUT' : 'POST',
        body: JSON.stringify({ name, spec }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['library-filters'] })
    },
    meta: { silent: true },
  })
}

export function useSetDefaultSavedFilter() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, isDefault }: { id: number; isDefault: boolean }) =>
      api<SavedFilterDto>(`/library/filters/${id}/default`, {
        method: 'PUT',
        body: JSON.stringify({ isDefault }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['library-filters'] })
    },
  })
}

export function useReorderSavedFilters() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (ids: number[]) =>
      api<SavedFilterDto[]>('/library/filters/order', { method: 'PUT', body: JSON.stringify({ ids }) }),
    onMutate: async (ids) => {
      await queryClient.cancelQueries({ queryKey: ['library-filters'] })
      queryClient.setQueryData<SavedFilterDto[]>(['library-filters'], (current) =>
        current ? ids.map((id) => current.find((f) => f.id === id)).filter((f) => f != null) : current,
      )
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['library-filters'] })
    },
  })
}

/** Undo for a delete: the preset comes back under its old id, so a Home rail built from it works again. */
export function useRestoreSavedFilter() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (filter: SavedFilterDto) =>
      api<SavedFilterDto>('/library/filters/restore', { method: 'POST', body: JSON.stringify(filter) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['library-filters'] })
      void queryClient.invalidateQueries({ queryKey: ['custom-rail-items'] })
    },
  })
}

export function useDeleteSavedFilter() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/library/filters/${id}`, { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['library-filters'] })
    },
  })
}

export function useSearchMissing() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesId: number) =>
      api<{ queued: number }>(`/series/${seriesId}/searchmissing`, { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export interface HealthIssue {
  type: string
  severity: string
  message: string
}

export const HEALTH_KEY = ['health']

export function useHealth(enabled = true) {
  return useQuery({
    queryKey: HEALTH_KEY,
    queryFn: () => api<HealthIssue[]>('/system/health'),
    staleTime: STATUS_STALE_MS,
    refetchInterval: 180_000,
    enabled,
  })
}

export const UPDATE_STATUS_KEY = ['system', 'update']

/** Cached, instant: reflects the last CheckForUpdatesJob run (or a manual check-now). */
export function useUpdateStatus(enabled = true) {
  return useQuery({
    queryKey: UPDATE_STATUS_KEY,
    queryFn: () => api<UpdateStatusDto>('/system/update'),
    enabled,
  })
}

/**
 * The OPDS catalogue. `feedUrl` is root-relative (`/api/v1/opds/<token>`) because the server has
 * no reliable idea of the host it is reached through; the UI prefixes `window.location.origin`
 * for the copy button.
 */
export interface OpdsSettings {
  enabled: boolean
  trackProgress: boolean
  hasToken: boolean
  /** First few characters, for identifying the token. Not usable as a credential. */
  tokenPrefix: string | null
  /**
   * Set **only** on the response that generated the token. The server stores nothing but its digest,
   * so a plain GET always returns null here and the URL cannot be shown a second time.
   */
  feedUrl: string | null
  /** The Komga-compatible API under `/komga`, opened by the same token. Only answers while `enabled` is on too. */
  komga: boolean
}

export function useOpdsSettings() {
  return useQuery({
    queryKey: ['settings', 'opds'],
    queryFn: () => api<OpdsSettings>('/settings/opds'),
  })
}

export function useSaveOpdsSettings() {
  const queryClient = useQueryClient()
  const merge = optimisticMerge(
    queryClient,
    ['settings', 'opds'],
    ({ enabled, trackProgress, komga }: { enabled: boolean; trackProgress: boolean; komga?: boolean }) => ({
      enabled,
      trackProgress,
      ...(komga !== undefined && { komga }),
    }),
    { seededBySave: true },
  )
  return useMutation({
    // `password` is only needed when the save mints the token (first enable); the server decides.
    mutationFn: (settings: { enabled: boolean; trackProgress: boolean; komga?: boolean; password?: string }) =>
      api<OpdsSettings>('/settings/opds', { method: 'PUT', body: JSON.stringify(settings) }),
    ...merge,
    onError: (error, vars, snapshot) => {
      merge.onError(error, vars, snapshot)
      refreshMintProofOn(queryClient, error)
    },
    onSuccess: (data) => {
      // The PUT mints the token on first enable, so seed the cache from the response rather
      // than refetching, otherwise the URL box stays empty until the round-trip lands.
      queryClient.setQueryData(['settings', 'opds'], data)
    },
  })
}

export function useRotateOpdsToken() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (password?: string) =>
      api<OpdsSettings>('/settings/opds/token', {
        method: 'POST',
        body: JSON.stringify({ password: password || undefined }),
      }),
    onSuccess: (data) => {
      queryClient.setQueryData(['settings', 'opds'], data)
    },
    onError: (error) => refreshMintProofOn(queryClient, error),
  })
}

export function useUpdateSettings() {
  return useQuery({
    queryKey: ['settings', 'updates'],
    queryFn: () => api<UpdateSettingsDto>('/settings/updates'),
  })
}

export function useSaveUpdateSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (checkForUpdates: boolean) =>
      api<UpdateSettingsDto>('/settings/updates', {
        method: 'PUT',
        body: JSON.stringify({ checkForUpdates }),
      }),
    ...optimisticMerge(queryClient, ['settings', 'updates'], (checkForUpdates: boolean) => ({ checkForUpdates })),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'updates'] })
    },
  })
}

export function useHostInfo(enabled = true) {
  return useQuery({
    queryKey: ['system', 'host'],
    queryFn: () => api<HostInfoDto>('/system/host'),
    enabled,
  })
}

export function useSetNetworkAccess() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (allowNetwork: boolean) =>
      api<HostInfoDto>('/system/host/network', { method: 'PUT', body: JSON.stringify({ allowNetwork }) }),
    onSuccess: (data) => queryClient.setQueryData(['system', 'host'], data),
  })
}

/** Stops Maki so whatever supervises it starts it again. The page loses its connection meanwhile. */
export function useRestartMaki() {
  return useMutation({
    mutationFn: () => api<void>('/system/restart', { method: 'POST' }),
  })
}

/** Desktop build: restarts into the update the tray app has downloaded. */
export function useApplyUpdate() {
  return useMutation({
    mutationFn: () => api<void>('/system/update/apply', { method: 'POST' }),
  })
}

export function useCheckForUpdatesNow() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<UpdateStatusDto>('/settings/updates/check', { method: 'POST' }),
    onSuccess: (data) => {
      queryClient.setQueryData(['system', 'update'], data)
    },
  })
}

/**
 * One source's state inside a running match, as `SourceMatchState` spells it server-side. `Failed`
 * means the search itself errored, so the source may still carry the series.
 */
export type SourceMatchState = 'Searching' | 'Matched' | 'NoMatch' | 'Failed'

/** Source name to its state, for the match currently running on one series. */
export type SourceMatchProgress = Record<string, SourceMatchState>

export interface SourceInfo {
  name: string
  displayName: string
  baseUrl: string
  /** Set for a source that is not built in. A Suwayomi source's `baseUrl` is the Suwayomi server, not the site. */
  provider?: 'suwayomi' | 'custom' | null
  /** Set for a Suwayomi source. */
  suwayomi?: SuwayomiSourceState | null
  /** Set for a custom source an admin defined. */
  custom?: CustomSourceState | null
  needsFlareSolverr: boolean
  /** Needs an account entered in Settings; starts switched off. */
  needsLogin?: boolean
  /**
   * Whether this source honours a mapping's `languageFilter`, so the mappings card offers a
   * language picker. Not the same as "has more than one language": MANGA Plus publishes nine and
   * answers false, because each is a separate series id rather than a filter over one list.
   */
  supportsLanguageFilter: boolean
  /** Lists several scanlation groups' uploads of a chapter, so the preferred and blocked groups apply to it. */
  scanlationGroups?: boolean
  /** Language codes this source publishes content in (`ISource.SupportedLanguages`). */
  supportedLanguages: string[]
  /** Global switch. False = can't be linked, and none of its existing mappings run. */
  enabled: boolean
  /** Optional until every server sends them; render nothing for a missing value. */
  kind?: SourceKind
  content?: SourceContent[]
  rating?: SourceRating
  /** Whether a fresh install turns this source on. What "Reset to defaults" restores. */
  defaultEnabled?: boolean
  /** Position in a fresh install's priority order. What "Reset to defaults" restores. */
  defaultRank?: number
  /** How this source's copies measure in general; null when nothing has measured it. */
  quality?: SourceQualitySummary | null
}

export interface CustomSourceState {
  /** The definition's id, the part of `name` after `custom-`. */
  id: string
  /** False for a site with neither search nor a catalogue page: series are linked by URL only. */
  hasSearch: boolean
  /** The stored definition can't be used by this build; `problem` says why. */
  invalid: boolean
  problem: string | null
  /** The health job's last check failed, or the definition is invalid. Older servers leave it out. */
  failing?: boolean
  /** The repository it was installed from, or null for a hand-made one. */
  origin?: {
    /** Admins only: a private repository's URL can carry a token. */
    repository: string | null
    repositoryName: string | null
    version: number
    /** A newer version waits, and the source isn't detached. */
    updateAvailable: boolean
    latestVersion: number | null
  } | null
  /** Edited here after it was installed, so the repository's updates no longer apply. */
  detached?: boolean
  /** An update replaced an earlier version that can be put back. */
  canRevert?: boolean
}

export interface SuwayomiSourceState {
  /** The Mihon source id, the part of `name` after `suwayomi-`. */
  sourceId: string
  /** The site without its language ("MangaDex"), shared by every language variant of one extension. */
  siteName: string
  /** The extension's own language code; `all`, `multi` or `other` for one that mixes languages. */
  lang: string
  mixedLanguage: boolean
  /** What every chapter is filed under. Null until someone picks one for a mixed-language source. */
  chapterLanguage: string | null
  /** A mixed-language source with no chapter language yet. It stays off until one is set. */
  needsSetup: boolean
  /** Suwayomi no longer listed it at the last refresh; kept because series are linked to it. */
  missing: boolean
}

export interface SourceQualitySummary {
  rating: 'high' | 'good' | 'fair' | 'low'
  /** JPG-equivalent median bits per pixel. */
  bitsPerPixel: number
  /** `library` when this instance's own measurements decide it, `baseline` for Maki's shipped sample. */
  basis: 'library' | 'baseline'
  samples: number
  series: number
}

export type SourceKind = 'official' | 'scanlator' | 'aggregator'
export type SourceContent = 'manga' | 'manhwa' | 'manhua' | 'webtoon' | 'doujinshi'
export type SourceRating = 'general' | 'mature' | 'adult'

export const SOURCES_KEY = ['sources']

export function useSources(enabled = true) {
  return useQuery({
    queryKey: SOURCES_KEY,
    queryFn: () => api<SourceInfo[]>('/search/sources'),
    staleTime: Infinity,
    enabled,
  })
}

/**
 * Where each source has got to in a source match that is still running. Pushed over the hub by
 * `sourceMatchProgress` and written straight into the cache in `signalr.ts`, there is no endpoint
 * behind it, so the query never fetches and an empty map simply means nothing has been pushed yet
 * (a match that finished, or a hub connection that came up mid-match).
 */
/**
 * Sources whose search failed in the last match of one series, from `sourceMatchFinished`. Like the
 * progress map there is no endpoint behind it: it lives in this tab until the next match starts.
 */
export function useSourceMatchFailures(seriesId: number) {
  return useQuery<string[]>({
    queryKey: ['sourcematch-failed', seriesId],
    queryFn: () => [],
    enabled: false,
    initialData: [],
    staleTime: Infinity,
  })
}

export function useSourceMatchProgress(seriesId: number) {
  return useQuery<SourceMatchProgress>({
    queryKey: ['sourcematch-progress', seriesId],
    queryFn: () => ({}),
    enabled: false,
    initialData: {},
    staleTime: Infinity,
  })
}

export interface SourceSearchResult {
  sourceSeriesId: string
  title: string
  url: string
  coverUrl: string | null
  description: string | null
}

export function useSourceSearch(sourceName: string, query: string) {
  return useQuery({
    queryKey: ['source-search', sourceName, query],
    queryFn: ({ signal }) =>
      api<SourceSearchResult[]>(
        `/search/source?sourceName=${encodeURIComponent(sourceName)}&query=${encodeURIComponent(query)}`,
        { signal },
      ),
    enabled: sourceName.length > 0 && query.trim().length > 1,
    staleTime: 5 * 60 * 1000,
  })
}

export interface ResolvedSourceUrl {
  sourceName: string
  displayName: string
  sourceSeriesId: string
  title: string
  url: string
  coverUrl: string | null
}

/** Resolves a pasted series-page URL to a source + series id. Pass '' to disable. */
export function useResolveSourceUrl(url: string) {
  return useQuery({
    queryKey: ['resolve-source', url],
    queryFn: () => api<ResolvedSourceUrl>(`/search/resolvesource?url=${encodeURIComponent(url)}`),
    enabled: url.length > 0,
    retry: false,
    staleTime: 5 * 60 * 1000,
  })
}

export function useCreateMapping() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (mapping: {
      seriesId: number
      sourceName: string
      sourceSeriesId: string
      url: string
      priority?: number
    }) => api<SourceMappingDto>('/sourcemapping', { method: 'POST', body: JSON.stringify(mapping) }),
    // The server lists the new source's chapters before it answers.
    onSuccess: (_d, v) => {
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['sourcenearmisses', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series', v.seriesId] })
    },
  })
}

/**
 * Re-runs auto source matching for one or more series. Returns immediately with how many were
 * queued; the work itself happens in the background worker and lands via `sourceMatchFinished`.
 * Existing mappings are never touched, only sources with none are searched.
 */
export function useAutoMatchSources() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesIds: number[]) =>
      api<{ queued: number }>('/sourcemapping/automatch', {
        method: 'POST',
        body: JSON.stringify({ seriesIds }),
      }),
    // Prefix match: picks up ['series', id], whose pending flag drives the spinner and the poll.
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ['series'] }),
  })
}

export function useUpdateMapping() {
  const queryClient = useQueryClient()
  const mutationKey = ['sourcemapping', 'update']
  // Each edit sends the whole mapping, so the cache takes it at once and the saves run in order:
  // a second edit before the first answered would otherwise send the old value back.
  return useMutation({
    mutationKey,
    scope: { id: 'sourcemapping-update' },
    mutationFn: (mapping: SourceMappingDto) =>
      api<SourceMappingDto>(`/sourcemapping/${mapping.id}`, {
        method: 'PUT',
        body: JSON.stringify(mapping),
      }),
    onMutate: async (mapping) => {
      const key = sourceMappingsKey(mapping.seriesId)
      await queryClient.cancelQueries({ queryKey: key })
      queryClient.setQueryData<SourceMappingDto[]>(key, (list) =>
        list?.map((m) => (m.id === mapping.id ? { ...m, ...mapping } : m)),
      )
    },
    onSettled: (_d, _e, v) => {
      // Refetching while a later save is still queued would put the server's older copy back.
      if (queryClient.isMutating({ mutationKey }) !== 1) return
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series', v.seriesId] })
    },
  })
}

/**
 * Rewrites a series' whole source order in one call, most preferred first. Dragging columns changes
 * every rank at once, so doing it through `useUpdateMapping` would fire one request per source.
 */
export function useReorderMappings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: { seriesId: number; orderedMappingIds: number[] }) =>
      api<SourceMappingDto[]>('/sourcemapping/priority', {
        method: 'PUT',
        body: JSON.stringify(value),
      }),
    onSuccess: (_d, v) => {
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', v.seriesId] })
    },
  })
}

/**
 * Kicks off a source comparison. The response is the initial snapshot, seeded into the query cache
 * so the modal has panels to draw before the first poll comes back.
 */
export function useStartSourceCompare() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: { seriesId: number; chapterNumber?: number }) =>
      api<CompareSnapshot>('/sourcemapping/compare', {
        method: 'POST',
        body: JSON.stringify(value),
      }),
    onSuccess: (snapshot, v) => {
      queryClient.setQueryData(['source-compare', v.seriesId], snapshot)
    },
  })
}

/**
 * Polls a running comparison. Sources fetch in parallel and land independently, so this keeps
 * ticking until the backend reports every panel settled.
 */
export function useSourceCompare(seriesId: number, enabled: boolean) {
  return useQuery({
    queryKey: ['source-compare', seriesId],
    queryFn: () => api<CompareSnapshot>(`/sourcemapping/compare?seriesId=${seriesId}`),
    enabled,
    retry: false,
    refetchInterval: (query) => (query.state.data?.running ? 1500 : false),
  })
}

/**
 * Re-downloads this series' chapters that came from any source other than `sourceName`. Chapters
 * the preferred source doesn't list come back in `unavailable` rather than being re-fetched from
 * the source they already came from, and files imported from disk are never touched.
 */
export function useRedownloadFromSource() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: { seriesId: number; sourceName: string }) =>
      api<{ queued: number; unavailable: number }>('/chapter/redownload', {
        method: 'POST',
        body: JSON.stringify(value),
      }),
    onSuccess: (_d, v) => {
      void queryClient.invalidateQueries({ queryKey: ['chapters', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
    },
  })
}

export function useDeleteMapping() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id }: { id: number; seriesId: number }) =>
      api<void>(`/sourcemapping/${id}`, { method: 'DELETE' }),
    onSuccess: (_d, v) => {
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', v.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series', v.seriesId] })
    },
  })
}

export interface SourceMappingRemovalResult {
  removedChapters: number
  retainedChapters: number
  detachedFiles: number
  deletedFiles: number
  failedFileDeletions: number
  failedFileDeletionPaths: string[]
}

/** Removes one mapping and reconciles the series from stored chapter snapshots. */
export function useRemoveMapping() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, deleteFiles }: { id: number; seriesId: number; deleteFiles: boolean }) =>
      api<SourceMappingRemovalResult>(`/sourcemapping/${id}/remove`, {
        method: 'POST',
        body: JSON.stringify({ deleteFiles }),
      }),
    onSuccess: (_data, value) => {
      void queryClient.invalidateQueries({ queryKey: ['sourcemappings', value.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['source-order', value.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', value.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', value.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['reader-progress', value.seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-history'] })
    },
  })
}

export type IndexerBackend = 'prowlarr' | 'jackett'

export interface IndexerSettings {
  backend: IndexerBackend
  url: string | null
  apiKey: string | null
}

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

export function useDownloadClientKinds() {
  return useQuery({
    queryKey: ['downloadclient-kinds'],
    queryFn: () => api<DownloadClientKindInfo[]>('/settings/downloadclient/kinds'),
    staleTime: Infinity,
  })
}

export type ConnectionName = 'indexer' | 'downloadclient' | 'kavita' | 'flaresolverr' | 'madokami'

/** `kavita`, `flaresolverr`, `madokami`, `downloadclient`, `suwayomi`, `sourceproxy`, or `indexer:{backend}`. */
export type ConnectionTestKey = Exclude<ConnectionName, 'indexer'> | 'suwayomi' | 'sourceproxy' | `indexer:${IndexerBackend}`

/** The last Test of a connection, present only while the saved settings are the ones it tested. */
export interface ConnectionTestStatus {
  key: ConnectionTestKey
  ok: boolean
  message: string | null
  testedAt: string
}

export const CONNECTION_TESTS_KEY = ['settings', 'connection-tests'] as const

export function useConnectionTests() {
  return useQuery({
    queryKey: CONNECTION_TESTS_KEY,
    queryFn: () => api<ConnectionTestStatus[]>('/settings/connection-tests'),
  })
}

export function useConnectionTest(key: ConnectionTestKey | undefined) {
  const { data, isSuccess } = useConnectionTests()
  return { status: data?.find((s) => s.key === key) ?? null, loaded: isSuccess }
}

export const invalidateConnectionTests = (queryClient: QueryClient) =>
  void queryClient.invalidateQueries({ queryKey: CONNECTION_TESTS_KEY })

export function useConnectionSettings<T>(name: ConnectionName) {
  return useQuery({
    queryKey: ['settings', name],
    queryFn: () => api<T>(`/settings/${name}`),
  })
}

export function useSaveConnectionSettings<T>(name: ConnectionName) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: T) =>
      api<T>(`/settings/${name}`, { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', name] })
      invalidateConnectionTests(queryClient)
      // The scrobble card's library picker lists Kavita's libraries through this connection.
      if (name === 'kavita') {
        void queryClient.invalidateQueries({ queryKey: ['kavita-libraries'] })
        void queryClient.invalidateQueries({ queryKey: ['reader-used'] })
      }
      // A source that needs a login is on by default once one is saved.
      if (name === 'madokami') {
        void queryClient.invalidateQueries({ queryKey: SOURCES_KEY })
        void queryClient.invalidateQueries({ queryKey: SOURCE_PRIORITY_KEY })
      }
    },
  })
}

export function useTestConnectionSettings<T>(name: ConnectionName) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: T) =>
      api<{ success: boolean }>(`/settings/${name}/test`, {
        method: 'POST',
        body: JSON.stringify(value),
      }),
    onSettled: () => invalidateConnectionTests(queryClient),
  })
}

/** The one proxy chosen sources go through, and which sources those are. */
export interface SourceProxySettings {
  url: string | null
  sources: string[]
}

export interface SourceProxyTestResult {
  success: boolean
  /** What the site answered through the proxy. */
  status: number | null
  /** True when the proxy also connects to private addresses; null when it could not be asked. */
  allowsPrivate: boolean | null
  /** FlareSolverr's own try through the proxy; null when the source does not need it. */
  flareSolverr: boolean | null
}

const SOURCE_PROXY_KEY = ['settings', 'source-proxy'] as const

export function useSourceProxy(enabled = true) {
  return useQuery({
    queryKey: SOURCE_PROXY_KEY,
    queryFn: () => api<SourceProxySettings>('/settings/source-proxy'),
    enabled,
  })
}

export function useSaveSourceProxy() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: SourceProxySettings) =>
      api<SourceProxySettings>('/settings/source-proxy', { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: (saved) => {
      queryClient.setQueryData(SOURCE_PROXY_KEY, saved)
      invalidateConnectionTests(queryClient)
    },
  })
}

export function useTestSourceProxy() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: { url: string | null; source: string }) =>
      api<SourceProxyTestResult>('/settings/source-proxy/test', { method: 'POST', body: JSON.stringify(value) }),
    onSettled: () => invalidateConnectionTests(queryClient),
  })
}

export interface IndexerOptions {
  indexerIds: string | null
  categories: string | null
}

export interface IndexerEntry {
  id: string
  name: string
  enabled: boolean
  protocol: string | null
  categories: { id: number; name: string }[]
}

/** The saved connection for one backend, or for the active backend when none is named. */
export function useIndexerSettings(backend?: IndexerBackend) {
  return useQuery({
    queryKey: backend ? ['settings', 'indexer', backend] : ['settings', 'indexer'],
    queryFn: () => api<IndexerSettings>(backend ? `/settings/indexer?backend=${backend}` : '/settings/indexer'),
  })
}

/** Saving makes `backend` the active one, so every list keyed on the active backend reloads. */
export function useSaveIndexerSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: IndexerSettings) =>
      api<IndexerSettings>('/settings/indexer', { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'indexer'] })
      void queryClient.invalidateQueries({ queryKey: ['settings', 'indexer-options'] })
      void queryClient.invalidateQueries({ queryKey: ['indexer-indexers'] })
      invalidateConnectionTests(queryClient)
    },
  })
}

export function useTestIndexerSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: Partial<IndexerSettings>) =>
      api<{ success: boolean }>('/settings/indexer/test', { method: 'POST', body: JSON.stringify(value) }),
    onSettled: () => invalidateConnectionTests(queryClient),
  })
}

/** The indexer and category filter of one backend; the query key and the request name the same backend. */
export function useIndexerOptions(backend: IndexerBackend | undefined) {
  return useQuery({
    queryKey: ['settings', 'indexer-options', backend],
    queryFn: () => api<IndexerOptions>(`/settings/indexer/options?backend=${backend}`),
    enabled: backend !== undefined,
  })
}

export function useSaveIndexerOptions() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: IndexerOptions & { backend: IndexerBackend }) =>
      api<IndexerOptions>('/settings/indexer/options', { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'indexer-options'] })
    },
  })
}

export interface KavitaLibrary {
  id: number
  name: string | null
}

/** Kavita's libraries, for the scrobble library filter. Admin-only on the server. */
export function useKavitaLibraries(enabled: boolean) {
  return useQuery({
    queryKey: ['kavita-libraries'],
    queryFn: () => api<KavitaLibrary[]>('/settings/kavita/libraries'),
    enabled,
    retry: false,
    staleTime: 5 * 60 * 1000,
  })
}

export function useIndexerList(backend: IndexerBackend | undefined, enabled: boolean) {
  return useQuery({
    queryKey: ['indexer-indexers', backend],
    queryFn: () => api<IndexerEntry[]>(`/settings/indexer/indexers?backend=${backend}`),
    enabled: enabled && backend !== undefined,
    retry: false,
    staleTime: 5 * 60 * 1000,
  })
}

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

export interface ReleaseRowDto extends ReleaseDto {
  /** Null when the series has no upgrade profile. */
  parsed: ReleaseParsedDto | null
}

export interface ReleaseSearchResult {
  query: string
  /** Every query the search sent, in order. */
  tried?: string[]
  releases: ReleaseRowDto[]
  /** Fewest seeders Maki takes a release with on its own; a manual grab ignores it. */
  minSeeders?: number
}

export function useReleaseSearch(seriesId: number, enabled: boolean, query?: string) {
  return useQuery({
    queryKey: ['releases', seriesId, query ?? ''],
    queryFn: () =>
      api<ReleaseSearchResult>(
        `/release?seriesId=${seriesId}${query ? `&query=${encodeURIComponent(query)}` : ''}`,
      ),
    enabled,
    staleTime: 5 * 60 * 1000,
    retry: false,
    meta: { silent: true },
  })
}

export function useGrabRelease() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: { seriesId: number; release: Pick<ReleaseDto, 'guid'> }) =>
      api<{ queueItemId: number }>('/release/grab', {
        method: 'POST',
        body: JSON.stringify({ seriesId: payload.seriesId, release: { guid: payload.release.guid } }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['queue'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-summary'] })
    },
    onError: (error, { seriesId }) => {
      // The server forgot the search (restart or expiry), so the cached rows can no longer be grabbed.
      if (error instanceof ApiError && error.code === 'error.release.searchExpired') {
        void queryClient.invalidateQueries({ queryKey: ['releases', seriesId] })
      }
    },
  })
}

export interface MetadataSettings {
  dumpPresent: boolean
  dumpSizeBytes: number | null
  dumpRefreshedAt: string | null
  /** No dump installed and the last download failed. The error text is admin-only (dump-progress). */
  dumpDownloadFailed: boolean
}

export const METADATA_SETTINGS_KEY = ['settings', 'metadata']

export function useMetadataSettings() {
  return useQuery({
    queryKey: METADATA_SETTINGS_KEY,
    queryFn: () => api<MetadataSettings>('/settings/metadata'),
    // The shell reads a failure here as "Discover is unavailable", so a failed load heals when the
    // user comes back to the tab (and when the live connection returns) instead of sticking.
    refetchOnWindowFocus: (query) => query.state.status === 'error',
    // The SPA is gated until the dump is installed, and only admins get the hub's install push, so
    // everyone else polls their way through the gate.
    refetchInterval: (query) => (query.state.data?.dumpPresent === false ? 5000 : false),
  })
}

/** Live progress of the MangaBaka dump refresh. Mirrors `MangaBakaDumpProgress` on the server. */
export interface DumpProgress {
  running: boolean
  /** 'idle' | 'checking' | 'downloading' | 'indexing' | 'installing' */
  phase: string
  /** Compressed bytes received, the same unit `totalBytes` is in. */
  downloadedBytes: number
  /** Null when the server withheld Content-Length, which leaves bytes but no percentage. */
  totalBytes: number | null
  /** Share of the index build done, 0 to 1; null outside the 'indexing' phase. */
  indexProgress: number | null
  bytesPerSecond: number | null
  estimatedSecondsRemaining: number | null
  startedAt: string | null
  finishedAt: string | null
  lastInstalled: boolean
  lastError: string | null
}

export const DUMP_PROGRESS_KEY = ['settings', 'metadata', 'dump-progress']

/**
 * Admin-only. Fetched once so a page opened mid-download starts from the real state; after that the
 * hub's `dumpProgress` push keeps it current (see MetadataDumpProgress). The slow poll while running
 * is the fallback for a hub connection that dropped during the transfer.
 */
export function useDumpProgress(enabled = true) {
  return useQuery({
    queryKey: DUMP_PROGRESS_KEY,
    queryFn: () => api<DumpProgress>('/settings/metadata/dump-progress'),
    enabled,
    staleTime: STATUS_STALE_MS,
    refetchInterval: (query) => (query.state.data?.running ? 5000 : false),
  })
}

export interface MonitoringSettings {
  unmonitorSpecials: boolean
  /** "All" | "MainOnly" | "Smart": what a series added without an explicit mode starts with. */
  defaultMode: string
  skipChapterZero: boolean
}

export function useMonitoringSettings() {
  return useQuery({
    queryKey: ['settings', 'monitoring'],
    queryFn: () => api<MonitoringSettings>('/settings/monitoring'),
  })
}

export function useSaveMonitoringSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    // Partial on purpose: the server leaves a field it isn't sent as it is.
    mutationFn: (patch: Partial<MonitoringSettings>) =>
      api<MonitoringSettings>('/settings/monitoring', {
        method: 'PUT',
        body: JSON.stringify(patch),
      }),
    ...optimisticMerge(queryClient, ['settings', 'monitoring'], (patch: Partial<MonitoringSettings>) => patch),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'monitoring'] })
    },
  })
}

export type ContentRating = 'safe' | 'suggestive' | 'erotica' | 'pornographic'

/** Least to most explicit, mirroring the server's `ContentRating.All` order. */
export const CONTENT_RATINGS: ContentRating[] = ['safe', 'suggestive', 'erotica', 'pornographic']

/** Ratings at or below `max`, what a content-rating filter should offer as options. */
export function allowedContentRatings(max: ContentRating | string | undefined | null): ContentRating[] {
  const index = CONTENT_RATINGS.indexOf(max as ContentRating)
  return CONTENT_RATINGS.slice(0, index < 0 ? 1 : index + 1)
}

/**
 * Descriptors, not strings: this table is built once when the module loads, so a rendered string
 * here would be stuck in whichever language was active at that moment. Render with `useLabel()`.
 */
export const CONTENT_RATING_LABELS: Record<string, MessageDescriptor> = {
  safe: msg`Safe`,
  suggestive: msg`Suggestive`,
  erotica: msg`Erotica`,
  pornographic: msg`Pornographic`,
}

export interface DiscoverSettings {
  maxContentRating: ContentRating
}

export function useDiscoverSettings() {
  return useQuery({
    queryKey: ['settings', 'discover'],
    queryFn: () => api<DiscoverSettings>('/settings/discover'),
  })
}

export function useSaveDiscoverSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (maxContentRating: ContentRating) =>
      api<DiscoverSettings>('/settings/discover', {
        method: 'PUT',
        body: JSON.stringify({ maxContentRating }),
      }),
    ...optimisticMerge(queryClient, ['settings', 'discover'], (maxContentRating: ContentRating) => ({
      maxContentRating,
    })),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'discover'] })
    },
  })
}

export type FolderNamingMode = 'rename' | 'keep-new-standard' | 'keep-original'

export interface LibrarySettings {
  writeComicInfo: boolean
  folderNamingMode: FolderNamingMode
  /**
   * Content rating ("safe" | "suggestive" | "erotica" | "pornographic") → the incognito mode a
   * newly added series of that rating starts at. Always complete on read. Leave it out of a write
   * to keep the stored rules as they are.
   */
  incognitoByRating?: Record<string, IncognitoMode>
  /** Also copy the downloaded poster into the series' library folder as "cover.jpg", for other
   * tools (Komga, Kavita) that read a cover placed directly in the folder. Default off. Leave it
   * out of a write to keep the stored value. */
  writeCoverToFolder?: boolean
  /**
   * Naming format for a series' folder, e.g. "{Series TitleYear}". Always filled in on read.
   * Leave it out of a write to keep the stored format, same contract as incognitoByRating, and
   * the reason the setup wizard's partial saves don't blank it.
   */
  seriesFolderFormat?: string
  /** Naming format for a downloaded chapter's file, extension excluded. */
  chapterFormat?: string
  /** Display title format for Komga, OPDS, and ComicInfo.xml. Blank means Automatic. */
  chapterTitleFormat?: string
  /**
   * Whether files adopted from disk (torrent grabs, manual queue imports) are renamed to the
   * chapter format, or keep the name they arrived with. Always filled in on read; leave it out of
   * a write to keep the stored value.
   */
  renameImportedFiles?: boolean
  /** Read-only: the mode an add with monitoring left at its default starts with. Ignored on a write. */
  newSeriesMonitorMode?: string
}

export function useLibrarySettings() {
  return useQuery({
    queryKey: ['settings', 'library'],
    queryFn: () => api<LibrarySettings>('/settings/library'),
  })
}

/**
 * Optimistic for the same reason as useSaveUiSettings: several optional fields are left out of a
 * write to keep their stored value, so the cache is merged rather than replaced, and consecutive
 * patches see each other's changes without waiting for a round trip.
 */
export function useSaveLibrarySettings() {
  const queryClient = useQueryClient()
  const key = ['settings', 'library']
  return useMutation({
    mutationFn: (settings: LibrarySettings) =>
      api<LibrarySettings>('/settings/library', {
        method: 'PUT',
        body: JSON.stringify(settings),
      }),
    onMutate: async (settings) => {
      await queryClient.cancelQueries({ queryKey: key })
      const previous = queryClient.getQueryData<LibrarySettings>(key)
      queryClient.setQueryData<LibrarySettings>(key, (old) => (old ? { ...old, ...settings } : settings))
      return { previous }
    },
    onError: (_err, _settings, context) => {
      if (context) queryClient.setQueryData(key, context.previous)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: key })
    },
  })
}

/** What the watermark scan has in hand: a series it is learning the stamp of, or searching file `file` of `files`. */
export interface WatermarkWorking {
  series: string
  phase: 'learning' | 'searching'
  file: number
  files: number
  /** Waiting for readers or the upscaler to go quiet. */
  holding: boolean
}

/**
 * Aggregator watermark removal, off unless an admin turns it on, what the scan found so far, and how far
 * it has got (`searched` of `total` chapter files).
 */
export interface WatermarkSettings {
  enabled: boolean
  series: number
  files: number
  searched: number
  total: number
  working: WatermarkWorking | null
  /** Nothing can be picked now: files left are in a series tried again later. */
  idle: boolean
}

export function useWatermarkSettings() {
  return useQuery({
    queryKey: ['settings', 'watermarks'],
    queryFn: () => api<WatermarkSettings>('/settings/watermarks'),
    refetchInterval: (query) => {
      const data = query.state.data
      if (!data?.enabled) return false
      return data.working || (!data.idle && data.searched < data.total) ? 5_000 : 30_000
    },
  })
}

export function useSaveWatermarkSettings() {
  const queryClient = useQueryClient()
  const key = ['settings', 'watermarks']
  return useMutation({
    mutationFn: (settings: { enabled: boolean }) =>
      api<{ enabled: boolean }>('/settings/watermarks', { method: 'PUT', body: JSON.stringify(settings) }),
    onMutate: async (settings) => {
      await queryClient.cancelQueries({ queryKey: key })
      const previous = queryClient.getQueryData<WatermarkSettings>(key)
      if (previous) queryClient.setQueryData<WatermarkSettings>(key, { ...previous, enabled: settings.enabled })
      return { previous }
    },
    onError: (_err, _settings, context) => {
      if (context) queryClient.setQueryData(key, context.previous)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: key })
      void queryClient.invalidateQueries({ queryKey: ['health-workspace', '/running'] })
    },
  })
}

/** The background credit page scan, off unless an admin turns it on. */
export interface CreditScanSettings {
  enabled: boolean
}

export function useCreditScanSettings() {
  return useQuery({
    queryKey: ['settings', 'creditscan'],
    queryFn: () => api<CreditScanSettings>('/settings/creditscan'),
  })
}

export function useSaveCreditScanSettings() {
  const queryClient = useQueryClient()
  const key = ['settings', 'creditscan']
  return useMutation({
    mutationFn: (settings: CreditScanSettings) =>
      api<CreditScanSettings>('/settings/creditscan', { method: 'PUT', body: JSON.stringify(settings) }),
    onMutate: async (settings) => {
      await queryClient.cancelQueries({ queryKey: key })
      const previous = queryClient.getQueryData<CreditScanSettings>(key)
      queryClient.setQueryData<CreditScanSettings>(key, settings)
      return { previous }
    },
    onError: (_err, _settings, context) => {
      if (context) queryClient.setQueryData(key, context.previous)
    },
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: key })
      // The Health page's Running now row comes and goes with it.
      void queryClient.invalidateQueries({ queryKey: ['health-workspace', '/running'] })
    },
  })
}

/** One language whose volume and chapter words the parsers can read besides English. */
export interface NameParsingLanguage {
  code: string
  /** The words as written in release names ("Tome", "T"), not translated. */
  volumeWords: string[]
  chapterWords: string[]
}

export interface NameParsingSettings {
  /** Switched-on languages, in picker order. */
  languages: string[]
  available: NameParsingLanguage[]
}

export function useNameParsingSettings() {
  return useQuery({
    queryKey: ['settings', 'nameparsing'],
    queryFn: () => api<NameParsingSettings>('/settings/nameparsing'),
  })
}

export function useSaveNameParsingSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (languages: string[]) =>
      api<NameParsingSettings>('/settings/nameparsing', {
        method: 'PUT',
        body: JSON.stringify({ languages }),
      }),
    ...optimisticMerge(queryClient, ['settings', 'nameparsing'], (languages: string[]) => ({ languages }), { seededBySave: true }),
    onSuccess: (saved) => queryClient.setQueryData(['settings', 'nameparsing'], saved),
  })
}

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

/** The token catalogue for the picker. Static per release, so it's cached for the session. */
export function useNamingTokens() {
  return useQuery({
    queryKey: ['settings', 'naming', 'tokens'],
    queryFn: () => api<NamingToken[]>('/settings/naming/tokens'),
    staleTime: Infinity,
  })
}

/**
 * Renders naming formats against the server's sample. Server-side on purpose: the example an admin
 * approves and the names that land on disk or in catalogues come out of one implementation.
 */
export function useNamingPreview(
  seriesFolderFormat: string,
  chapterFormat: string,
  chapterTitleFormat?: string,
) {
  return useQuery({
    queryKey: ['settings', 'naming', 'preview', seriesFolderFormat, chapterFormat, chapterTitleFormat ?? ''],
    queryFn: () =>
      api<NamingPreview>('/settings/naming/preview', {
        method: 'POST',
        body: JSON.stringify({
          seriesFolderFormat,
          chapterFormat,
          ...(chapterTitleFormat !== undefined ? { chapterTitleFormat } : {}),
        }),
      }),
    enabled: seriesFolderFormat.length > 0 && chapterFormat.length > 0,
    placeholderData: (previous) => previous,
  })
}

export interface UpdateComicInfoResult {
  updated: number
  total: number
  skippedHardlinks: number
}

export function useUpdateComicInfo() {
  return useMutation({
    mutationFn: ({ seriesId, replaceTitles = false }: { seriesId: number; replaceTitles?: boolean }) =>
      api<UpdateComicInfoResult>(`/series/${seriesId}/updatecomicinfo`, {
        method: 'POST',
        body: JSON.stringify({ replaceTitles }),
      }),
  })
}

export interface SeriesRenameFile {
  chapterFileId: number
  from: string
  to: string
}

export interface SeriesRenamePlan {
  seriesId: number
  title: string
  folderFrom: string
  folderTo: string
  files: SeriesRenameFile[]
  conflicts: string[]
  folderChanged: boolean
  hasChanges: boolean
  /** Sent back with the confirm so the server can refuse a plan that changed since this preview. */
  fingerprint: string
}

export interface SeriesRenameResult {
  plan: SeriesRenamePlan | null
  applied: boolean
  error: string | null
  warnings: string[]
}

/** What renaming this series to the current formats would move. Read-only. */
export function useSeriesRenamePreview(seriesId: number, enabled: boolean) {
  return useQuery({
    queryKey: ['series', seriesId, 'rename-preview'],
    queryFn: () => api<SeriesRenamePlan>(`/series/${seriesId}/rename/preview`),
    enabled,
  })
}

export function useRenameSeries(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (fingerprint: string) =>
      api<SeriesRenameResult>(`/series/${seriesId}/rename`, {
        method: 'POST',
        body: JSON.stringify({ fingerprint }),
      }),
    // The rename dialog says why it refused (a folder another series owns, the root offline) in place.
    meta: { silent: true },
    // File names and paths changed on disk, so the Files tab and the chapter list are stale too.
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series-files', seriesId] })
    },
  })
}

/** Applies the current naming formats to every series in one go, e.g. after editing them here. */
export function useRenameManySeries() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (seriesIds: number[]) =>
      api<SeriesRenameResult[]>('/series/rename', {
        method: 'POST',
        body: JSON.stringify({ seriesIds }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['chapters'] })
      void queryClient.invalidateQueries({ queryKey: ['series-files'] })
    },
  })
}

export interface SetupStatus {
  completed: boolean
}

export const SETUP_STATUS_KEY = ['settings', 'setup']

export function useSetupStatus() {
  return useQuery({
    queryKey: SETUP_STATUS_KEY,
    queryFn: () => api<SetupStatus>('/settings/setup'),
    staleTime: Infinity,
  })
}

export function useCompleteSetup() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (completed: boolean) =>
      api<SetupStatus>('/settings/setup', {
        method: 'PUT',
        body: JSON.stringify({ completed }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'setup'] })
    },
  })
}

export interface DownloadSettings {
  concurrentChapters: number
  retryEnabled: boolean
  retryMaxAttempts: number
  smartDownloadChaptersLeft : number
  smartDownloadChapters : number
  /** Wall-clock cap on one chapter download before the worker gives up on it. 0 means no cap. */
  itemTimeoutMinutes: number
  /** Hardlink completed torrents into the library where possible instead of copying them. */
  useHardlinks: boolean
  /** More new chapters than this in one refresh are held back instead of queued. 0 means never hold. */
  bulkHoldThreshold: number
  /** Which source a series without its own setting downloads from first. */
  sourceOrder: SourceOrderMode
  /** Measure every linked source of a newly matched series before anything downloads. */
  scoutOnMatch: boolean
  /** Check each series on a tier picked from how recently it had a new chapter, instead of every 30 minutes. */
  adaptiveRefresh: boolean
  /** When Maki removes an imported torrent from the download client. */
  removeCompleted: TorrentRemovalMode
  /** Delete the downloaded files with the torrent, where the library is known to hold its own copy. */
  removeData: boolean
  /** Look for a volume release before a new series downloads anything from its sources. */
  volumeFirst: boolean
  /** Search a few library series per source every half hour for sources they are not linked to yet. */
  sourceDiscovery: boolean
}

export type TorrentRemovalMode = 'never' | 'afterimport' | 'afterseeding'

/** `manual` follows each mapping's priority; `quality` ranks sources by the series' upgrade profile. */
export type SourceOrderMode = 'manual' | 'quality'

export function useDownloadSettings() {
  return useQuery({
    queryKey: ['settings', 'download'],
    queryFn: () => api<DownloadSettings>('/settings/download'),
  })
}

/** `silentCodes`: error codes the calling form shows under their field, so they don't toast as well. */
export function useSaveDownloadSettings(silentCodes?: string[]) {
  const queryClient = useQueryClient()
  return useSaveSettingsRecord<DownloadSettings>(
    ['settings', 'download'],
    '/settings/download',
    () => {
      void queryClient.invalidateQueries({ queryKey: ['source-order'] })
    },
    { meta: silentCodes && { silentCodes } },
  )
}

export interface SourcePrioritySettings {
  order: string[]
  /** Globally switched-off sources. They stay in `order` so an off/on cycle keeps their rank. */
  disabled: string[]
}

export const SOURCE_PRIORITY_KEY = ['settings', 'sources', 'priority']

/** Admin-only endpoint, so callers outside Settings have to gate this on the caller being one. */
export function useSourcePriority(enabled = true) {
  return useQuery({
    queryKey: SOURCE_PRIORITY_KEY,
    queryFn: () => api<SourcePrioritySettings>('/settings/sources/priority'),
    enabled,
    // Changes only through its own save, which writes the cache.
    staleTime: 5 * 60 * 1000,
  })
}

export function useSaveSourcePriority() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: SourcePrioritySettings) =>
      api<SourcePrioritySettings>('/settings/sources/priority', {
        method: 'PUT',
        body: JSON.stringify(value),
      }),
    onSuccess: (saved) => {
      // Written straight in so a reopen right after saving seeds from the new order, not the old
      // cache entry a refetch has yet to replace.
      queryClient.setQueryData(['settings', 'sources', 'priority'], saved)
      void queryClient.invalidateQueries({ queryKey: ['settings', 'sources', 'priority'] })
      // /search/sources carries the enabled flag and is cached with staleTime: Infinity,
      // so every screen showing source state would go stale without this.
      void queryClient.invalidateQueries({ queryKey: ['sources'] })
      // A Suwayomi source's language is offered for ranking only while that source is on.
      void queryClient.invalidateQueries({ queryKey: ['settings', 'sources', 'languages'] })
    },
  })
}

export interface SourceLanguageSettings {
  order: string[]
  /** Switched-off languages. They stay in `order` so an off/on cycle keeps their rank. */
  disabled: string[]
  /** Every language code any registered source publishes. */
  available: string[]
}

/** Admin-only endpoint, so callers outside Settings have to gate this on the caller being one. */
export function useSourceLanguages(enabled = true) {
  return useQuery({
    queryKey: ['settings', 'sources', 'languages'],
    queryFn: () => api<SourceLanguageSettings>('/settings/sources/languages'),
    enabled,
  })
}

export function useSaveSourceLanguages() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: SourceLanguageSettings) =>
      api<SourceLanguageSettings>('/settings/sources/languages', {
        method: 'PUT',
        body: JSON.stringify(value),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['settings', 'sources', 'languages'] })
      void queryClient.invalidateQueries({ queryKey: ['sources'] })
    },
  })
}

export function useRefreshMetadataDump() {
  return useMutation({
    mutationFn: () =>
      api<{ started: boolean; alreadyRunning: boolean }>('/settings/metadata/refresh', {
        method: 'POST',
      }),
  })
}

export const ROOT_FOLDERS_KEY = ['rootfolders']

/**
 * Root folders the caller may add a series into: every folder for an admin, the granted ones for
 * anyone else with AddSeries, nothing at all without it.
 *
 * `GET /rootfolder` needs AddSeries. Without the gate every reader landing on the library, Home,
 * Discover, a series page or the request form fires a request that 403s, and the global
 * query-error handler turns each one into a red toast on page load. Every call site already treats
 * the list as optional.
 */
export function useRootFolders() {
  const { can } = useAuth()
  return useQuery({
    queryKey: ROOT_FOLDERS_KEY,
    queryFn: () => api<RootFolder[]>('/rootfolder'),
    enabled: can('AddSeries'),
    // Mounted by some twenty components, often several per page. Edits invalidate it; only the
    // free space and the reachable flag move on their own, and a couple of minutes is fine for those.
    staleTime: 2 * 60 * 1000,
  })
}

/** Sets the free space below which downloads into a root folder wait: null for the default, 0 for never. */
export function useSetRootFolderMinFree() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, minFreeBytes }: { id: number; minFreeBytes: number | null }) =>
      api<RootFolder>(`/rootfolder/${id}/minfree`, { method: 'PUT', body: JSON.stringify({ minFreeBytes }) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['rootfolders'] })
      void queryClient.invalidateQueries({ queryKey: ['queue-pause'] })
    },
  })
}

export function useAddRootFolder() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (path: string) =>
      api<RootFolder>('/rootfolder', { method: 'POST', body: JSON.stringify({ path }) }),
    // Both forms that add a folder show the refusal under the path.
    meta: { silent: true },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['rootfolders'] })
    },
  })
}

/** One level of the server's filesystem for the folder picker. An empty `path` is the drive list (Windows). */
export interface FolderListing {
  path: string
  parent: string | null
  folders: { name: string; path: string }[]
}

/** The picker shows its own failure inline, so the toast stays out of it. */
export function useBrowseFolders(path: string | null) {
  return useQuery({
    queryKey: ['rootfolders', 'browse', path],
    queryFn: () =>
      api<FolderListing>(`/rootfolder/browse${path ? `?path=${encodeURIComponent(path)}` : ''}`),
    enabled: path !== null,
    placeholderData: keepPreviousData,
    staleTime: 0,
    meta: { silent: true },
  })
}

/** What pointing a root folder at `path` would find. `busy` and `warnings` are codes the client words. */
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

/** The edit modal shows a refusal inline. */
export function useCheckRootFolderPath() {
  return useMutation({
    mutationFn: ({ id, path }: { id: number; path: string }) =>
      api<RootFolderPathCheck>(`/rootfolder/${id}/path/check`, { method: 'POST', body: JSON.stringify({ path }) }),
    meta: { silent: true },
  })
}

export function useChangeRootFolderPath() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, path }: { id: number; path: string }) =>
      api<RootFolder>(`/rootfolder/${id}/path`, { method: 'PUT', body: JSON.stringify({ path }) }),
    meta: { silent: true },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['rootfolders'] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
    },
  })
}

export function useDeleteRootFolder() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/rootfolder/${id}`, { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['rootfolders'] })
    },
  })
}

// ---- Scrobbling ----

export interface ScrobbleConnection {
  service: string
  label: string
  configured: boolean
  connected: boolean
  username: string | null
  oAuth: boolean
  /** Per-tracker: push reading progress to this service. */
  syncReading: boolean
  /** Per-tracker: push ratings to this service. */
  syncRatings: boolean
  /** Per-tracker: push "so far" scores too, on top of `syncRatings`. Absent on older responses. */
  syncSoFar?: boolean
  /** Whether this tracker can hand over an anime list at all, which is what draws the switch. */
  animeList: boolean
  /** Per-tracker: let this service's watched anime steer recommendations. */
  animeSignals: boolean
  /** Whether this reader has saved sign-in details, for trackers each reader signs in to themselves; null for the rest. */
  savedDetails?: boolean | null
  /** When a tracker that is refusing calls will be tried again; null or past when it is not backing off. */
  backOffUntil?: string | null
}

export interface ScrobbleCandidate {
  id: string
  title: string
  url: string
}

export interface ScrobbleUnmatchedItem {
  kavitaSeriesId: number
  service: string
  title: string
  reason: string
  candidates: ScrobbleCandidate[]
  /** The library series this title matched, by normalized title or folder name; null when none did. */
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
  /** The library series this row is about; null for a Kavita title no library series matched. */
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

export interface SystemStatus {
  version: string
  isDevBuild?: boolean
  /** The version run before the latest upgrade; null on a fresh install. */
  upgradedFrom?: string | null
}

export const SYSTEM_STATUS_KEY = ['system-status']

const systemStatusQuery = {
  queryKey: SYSTEM_STATUS_KEY,
  queryFn: () => api<SystemStatus>('/system/status'),
  staleTime: Infinity,
}

export function useSystemStatus() {
  return useQuery(systemStatusQuery)
}

export function useAppVersion() {
  return useQuery({ ...systemStatusQuery, select: (s: SystemStatus) => s.version })
}

export function useScrobbleStatus(refetchInterval = 5000) {
  return useQuery({
    queryKey: ['scrobble', 'status'],
    queryFn: () => api<ScrobbleStatus>('/scrobble/status'),
    refetchInterval,
  })
}

export function useScrobbleSyncNow() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<{ message: string }>('/scrobble/sync', { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['scrobble'] })
      void queryClient.invalidateQueries({ queryKey: ['series-scrobble'] })
    },
  })
}

export function useScrobbleMatch() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: { kavitaSeriesId: number; service: string; remoteId: string }) =>
      api<{ message: string }>('/scrobble/match', {
        method: 'POST',
        body: JSON.stringify(request),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['scrobble'] })
      void queryClient.invalidateQueries({ queryKey: ['series-scrobble'] })
    },
  })
}

export function useScrobbleIgnore() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: { kavitaSeriesId: number; service: string }) =>
      api<{ message: string }>('/scrobble/ignore', {
        method: 'POST',
        body: JSON.stringify(request),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['scrobble'] })
      void queryClient.invalidateQueries({ queryKey: ['series-scrobble'] })
    },
  })
}

export function useScrobbleAuthStart() {
  return useMutation({
    // Pass the origin the user is actually browsing so the OAuth redirect URI lands
    // back on this SPA, not the API host, which can differ (dev: SPA :5173 / API :8990).
    mutationFn: (service: string) =>
      api<{ url: string }>(
        `/scrobble/auth/${service}/start?origin=${encodeURIComponent(window.location.origin)}`,
      ),
  })
}

export function useScrobbleDisconnect() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (service: string) =>
      api<{ message: string }>(`/scrobble/auth/${service}/disconnect`, { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['scrobble'] })
    },
  })
}

/** Sets the per-tracker "scrobble reading" / "sync ratings" toggles. */
export function useScrobblePreferences() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      service,
      reading,
      ratings,
      anime,
      soFar,
    }: {
      service: string
      reading: boolean
      ratings: boolean
      /** Omitted for trackers with no anime list, so the server leaves that setting alone. */
      anime?: boolean
      /** Omitted unless this switch changed: an unset value is also what "not asked yet" means. */
      soFar?: boolean
    }) =>
      api<{ service: string; reading: boolean; ratings: boolean; anime: boolean | null; soFar: boolean | null }>(
        `/scrobble/preferences/${service}`,
        { method: 'PUT', body: JSON.stringify({ reading, ratings, anime, soFar }) },
      ),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['scrobble', 'status'] }),
  })
}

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

/** Kicks off a background preview of the ratings held on a service. */
export function useStartRatingImport() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (service: string) =>
      api<{ started: boolean }>(`/scrobble/import-ratings/${service}/preview`, { method: 'POST' }),
    // The rating import dialog shows the failure with Retry.
    meta: { silent: true },
    onSuccess: (_data, service) => {
      void queryClient.invalidateQueries({ queryKey: ['rating-import', service] })
    },
  })
}

/** Polls the in-flight/last rating-import preview for a service. Only enabled while a modal is open. */
export function useRatingImport(service: string, enabled: boolean) {
  return useQuery({
    queryKey: ['rating-import', service],
    queryFn: () => api<RatingImportState>(`/scrobble/import-ratings/${service}`),
    enabled,
    refetchInterval: (query) => (query.state.data?.running ? 1500 : false),
  })
}

/** Applies the chosen previewed remote scores to local ratings. */
export function useApplyRatingImport() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ service, seriesIds }: { service: string; seriesIds: number[] }) =>
      api<{ applied: number }>(`/scrobble/import-ratings/${service}/apply`, {
        method: 'POST',
        body: JSON.stringify({ seriesIds }),
      }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['recommendations'] })
    },
  })
}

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
  /** The server never echoes the secrets back; these say whether one is stored. */
  kitsuPasswordSet: boolean
  mangaUpdatesPasswordSet: boolean
  mangaBakaTokenSet: boolean
  /** Always false for a non-admin, who gets none of the instance half. */
  aniListClientSecretSet: boolean
  malClientSecretSet: boolean
  intervalMinutes: number
  planToRead: boolean
  libraryIds: string | null
  /** The app registrations, interval and library filter are instance-wide; the server drops them for anyone else. */
  isAdmin: boolean
  /** Write-only: stored secrets to remove on this save. An empty or null secret keeps the stored one. */
  clearSecrets?: ScrobbleSecret[]
}

export type ScrobbleSecret = 'mangaBakaToken' | 'kitsuPassword' | 'mangaUpdatesPassword' | 'aniListClientSecret' | 'malClientSecret'

export function useScrobbleSettings() {
  return useQuery({
    queryKey: ['settings', 'scrobble'],
    queryFn: () => api<ScrobbleSettings>('/settings/scrobble'),
  })
}

export function useSaveScrobbleSettings() {
  const queryClient = useQueryClient()
  return useSaveSettingsRecord<ScrobbleSettings>(['settings', 'scrobble'], '/settings/scrobble', () => {
    void queryClient.invalidateQueries({ queryKey: ['scrobble'] })
  })
}

// ---- Import lists ------------------------------------------------------------

export interface ImportListSettings {
  enabled: boolean
  intervalMinutes: number
}

export function useImportListSettings() {
  return useQuery({
    queryKey: ['settings', 'importlists'],
    queryFn: () => api<ImportListSettings>('/settings/importlists'),
  })
}

export function useSaveImportListSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: ImportListSettings) =>
      api<ImportListSettings>('/settings/importlists', { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: (saved) => {
      queryClient.setQueryData(['settings', 'importlists'], saved)
      void queryClient.invalidateQueries({ queryKey: ['importlists'] })
    },
  })
}

export function useImportLists() {
  return useQuery({
    queryKey: ['importlists'],
    queryFn: () => api<ImportListsStatusDto>('/importlists'),
  })
}

/**
 * Each save sends the whole record, so two quick edits built from the same fetched prefs would
 * undo each other. The patch goes into the cache straight away, saves run one at a time, and each
 * one sends the cached record, which by then holds every edit made so far.
 */
export function useSaveImportListPrefs() {
  const queryClient = useQueryClient()
  const key = ['importlists']
  const mutationKey = ['importlists', 'prefs']
  return useMutation({
    mutationKey,
    scope: { id: 'importlists-prefs' },
    mutationFn: ({ service, patch }: { service: string; patch: Partial<ImportListTrackerPrefs> }) => {
      const current = queryClient
        .getQueryData<ImportListsStatusDto>(key)
        ?.trackers.find((t) => t.service === service)?.prefs
      return api<void>('/importlists/prefs', {
        method: 'PUT',
        body: JSON.stringify({ service, ...current, ...patch }),
      })
    },
    onMutate: async ({ service, patch }) => {
      await queryClient.cancelQueries({ queryKey: key })
      queryClient.setQueryData<ImportListsStatusDto>(key, (data) =>
        data && {
          ...data,
          trackers: data.trackers.map((t) => (t.service === service ? { ...t, prefs: { ...t.prefs, ...patch } } : t)),
        },
      )
    },
    onSettled: () => {
      // Refetching while a later save is still queued would put the server's older copy back.
      if (queryClient.isMutating({ mutationKey }) === 1) {
        void queryClient.invalidateQueries({ queryKey: key })
      }
    },
  })
}

export function useRunImportList() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: { service?: string; full: boolean }) =>
      api<ImportListRunResponse>('/importlists/run', { method: 'POST', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['importlists'] })
    },
  })
}

export function useRetryImportListSkip() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/importlists/skipped/${id}`, { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['importlists'] })
    },
  })
}

export function useIgnoreImportListSkip() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/importlists/skipped/${id}/ignore`, { method: 'POST' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['importlists'] })
    },
  })
}

// ---- Backups ---------------------------------------------------------------

export interface BackupManifest {
  appVersion: string
  createdUtc: string
  lastMigration: string | null
  kind: string
}

export interface BackupInfo {
  name: string
  sizeBytes: number
  manifest: BackupManifest
}

export function useBackups() {
  return useQuery({
    queryKey: ['backups'],
    queryFn: () => api<BackupInfo[]>('/system/backups'),
  })
}

export function useCreateBackup() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => api<BackupInfo>('/system/backups', { method: 'POST' }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['backups'] }),
  })
}

export function useDeleteBackup() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (name: string) =>
      api<void>(`/system/backups/${encodeURIComponent(name)}`, { method: 'DELETE' }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['backups'] }),
  })
}

export function useRestoreBackup() {
  return useMutation({
    mutationFn: (name: string) =>
      api<{ message: string }>(`/system/backups/${encodeURIComponent(name)}/restore`, {
        method: 'POST',
      }),
    meta: { silent: true },
  })
}

// Download and upload bypass the shared api() helper: it forces Content-Type: application/json
// and JSON-parses the body, both wrong for a zip blob / multipart form. The session cookie still
// authenticates them, and the upload still needs the antiforgery header.
export async function downloadBackup(name: string): Promise<void> {
  const init = await getInitialize()
  const res = await fetch(`${init.apiRoot}/system/backups/${encodeURIComponent(name)}`, {
    credentials: 'same-origin',
  })
  if (!res.ok) throw new Error(`Download failed: ${res.status}`)
  const blob = await res.blob()
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = name
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

export function useUploadRestore() {
  return useMutation({
    mutationFn: async (file: File) => {
      const init = await getInitialize()
      const form = new FormData()
      form.append('file', file)
      const res = await fetch(`${init.apiRoot}/system/backups/restore-upload`, {
        method: 'POST',
        credentials: 'same-origin',
        // Not authHeaders(): that sets a JSON Content-Type, which would stop the browser writing the
        // multipart boundary. Only the antiforgery token is wanted here.
        headers: xsrfHeader(),
        body: form,
      })
      if (!res.ok) {
        const body = await res.text()
        const status = res.status
        throw new Error(body || t`Upload failed: ${status}`)
      }
      return (await res.json()) as { message: string }
    },
    meta: { silent: true },
  })
}

export interface BackupRetentionSettings {
  retention: number
  scheduled: boolean
}

export function useBackupSettings() {
  return useQuery({
    queryKey: ['settings', 'backup'],
    queryFn: () => api<BackupRetentionSettings>('/settings/backup'),
  })
}

export function useSaveBackupSettings() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: BackupRetentionSettings) =>
      api<BackupRetentionSettings>('/settings/backup', {
        method: 'PUT',
        body: JSON.stringify(value),
      }),
    ...optimisticMerge(queryClient, ['settings', 'backup'], (value: BackupRetentionSettings) => value),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['settings', 'backup'] }),
  })
}

// ---- Image cache -----------------------------------------------------------

export interface ImageCacheStatus {
  running: boolean
  /** "idle", "clearing" (thumbnails) or "covers". */
  phase: string
  /** Whether the run re-downloads every poster or only the missing ones. */
  force: boolean
  processed: number
  total: number
  downloaded: number
  failed: number
  /** Series with no provider id, so there is no poster to fetch. */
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

export interface ImageCacheInfo {
  status: ImageCacheStatus
  usage: ImageCacheUsage
}

/**
 * @param awaitingStart keeps polling over the gap between the trigger returning and the job
 * actually claiming the run. Without it the first refetch after the click reads `running: false`,
 * polling never starts, and the card sits on the previous run's summary until the page is
 * revisited.
 */
export function useImageCache(awaitingStart = false) {
  return useQuery({
    queryKey: ['image-cache'],
    queryFn: () => api<ImageCacheInfo>('/system/image-cache'),
    // Poll while a rebuild runs; idle costs a walk of the thumbnail folder, so don't poll then.
    refetchInterval: (query) => (query.state.data?.status.running || awaitingStart ? 1500 : false),
  })
}

export function useRebuildImageCache() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (force: boolean) =>
      api<{ started: boolean; message?: string }>('/system/image-cache/rebuild', {
        method: 'POST',
        body: JSON.stringify({ force }),
      }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['image-cache'] }),
  })
}

// ---- Reading activity ------------------------------------------------------
// One window of a reader's activity. Feeds the Stats page's Overview tab, and the Rewind
// slideshow off the same payload, "Rewind" is a consumer of this, not a shape of its own.

/** userId targets another account; admin-only server-side, and ignored for anyone else. */
const forUser = (userId?: number) => (userId ? `?userId=${userId}` : '')

export interface ActivityTotals {
  chaptersRead: number
  volumesRead: number
  chaptersDownloaded: number
  seriesAdded: number
  seriesRemoved: number
  seriesFinished: number
  seriesDropped: number
  /**
   * Active seconds in Maki's own reader. Kavita reports what was read but never for how long, so
   * this is legitimately 0 for somebody whose reading all arrives over the Kavita pass.
   */
  readingSeconds: number
  /** Distinct local dates in the window on which anything was read. */
  daysActive: number
  pagesRead: number
  /** Series whose first chapter was opened in the window. */
  seriesStarted: number
}

/** bucket is "yyyy-MM" (month granularity) or "yyyy-MM-dd" (ranges ≤ 62 days). */
export interface ActivityTimelinePoint {
  bucket: string
  chaptersRead: number
  chaptersDownloaded: number
  seriesAdded: number
  readingSeconds: number
}

/** coverUrl is null for a series that has since been removed, or one outside your root folders. */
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

export interface ActivityWeightedName {
  name: string
  weight: number
}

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
  /** When the series was set to Dropped, by hand or by the auto rule. */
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

export function useActivityYears(userId?: number) {
  return useQuery({
    queryKey: ['stats', 'years', userId ?? 'me'],
    queryFn: () =>
      api<number[]>(
        `/stats/years?utcOffsetMinutes=${new Date().getTimezoneOffset()}` +
          (userId ? `&userId=${userId}` : ''),
      ),
  })
}

/**
 * from/to are inclusive local dates (yyyy-MM-dd); the browser's UTC offset is sent along so
 * day/month buckets match the user's calendar.
 *
 * `userId` is part of the query key, not just the URL: without it an admin switching readers gets
 * a cache hit on their own numbers under somebody else's name.
 */
export function useActivityStats(from: string, to: string, userId?: number, enabled = true) {
  return useQuery({
    queryKey: ['stats', 'activity', from, to, userId ?? 'me'],
    queryFn: () =>
      api<ActivityStats>(
        `/stats/activity?from=${from}&to=${to}&utcOffsetMinutes=${new Date().getTimezoneOffset()}` +
          (userId ? `&userId=${userId}` : ''),
      ),
    enabled,
    placeholderData: keepPreviousData,
  })
}

// ---- Library composition ---------------------------------------------------
// Distinct from `useLibraryStats` above, which tallies the series list the client already holds.
// This is the server-side view: sizes, sources, growth, things no page has in memory.

export interface LibraryCompositionTotals {
  seriesCount: number
  monitoredCount: number
  completedCount: number
  chapterCount: number
  downloadedChapterCount: number
  fileCount: number
  totalBytes: number
}

export interface NamedCount {
  name: string
  count: number
}

export interface SourceUsage {
  name: string
  files: number
  bytes: number
}

/** bucket is a local "yyyy-MM-dd" or "yyyy-MM"; the cumulative fields are the library at the end of it. */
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
  /** "unknown" for series with no rating. */
  byContentRating: NamedCount[]
  sourceReliability: SourceReliabilityDto[]
  requests: RequestSummaryDto
  /** Chapters the monitor fetched in the last 30 days. */
  monitorCatches: number
}

/** No userId: the library is shared, and root-folder visibility is applied server-side. */
export function useLibraryComposition(enabled = true) {
  return useQuery({
    queryKey: ['stats', 'library'],
    queryFn: () => api<LibraryComposition>('/stats/library'),
    enabled,
    staleTime: 60_000,
  })
}

/** Series count and disk use over an inclusive local-date window, by day or month like the activity timeline. */
export function useLibraryGrowth(from: string, to: string, enabled = true) {
  return useQuery({
    queryKey: ['stats', 'library', 'growth', from, to],
    queryFn: () =>
      api<LibraryGrowth[]>(
        `/stats/library/growth?from=${from}&to=${to}&utcOffsetMinutes=${new Date().getTimezoneOffset()}`,
      ),
    enabled,
    staleTime: 60_000,
    placeholderData: keepPreviousData,
  })
}

// ---- Progress --------------------------------------------------------------

export interface Achievement {
  key: string
  name: string
  description: string
  track: 'Reader' | 'Library'
  icon: string
  graded: boolean
  hidden: boolean
  /** Highest tier earned, 0 for none. */
  tier: number
  tierName: string | null
  value: number
  /** What the next tier needs, or null at the top. */
  nextThreshold: number | null
  tiers: number[]
  unlockedAt: string | null
  /** Set only on stored rows; posted back to stamp the unlock as seen. */
  unlockId: number | null
}

export interface LevelInfo {
  level: number
  xp: number
  intoLevel: number
  levelSpan: number
  nextLevelXp: number
  /** 0..1 through the current level. */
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

export interface HeatmapDay {
  date: string
  chapters: number
  seconds: number
}

export interface LeaderboardRow {
  userId: number
  /** Null when the user has no display name and the reader may not see their login name. */
  name: string | null
  level: number
  chaptersRead: number
  /** Null when that user switched streaks off. */
  currentStreak: number | null
}

export interface ProgressSettings {
  enabled: boolean
  showStreaks: boolean
  showOnLeaderboard: boolean
  /** IANA id, or "" for UTC. */
  timeZone: string
}

export const progressSummaryKey = (userId?: number) => ['progress', 'summary', userId ?? 'me']

export function useProgressSummary(userId?: number, enabled = true) {
  return useQuery({
    queryKey: progressSummaryKey(userId),
    queryFn: () => api<ProgressSummary>(`/progress/summary${forUser(userId)}`),
    enabled,
    staleTime: 30_000,
  })
}

export function useAchievements(userId?: number, enabled = true) {
  return useQuery({
    queryKey: ['progress', 'achievements', userId ?? 'me'],
    queryFn: () => api<Achievement[]>(`/progress/achievements${forUser(userId)}`),
    enabled,
    placeholderData: keepPreviousData,
  })
}

export const readingHeatmapKey = (userId?: number, days?: number) =>
  days != null ? ['progress', 'heatmap', userId ?? 'me', days] : ['progress', 'heatmap', userId ?? 'me']

export function useReadingHeatmap(userId?: number, enabled = true, days?: number) {
  return useQuery({
    queryKey: readingHeatmapKey(userId, days),
    queryFn: () => {
      const params = new URLSearchParams()
      if (userId != null) params.set('userId', String(userId))
      if (days != null) params.set('days', String(days))
      const q = params.toString()
      return api<HeatmapDay[]>(`/progress/heatmap${q ? `?${q}` : ''}`)
    },
    enabled,
    placeholderData: keepPreviousData,
  })
}

export function useLeaderboard(enabled = true) {
  return useQuery({
    queryKey: ['progress', 'leaderboard'],
    queryFn: () => api<LeaderboardRow[]>('/progress/leaderboard'),
    enabled,
    staleTime: 60_000,
  })
}

export function useProgressSettings() {
  return useQuery({
    queryKey: ['progress', 'settings'],
    queryFn: () => api<ProgressSettings>('/progress/settings'),
    staleTime: 5 * 60_000,
  })
}

export function useSaveProgressSettings() {
  const queryClient = useQueryClient()
  return useSaveSettingsRecord<ProgressSettings>(['progress', 'settings'], '/progress/settings', () => {
    // Every surface depends on the switches and on which calendar days are bucketed into.
    void queryClient.invalidateQueries({ queryKey: ['progress'] })
  }, { optimistic: true })
}

export function useSaveReadingGoal() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (goal: { period: string; metric: string; target: number }) =>
      api<ReadingGoal[]>('/progress/goals', { method: 'PUT', body: JSON.stringify(goal) }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['progress'] }),
  })
}

export function useDeleteReadingGoal() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api(`/progress/goals/${id}`, { method: 'DELETE' }),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['progress'] }),
  })
}

export function useNotifications() {
  return useQuery({
    queryKey: ['notifications'],
    queryFn: () => api<NotificationDto[]>('/notifications'),
  })
}

export function useNotificationProviders() {
  return useQuery({
    queryKey: ['notifications', 'providers'],
    queryFn: () => api<NotificationProviderDescriptor[]>('/notifications/providers'),
    staleTime: Infinity,
  })
}

export function useCreateNotification() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (value: NotificationRequest) =>
      api<NotificationDto>('/notifications', { method: 'POST', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['notifications'], exact: true })
    },
    // The modal's own onError already shows a toast; without this the global MutationCache
    // handler shows a second one for the same failure.
    meta: { silent: true },
  })
}

export function useUpdateNotification() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, value }: { id: number; value: NotificationRequest }) =>
      api<NotificationDto>(`/notifications/${id}`, { method: 'PUT', body: JSON.stringify(value) }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['notifications'], exact: true })
    },
    meta: { silent: true },
  })
}

export function useDeleteNotification() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (id: number) => api<void>(`/notifications/${id}`, { method: 'DELETE' }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['notifications'], exact: true })
    },
  })
}

/** Pass `id` when testing a saved connection so the result counts toward its delivery health. */
export function useTestNotification() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ value, id }: { value: NotificationRequest; id?: number | null }) =>
      api<{ success: boolean }>(`/notifications/test${id != null ? `?id=${id}` : ''}`, {
        method: 'POST',
        body: JSON.stringify(value),
      }),
    onSettled: () => {
      void queryClient.invalidateQueries({ queryKey: ['notifications'], exact: true })
    },
    meta: { silent: true },
  })
}
