import { queryOptions, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { useCallback, useEffect, useRef, useState } from 'react'
import type { ReaderPrefs } from '../pages/reader/prefs'
import type { QualityTierName } from './upgrades'
import { t } from '@lingui/core/macro'
import { getConnectivity } from '../lib/connectivity'
import { avifParam, avifSupport, avifSupportNow, type AvifSupport } from '../lib/avifSupport'
import { jpegXlSupported, jpegXlSupportedNow } from '../lib/enhance/jpegXl'
import { randomUUID } from '../lib/uuid'
import { OFFLINE_HEADER } from '../pwa/contract'
import { queueOfflineWrite } from '../pwa/progressQueue'
import { apiPost, apiPut, invalidateKeys, useApiMutation, useApiQuery } from './apiHelpers'
import { api, ApiError, apiRootNow, apiWithOrigin, authHeaders, getInitialize, takePreload, trackedFetch } from './client'
import { optimistic } from './optimistic'
import { markInChunks, restoreInChunks, type MarkAnswer } from './readMarkChunks'
import { useSaveSettingsRecord } from './settingsRecord'
import { readerExit } from '../lib/readerExit'
import { whenIdle } from '../lib/routePreload'

/** The body of the manifest's 404 for a chapter you may see but cannot open. */
export interface UnreadableChapterInfo {
  seriesId: number
  seriesTitle: string
  seriesCoverUrl: string | null
  label: string
  /** The chapter has a file recorded, but it is gone or cannot be read. */
  hasFile: boolean
  /** The next chapter with a file, in reading order. */
  nextChapterId: number | null
  nextChapterLabel: string | null
}

export interface ReaderManifest {
  chapterId: number
  seriesId: number
  seriesTitle: string
  label: string
  number: number | null
  /** The chapter's own title, release tags left out. Null when it has none; absent on a manifest saved offline before it existed. */
  title?: string | null
  pageCount: number
  /** Downloaded chapters in the series, and how many of them are read. Same pair the series page draws. */
  seriesChapterCount: number
  seriesReadCount: number
  /**
   * How long the series actually is (wanted chapters plus anything on disk). Shown as a hint next
   * to the read meter: the meter deliberately measures what's downloaded, which on a series that
   * arrives in batches says nothing about how much is still to come.
   */
  seriesWantedCount: number
  /** Finishing this chapter finishes the series: it is complete and this is its last numbered chapter. Absent on a manifest saved offline before it existed. */
  finishesSeries?: boolean
  /** You have already finished the series. Absent on a manifest saved offline before it existed. */
  seriesFinished?: boolean
  /** Your median time per chapter, from your own timed reads. Null until three chapters are timed. Absent on a manifest saved offline before it existed. */
  readingPace?: ReadingPace | null
  resumePage: number
  /** How far down the resume page (0 to 1) the continuous strip opens. Absent on a manifest saved offline before it existed. */
  resumeOffset?: number
  completed: boolean
  previousChapterId: number | null
  /** Null for an unnumbered chapter. Absent on a manifest saved offline before it existed. */
  previousChapterNumber?: number | null
  nextChapterId: number | null
  /** The next chapter's label and number, for the end-of-chapter screen. Null with no next chapter. */
  nextChapterLabel: string | null
  nextChapterNumber: number | null
  /** Whole chapters before the next one that are on disk but switched off. Absent on a manifest saved offline before it existed. */
  passedOverOnDisk?: number[]
  seriesCoverUrl: string | null
  /** Whatever won: the series override, a reading profile, or the global defaults. */
  prefs: ReaderPrefs
  prefsSource: PrefsSource
  /** The profile in force, when `prefsSource` is `Profile`. */
  profileId: number | null
  /** Set when the user pinned that profile by hand rather than the series' type selecting it. */
  pinnedProfileId: number | null
  /** What the series' type selects, whether or not it won. Labels the picker's "Auto" entry. */
  autoProfileId: number | null
  /** The page width in source pixels that 1:1 and Continuous Fit height draw this series against. Null until a chapter sets it; absent on a manifest saved offline before it existed. */
  pageWidth?: number | null
  /** Each page's [width, height] as served, so the reader holds its box before the image loads. Null for a page the server could not read, or for a PDF; absent on an older server or a manifest saved offline before it existed. */
  pageSizes?: ([number, number] | null)[] | null
  /** Identifies the file behind the pages; page URLs carry it so they can be cached until a re-download. */
  pageVersion: string
  /** Names the chapter starts these pages were cut by, empty for a file nobody marked. Goes back with every progress write. Absent on an older server or a manifest saved offline before it existed. */
  marks?: string
  /**
   * The credit pages to leave out, when credit pages are hidden and the background scan already found
   * them for this file, so the first paint needs no search. Null or absent: ask `GET credits`.
   */
  credits?: Omit<ReaderCredits, 'pageVersion'> | null
  /** The quality tier of the file behind the pages. Absent on a manifest saved offline before it existed. */
  tier?: QualityTierName
  /** Whether the admin turned on server upscaling, and which of its models this reader can pick. Absent on a manifest saved offline before it existed. */
  enhanceServer?: EnhanceServer
  /** Visible notes on the chapter, tombstones left out. Absent on a manifest saved offline before it existed. */
  noteCount?: number
  /** Zero based pages with at least one visible note, sorted. Absent on a manifest saved offline before it existed. */
  notedPages?: number[]
}

export interface ReadingPace {
  chapterSeconds: number
  style: 'scrolling' | 'paged'
  /** What the series is meant to hold, the same total the series page's time to finish counts against. */
  totalChapters: number
}

/** What the end screen reads live, so the reader's manifest never has to be refetched for it. */
export interface ReaderEnding {
  nextChapterId: number | null
  nextChapterLabel: string | null
  nextChapterNumber: number | null
  passedOverOnDisk?: number[]
  seriesChapterCount: number
  /** Counts this chapter once its completing write has landed, which `completed` tells. */
  seriesReadCount: number
  seriesWantedCount: number
  completed: boolean
  finished: boolean
  rating: number | null
  provisionalRating: number | null
  rateHintDismissed: boolean
  /** Set when the end screen asks whether you're done with a finished series: chapters you switched off, 0 when none. Null means no ask. */
  leftOutToComplete: number | null
}

export interface EnhanceServer {
  enabled: boolean
  /** Model ids as the server knows them, without the `server:` prefix. */
  models: { id: string; ready: boolean }[]
  /** The model a reader gets while they have not picked a method, as setup recommended it. Unset on an older server. */
  default?: string | null
}

/** Which layer answered "what does this series look like". Mirrors `ReaderPrefsSource`. */
export type PrefsSource = 'Global' | 'Profile' | 'Series'

/** What both per-series prefs writes hand back: the freshly re-resolved answer. */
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
  /** Read state came from Kavita, not from reading it here: no page position is known. */
  external: boolean
  /**
   * Ticked off without being read ("I've seen the anime"). Always carried alongside `completed`,
   * so it counts as read everywhere the UI counts reads, but it never reached the stats log and
   * so is invisible to Rewind and progression. Opening the chapter clears it.
   */
  watched: boolean
  /**
   * Set when the chapter was explicitly marked unread here. Such a row is a tombstone, kept only
   * to stop the Kavita scan re-marking it, so it must read as unread and not as "in progress".
   */
  unreadAt: string | null
  updatedAt: string
}

/**
 * Page images are loaded by plain `<img src>`, which cannot send a header, but the request is
 * same-origin, so the browser attaches the session cookie by itself and the URL needs no credential.
 * This used to append the instance API key, which put it into browser history and into the access log
 * of every proxy the image request passed through.
 */
export function pageUrlNow(chapterId: number, page: number, thumb = false, version?: string): string | null {
  const apiRoot = apiRootNow()
  const avif = thumb ? 'full' : avifSupportNow()
  if (apiRoot === null || avif === null) return null
  return buildPageUrl(apiRoot, chapterId, page, thumb, version, avif)
}

export async function pageUrl(chapterId: number, page: number, thumb = false, version?: string): Promise<string> {
  const [init, avif] = await Promise.all([getInitialize(), thumb ? Promise.resolve<AvifSupport>('full') : avifSupport()])
  return buildPageUrl(init.apiRoot, chapterId, page, thumb, version, avif)
}

void avifSupport()

// A thumbnail is made on the server, so only full pages ask for AVIF the browser can decode.
function buildPageUrl(apiRoot: string, chapterId: number, page: number, thumb: boolean, version: string | undefined, avif: AvifSupport): string {
  const kind = thumb ? 'thumb' : 'page'
  const params = [version ? `v=${encodeURIComponent(version)}` : null, avifParam(avif)].filter(Boolean)
  const query = params.length > 0 ? `?${params.join('&')}` : ''
  return `${apiRoot}/reader/chapter/${chapterId}/${kind}/${page}${query}`
}

/**
 * `UpscaleCache.Generation` on the server. The enhanced page is kept as immutable, so a pipeline change
 * only reaches a browser that already has the page when its URL changes. Raise the two together.
 */
const ENHANCE_GENERATION = 'g8'

void jpegXlSupported()

function enhancedUrl(apiRoot: string, chapterId: number, page: number, model: string, pageVersion: string, jpegXl: boolean): string {
  // Colour pages are cached as JPEG XL; without `jxl=1` the server sends them as WebP instead.
  const jxl = jpegXl ? '&jxl=1' : ''
  const query = `?model=${encodeURIComponent(model)}&v=${encodeURIComponent(pageVersion)}&g=${ENHANCE_GENERATION}${jxl}`
  return `${apiRoot}/reader/chapter/${chapterId}/page/${page}/enhanced${query}`
}

/** Where a page upscaled on the server is served from. A 404 there means not upscaled yet; it never queues one. */
export async function serverEnhancedUrl(chapterId: number, page: number, model: string, pageVersion: string): Promise<string> {
  const [init, jpegXl] = await Promise.all([getInitialize(), jpegXlSupported()])
  return enhancedUrl(init.apiRoot, chapterId, page, model, pageVersion, jpegXl)
}

/** `serverEnhancedUrl` without the wait, or null while the bootstrap or the JPEG XL probe has not settled. */
export function serverEnhancedUrlNow(chapterId: number, page: number, model: string, pageVersion: string): string | null {
  const apiRoot = apiRootNow()
  const jpegXl = jpegXlSupportedNow()
  return apiRoot === null || jpegXl === null ? null : enhancedUrl(apiRoot, chapterId, page, model, pageVersion, jpegXl)
}

export type ServerPageState = 'ready' | 'queued' | 'working' | 'failed' | 'skipped'

// One per tab: the server keeps a queue per session, so two tabs on one account never cancel each other's pages.
const ENHANCE_SESSION = randomUUID()

/**
 * Asks the server to upscale a window of pages, current page first. At most 32 are taken, or 1000
 * with `wholeChapter`; `next` fills whatever room is left with the next chapter's pages, which are
 * not answered here. `notWanted` names this chapter's pages to drop from what is still queued.
 * `window` is how many leading `pages` are the reading window, ahead of the whole chapter's rest. A
 * hidden tab says so, and the server does not count its request as reading. `jpegXl` lets the server
 * encode pages only this browser wants as WebP when it cannot show JPEG XL; the probe is awaited so a
 * tab's first request never says no only because the probe had not answered yet.
 */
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
  // Sent in the same tick once the probe has settled, so a cancel issued after it stays behind it.
  const known = jpegXlSupportedNow()
  if (known !== null) return post(known)
  // A cancel that arrives while the probe is still out must not be overtaken by this request.
  const cancelsBefore = enhanceCancels
  return jpegXlSupported().then((jpegXl) => (cancelsBefore === enhanceCancels ? post(jpegXl) : { pages: [] }))
}

let enhanceCancels = 0

/** Drops this tab's pending server upscales. `keepalive` lets it go out while the tab closes. */
export function cancelServerEnhance() {
  enhanceCancels++
  return api<void>(`/reader/enhance?session=${encodeURIComponent(ENHANCE_SESSION)}`, { method: 'DELETE', keepalive: true })
}

// Chapters whose manifest this tab last got from the device's offline copy rather than the server.
const offlineManifests = new Set<number>()

export function manifestServedOffline(chapterId: number): boolean {
  return offlineManifests.has(chapterId)
}

/** A chapter's page list, asked for now, noting whether this device's offline copy gave it. */
export async function fetchReaderManifest(chapterId: number): Promise<ReaderManifest> {
  const { data, servedOffline } = await apiWithOrigin<ReaderManifest>(`/reader/chapter/${chapterId}`)
  if (servedOffline) offlineManifests.add(chapterId)
  else offlineManifests.delete(chapterId)
  return data
}

export function useReaderManifest(chapterId: number) {
  return useQuery({
    queryKey: ['reader-manifest', chapterId],
    queryFn: async () => {
      const preloaded = takePreload('reader')
      if (preloaded && preloaded.id === chapterId) {
        try {
          const res = await preloaded.promise
          if (res && res.ok) {
            const servedOffline = res.headers.get(OFFLINE_HEADER) === '1'
            const data = (await res.json()) as ReaderManifest
            if (servedOffline) offlineManifests.add(chapterId)
            else offlineManifests.delete(chapterId)
            return data
          }
        } catch {
          // Fall through to normal fetch on network/parse error.
        }
      }
      return fetchReaderManifest(chapterId)
    },
    enabled: Number.isFinite(chapterId) && chapterId > 0,
    // The reader draws its own failure state, so the global error toast would only double it.
    meta: { silent: true },
    // The page list of a stored archive doesn't change while the reader is open, so nothing
    // refetches mid-chapter, but `resumePage` and `completed` do change, and a cached snapshot of
    // them is poison: reopening a chapter would resume off the position it had when first opened,
    // then persist that stale page over the real one. `refetchOnMount: 'always'` only forces a
    // refetch on a real mount, though: with ReaderPage staying mounted across /read/:chapterId
    // changes, a chapter revisited without an unmount in between is served this cached manifest as-is.
    // The reader's `openChapter` covers that by dropping the target's cache entry before navigating,
    // and see ReaderPage for why the resume waits for a fetch instead of applying a cached value first.
    staleTime: Infinity,
    refetchOnMount: 'always',
  })
}

/**
 * Kept apart from the manifest on purpose: a manifest refetch flips `isFetching` and replaces the
 * object every page effect keys on, while this only feeds the end screen. The socket invalidates it
 * when a chapter of the series lands, which is what swaps "Last chapter on disk" for the next one.
 */
const readerEndingUrl = (chapterId: number) => `/reader/chapter/${chapterId}/ending`

/** The same answer once, for a step past the end that is made ready before the end is reached. */
export const fetchReaderEnding = (chapterId: number) => api<ReaderEnding>(readerEndingUrl(chapterId))

export function useReaderEnding(seriesId: number | undefined, chapterId: number, enabled = true) {
  return useApiQuery<ReaderEnding>(['reader-ending', seriesId, chapterId], readerEndingUrl(chapterId), {
    enabled: enabled && seriesId != null,
    staleTime: 0,
    retry: false,
    meta: { silent: true },
  })
}

/** Where a chapter's recap of the previous chapter ends: the page new content starts on and how far down it (0 to 1). Both null without one. */
export interface ReaderRecap {
  page: number | null
  offset: number | null
}

/** The server decodes about 35 pages the first time, so the reader also asks ahead for the next chapter. */
export const readerRecapQuery = (chapterId: number) =>
  queryOptions({
    queryKey: ['reader-recap', chapterId],
    queryFn: () => api<ReaderRecap>(`/reader/chapter/${chapterId}/recap`),
    staleTime: Infinity,
    retry: false,
    meta: { silent: true },
  })

/**
 * The credit, recruitment and notice pages the reader leaves out: whole pages at the chapter's start
 * and end, how far down the first page shown (0 to 1) a banner fused into it ends, and what share of
 * the last page shown (0 to 1, from its bottom) a banner fused into it takes. All zero when nothing
 * repeats. `pageVersion` is the manifest's for the file the answer was found in.
 */
export interface ReaderCredits {
  headPages: number
  headOffset: number
  tailPages: number
  tailOffset: number
  pageVersion: string
}

const readerCreditsUrl = (chapterId: number) => `/reader/chapter/${chapterId}/credits`

/**
 * Cached per file version, so a chapter whose file was replaced (an upgrade, a page conversion) is
 * searched again instead of hiding pages by the old file's answer.
 */
export const readerCreditsQuery = (chapterId: number, pageVersion: string | undefined) =>
  queryOptions({
    queryKey: ['reader-credits', chapterId, pageVersion],
    queryFn: () => api<ReaderCredits>(readerCreditsUrl(chapterId)),
    staleTime: Infinity,
    retry: false,
    meta: { silent: true },
  })

const warmed = new Set<number>()

/**
 * Has the server start a chapter's credit page search before the reader asks, from where the next
 * chapter to read is shown (the series page, Home's Continue). Deferred until idle so it does not
 * compete with initial page rendering or API bundles. Once per chapter per page load.
 */
export function warmReaderCredits(chapterId: number): void {
  if (warmed.has(chapterId)) return
  warmed.add(chapterId)
  whenIdle(() => {
    apiPost(`${readerCreditsUrl(chapterId)}/warm`).catch(() => warmed.delete(chapterId))
  })
}

/**
 * Asks ahead for the next chapter's credit pages once this one's are known, since a search that is
 * not stored yet decodes the edges of up to seven chapters. Its file version is not known yet, so the
 * answer is stored under the version it carries.
 */
export async function prefetchReaderCredits(queryClient: QueryClient, chapterId: number): Promise<void> {
  try {
    const found = await api<ReaderCredits>(readerCreditsUrl(chapterId))
    queryClient.setQueryData(readerCreditsQuery(chapterId, found.pageVersion).queryKey, found)
  } catch {
    // The chapter's own search runs when it opens.
  }
}

export const READER_USED_KEY = ['reader-used']

/**
 * Whether the built-in reader has ever been used, and whether Kavita is connected. Kavita's state
 * comes from here rather than `useConnectionSettings('kavita')`, which is admin-only and 403s for
 * everyone else on every page that shows read state.
 */
export function useReaderUsed() {
  return useApiQuery<{ used: boolean; kavita?: boolean }>(READER_USED_KEY, '/reader/used', {
    staleTime: 60_000,
  })
}

/**
 * Whether read progress is meaningful at all: Kavita is connected, or the built-in reader has been
 * used. Everything that renders read state gates on this, so a stale `ReadingState` row left by a
 * Kavita connection that has since been removed doesn't linger on the cards.
 */
export function useReadTracking(): boolean {
  const { data: readerUsed } = useReaderUsed()
  return Boolean(readerUsed?.kavita) || Boolean(readerUsed?.used)
}

/**
 * Per-chapter read state, the ground truth. Deliberately not accompanied by the series'
 * high-water mark: that mark is forward-only and covers every chapter numbered below it, so
 * displaying it reported chapters read that had never been opened.
 */
export function useSeriesReadProgress(seriesId: number, enabled = true) {
  return useApiQuery<ChapterProgressDto[]>(['reader-progress', seriesId], `/reader/series/${seriesId}/progress`, {
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
  })
}

export const readerContinueKey = (seriesId: number) => ['reader-continue', seriesId]

/** One page on the Last pages strip. `page` is from 0, as the thumbnail endpoint takes it. */
export interface LastPageDto {
  chapterId: number
  /** Rendered server-side; `serverChapterLabel` turns it into the house form. */
  chapterLabel: string
  page: number
  /**
   * The page you stopped on, or the last page of a finished chapter. When that is a credit page the
   * strip leaves out, the nearest page shown before it, which can be in the chapter before.
   */
  here: boolean
  /** The first page of its chapter shown, after any credit pages left out. Absent: page 0 is. */
  first?: boolean
  /** The share of the page from its top, then from its bottom, that is a credit banner fused into it. */
  clipTop?: number
  clipBottom?: number
}

/**
 * Where you left off and the pages just before it, newest first. Credit, ad and notice pages a stored
 * credit answer names are left out; `page` and `offset` still say where you stopped.
 */
export interface LastPagesDto {
  chapterId: number
  chapterLabel: string
  page: number
  pageCount: number
  /** That chapter is finished, so the next one has not been started. */
  finished: boolean
  contentRating: string | null
  pages: LastPageDto[]
  /** How far down `page` you stopped, 0 to 1: the strip offset the reader saved, or 1 once finished. */
  offset: number
  /** The series reads as one long strip (the reader would open it in Continuous), so its pages are slices. */
  strip: boolean
}

/**
 * Under the series' `reader-progress` key, so every write that refreshes read state refreshes the
 * strip too. Null when nothing in the series has been read (the endpoint's 204).
 */
export const lastPagesKey = (seriesId: number) => ['reader-progress', seriesId, 'last-pages']

export function useLastPages(seriesId: number, enabled = true) {
  return useQuery({
    queryKey: lastPagesKey(seriesId),
    queryFn: async () => (await api<LastPagesDto | undefined>(`/reader/series/${seriesId}/last-pages`)) ?? null,
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    staleTime: 60_000,
    meta: { silent: true },
  })
}

/** A chapter on Home's reading map: read, or on disk and still to read. */
export interface ReadingMapCellDto {
  id: number
  label: string
  /** Null for a one-shot or a volume entry. */
  number: number | null
  volume: number | null
  read: boolean
  /** The file is present, so the reader can open it; a read chapter can have lost it. */
  onDisk: boolean
}

export function useReadingMap(seriesId: number, enabled = true) {
  return useApiQuery<{ chapters: ReadingMapCellDto[] }>(['reader-progress', seriesId, 'reading-map'], `/reader/series/${seriesId}/reading-map`, {
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
    staleTime: 60_000,
    meta: { silent: true },
  })
}

/** A Last pages tile's link: the chapter in the reader at that page (from 1, as the reader's `?page=` takes it). */
export const readerPageHref = (chapterId: number, page: number) => `/read/${chapterId}?page=${page + 1}`

export interface ContinuePoint {
  chapterId: number
  page: number
  /** The server's label. Absent from servers older than the field. */
  label?: string | null
  /** 0 for a chapter that hasn't been opened. */
  pageCount?: number
}

export const continueReadingQuery = (seriesId: number) =>
  queryOptions({
    queryKey: readerContinueKey(seriesId),
    // Nothing left to read is an empty answer, which a query takes for a failure. A lost connection stays a
    // failure, or it would read as nothing left.
    queryFn: async () =>
      (await api<ContinuePoint | null>(`/reader/series/${seriesId}/continue`).catch((error: unknown) => {
        if (error instanceof ApiError && error.status === 404) return null
        throw error
      })) ?? null,
    meta: { silent: true },
  })

export function useContinueReading(seriesId: number, enabled = true) {
  return useQuery({
    ...continueReadingQuery(seriesId),
    enabled: enabled && Number.isFinite(seriesId) && seriesId > 0,
  })
}

/**
 * Where to go on reading right after the reader closed: waits for the reader's last write, then asks.
 * Past `capMs` it answers with what is cached.
 */
export async function continueAfterReader(queryClient: QueryClient, seriesId: number, capMs = 2000) {
  const cached = () => queryClient.getQueryData<ContinuePoint | null>(readerContinueKey(seriesId)) ?? null
  const fresh = readerExit().then(() => queryClient.fetchQuery({ ...continueReadingQuery(seriesId), staleTime: 0 }))
  return Promise.race([
    fresh.catch(cached),
    new Promise<null>((resolve) => setTimeout(resolve, capMs, null)).then(cached),
  ])
}

/**
 * Fire-and-forget position write. `pageIndex` is absolute so a debounced client may retry or
 * reorder freely, and failures stay silent: losing a page position must never interrupt reading.
 * `pageOffset` is how far down that page the continuous strip is (0 to 1); absent means its top.
 *
 * `seconds` is the exception: a delta of active reading time since the last write, which the
 * server adds up. Only ever send time the caller has consumed from its clock, or a retry counts
 * the same stretch twice.
 *
 * Every write carries an `opId`, so a copy the service worker queued after the connection dropped
 * mid-send is recognised as a repeat, and `seriesId`, which the worker files a queued copy under.
 * While offline the write goes straight to this device's queue, which needs `pageCount` to keep a
 * completion the server would have derived from the position. An explicit `completed: false` is kept
 * as such, so a held-back last half is not completed on replay.
 *
 * `marks` is the manifest's: the server refuses a position counted from chapter starts that have moved.
 */
export async function saveProgress(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed?: boolean,
  seconds?: number,
  pageCount = 0,
  pageOffset?: number,
  marks?: string,
): Promise<void> {
  if (await queuedOffline(chapterId, seriesId, pageIndex, completed, seconds, pageCount, pageOffset, marks)) return
  await apiPut(
    `/reader/chapter/${chapterId}/progress`,
    { pageIndex, pageOffset, completed, seconds, opId: randomUUID(), seriesId, marks },
  )
}

/**
 * Position flush that survives the page being closed. Bypasses `api()` only for `keepalive`, which
 * lets the request outlive the document, but it still needs the antiforgery header, since this is a
 * cookie-authenticated PUT like any other.
 *
 * This is the write that means "the sitting is over" (tab hidden, reader closed, chapter changed), so it
 * always sends `final`, which tells the server to log the chapter's banked reading time
 * rather than wait for a report that is not coming.
 */
export async function flushProgress(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed?: boolean,
  seconds?: number,
  pageCount = 0,
  pageOffset?: number,
  marks?: string,
): Promise<void> {
  if (await queuedOffline(chapterId, seriesId, pageIndex, completed, seconds, pageCount, pageOffset, marks)) return
  const init = await getInitialize()
  const res = await trackedFetch(`${init.apiRoot}/reader/chapter/${chapterId}/progress`, {
    method: 'PUT',
    keepalive: true,
    credentials: 'same-origin',
    headers: authHeaders(),
    body: JSON.stringify({ pageIndex, pageOffset, completed, seconds, final: true, opId: randomUUID(), seriesId, marks }),
  })
  if (!res.ok) {
    const status = res.status
    const refusal = (await res.json().catch(() => null)) as { error?: string; code?: string } | null
    throw new ApiError(status, refusal?.error ?? t`The server returned an error (${status}).`, refusal?.code ?? null)
  }
}

function queuedOffline(
  chapterId: number,
  seriesId: number,
  pageIndex: number,
  completed: boolean | undefined,
  seconds: number | undefined,
  pageCount: number,
  pageOffset: number | undefined,
  marks: string | undefined,
): Promise<boolean> {
  if (getConnectivity() !== 'offline') return Promise.resolve(false)
  return queueOfflineWrite(chapterId, seriesId, pageIndex, completed, seconds ?? 0, pageCount, pageOffset, marks).catch(
    () => false,
  )
}

export interface ReaderSettings {
  defaults: ReaderPrefs
  pushToKavita: boolean
  /**
   * Which account Kavita's reading is attributed to. Read-only here: it is an instance setting,
   * because Kavita is one external server behind one API key, but the reader card is where
   * "push my reads to Kavita" lives, and that toggle only does anything for this user.
   */
  kavitaUserId?: number | null
  pullFromKavita?: boolean
  /** Read-only: state of the live connection that {@link ReaderSettings.pullFromKavita} opens. */
  kavitaLive?: KavitaLiveStatus
  /** Read-only: the server model a reader who has not picked a method gets; null when the server offers none. */
  enhanceDefault?: string | null
}

export type KavitaLiveStatus = 'Off' | 'Connecting' | 'Connected' | 'NotAdmin' | 'Unreachable'

export const readerSettingsQuery = queryOptions({
  queryKey: ['settings', 'reader'],
  queryFn: () => api<ReaderSettings>('/settings/reader'),
})

export function useReaderSettings() {
  return useQuery(readerSettingsQuery)
}

export function useSaveReaderSettings({ silent = false }: { silent?: boolean } = {}) {
  return useSaveSettingsRecord<ReaderSettings>(['settings', 'reader'], '/settings/reader', undefined, {
    optimistic: true,
    meta: { silent },
  })
}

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
    // Only poll while an import is actually in flight.
    refetchInterval: polling ? 1500 : false,
  })

  useEffect(() => {
    setPolling(query.data?.running ?? false)
  }, [query.data?.running])

  const queryClient = useQueryClient()
  const start = useMutation({
    mutationFn: () => apiPost('/reader/import/kavita'),
    onSuccess: () => {
      setPolling(true)
      void queryClient.invalidateQueries({ queryKey: ['reader-kavita-import'] })
    },
  })

  // A finished import changes read state across the whole library. The first finishedAt seen is
  // an earlier run's and must not refetch it; only a change after that is a run ending here.
  const finishedAt = query.data ? (query.data.finishedAt ?? null) : undefined
  const seenFinishedAt = useRef<string | null | undefined>(undefined)
  useEffect(() => {
    if (finishedAt === undefined) return
    const previous = seenFinishedAt.current
    seenFinishedAt.current = finishedAt
    if (previous === undefined || previous === finishedAt) return
    invalidateKeys(queryClient, ['series', 'reader-progress', 'reader-used'])
  }, [finishedAt, queryClient])

  return { status: query.data, start }
}

export interface BookmarkDto {
  id: number
  chapterId: number
  pageIndex: number
  createdAt: string
}

export function useBookmarks(chapterId: number) {
  return useApiQuery<BookmarkDto[]>(['reader-bookmarks', chapterId], `/reader/chapter/${chapterId}/bookmarks`, {
    enabled: Number.isFinite(chapterId) && chapterId > 0,
  })
}

/** Asks ahead, so a chapter that becomes the present one has its marks at once. */
export const prefetchBookmarks = (queryClient: QueryClient, chapterId: number) =>
  queryClient.prefetchQuery({
    queryKey: ['reader-bookmarks', chapterId],
    queryFn: () => api<BookmarkDto[]>(`/reader/chapter/${chapterId}/bookmarks`),
    meta: { silent: true },
  })

export function useToggleBookmark(chapterId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (page: number) =>
      apiPut<{ bookmarked: boolean }>(`/reader/chapter/${chapterId}/bookmark/${page}`),
    ...optimistic<number>(queryClient, (page) => [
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

/** One chapter a bulk change touched and what its progress held before. Only ever sent back as it came. */
export interface ReadMark {
  chapterId: number
  markedAt: string
  row: object | null
}

/**
 * Bulk read-state change over a set of chapters, for the chapter table's select mode and for
 * ticking a whole anime season off at once. Invalidates the same queries as
 * {@link useSetChapterRead}, read state feeds both Home rails and the series read counts.
 */
export function useSetChaptersState(seriesId: number) {
  const queryClient = useQueryClient()
  return useApiMutation(
    ({ chapterIds, state }: { chapterIds: number[]; state: ChapterReadState }) =>
      markInChunks(
        chapterIds,
        (ids) => apiPost<MarkAnswer>('/reader/chapters/state', { chapterIds: ids, state }),
        postRestore,
      ),
    { invalidates: readStateKeys(seriesId), onError: () => invalidateKeys(queryClient, readStateKeys(seriesId)) },
  )
}

/** Undoes a bulk change with the `before` it answered with. A chapter read since keeps what it has now. */
export function useRestoreChaptersState(seriesId: number) {
  const queryClient = useQueryClient()
  return useApiMutation(
    (marks: ReadMark[]) => restoreInChunks(marks, postRestore),
    {
      meta: { silent: true },
      invalidates: readStateKeys(seriesId),
      onError: () => invalidateKeys(queryClient, readStateKeys(seriesId)),
    },
  )
}

/**
 * Marks chapters read for a caller that knows the series only when it marks. `undo` puts the rows back as
 * they were. Both reject without a message of their own.
 */
export function useMarkRead() {
  const queryClient = useQueryClient()
  return useCallback(
    async (seriesId: number, chapterIds: number[]) => {
      const changed = () => invalidateKeys(queryClient, readStateKeys(seriesId))
      const { updated, before } = await markInChunks(
        chapterIds,
        (ids) => apiPost<MarkAnswer>('/reader/chapters/state', { chapterIds: ids, state: 'read' }),
        postRestore,
      ).finally(changed)
      return { updated, undo: () => restoreInChunks(before, postRestore).finally(changed) }
    },
    [queryClient],
  )
}

const postRestore = (marks: ReadMark[]) => apiPost<{ restored: number }>('/reader/chapters/restore', { marks })

const readStateKeys = (seriesId: number) => [
  ['reader-progress', seriesId],
  ['reader-continue', seriesId],
  ['chapters', seriesId, 'summary'],
  ['series', seriesId],
  'series',
  'home',
  'progress',
  READER_USED_KEY,
  // Ticking a season off (or back on) can change whether the anime-resume callout has
  // anything left to offer.
  ['anime-resume', 'series', seriesId],
]

interface ChapterReadFlight {
  token: symbol
  /** Original progress row before the first overlapping click on this chapter. */
  baseRow: ChapterProgressDto | undefined
  chain: Promise<unknown>
}
const chapterReadInFlight = new Map<number, ChapterReadFlight>()
const seriesReadPendingCount = new Map<number, number>()

export function useSetChapterRead(seriesId: number) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ chapterId, read }: { chapterId: number; read: boolean }) => {
      const flight = chapterReadInFlight.get(chapterId)
      const prevChain = flight?.chain ?? Promise.resolve()
      const next = prevChain
        .catch(() => {})
        .then(() => apiPost(`/reader/chapter/${chapterId}/${read ? 'read' : 'unread'}`))
      if (flight) flight.chain = next
      return next
    },
    onMutate: async ({ chapterId, read }) => {
      const token = Symbol('read')
      seriesReadPendingCount.set(seriesId, (seriesReadPendingCount.get(seriesId) ?? 0) + 1)
      const key = ['reader-progress', seriesId] as const
      await queryClient.cancelQueries({ queryKey: key, exact: true })
      const current = queryClient.getQueryData<ChapterProgressDto[]>(key)
      const existingFlight = chapterReadInFlight.get(chapterId)
      const baseRow = existingFlight ? existingFlight.baseRow : current?.find((p) => p.chapterId === chapterId)
      chapterReadInFlight.set(chapterId, {
        token,
        baseRow,
        chain: existingFlight?.chain ?? Promise.resolve(),
      })
      const nowIso = new Date().toISOString()
      if (current) {
        queryClient.setQueryData<ChapterProgressDto[]>(key, (old) => {
          if (!old) return old
          const idx = old.findIndex((p) => p.chapterId === chapterId)
          if (read) {
            const nextRow: ChapterProgressDto =
              idx >= 0
                ? { ...old[idx], completed: true, watched: false, unreadAt: null, updatedAt: nowIso }
                : {
                    chapterId,
                    pageIndex: 0,
                    pageCount: 0,
                    completed: true,
                    external: false,
                    watched: false,
                    unreadAt: null,
                    updatedAt: nowIso,
                  }
            return idx >= 0 ? old.map((p, i) => (i === idx ? nextRow : p)) : [...old, nextRow]
          }
          if (idx < 0) return old
          const nextRow: ChapterProgressDto = {
            ...old[idx],
            pageIndex: 0,
            completed: false,
            watched: false,
            unreadAt: nowIso,
            updatedAt: nowIso,
          }
          return old.map((p, i) => (i === idx ? nextRow : p))
        })
      }
      return { token, chapterId, baseRow }
    },
    onError: (_err, _vars, ctx) => {
      if (!ctx || chapterReadInFlight.get(ctx.chapterId)?.token !== ctx.token) return
      const key = ['reader-progress', seriesId] as const
      queryClient.setQueryData<ChapterProgressDto[]>(key, (old) => {
        if (!old) return old
        if (ctx.baseRow) {
          const exists = old.some((p) => p.chapterId === ctx.chapterId)
          return exists
            ? old.map((p) => (p.chapterId === ctx.chapterId ? ctx.baseRow! : p))
            : [...old, ctx.baseRow]
        }
        return old.filter((p) => p.chapterId !== ctx.chapterId)
      })
    },
    onSettled: (_data, _err, vars, ctx) => {
      if (ctx && chapterReadInFlight.get(vars.chapterId)?.token === ctx.token) {
        chapterReadInFlight.delete(vars.chapterId)
      }
      const left = Math.max(0, (seriesReadPendingCount.get(seriesId) ?? 1) - 1)
      if (left > 0) {
        seriesReadPendingCount.set(seriesId, left)
        return
      }
      seriesReadPendingCount.delete(seriesId)
      invalidateKeys(queryClient, [
        ['reader-progress', seriesId],
        ['reader-continue', seriesId],
        ['chapters', seriesId, 'summary'],
        ['series', seriesId],
        'series',
        READER_USED_KEY,
      ])
      // Both Home rails are derived from ChapterProgress, and marking unread can move a series
      // between them (or drop it from both).
      invalidateKeys(queryClient, ['home', 'progress'])
    },
  })
}
