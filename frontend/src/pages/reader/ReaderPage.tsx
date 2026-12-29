import '../../styles/reader.css'
import { Center, Switch, VisuallyHidden } from '@mantine/core'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyBoundary } from '../../components/LazyOverlay'
import { useNavigate, useParams, useSearchParams } from 'react-router-dom'
import { invalidateKeys } from '../../api/apiHelpers'
import { api, ApiError, isOfflineUnavailable } from '../../api/client'
import { Trans, useLingui } from '@lingui/react/macro'
import { EmptyState } from '../../components/ui/EmptyState'
import { useDocumentTitle } from '../../lib/documentTitle'
import { getConnectivity, useConnectivity } from '../../lib/connectivity'
import { settleQueuedProgress } from '../../pwa/progressQueue'
import {
  flushProgress,
  manifestServedOffline,
  prefetchReaderCredits,
  readerCreditsQuery,
  readerRecapQuery,
  useBookmarks,
  useReaderEnding,
  useReaderManifest,
  useToggleBookmark,
  type ReaderManifest,
} from '../../api/reader'
import { notesEscapeCloses } from '../../components/notes/notesEscape'
import { usePhoneWidth } from '../../lib/phoneWidth'

const LazyNotesPanel = retryableLazy(() => import('../../components/notes/NotesPanel'))
const LazyNotesDropdown = retryableLazy(() =>
  import('../../components/notes/NotesDropdown').then((m) => ({ default: m.NotesDropdown })),
)
const LazyAdaptiveDebugHud = retryableLazy(() => import('./AdaptiveDebugHud'))
import ChapterBanner from './ChapterBanner'
import ChapterEnd from './ChapterEnd'
import { skippedChapters } from './endScreen'
import NotesMargin from './NotesMargin'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'
import { useDismissRatingCheckpoint, useRatingCheckpoint, useSetProvisionalRating } from '../../api/hooks'
import { useRatingFormat } from '../../api/ratings'
import { useChapterNotes } from '../../api/notes'
import { useSeriesOutlook } from '../../api/releases'
import { notifications } from '../../lib/toast'
import { t as now } from '@lingui/core/macro'
import ShortcutSheet from './ShortcutSheet'
import { actionFor, buildKeyMap, comboFromEvent, parseCombo, useShortcutBindings } from '../../lib/shortcuts'
import ContinuousView from './ContinuousView'
import ServerEnhanceStatus, { useEnhancePhase } from './ServerEnhanceStatus'
import RecapSkip from './RecapSkip'
import { serverModelFor, useServerEnhance, type AutoPages } from './useServerEnhance'
import PagedView from './PagedView'
import PageStrip from './PageStrip'
import ReaderToolbar from './ReaderToolbar'
import { OVERLAY_Z } from './overlayZ'
import { cropRegion, peekWebtoonGuess, probeWebtoon, webtoonFromSizes } from './pageShape'
import { BACKGROUNDS, enhanceFor, toneFilter, useReaderPrefs, type ReaderPrefs } from './prefs'
import { effectiveEnhanceMethod } from './enhanceMethods'
import { usePageUrls, usePreload, useWarmChapter } from './usePageUrls'
import { useReaderProgress, worthResending } from './useReaderProgress'
import { adjacentBookmark } from './bookmarkSteps'
import { useHoldSeriesPage } from './useHoldSeriesPage'
import { useReaderBack } from './useReaderBack'
import { edgeOf, useReaderGround } from './useEdgeBackground'
import { HeldPage, useHeldPicture } from './heldPicture'
import { useIdleCursor } from './useIdleCursor'
import { useReadingClock } from './useReadingClock'
import { useWakeLock } from './useWakeLock'
import { usePairStarts } from './pairShift'
import { groupSpreads, pairRuns, shiftedStart, spreadIndexOf, usePageAspects } from './useSpreads'
import { saveSeriesPageWidth, seriesPageWidth, sizedByPixels } from './pageWidth'
import { serverChapterLabel } from '../../format'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { noteReading } from '../../lib/shownProgress'
import { useAutoScroll, useAutoScrollLevel } from './useAutoScroll'
import { useLinger } from './useLinger'
import ProgressRail from './ProgressRail'
import {
  createStripTracker,
  liveStripOffset,
  resumeOffsetOf,
  useSettledOffset,
  useStripOffset,
  type StripAnchor,
  type StripResume,
} from './stripPosition'
import { usePagedGestures } from './usePagedGestures'
import { useStripZoom } from './useStripZoom'
import { CREDITS_MIN_PAGES, clampToCut, clampToWindow, creditWindow, tailCut, type PageWindow } from './creditWindow'
import { escapeStep, isInsideOverlay, overlayOpen } from './overlayKeys'
import { stripTapActionAt, tapActionAt } from './tapZones'
import TapZoneOverlay from './TapZoneOverlay'
import { UnreadableChapter } from './UnreadableChapter'
import { adaptiveDebug, anchorAtY, isAdaptiveDebugEnabled, type TurnTrigger } from './adaptiveDebug'

const ZOOM_STEP = 0.25
const ZOOM_MAX = 4
const DOUBLE_TAP_ZOOM = 2
// Two taps closer together than this, and within this many pixels, are a double tap. A toolbar-toggling
// tap waits this long on touch screens so it can tell the two apart; page-turning taps never wait.
const DOUBLE_TAP_MS = 250
const DOUBLE_TAP_SLOP = 40
// How many pages from the end of a chapter the next chapter's first pages start loading.
const WARM_NEXT_WITHIN = 3
/** How long "Recap skipped" stays up after an automatic skip. */
const RECAP_SKIPPED_MS = 2400
/** How long a chapter's first render waits for its credit pages. Later than this, only the end is trimmed. */
const CREDITS_WAIT_MS = 1200
let creditsWaitMs = CREDITS_WAIT_MS

export function setCreditsWaitMsForTest(ms: number | null) {
  creditsWaitMs = ms ?? CREDITS_WAIT_MS
}
const PLAIN_SEEK = { offset: 0, smooth: false }
const CHROME_HIDE_MS = 4000
// Pages measured before a chapter's width is saved as the series' own.
const WIDTH_SAMPLES = 3
const NO_PAGES: ReadonlySet<number> = new Set()
const NO_AUTO_PAGES: AutoPages = { wanted: NO_PAGES, plain: NO_PAGES }
const NO_STRIP_RANGE: { pages: number[]; beyond: number } = { pages: [], beyond: 0 }
// A page turn this soon after moving to another chapter or the end screen is the tail of a double tap,
// a fling or a held key, and must not carry on through the next chapter boundary.
const CHAPTER_SETTLE_MS = 800
const FLUSH_WAIT_MS = 2000
/** How long a failed chapter-change write waits before its one retry. */
const FLUSH_RETRY_MS = 3000
// A screen step in continuous mode moves this share of the viewport, so the last lines read stay on
// screen at the top and the eye finds its place again.
const STRIP_STEP_SHARE = 0.85
// A step pressed while the last one is still gliding goes on from where that one is headed.
// Firefox smooth scrolls take ~750-850 ms, so the chain window covers that glide.
const STRIP_STEP_CHAIN_MS = 900
// Same-direction key/tap bounces within this window (e.g. mechanical switch chatter) are ignored
// so a single press cannot chain into a double jump before the first scroll even starts.
const STRIP_STEP_DEBOUNCE_MS = 90
const STRIP_BOTTOM_EPSILON = 2
/** How much of the screen Space and Page Down move within a tall page. */
const PAGE_SCROLL_SHARE = 0.9
const MAX_STRIP_HISTORY = 64

/**
 * Whether the chapter at `urls` reads as a webtoon, once known; undefined while the probe runs.
 * False whenever detection does not apply, so nothing waits on it.
 */
function useWebtoonGuess(
  urls: string[],
  active: boolean,
  from: number,
  sizes: ReaderManifest['pageSizes'],
): boolean | undefined {
  const cached = active && urls.length > 0 ? (webtoonFromSizes(sizes, from) ?? peekWebtoonGuess(urls, from)) : undefined
  const [guess, setGuess] = useState<{ urls: string[]; webtoon: boolean } | null>(null)
  useEffect(() => {
    if (!active || urls.length === 0 || cached !== undefined) return
    const controller = new AbortController()
    void probeWebtoon(urls, from, controller.signal).then((webtoon) => {
      if (!controller.signal.aborted) setGuess({ urls, webtoon })
    })
    return () => controller.abort()
  }, [urls, active, from, cached])
  if (!active) return false
  if (cached !== undefined) return cached
  return guess?.urls === urls ? guess.webtoon : undefined
}

/** Announces the page to screen readers, counted over the pages shown. */
function PageStatus({ pageNumber, pageCount }: { pageNumber: string; pageCount: number }) {
  return (
    <VisuallyHidden role="status" aria-live="polite">
      <Trans>
        Page {pageNumber} of {pageCount}
      </Trans>
    </VisuallyHidden>
  )
}

/**
 * The chromeless reader. Rendered outside the AppShell (see App.tsx) so it owns the whole
 * viewport, and always dark regardless of the theme preset, the same choice the Rewind overlay
 * makes, because page art has to sit on neutral black.
 */
export default function ReaderPage() {
  const { chapterId: param } = useParams()
  const chapterId = Number(param)
  const navigate = useNavigate()
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const {
    data: manifest,
    error,
    isLoading,
    isError,
    isFetching,
    refetch,
  } = useReaderManifest(chapterId)
  const back = useReaderBack(manifest?.seriesId)
  useHoldSeriesPage(manifest?.seriesId)
  useEffect(() => {
    if (manifest) noteReading(manifest.seriesId)
  }, [manifest])
  useDocumentTitle(manifest ? `${manifest.seriesTitle} - ${serverChapterLabel(manifest.label)}` : null)
  const { prefs, update, keepForSeries, selection, setSelection, source, autoProfileId, profiles } =
    useReaderPrefs(manifest, !isFetching && !isError)
  // A layout or fit picked by hand during this visit to the series. Webtoon detection only stands
  // in for a choice nobody made, so either one ends it for the series.
  const [handPicked, setHandPicked] = useState<{ seriesId: number; mode: boolean; fit: boolean } | null>(null)
  const picked = handPicked != null && handPicked.seriesId === manifest?.seriesId ? handPicked : null

  const [page, setPage] = useState(0)
  // Which half of a split wide page is up, in reading order. Progress only ever sees `page`.
  const [half, setHalf] = useState<0 | 1>(0)
  // Bumped on every *explicit* jump (resume, toolbar scrub, page-strip click, Home/End) so
  // ContinuousView knows to scroll. Plain page updates from its own scroll tracking don't touch
  // this: scrolling to match a page the user just scrolled to would fight the scroll itself.
  const [seekVersion, setSeekVersion] = useState(0)
  // Where on the target page continuous mode lands, and whether it scrolls there. Only a recap
  // skip asks for more than the top of the page, at once.
  const [seekAt, setSeekAt] = useState(PLAIN_SEEK)
  // The pages shown, read by every explicit jump so none lands on a credit page left out.
  const windowRef = useRef<PageWindow>({ first: 0, last: Number.MAX_SAFE_INTEGER })
  const seekToPage = useCallback((index: number, toHalf: 0 | 1 = 0, at = PLAIN_SEEK) => {
    setPage(clampToWindow(index, windowRef.current))
    setHalf(toHalf)
    setSeekAt(at)
    setSeekVersion((v) => v + 1)
  }, [])
  /** The chapter whose saved position has been applied; gates every progress write. */
  const [resumedFor, setResumedFor] = useState<number | null>(null)
  /** The chapter opened at its first page this visit, the only time a recap is offered. */
  const [startedFor, setStartedFor] = useState<number | null>(null)
  const [recap, setRecap] = useState<{ chapterId: number; phase: 'offer' | 'skipped' | 'done' } | null>(null)
  /**
   * Where to resume once this device's queued progress for the chapter is accounted for. Offline, a
   * queued row is newer than anything the manifest says, so it wins.
   */
  const [queued, setQueued] = useState<{ chapterId: number; resumePage: number; resumeOffset: number; finished: boolean } | null>(null)
  /**
   * Which edges this visit leaves credit pages out of. The start when they were known before the
   * first render, or arrived while the reader was still on the part they leave out; the end once
   * known (null until then), unless the reader is already past where it begins. `cut` is whether the
   * end may also cut the last page shown short, false when a late answer found the cut on screen.
   */
  const [creditsVisit, setCreditsVisit] = useState<{ chapterId: number; head: boolean; tail: boolean | null; cut?: boolean } | null>(
    null,
  )
  /** The chapter whose first render stopped waiting for its credit pages. */
  const [creditsWaited, setCreditsWaited] = useState<number | null>(null)
  /** The chapter whose hidden pages were shown again this visit. */
  const [creditsShown, setCreditsShown] = useState<number | null>(null)
  const [stripTracker] = useState(createStripTracker)
  const [resumedAt, setResumedAt] = useState<StripResume | null>(null)
  // Set just before navigating to a *previous* chapter: stepping backward off page 1 should land
  // on that chapter's last page, not wherever it was last resumed (page 1 for a completed one).
  const enterAtEndRef = useRef(false)
  const leavingRef = useRef(false)
  const lastTransitionRef = useRef(0)
  const rootRef = useRef<HTMLDivElement>(null)
  const { held, hold: holdPicture, release: releasePicture, opening, open: setOpening } = useHeldPicture(chapterId)
  const changingChapterRef = useRef(false)
  const mountedRef = useRef(true)
  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
    }
  }, [])
  // The chrome starts hidden and is summoned by a tap in the middle of the page: the art gets
  // the whole viewport until you ask for controls.
  const [chrome, setChrome] = useState(false)
  // One hold per source, so one letting go (the cursor leaving a bar) cannot release another
  // (the cursor arriving on the thumbnail strip).
  const [toolbarHeld, setToolbarHeld] = useState(false)
  const [stripHeld, setStripHeld] = useState(false)
  const [railHeld, setRailHeld] = useState(false)
  const chromeHeld = toolbarHeld || stripHeld || railHeld
  const [fullscreen, setFullscreen] = useState(false)
  const [stripOpen, setStripOpen] = useState(false)
  const [zoom, setZoom] = useState(1)
  const zoomFocus = useRef<{ x: number; y: number } | null>(null)
  const zoomAnimate = useRef(false)
  const [incognito, setIncognito] = useState(false)
  const [atEnd, setAtEnd] = useState(false)
  const [endChapter, setEndChapter] = useState<number | null>(null)
  /** The end screen came up from the toolbar's next chapter button, maybe mid-chapter, so leaving it finishes nothing by itself. */
  const [endEarly, setEndEarly] = useState(false)
  // The chapter this visit ran off the end of. Sticky, so "Stay here" and paging back cannot take
  // the completion back out of a write that has not gone out yet.
  const [finishedFor, setFinishedFor] = useState<number | null>(null)
  const [shortcutsOpen, setShortcutsOpen] = useState(false)
  const [tapZonesShown, setTapZonesShown] = useState(false)
  const [notesOpen, setNotesOpen] = useState(false)
  const [notesLoaded, setNotesLoaded] = useState(false)
  if (notesOpen && !notesLoaded) setNotesLoaded(true)
  const endMounted = useLinger(atEnd, reduceMotion() ? 0 : pacedMs(DUR.fast))
  const [surface, setSurface] = useState<HTMLDivElement | null>(null)
  const [autoScroll, setAutoScroll] = useState(false)
  const [autoScrollLevel, setAutoScrollLevel] = useAutoScrollLevel()
  // The thread an inbox link points at, tied to its chapter so paging on cannot carry it along.
  const [notesThread, setNotesThread] = useState<{ chapterId: number; rootId: number } | null>(null)
  const phoneSheet = usePhoneWidth()
  const [searchParams, setSearchParams] = useSearchParams()
  const notesParam = searchParams.get('notes')
  const pageParam = searchParams.get('page')
  // A link to one page (Last pages on the series page and Home) opens the chapter there instead of
  // at its saved place, once. From 1, as the strip labels pages.
  const askedPageRef = useRef<{ chapterId: number; page: number } | null>(null)
  // The chapter that opened at an asked page: that page is a look back, not a place to save.
  const [peekFor, setPeekFor] = useState<number | null>(null)

  const pageCount = manifest?.pageCount ?? 0
  const urls = usePageUrls(chapterId, pageCount, manifest?.pageVersion)
  const thumbs = usePageUrls(chapterId, pageCount, manifest?.pageVersion, true, stripOpen || chrome)
  const { wide, measure, pageWidth: pagedWidth, pageWidthSamples: pagedSamples } = usePageAspects(
    urls,
    manifest?.pageSizes,
  )
  const offline = useConnectivity() === 'offline'

  // Credit pages are left out as a window over the chapter's own page indexes (see creditWindow.ts).
  // Offline, or when the search fails, nothing is left out.
  const creditsWanted =
    prefs.hideCredits &&
    manifest?.chapterId === chapterId &&
    pageCount >= CREDITS_MIN_PAGES &&
    !offline &&
    !manifestServedOffline(chapterId)
  // An answer the server already stored comes with the manifest, so nothing waits for a search.
  const storedCredits = manifest?.chapterId === chapterId ? manifest.credits : null
  const { data: creditsFound, isError: creditsFailed } = useQuery({
    ...readerCreditsQuery(chapterId, manifest?.pageVersion),
    enabled: creditsWanted,
    initialData: storedCredits && manifest ? { ...storedCredits, pageVersion: manifest.pageVersion } : undefined,
  })
  const creditsPending = creditsWanted && creditsFound === undefined && !creditsFailed
  const creditsHeld = creditsPending && creditsWaited !== chapterId
  const visit = creditsVisit?.chapterId === chapterId ? creditsVisit : null
  const credits = creditsWanted && creditsShown !== chapterId ? creditsFound : undefined
  const pageWindow = useMemo(
    () => creditWindow(pageCount, credits, visit?.head ?? false, visit?.tail ?? false),
    [pageCount, credits, visit?.head, visit?.tail],
  )
  windowRef.current = pageWindow
  const { first, last } = pageWindow
  const shownCount = last - first + 1
  const hiddenCount = pageCount > 0 ? pageCount - shownCount : 0
  const shownUrls = useMemo(() => (first === 0 && last === urls.length - 1 ? urls : urls.slice(first, last + 1)), [urls, first, last])

  const autoWanted = prefs.autoWebtoon && prefs.mode !== 'vertical' && !picked?.mode && pageCount > 0
  const webtoon = useWebtoonGuess(urls, autoWanted, manifest?.resumePage ?? 0, manifest?.pageSizes)
  const autoVertical = autoWanted && webtoon === true
  const mode = autoVertical ? 'vertical' : prefs.mode
  // Only the strip can end part way down a page; the paged layouts show the last page whole.
  const lastCut = mode === 'vertical' ? tailCut(pageCount, credits, pageWindow, Boolean(visit?.tail && visit.cut !== false)) : 0
  // Fit height squeezes every slice of a strip to one screen; 1:1 is what the Webtoon profile uses.
  const fit = autoVertical && !picked?.fit && prefs.fit === 'height' ? 'original' : prefs.fit
  const view = useMemo<ReaderPrefs>(() => ({ ...prefs, mode, fit }), [prefs, mode, fit])

  // Chapters from another group or site come at another resolution; the fits that size pages from
  // their pixels draw every chapter against the width the series was first read at instead.
  const [stripWidth, setStripWidth] = useState<{ urls: string[]; width: number; samples: number } | null>(null)
  const onStripWidth = useCallback(
    (width: number, samples: number) =>
      setStripWidth((prev) =>
        prev?.urls === shownUrls && prev.width === width && prev.samples >= WIDTH_SAMPLES
          ? prev
          : { urls: shownUrls, width, samples },
      ),
    [shownUrls],
  )
  const [, setWidthSaves] = useState(0)
  const seriesWidth = manifest ? seriesPageWidth(manifest.seriesId, manifest.pageWidth) : null
  const strip = stripWidth?.urls === shownUrls ? stripWidth : null
  const chapterWidth = mode === 'vertical' ? (strip?.width ?? null) : pagedWidth
  const chapterSamples = mode === 'vertical' ? (strip?.samples ?? 0) : pagedSamples
  const widthSeries = manifest?.chapterId === chapterId ? manifest.seriesId : null
  const widthApplies = sizedByPixels(mode, fit)
  // A few pages first, so a credit or title page of its own size does not set the width.
  const widthSettled = chapterSamples >= Math.min(WIDTH_SAMPLES, shownCount)
  useEffect(() => {
    if (widthSeries == null || !widthApplies || seriesWidth != null || chapterWidth == null || !widthSettled) return
    saveSeriesPageWidth(widthSeries, chapterWidth)
    setWidthSaves((n) => n + 1)
  }, [widthSeries, widthApplies, seriesWidth, chapterWidth, widthSettled])
  const pagedScale =
    fit === 'original' && seriesWidth != null && pagedWidth != null ? (prefs.scale * seriesWidth) / pagedWidth : prefs.scale
  const edit = useCallback(
    (patch: Partial<ReaderPrefs>) => {
      const seriesId = manifest?.seriesId
      const layout = 'mode' in patch || 'fit' in patch
      if (seriesId != null && layout) {
        setHandPicked((current) => {
          const same = current?.seriesId === seriesId ? current : null
          return { seriesId, mode: Boolean(same?.mode) || 'mode' in patch, fit: Boolean(same?.fit) || 'fit' in patch }
        })
      }
      // Overriding what detection chose is a choice for this series. Kept on the profile or the
      // global defaults, detection would switch the next visit straight back.
      if (layout && autoVertical) {
        keepForSeries({ mode, fit, ...patch, autoWebtoon: false })
        return
      }
      update(patch)
    },
    [manifest, update, keepForSeries, autoVertical, mode, fit],
  )
  const splitting = mode === 'paged' && prefs.splitWide === 'split'
  // A half only means something while splitting, so a page reached any other way starts on the first.
  useEffect(() => {
    if (!splitting) setHalf(0)
  }, [splitting])
  const onStripPage = useCallback((index: number) => {
    setPage(index)
    setHalf(0)
  }, [])

  const { starts, setStart } = usePairStarts(chapterId, pageCount, !incognito)
  const pageSizes = manifest?.pageSizes
  const runs = useMemo(
    () => (mode === 'double' ? pairRuns(pageCount, wide, pageSizes, starts) : null),
    [mode, pageCount, wide, pageSizes, starts],
  )
  const spreads = useMemo(() => groupSpreads(pageCount, runs, first, last), [pageCount, runs, first, last])
  // The pages the shift would re-pair. A wide page, or a single one between two of them, has none.
  // Hidden credit pages do not count: a shift against one would change nothing on screen.
  const pairRun =
    runs?.find(
      (run) =>
        page >= run.start && page < run.end && Math.min(run.end, last + 1) - Math.max(run.start, first) > 1,
    ) ?? null
  const shiftPairs = () => {
    if (pairRun && !atEnd) setStart(pairRun, pairRun.shifted ? null : shiftedStart(pairRun, page))
  }
  const spreadIndex = useMemo(() => spreadIndexOf(spreads, page), [spreads, page])
  // `page` can be either page of a spread: a seek or a shifted pairing lands on the second one too.
  const shownFrom = spreads[spreadIndex]?.[0] ?? page
  // The position on record is the furthest page on screen.
  const shownTo = useMemo(() => Math.max(page, ...(spreads[spreadIndex] ?? [])), [spreads, spreadIndex, page])
  // "4-5" while a spread shows two pages, so the last spread can say it reached the final page.
  // Counted from the first page shown, like the total beside it.
  const pageNumber = shownTo > shownFrom ? `${shownFrom - first + 1}-${shownTo - first + 1}` : `${page - first + 1}`
  // The first half of a wide last page is not the end of the chapter: it completes once the second
  // half is up, so until then the position on record stops a page short.
  const heldBack = splitting && half === 0 && wide[shownTo] && shownTo >= last
  // The last page shown completes the chapter, as the real last page does: credit pages left out
  // after it are recorded as read past.
  const recordedTo = heldBack ? Math.max(0, shownTo - 1) : shownTo >= last ? Math.max(shownTo, pageCount - 1) : shownTo
  const ground = useReaderGround(prefs.background, urls, shownFrom, shownTo, mode === 'vertical')
  const cursorIdle = useIdleCursor(chromeHeld || shortcutsOpen || notesOpen)
  // A one-page chapter has no page before it, so the hold has to be sent as `completed: false`.
  const holdCompletion = heldBack && recordedTo >= pageCount - 1

  // list-state: bookmarks only mark pages; a failed load leaves the marks off and the reader works on.
  const { data: bookmarks, isLoading: bookmarksLoading } = useBookmarks(chapterId)
  const toggleBookmark = useToggleBookmark(chapterId)
  // A toggle cannot be replayed safely, so bookmarks wait for the connection.
  const bookmarkOffline = offline
  const bookmarkDisabled = bookmarkOffline || bookmarksLoading
  const bookmarkedPages = useMemo(
    () => new Set((bookmarks ?? []).map((b) => b.pageIndex)),
    [bookmarks],
  )
  const bookmarked = bookmarkedPages.has(page)

  // The preload window counts spreads, so double-page mode warms as many turns as single-page does.
  const preloadPages = useMemo(
    () =>
      mode === 'vertical' || prefs.preload <= 0
        ? []
        : spreads.slice(spreadIndex, spreadIndex + 1 + prefs.preload).flat(),
    [spreads, spreadIndex, mode, prefs.preload],
  )
  // The two spreads behind stay held as well, so turning back is as quick as turning forward.
  const heldPages = useMemo(
    () => (preloadPages.length === 0 ? [] : [...spreads.slice(Math.max(0, spreadIndex - 2), spreadIndex).flat(), ...preloadPages]),
    [preloadPages, spreads, spreadIndex],
  )
  usePreload(urls, heldPages, measure, (index, image) => {
    if (prefs.cropBorders) cropRegion(image)
    // A page on screen reports itself: read here, the ground would not know to take its colour.
    if (prefs.background === BACKGROUNDS.auto && (index < shownFrom || index > shownTo)) edgeOf(urls[index], image)
  })

  const current = manifest?.chapterId === chapterId ? manifest : undefined
  const chapterOpen = current !== undefined && resumedFor === chapterId
  const enhance = enhanceFor(prefs, manifest?.tier)

  // E jumps to Always and a second press goes back to the level it came from. Starting on Always,
  // there is nothing to go back to, so it goes Off.
  const enhanceBefore = useRef<{ seriesId: number; level: ReaderPrefs['enhance'] } | null>(null)
  useEffect(() => {
    if (prefs.enhance !== 'always') enhanceBefore.current = null
  }, [prefs.enhance])
  const toggleAlwaysEnhance = () => {
    const seriesId = manifest?.seriesId
    if (seriesId == null) return
    const before = enhanceBefore.current?.seriesId === seriesId ? enhanceBefore.current.level : null
    const level = prefs.enhance !== 'always' ? 'always' : (before ?? 'off')
    enhanceBefore.current = level === 'always' ? { seriesId, level: prefs.enhance } : null
    update({ enhance: level })
    const skipped = level !== 'off' && enhanceFor({ ...prefs, enhance: level }, manifest?.tier) === 'off'
    const message = skipped
      ? t`Enhance is set, but stays off for this chapter because of its quality.`
      : level === 'always'
        ? t`Enhance: Always`
        : level === 'auto'
          ? t`Enhance: Auto`
          : t`Enhance: Off`
    notifications.update({ id: 'reader-enhance', message, autoClose: 1500 })
  }
  const enhanceMethod = effectiveEnhanceMethod(prefs, current?.enhanceServer?.default)
  const serverModel = current
    ? serverModelFor(enhance, enhanceMethod, current.enhanceServer, offline || manifestServedOffline(chapterId))
    : null
  // The strip sizes its own range from the pages' pixels, so the server follows it there.
  const [measuredRange, setMeasuredRange] = useState({ chapterId, ...NO_STRIP_RANGE })
  const onEnhanceRange = useCallback(
    (_pages: number[], beyond: number, server: number[]) => setMeasuredRange({ chapterId, pages: server, beyond }),
    [chapterId],
  )
  // The last chapter's range stays until this one's strip has measured itself.
  const stripRange = measuredRange.chapterId === chapterId ? measuredRange : NO_STRIP_RANGE
  const enhanceWindow = useMemo(() => {
    if (!serverModel) return []
    if (mode !== 'vertical') return preloadPages.length > 0 ? preloadPages : (spreads[spreadIndex] ?? [])
    return stripRange.pages
  }, [serverModel, mode, preloadPages, spreads, spreadIndex, stripRange])
  // A window that runs past the last page carries on into the next chapter's first pages.
  const nextChapterId = current?.nextChapterId ?? null
  const beyondEnd =
    !serverModel || nextChapterId == null || resumedFor !== chapterId
      ? 0
      : mode === 'vertical'
        ? stripRange.beyond
        : prefs.preload > 0
          ? Math.max(0, spreadIndex + 1 + prefs.preload - spreads.length) * (mode === 'double' ? 2 : 1)
          : 0
  // With Whole chapter on, the server queues every page of the next chapter behind this one.
  const wholeNext = prefs.enhanceWholeChapter && serverModel !== null && resumedFor === chapterId
  const enhanceNext = useMemo(
    () =>
      nextChapterId != null && (beyondEnd > 0 || wholeNext)
        ? { chapterId: nextChapterId, pages: Array.from({ length: beyondEnd }, (_, index) => index) }
        : null,
    [nextChapterId, beyondEnd, wholeNext],
  )
  // On `auto` the server is asked only for pages a view has measured as wanted.
  const [autoPages, setAutoPages] = useState<AutoPages>(NO_AUTO_PAGES)
  const onStretched = useCallback((wanted: ReadonlySet<number>, plain: ReadonlySet<number>) => setAutoPages({ wanted, plain }), [])
  const wholeFrom = mode === 'vertical' ? page : (spreads[spreadIndex]?.[0] ?? page)
  const enhanceWhole = useMemo(
    () =>
      !current || resumedFor !== chapterId
        ? undefined
        : prefs.enhanceWholeChapter && serverModel
          ? { from: wholeFrom, pageCount }
          : null,
    [current, resumedFor, chapterId, prefs.enhanceWholeChapter, serverModel, wholeFrom, pageCount],
  )
  const server = useServerEnhance(
    chapterId,
    serverModel,
    enhanceWindow,
    current?.pageVersion,
    enhance === 'auto' ? autoPages : null,
    enhanceNext,
    enhanceWhole,
  )

  const serverStates = server?.states
  const enhancedPages = useMemo(
    () =>
      serverStates
        ? new Set([...serverStates].filter(([, state]) => state === 'ready').map(([index]) => index))
        : undefined,
    [serverStates],
  )
  const upscalingPages = useMemo(
    () =>
      serverStates
        ? new Set([...serverStates].filter(([, state]) => state === 'working').map(([index]) => index))
        : undefined,
    [serverStates],
  )
  const onScreen = useMemo(
    () => (atEnd ? [] : mode === 'vertical' ? [page] : (spreads[spreadIndex] ?? [page])),
    [atEnd, mode, page, spreads, spreadIndex],
  )
  const enhancePhase = useEnhancePhase(server, onScreen)

  const tone = useMemo(() => toneFilter(prefs), [prefs])
  // Paused whenever something sits over the page; the chrome hides itself after a few seconds, so a
  // tap in the middle is a pause that lets go on its own.
  const autoScrolling = autoScroll && mode === 'vertical' && !atEnd && !chrome && !shortcutsOpen && !notesOpen
  useWakeLock(prefs.keepAwake, autoScrolling)

  const invalidateProgress = useCallback(
    (seriesId: number) => {
      invalidateKeys(queryClient, [
        ['reader-progress', seriesId],
        ['reader-continue', seriesId],
        ['chapters', seriesId, 'summary'],
        'series',
        ['home', 'reading'],
        'progress',
        'stats',
      ])
      // Reading days decide what Automatic picks for the series cards. Marked stale only, so the
      // cards pick it up on the next page instead of refetching on every flush here.
      void queryClient.invalidateQueries({ queryKey: ['settings', 'ui'], refetchType: 'none' })
    },
    [queryClient],
  )
  const seriesId = manifest?.seriesId
  const onFlushed = useCallback(() => {
    if (seriesId != null) invalidateProgress(seriesId)
  }, [seriesId, invalidateProgress])

  // The position writer stays off until the chapter has resumed. `page` is 0 until then, and
  // writing that would overwrite the saved position with page 1, the very thing being resumed to.
  const tracking = resumedFor === manifest?.chapterId && !incognito
  const finished = finishedFor != null && finishedFor === manifest?.chapterId
  // Held back until this chapter's own resume has landed, so the warm-up never competes with the
  // pages being opened. A preload of 0 switches off warming the next chapter too.
  const nearEnd =
    atEnd ||
    (pageCount > 0 &&
      (mode === 'vertical'
        ? page >= last + 1 - WARM_NEXT_WITHIN
        : spreadIndex >= spreads.length - WARM_NEXT_WITHIN))
  // What the end screen adds below its centred heading, loaded while the last pages are up so it opens
  // whole instead of growing and re-centring when they land: the chapter's notes (a chapter with none
  // needs no list) and, with no next chapter, when the next one is likely.
  useChapterNotes(manifest?.chapterId ?? 0, nearEnd && (manifest?.noteCount ?? 0) > 0)
  useSeriesOutlook(manifest?.seriesId ?? 0, nearEnd && manifest != null && manifest.nextChapterId == null)
  useWarmChapter(
    manifest?.nextChapterId ?? null,
    resumedFor === manifest?.chapterId && nearEnd && prefs.preload > 0,
    Math.max(2, prefs.preload),
  )

  // Recaps are looked for in Continuous only, where webtoons are read, and only for a chapter
  // opened at its start. The search decodes pages on the server, so the next chapter's is asked
  // for while this one ends.
  const recapWanted =
    mode === 'vertical' &&
    manifest != null &&
    startedFor === manifest.chapterId &&
    manifest.previousChapterId != null
  const { data: recapFound } = useQuery({ ...readerRecapQuery(chapterId), enabled: recapWanted })
  const recapEnd = useMemo(
    () =>
      recapWanted && recapFound?.page != null && recapFound.page < pageCount
        ? { page: recapFound.page, offset: recapFound.offset ?? 0 }
        : null,
    [recapWanted, recapFound, pageCount],
  )
  const recapAhead =
    mode === 'vertical' && resumedFor === manifest?.chapterId && nearEnd ? (manifest?.nextChapterId ?? null) : null
  useEffect(() => {
    if (recapAhead != null) void queryClient.prefetchQuery(readerRecapQuery(recapAhead))
  }, [recapAhead, queryClient])
  // The next chapter's credit pages are asked for once this one's are known, so it opens without
  // waiting: on a cold server the search takes longer than reading a short chapter.
  const creditsAhead =
    prefs.hideCredits && !offline && resumedFor === manifest?.chapterId && !creditsPending
      ? (manifest?.nextChapterId ?? null)
      : null
  useEffect(() => {
    if (creditsAhead != null) void prefetchReaderCredits(queryClient, creditsAhead)
  }, [creditsAhead, queryClient])
  const recapPhase = recap?.chapterId === chapterId ? recap.phase : null
  const skipRecap = useCallback(
    (smooth: boolean) => {
      if (recapEnd) seekToPage(recapEnd.page, 0, { offset: recapEnd.offset, smooth })
    },
    [recapEnd, seekToPage],
  )
  useEffect(() => {
    if (!recapEnd || recapPhase !== null) return
    if (page > recapEnd.page || (page === recapEnd.page && page !== first)) {
      setRecap({ chapterId, phase: 'done' })
    } else if (prefs.autoSkipRecap && page === first) {
      skipRecap(false)
      setRecap({ chapterId, phase: 'skipped' })
    } else {
      setRecap({ chapterId, phase: 'offer' })
    }
  }, [recapEnd, recapPhase, page, first, prefs.autoSkipRecap, chapterId, skipRecap])
  // Scrolling past the recap by hand retires the offer. Its end can sit partway down a tall slice.
  const recapSettled = useSettledOffset(stripTracker, mode === 'vertical' && recapPhase === 'offer', chapterId)
  const pastRecap =
    recapEnd != null &&
    (page > recapEnd.page ||
      (page === recapEnd.page && recapSettled?.page === page && recapSettled.offset >= recapEnd.offset - 0.01))
  useEffect(() => {
    if (recapPhase === 'offer' && pastRecap) setRecap({ chapterId, phase: 'done' })
  }, [recapPhase, pastRecap, chapterId])
  useEffect(() => {
    if (recapPhase !== 'skipped') return
    const timer = setTimeout(() => setRecap({ chapterId, phase: 'done' }), RECAP_SKIPPED_MS)
    return () => clearTimeout(timer)
  }, [recapPhase, chapterId])
  // Lives here rather than inside the progress hook so a chapter change can hand its banked
  // seconds to the same flush that writes the position out.
  // On a phone the notes sheet covers the page, so nothing is being read while it is up.
  const clock = useReadingClock(tracking, notesOpen && phoneSheet, autoScrolling)
  const stripOffset = useStripOffset(stripTracker, mode === 'vertical' && tracking && !finished, chapterId, recordedTo, resumedAt)
  const { settle: settleProgress, rebase: rebaseProgress, holding: holdingProgress } = useReaderProgress(
    manifest?.chapterId,
    manifest?.seriesId,
    finished ? pageCount - 1 : recordedTo,
    pageCount,
    finished || (holdCompletion ? false : undefined),
    tracking,
    clock,
    onFlushed,
    stripOffset,
    () => liveStripOffset(stripTracker, finished ? pageCount - 1 : recordedTo, stripOffset),
    peekFor !== null && peekFor === manifest?.chapterId,
  )

  /**
   * Before resuming, lets the chapter's queued offline progress reach the server (briefly). While
   * offline, whatever is still waiting is folded in. Online it is left to the replay: the server
   * keeps a queued completion that arrives stale unless the chapter was marked unread since.
   */
  useEffect(() => {
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId === manifest.chapterId) return
    let cancelled = false
    const opened = manifest
    void (async () => {
      const { rows, sent } = await settleQueuedProgress(opened.chapterId)
      let base: ReaderManifest = opened
      // What went out changed the server's copy since this manifest was fetched.
      if (sent) {
        const fresh = await api<ReaderManifest>(`/reader/chapter/${opened.chapterId}`).catch(() => null)
        if (fresh && !cancelled) {
          base = fresh
          queryClient.setQueryData(['reader-manifest', opened.chapterId], fresh)
        }
      }
      if (cancelled) return
      const waiting = getConnectivity() === 'offline' ? rows : []
      const resumePage = waiting.reduce((furthest, row) => Math.max(furthest, row.pageIndex), base.resumePage)
      setQueued({
        chapterId: opened.chapterId,
        resumePage,
        resumeOffset: resumeOffsetOf(waiting, resumePage, base),
        finished: waiting.some((row) => row.completed),
      })
    })()
    return () => {
      cancelled = true
    }
  }, [manifest, isFetching, isError, resumedFor, queued, queryClient])

  /**
   * Resume where the chapter was left off, once per chapter, and only off a freshly fetched
   * manifest. React Query serves the cached one first on a reopen, and its `resumePage` is a
   * snapshot from the previous visit: applying it would jump to page 1 and then save that.
   */
  useEffect(() => {
    // A failed refetch leaves the cached manifest in place, and its resumePage is the previous
    // visit's snapshot: resuming from it would start writing that position back.
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId !== manifest.chapterId) return
    if (creditsHeld) return
    setResumedFor(manifest.chapterId)
    setQueued(null)
    const toEnd = enterAtEndRef.current
    enterAtEndRef.current = false
    // Credit pages known by now are left out from the start; ones that arrive later trim only the end.
    const found = creditsWanted ? creditsFound : undefined
    setCreditsVisit({ chapterId: manifest.chapterId, head: found !== undefined, tail: found !== undefined ? true : null, cut: true })
    setCreditsShown(null)
    setCreditsWaited(null)
    const shown = creditWindow(manifest.pageCount, found, true, true)
    const lastPage = Math.max(0, manifest.pageCount - 1)
    const asked = askedPageRef.current?.chapterId === manifest.chapterId ? askedPageRef.current.page : null
    if (asked !== null) askedPageRef.current = null
    // Turning back into a chapter lands on its last page: a look back too, so turning forward again
    // without moving inside it does not complete it.
    setPeekFor(asked !== null || toEnd ? manifest.chapterId : null)
    const stored =
      asked !== null ? Math.min(asked, lastPage) : queued.resumePage <= lastPage ? Math.max(0, queued.resumePage) : 0
    // A position inside a run of pages left out opens at the nearest page shown.
    const saved = clampToWindow(stored, shown)
    const resumed = asked === null && !toEnd && saved === queued.resumePage ? queued.resumeOffset : 0
    const fromStart = !toEnd && saved === shown.first && stored <= shown.first && resumed === 0
    // Opened at its first page shown, the strip starts below a banner fused into the top of it. A
    // position inside a banner cut from the bottom of the last page shown opens at the cut.
    const cut = !toEnd && found && saved === shown.last ? tailCut(manifest.pageCount, found, shown, true) : 0
    const offset = clampToCut(fromStart && found ? found.headOffset : resumed, cut)
    seekToPage(toEnd ? shown.last : saved, 0, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
    setResumedAt({ chapterId: manifest.chapterId, page: saved, offset })
    setStartedFor(fromStart ? manifest.chapterId : null)
    setZoom(1)
    zoomAnimate.current = false
    setAtEnd(false)
    // A completion still in the queue rides along on this visit's own writes, as if finished here.
    setFinishedFor(queued.finished ? manifest.chapterId : null)
    leavingRef.current = false
    if (changingChapterRef.current) lastTransitionRef.current = Date.now()
    changingChapterRef.current = false
  }, [manifest, isFetching, isError, resumedFor, queued, seekToPage, creditsHeld, creditsWanted, creditsFound])

  // The chapter asked for could not be opened, so the resume above never runs. Its page links back into
  // the chapter this reader still has resumed, where the next page turn has to work again.
  useEffect(() => {
    if (!isError || resumedFor === chapterId) return
    leavingRef.current = false
    enterAtEndRef.current = false
    changingChapterRef.current = false
  }, [isError, resumedFor, chapterId])

  // The first render waits for the credit pages only so long.
  useEffect(() => {
    if (!creditsPending || resumedFor === chapterId) return
    const timer = setTimeout(() => setCreditsWaited(chapterId), creditsWaitMs)
    return () => clearTimeout(timer)
  }, [creditsPending, resumedFor, chapterId])

  /** Lands explicitly where the reader already is, so a strip whose pages change keeps its place. */
  const holdPlace = useCallback(() => {
    const place = stripTracker.get()
    const offset = mode === 'vertical' && place?.page === page ? place.offset : 0
    seekToPage(page, half, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
  }, [stripTracker, mode, page, half, seekToPage])

  /**
   * Whether the line a late answer would cut the last page shown at is already above the bottom of the
   * screen: the reader is looking at the banner, so the strip is not shortened under them.
   */
  const cutOnScreen = useCallback(
    (trimmed: PageWindow) => {
      const cut = mode === 'vertical' ? tailCut(pageCount, credits, trimmed, true) : 0
      if (cut <= 0 || !surface) return false
      const image = surface.querySelector<HTMLElement>(`.reader-continuous img[data-page="${trimmed.last - first}"]`)
      if (!image) return false
      const box = image.getBoundingClientRect()
      return box.height > 0 && box.top + box.height * (1 - cut) < surface.getBoundingClientRect().bottom
    },
    [mode, pageCount, credits, surface, first],
  )

  // Credit pages that arrive after the chapter opened still skip the start while the reader is on
  // the part it leaves out, landing where an answer known on opening would have. The end is trimmed
  // unless the reader is already past where it begins.
  useEffect(() => {
    if (!visit || visit.tail !== null || !credits) return
    const fromStart = startedFor === chapterId
    const place = stripTracker.get()
    const above = place?.page === page ? place.offset : 0
    const inBanner = fromStart && mode === 'vertical' && page === credits.headPages && above < credits.headOffset
    const head = visit.head || page < credits.headPages || inBanner
    const trimmed = creditWindow(pageCount, credits, head, true)
    const tail = shownTo <= trimmed.last
    setCreditsVisit({ ...visit, head, tail, cut: tail && !cutOnScreen(trimmed) })
    if (head && !visit.head) {
      const offset = fromStart ? credits.headOffset : 0
      rebaseProgress()
      setResumedAt({ chapterId, page: credits.headPages, offset })
      seekToPage(credits.headPages, 0, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
    } else if (tail) holdPlace()
  }, [visit, credits, shownTo, pageCount, holdPlace, startedFor, chapterId, stripTracker, page, mode, rebaseProgress, seekToPage, cutOnScreen])

  // Turning the setting back on mid-chapter can leave the reader on a page no longer shown.
  useEffect(() => {
    if (resumedFor === chapterId && !atEnd && (page < first || page > last)) seekToPage(page)
  }, [resumedFor, chapterId, atEnd, page, first, last, seekToPage])

  const showCredits = useCallback(() => {
    setCreditsShown(chapterId)
    // The jump below must not be held to the window that is going away.
    windowRef.current = creditWindow(pageCount, undefined, false, false)
    if (page === first && first > 0) seekToPage(0)
    else holdPlace()
  }, [chapterId, page, first, pageCount, seekToPage, holdPlace])

  // An inbox link names a thread. It is read once and then dropped from the address, or paging to
  // the next chapter (this component stays mounted) would open the panel again.
  useEffect(() => {
    if (notesParam === null) return
    const rootId = Number(notesParam)
    if (Number.isInteger(rootId) && rootId > 0) {
      setNotesThread({ chapterId, rootId })
      setNotesOpen(true)
    }
    setSearchParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('notes')
        return next
      },
      { replace: true },
    )
  }, [notesParam, chapterId, setSearchParams])

  useEffect(() => {
    if (pageParam === null) return
    const page = Number(pageParam)
    if (Number.isInteger(page) && page >= 1) askedPageRef.current = { chapterId, page: page - 1 }
    setSearchParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('page')
        return next
      },
      { replace: true },
    )
  }, [pageParam, chapterId, setSearchParams])

  // Captured so it runs before the reader's own Escape, which leaves for the series page. The
  // shortcut sheet sits above the notes and takes Escape first. In a text field Escape only leaves
  // the field, and a composer holding unsaved text keeps the panel open.
  useEffect(() => {
    if (!notesOpen || shortcutsOpen) return
    const onEscape = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing) return
      event.preventDefault()
      const panel = document.querySelector<HTMLElement>('.notes-dropdown-fixed, .notes-drawer')
      if (!notesEscapeCloses(event, panel)) return
      setNotesOpen(false)
      setNotesThread(null)
    }
    window.addEventListener('keydown', onEscape, true)
    return () => window.removeEventListener('keydown', onEscape, true)
  }, [notesOpen, shortcutsOpen])

  const notedPageSet = useMemo(() => new Set(manifest?.notedPages ?? []), [manifest?.notedPages])

  // Own the viewport: no page scrolling behind the reader, and always-dark chrome.
  useEffect(() => {
    document.body.classList.add('reader-open')
    return () => document.body.classList.remove('reader-open')
  }, [])

  // Auto-hide, unless the toolbar is holding it open (cursor over a bar, or a menu is up):
  // yanking the controls out from under an open settings popover would close it mid-click.
  useEffect(() => {
    if (!chrome || chromeHeld) return
    const timer = setTimeout(() => setChrome(false), CHROME_HIDE_MS)
    return () => clearTimeout(timer)
  }, [chrome, chromeHeld, page])

  useEffect(() => {
    const onChange = () => setFullscreen(Boolean(document.fullscreenElement))
    document.addEventListener('fullscreenchange', onChange)
    return () => {
      document.removeEventListener('fullscreenchange', onChange)
      // Leaving the reader must not leave the whole app fullscreen.
      if (document.fullscreenElement) void document.exitFullscreen().catch(() => {})
    }
  }, [])

  const toggleFullscreen = useCallback(() => {
    // iPhone Safari has no element fullscreen; the method is missing there, not just rejected.
    if (!document.fullscreenEnabled) return
    if (document.fullscreenElement) {
      void document.exitFullscreen().catch(() => {})
    } else {
      void document.documentElement.requestFullscreen().catch(() => {})
    }
  }, [])

  // The end screen's own read of what comes next, so the forward key follows a chapter that landed after open.
  const { data: ending } = useReaderEnding(manifest?.seriesId, chapterId, atEnd)

  /**
   * Moves to another chapter, flushing the current position first. `complete` is passed
   * explicitly on a forward exit so leaving the last page counts as read even when the
   * debounced write hasn't fired yet.
   */
  const goToChapter = useCallback(
    async (target: number | null, complete: boolean, toEnd = false) => {
      if (target === null || leavingRef.current) return
      leavingRef.current = true
      enterAtEndRef.current = toEnd
      if (manifest) {
        const back = target === manifest.previousChapterId
        const label = [ending, manifest].find((from) => from?.nextChapterId === target)?.nextChapterLabel ?? null
        const { seriesTitle, seriesCoverUrl: coverUrl } = manifest
        setOpening({ chapterId: target, label, back, seriesTitle, coverUrl })
      }
      // Same gate as the position writer: before the resume lands, `page` is 0 and not a position.
      // A chapter still held where it was opened (an asked page, or its end after turning back into
      // it) is left without a write, so passing through it never completes it.
      const held = holdingProgress()
      if (manifest && tracking && (finished || !held)) {
        const done = complete || finished
        // Banked time belongs to the chapter being left, and the next chapter's clock starts
        // from nothing, so it has to go out with this write or it is lost.
        const seconds = clock.take()
        const { chapterId: leftId, seriesId } = manifest
        const at = done ? pageCount - 1 : recordedTo
        // Where in a tall slice the reader left it, or going back a chapter would reopen it at the slice's top.
        const offset = done ? undefined : liveStripOffset(stripTracker, recordedTo, stripOffset)
        // Navigation waits for the write only up to a short grace period: a hung save must not
        // freeze the page turn. The chain keeps running after navigating, so the position still
        // lands, and settle-then-flush stays in order.
        const flushed = (async () => {
          await settleProgress()
          const completed = done || (holdCompletion ? false : undefined)
          // Nothing resends this write once the reader has moved on, so a failure (a Wi-Fi blip, a
          // server restart) gets one more try. Without the seconds, which may have been counted.
          await flushProgress(leftId, seriesId, at, completed, seconds, pageCount, offset).catch(async (error: unknown) => {
            if (!worthResending(error)) return
            await new Promise((resolve) => setTimeout(resolve, FLUSH_RETRY_MS))
            await flushProgress(leftId, seriesId, at, completed, undefined, pageCount, offset).catch(() => {})
          })
          invalidateProgress(seriesId)
        })()
        await Promise.race([flushed, new Promise((resolve) => setTimeout(resolve, FLUSH_WAIT_MS))])
      }
      // Left the reader during the grace wait (Escape, browser back): do not pull the user back in.
      if (!mountedRef.current) return
      // ReaderPage stays mounted across /read/:chapterId changes, so a manifest cached from an
      // earlier visit to `target` would otherwise be served as-is (staleTime is Infinity) with its
      // now-stale resumePage. Drop it so the coming mount always fetches fresh.
      queryClient.removeQueries({ queryKey: ['reader-manifest', target] })
      changingChapterRef.current = true
      if (mode !== 'vertical') holdPicture(target, rootRef.current)
      navigate(`/read/${target}`, { replace: true })
    },
    [
      manifest,
      navigate,
      recordedTo,
      holdCompletion,
      pageCount,
      queryClient,
      invalidateProgress,
      tracking,
      clock,
      finished,
      settleProgress,
      holdingProgress,
      stripTracker,
      stripOffset,
      mode,
      holdPicture,
      ending,
      setOpening,
    ],
  )

  const zoomIn = useCallback(() => {
    setZoom((z) => {
      const next = Math.min(ZOOM_MAX, z + ZOOM_STEP)
      if (next !== z) zoomAnimate.current = true
      return next
    })
  }, [])
  const zoomOut = useCallback(() => {
    setZoom((z) => {
      const next = Math.max(1, z - ZOOM_STEP)
      if (next !== z) zoomAnimate.current = true
      return next
    })
  }, [])
  const zoomReset = useCallback(() => {
    setZoom((z) => {
      if (z !== 1) zoomAnimate.current = true
      return 1
    })
  }, [])

  const endNextId = ending ? ending.nextChapterId : (manifest?.nextChapterId ?? null)

  const reachEnd = useCallback(() => {
    lastTransitionRef.current = Date.now()
    setAtEnd(true)
    setEndEarly(false)
    if (manifest) setEndChapter(manifest.chapterId)
    if (manifest && tracking && !holdingProgress()) setFinishedFor(manifest.chapterId)
  }, [manifest, tracking, holdingProgress])

  // Chapters missing between this one and the next on disk. Running off the last page then stops at
  // the end screen even with auto-advance on, or the reader lands two chapters on without noticing.
  const skipsAhead = skippedChapters(manifest?.number, manifest?.nextChapterNumber, manifest?.passedOverOnDisk) !== null
  const advances = prefs.autoNextChapter && !skipsAhead

  const settling = useCallback(() => Date.now() - lastTransitionRef.current < CHAPTER_SETTLE_MS, [])

  // Skipping ahead is not finishing: only leaving from the last page counts as read.
  const leavesFinished = recordedTo >= pageCount - 1 && !holdCompletion

  const openFromEnd = useCallback(
    (target: number | null) => void goToChapter(target, !endEarly || leavesFinished),
    [goToChapter, endEarly, leavesFinished],
  )

  /** The toolbar's next chapter button: the end screen first when it would skip chapters, from any page. */
  const toolbarNextChapter = () => {
    if (atEnd) {
      if (!settling()) openFromEnd(endNextId)
      return
    }
    if (!skipsAhead) {
      void goToChapter(manifest?.nextChapterId ?? null, leavesFinished)
      return
    }
    lastTransitionRef.current = Date.now()
    // "Stay here" remounts the pages, which land on the last seek.
    holdPlace()
    setChrome(false)
    setEndEarly(true)
    setEndChapter(chapterId)
    setAtEnd(true)
  }

  const next = useCallback(() => {
    // On the end screen the forward key is the "second press" it asks for.
    if (atEnd) {
      if (settling()) return
      openFromEnd(endNextId)
      return
    }
    if (splitting && half === 0 && wide[page]) {
      setHalf(1)
      return
    }
    const nextSpread = spreads[spreadIndex + 1]
    if (nextSpread) {
      seekToPage(nextSpread[0])
      return
    }
    if (manifest?.nextChapterId == null) {
      reachEnd()
      return
    }
    // Auto-advance means what it says: the page turn off the last page lands in the next chapter.
    // With it off, or with chapters missing in between, an interstitial instead: the chapter ends
    // where you asked it to, and the jump is a deliberate second press.
    if (settling()) return
    if (advances) void goToChapter(manifest.nextChapterId, true)
    else reachEnd()
  }, [
    atEnd,
    endNextId,
    openFromEnd,
    spreads,
    spreadIndex,
    manifest,
    advances,
    goToChapter,
    seekToPage,
    reachEnd,
    settling,
    splitting,
    half,
    wide,
    page,
  ])

  /** Continuous mode's equivalent of `next()` hitting the chapter boundary: no spreads to check,
   *  the strip only ever has one more chapter to reach for. */
  const continuousPastEnd = useCallback(() => {
    if (settling()) return false
    if (manifest?.nextChapterId == null || !advances) {
      reachEnd()
      return false
    }
    void goToChapter(manifest.nextChapterId, true)
    return true
  }, [manifest, advances, goToChapter, reachEnd, settling])

  const previous = useCallback(() => {
    if (atEnd) {
      setAtEnd(false)
      return
    }
    if (splitting && half === 1) {
      setHalf(0)
      return
    }
    const previousSpread = spreads[spreadIndex - 1]
    if (previousSpread) {
      // Stepping back onto a split page lands on the half read last.
      seekToPage(previousSpread[0], splitting && wide[previousSpread[0]] ? 1 : 0)
    } else if (manifest?.previousChapterId != null && !settling()) {
      void goToChapter(manifest.previousChapterId, false, true)
    }
  }, [spreads, spreadIndex, manifest, goToChapter, atEnd, seekToPage, settling, splitting, half, wide])

  /** Continuous mode's page turn: about a screen down or up, or on into the next or previous chapter at either end. */
  const stripStep = useRef<{
    from: number
    top: number
    fromAnchor: StripAnchor | null
    topAnchor: StripAnchor | null
    at: number
    max: number
    width: number
    height: number
    direction: 1 | -1
    eventTimeStamp?: number
  } | null>(null)
  type StripHistoryStop = { anchor: StripAnchor | null; y: number; max: number }
  const stripHistory = useRef<{ back: StripHistoryStop[]; forward: StripHistoryStop[] }>({ back: [], forward: [] })
  const clearStripStep = useCallback(() => {
    stripStep.current = null
    stripHistory.current.back.length = 0
    stripHistory.current.forward.length = 0
  }, [])
  useEffect(() => {
    clearStripStep()
  }, [clearStripStep, surface, shownUrls, seekVersion, zoom, fit, prefs.scale, prefs.pageGap, prefs.maxWidth, lastCut, prefs.adaptiveScroll, autoScroll, atEnd])
  useEffect(() => {
    if (!surface) return
    surface.addEventListener('wheel', clearStripStep, { passive: true })
    surface.addEventListener('touchmove', clearStripStep, { passive: true })
    return () => {
      surface.removeEventListener('wheel', clearStripStep)
      surface.removeEventListener('touchmove', clearStripStep)
    }
  }, [surface, clearStripStep])

  const stepStrip = useCallback(
    (direction: 1 | -1, trigger: TurnTrigger = { source: 'other' }) => {
      if (!surface) return
      const { clientHeight: height, clientWidth: width, scrollTop } = surface
      const max = surface.scrollHeight - height
      const now = performance.now()
      const last = stripStep.current
      const resolveStop = (anchor: StripAnchor | null, savedTop: number, savedMax: number): number | null => {
        if (anchor) {
          const resolved = stripTracker.resolveAnchor?.(anchor) ?? null
          return resolved === null ? null : Math.max(0, Math.min(max, resolved))
        }
        return savedMax === max ? Math.max(0, Math.min(max, savedTop)) : null
      }
      const sameViewport = Boolean(last && last.height === height && last.width === width)
      const liveLastFrom = sameViewport ? resolveStop(last!.fromAnchor, last!.from, last!.max) : null
      const liveLastTop = sameViewport ? resolveStop(last!.topAnchor, last!.top, last!.max) : null
      const sameLayout = sameViewport && liveLastFrom !== null && liveLastTop !== null
      const arrived = sameLayout && Math.abs(scrollTop - liveLastTop!) <= STRIP_BOTTOM_EPSILON
      const sameEvent =
        last &&
        last.direction === direction &&
        trigger.timeStamp !== undefined &&
        last.eventTimeStamp !== undefined &&
        trigger.timeStamp === last.eventTimeStamp
      const bounced =
        last &&
        last.direction === direction &&
        !arrived &&
        now - last.at < STRIP_STEP_DEBOUNCE_MS
      if (sameEvent || bounced) {
        if (isAdaptiveDebugEnabled()) {
          adaptiveDebug.recordEvent('step-debounced', {
            direction,
            msSinceLast: Math.round((now - last!.at) * 10) / 10,
            sameEvent: Boolean(sameEvent),
            bounced: Boolean(bounced),
            trigger,
            lastEventTimeStamp: last!.eventTimeStamp ?? null,
          })
        }
        return
      }
      const chained = sameLayout && now - last!.at < STRIP_STEP_CHAIN_MS &&
        scrollTop >= Math.min(liveLastFrom!, liveLastTop!) - STRIP_BOTTOM_EPSILON &&
        scrollTop <= Math.max(liveLastFrom!, liveLastTop!) + STRIP_BOTTOM_EPSILON
      const from = chained ? liveLastTop! : scrollTop
      if (direction > 0 && from >= max - STRIP_BOTTOM_EPSILON) {
        clearStripStep()
        continuousPastEnd()
        return
      }
      if (direction < 0 && from <= 0) {
        clearStripStep()
        if (manifest?.previousChapterId != null && !settling()) void goToChapter(manifest.previousChapterId, false, true)
        return
      }
      if (!(arrived || chained)) {
        stripHistory.current.back.length = 0
        stripHistory.current.forward.length = 0
      }
      const debug = isAdaptiveDebugEnabled()
      const beforeTopAnchor = debug ? anchorAtY(surface, scrollTop, first) : null
      const beforeBottomAnchor = debug ? anchorAtY(surface, scrollTop + height, first) : null
      const fallback = Math.min(max, Math.max(0, from + direction * height * STRIP_STEP_SHARE))
      let historyTarget: number | undefined
      if (prefs.adaptiveScroll && (arrived || chained)) {
        const popStack = direction < 0 ? stripHistory.current.back : stripHistory.current.forward
        const entry = popStack.pop()
        if (entry) {
          const resolved = resolveStop(entry.anchor, entry.y, entry.max)
          if (resolved !== null && (resolved - from) * direction > STRIP_BOTTOM_EPSILON) {
            historyTarget = resolved
          } else {
            popStack.length = 0
          }
        }
      }
      const reversing = historyTarget !== undefined
      if (debug) adaptiveDebug.takeLastGutterPlan()
      const framed = reversing ? undefined : (prefs.adaptiveScroll ? stripTracker.framedTarget?.(from, direction, max) : undefined)
      const top = historyTarget ?? framed ?? fallback
      const fromAnchor = stripTracker.anchorAt?.(from) ?? null
      const topAnchor = stripTracker.anchorAt?.(top) ?? null
      if (prefs.adaptiveScroll && Math.abs(top - from) > STRIP_BOTTOM_EPSILON) {
        const pushStack = direction > 0 ? stripHistory.current.back : stripHistory.current.forward
        if (!reversing) {
          const oppStack = direction > 0 ? stripHistory.current.forward : stripHistory.current.back
          oppStack.length = 0
        }
        pushStack.push({ anchor: fromAnchor, y: from, max })
        if (pushStack.length > MAX_STRIP_HISTORY) pushStack.shift()
      }
      const behavior = scrollBehavior()
      stripStep.current = { from, top, fromAnchor, topAnchor, at: now, max, width, height, direction, eventTimeStamp: trigger.timeStamp }
      stripTracker.abandonSeek?.()
      surface.scrollTo({ top, behavior })
      if (debug) {
        const gutters = adaptiveDebug.takeLastGutterPlan()
        const plannedSkipPx = direction > 0 ? top - (from + height) : from - (top + height)
        adaptiveDebug.recordTurn(surface, first, {
          at: Math.round(now * 10) / 10,
          chapterId: manifest?.chapterId ?? null,
          seriesTitle: manifest?.seriesTitle ?? null,
          chapterLabel: manifest?.label ?? null,
          trigger,
          direction,
          prefs: {
            fit,
            scale: prefs.scale,
            pageGap: prefs.pageGap,
            adaptiveScroll: prefs.adaptiveScroll,
            enhance,
            zoom,
            chrome,
            scrollBehavior: behavior,
          },
          before: {
            scrollTop: Math.round(scrollTop * 10) / 10,
            clientHeight: height,
            clientWidth: width,
            scrollHeight: surface.scrollHeight,
            max,
            topAnchor: beforeTopAnchor,
            bottomAnchor: beforeBottomAnchor,
          },
          step: {
            last: last ? { ...last } : null,
            sameLayout,
            arrived,
            chained,
            reversing,
            from: Math.round(from * 10) / 10,
            fallback: Math.round(fallback * 10) / 10,
            target: Math.round(top * 10) / 10,
            usedFallback: !reversing && framed === undefined,
            plannedDelta: Math.round((top - from) * 10) / 10,
            plannedSkipPx: Math.round(plannedSkipPx * 10) / 10,
          },
          gutters,
        })
      }
    },
    [surface, continuousPastEnd, manifest, goToChapter, settling, clearStripStep, prefs.adaptiveScroll, prefs.scale, prefs.pageGap, stripTracker, first, fit, enhance, zoom, chrome],
  )

  /** Moves most of a screen up or down a page taller than the screen; false once there is no more of it. */
  const scrollPage = (direction: 1 | -1): boolean => {
    if (!surface) return false
    const { scrollTop, scrollHeight, clientHeight } = surface
    const left = direction > 0 ? scrollHeight - clientHeight - scrollTop : scrollTop
    if (left <= STRIP_BOTTOM_EPSILON) return false
    surface.scrollBy({ top: direction * clientHeight * PAGE_SCROLL_SHARE, behavior: scrollBehavior() })
    return true
  }

  const toggleAutoScroll = useCallback(() => {
    setAutoScroll((on) => !on)
    // Starting it is a request to read, so the bars get out of the way at once.
    setChrome(false)
  }, [])

  useEffect(() => {
    if (mode !== 'vertical') setAutoScroll(false)
  }, [mode])

  // Switching layout starts unzoomed.
  useEffect(() => {
    zoomAnimate.current = false
    setZoom(1)
  }, [mode])

  // Auto-scroll is the reader moving on: a seek still settling must not pull the strip back.
  useEffect(() => {
    if (autoScrolling) stripTracker.abandonSeek?.()
  }, [autoScrolling, stripTracker])

  useAutoScroll(
    surface,
    autoScrolling,
    autoScrollLevel,
    continuousPastEnd,
  )

  // The listener is registered once and reads the latest handler, so it is not torn down and
  // re-added on every render (a page change in continuous mode re-renders on each scroll step).
  const shortcutBindings = useShortcutBindings()
  const keyMap = useMemo(() => buildKeyMap(shortcutBindings, prefs.direction === 'rtl'), [shortcutBindings, prefs.direction])

  const onKey = useRef<(event: KeyboardEvent) => void>(() => {})
  onKey.current = (event: KeyboardEvent) => {
    const isScrollKey =
      event.key === 'ArrowDown' ||
      event.key === 'ArrowUp' ||
      event.key === ' ' ||
      event.key === 'PageDown' ||
      event.key === 'PageUp'
    if (event.defaultPrevented) {
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-defaultPrevented', {
          key: event.key,
          code: event.code,
          repeat: event.repeat,
          timeStamp: Math.round(event.timeStamp * 10) / 10,
          targetTag: event.target instanceof HTMLElement ? event.target.tagName : null,
        })
      }
      return
    }
    const target = event.target instanceof HTMLElement ? event.target : null
    if (target && ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName)) return
    // Keys inside the notes belong to them, not to the page behind.
    if (target?.closest('.notes-surface')) return
    const combo = comboFromEvent(event)
    if (!combo) return
    // Space or Enter on a control reached by keyboard presses that control, it does not turn the page.
    const { key } = parseCombo(combo)
    if (
      (key === 'Space' || key === 'Enter') &&
      target?.matches(':focus-visible') &&
      target.closest('button, a, [role="button"], [role="slider"], [contenteditable="true"]')
    ) {
      return
    }
    const action = actionFor(keyMap, combo)

    // The sheet is read, not driven: while it is up the only keys that do anything close it.
    if (shortcutsOpen) {
      if (combo === 'Escape' || action === 'reader.shortcuts') {
        event.preventDefault()
        setShortcutsOpen(false)
      }
      return
    }

    // The reader's own settings panel keeps the page keys; any other overlay over the page takes them.
    if (!target?.closest('.reader-settings') && (isInsideOverlay(event.target) || overlayOpen())) return

    if (combo === 'Escape') {
      // One step per press: a held key would run through all of them and leave.
      if (event.repeat || document.fullscreenElement || !manifest) return
      const step = escapeStep({ bars: chrome, strip: stripOpen, earlyEnd: atEnd && endEarly })
      if (step === 'strip') setStripOpen(false)
      else if (step === 'bars') setChrome(false)
      else if (step === 'end') setAtEnd(false)
      else back.go()
      return
    }
    if (!action) {
      // The page is the only thing here that scrolls, and the arrows scroll what has the focus: without
      // this they do nothing until the first click on it.
      if ((combo === 'ArrowDown' || combo === 'ArrowUp') && !target?.matches(':focus-visible') && !target?.closest('.reader-settings')) {
        surface?.focus({ preventScroll: true })
      }
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-unbound', {
          key: event.key,
          code: event.code,
          combo,
          repeat: event.repeat,
          timeStamp: Math.round(event.timeStamp * 10) / 10,
        })
      }
      return
    }

    // Until the chapter has resumed, `page` is still the last one's and the layout may be too.
    if (!chapterOpen && action !== 'reader.fullscreen') {
      event.preventDefault()
      return
    }

    switch (action) {
      case 'reader.next':
        event.preventDefault()
        next()
        break
      case 'reader.previous':
        event.preventDefault()
        previous()
        break
      case 'reader.screenDown':
      case 'reader.screenUp': {
        event.preventDefault()
        const up = action === 'reader.screenUp'
        if (mode === 'vertical' && !atEnd) {
          stepStrip(up ? -1 : 1, {
            source: 'key',
            key: event.key,
            code: event.code,
            combo,
            repeat: event.repeat,
            timeStamp: Math.round(event.timeStamp * 10) / 10,
            targetTag: target?.tagName,
          })
        } else if (!atEnd && scrollPage(up ? -1 : 1)) break
        else if (up) previous()
        else next()
        break
      }
      case 'reader.autoScroll':
      case 'reader.autoScrollSlower':
      case 'reader.autoScrollFaster':
        // Outside Continuous these do nothing, so the key keeps whatever the browser does with it.
        if (mode !== 'vertical') break
        event.preventDefault()
        if (action === 'reader.autoScroll') toggleAutoScroll()
        else setAutoScrollLevel(autoScrollLevel + (action === 'reader.autoScrollFaster' ? 1 : -1))
        break
      case 'reader.first':
        event.preventDefault()
        setAtEnd(false)
        seekToPage(0)
        break
      case 'reader.last':
        event.preventDefault()
        setAtEnd(false)
        seekToPage(Math.max(0, pageCount - 1))
        break
      case 'reader.fullscreen':
        event.preventDefault()
        toggleFullscreen()
        break
      case 'reader.direction':
        event.preventDefault()
        update({ direction: prefs.direction === 'rtl' ? 'ltr' : 'rtl' })
        break
      case 'reader.bookmark':
        if (bookmarkDisabled) break
        event.preventDefault()
        toggleBookmark.mutate(page)
        break
      case 'reader.thumbnails':
        event.preventDefault()
        setStripOpen((open) => !open)
        break
      case 'reader.previousBookmark':
      case 'reader.nextBookmark': {
        const toward = action === 'reader.previousBookmark' ? -1 : 1
        const target = adjacentBookmark(bookmarkedPages, shownFrom, shownTo, toward)
        if (target !== null) {
          event.preventDefault()
          setAtEnd(false)
          seekToPage(target)
        }
        break
      }
      case 'reader.single':
      case 'reader.double':
      case 'reader.continuous':
        event.preventDefault()
        edit({ mode: action === 'reader.single' ? 'paged' : action === 'reader.double' ? 'double' : 'vertical' })
        break
      case 'reader.shiftPairs':
        if (mode !== 'double') break
        event.preventDefault()
        shiftPairs()
        break
      case 'reader.crop':
        event.preventDefault()
        update({ cropBorders: !prefs.cropBorders })
        break
      case 'reader.enhance':
        event.preventDefault()
        toggleAlwaysEnhance()
        break
      case 'reader.zoomIn':
        event.preventDefault()
        zoomIn()
        break
      case 'reader.zoomOut':
        event.preventDefault()
        zoomOut()
        break
      case 'reader.zoomReset':
        event.preventDefault()
        zoomReset()
        break
      case 'reader.shortcuts':
        event.preventDefault()
        setShortcutsOpen(true)
        break
    }
  }

  useEffect(() => {
    const listener = (event: KeyboardEvent) => onKey.current(event)
    window.addEventListener('keydown', listener)
    return () => window.removeEventListener('keydown', listener)
  }, [])

  usePagedGestures(surface, {
    enabled: mode !== 'vertical' && !atEnd,
    zoom,
    zoomMax: ZOOM_MAX,
    rtl: prefs.direction === 'rtl',
    canTurnBack: spreadIndex > 0 || (splitting && half === 1) || manifest?.previousChapterId != null,
    canTurnForward: true,
    onZoom: (next) => {
      zoomAnimate.current = false
      setZoom(next)
    },
    onTurn: (forward) => (forward ? next() : previous()),
  })
  useStripZoom(surface, {
    enabled: mode === 'vertical',
    zoom,
    zoomMax: ZOOM_MAX,
    onZoom: setZoom,
  })
  const tapAction = (clientX: number, clientY: number, bounds: DOMRect) =>
    tapActionAt(
      prefs.tapLayout,
      prefs.tapWidth,
      prefs.tapInvert,
      prefs.direction === 'rtl',
      (clientX - bounds.left) / bounds.width,
      (clientY - bounds.top) / bounds.height,
    )

  /** Tap zones: the paged layouts follow the chosen zone layout. Continuous mode splits top to bottom in thirds. */
  const handleTap = (clientX: number, clientY: number, bounds: DOMRect) => {
    if (prefs.tapZones && mode === 'vertical') {
      const yShare = (clientY - bounds.top) / bounds.height
      const action = stripTapActionAt(prefs.tapWidth, prefs.tapInvert, yShare)
      const tapTrigger: TurnTrigger = {
        source: 'tap',
        pointerType: pointerKind.current,
        clientX: Math.round(clientX),
        clientY: Math.round(clientY),
        yShare: Math.round(yShare * 1000) / 1000,
      }
      if (action === 'previous' && surface && surface.scrollTop > 0) stepStrip(-1, tapTrigger)
      else if (action === 'next') stepStrip(1, tapTrigger)
      else setChrome((visible) => !visible)
      return
    }
    if (!prefs.tapZones || mode === 'vertical' || zoom !== 1) {
      setChrome((visible) => !visible)
      return
    }

    const action = tapAction(clientX, clientY, bounds)
    if (action === 'next') next()
    else if (action === 'previous') previous()
    else setChrome((visible) => !visible)
  }

  // Read through a ref so the delayed single tap acts on the state at the time it fires.
  const tapRef = useRef(handleTap)
  tapRef.current = handleTap
  const pointerKind = useRef('mouse')
  const pendingTap = useRef<{
    timer: ReturnType<typeof setTimeout>
    x: number
    y: number
    bounds: DOMRect
  } | null>(null)
  useEffect(
    () => () => {
      if (pendingTap.current) clearTimeout(pendingTap.current.timer)
    },
    [],
  )

  // Only on the end screen: the server arms a checkpoint from the completing write, so there is
  // nothing to ask while the chapter is still open. Incognito reading writes nothing to arm one.
  const { data: checkpoint } = useRatingCheckpoint(manifest?.seriesId, chapterId, atEnd && !incognito)
  const setSoFar = useSetProvisionalRating()
  const { format: formatRating } = useRatingFormat()
  const dismissCheckpoint = useDismissRatingCheckpoint()

  /**
   * A mouse click acts at once, and so does a touch tap in a page-turning side zone. Only a touch
   * tap that toggles the toolbar (the centre zone, or anywhere while zoomed or without tap zones)
   * waits a moment for a second tap, which toggles zoom instead.
   */
  const onSurfaceClick = (event: React.MouseEvent<HTMLDivElement>) => {
    // A tap on the page is a tap outside the notes dropdown; it closes and the tap still counts.
    if (notesOpen && !phoneSheet) {
      setNotesOpen(false)
      setNotesThread(null)
    }
    const bounds = event.currentTarget.getBoundingClientRect()
    if (pointerKind.current !== 'touch' || mode === 'vertical') {
      handleTap(event.clientX, event.clientY, bounds)
      return
    }

    const { clientX, clientY } = event
    if (zoom === 1 && prefs.tapZones && tapAction(clientX, clientY, bounds) !== 'menu') {
      handleTap(clientX, clientY, bounds)
      return
    }

    const first = pendingTap.current
    if (first) {
      clearTimeout(first.timer)
      pendingTap.current = null
      if (Math.hypot(clientX - first.x, clientY - first.y) <= DOUBLE_TAP_SLOP) {
        zoomFocus.current = { x: clientX, y: clientY }
        setZoom((z) => {
          const next = z === 1 ? DOUBLE_TAP_ZOOM : 1
          if (next !== z) zoomAnimate.current = true
          return next
        })
        return
      }
      tapRef.current(first.x, first.y, first.bounds)
    }
    const timer = setTimeout(() => {
      pendingTap.current = null
      tapRef.current(clientX, clientY, bounds)
    }, DOUBLE_TAP_MS)
    pendingTap.current = { timer, x: clientX, y: clientY, bounds }
  }

  // A cached manifest is shown only once the fresh one has landed and the resume is applied;
  // before that its prefs and position are a snapshot of the previous visit.
  // Also held while webtoon detection reads the first page headers, so a strip never opens paged.
  const guessing = autoWanted && webtoon === undefined
  // The strip opens as it always has, a failure has something of its own to show, and a chapter
  // without pages has none to wait for.
  useEffect(() => {
    // The end screen of a chapter whose only page never got drawn takes the place of that page.
    const ended = atEnd && endChapter === chapterId
    const undrawn = mode === 'vertical' || urls.length === 0
    if (isError || ended || (chapterOpen && !guessing && undrawn)) releasePicture()
  }, [isError, atEnd, endChapter, chapterId, chapterOpen, guessing, mode, urls.length, releasePicture])
  const heldPage = held && <HeldPage key="held" picture={held} />
  // One card from the moment the chapter is asked for: it says it is loading, then which chapter this is.
  const banner = opening ? (
    <ChapterBanner
      key={`banner-${opening.chapterId}`}
      opening
      overPage={held !== null || opening.chapterId !== chapterId}
      seriesTitle={opening.seriesTitle}
      label={
        opening.label !== null ? serverChapterLabel(opening.label) : opening.back ? t`Previous chapter` : t`Next chapter`
      }
      coverUrl={opening.coverUrl}
    />
  ) : (
    manifest &&
    prefs.chapterBanner && (
      <ChapterBanner
        key={`banner-${manifest.chapterId}`}
        seriesTitle={manifest.seriesTitle}
        label={serverChapterLabel(manifest.label)}
        pageCount={shownCount}
        coverUrl={manifest.seriesCoverUrl}
      />
    )
  )
  if (!isError && (isLoading || (manifest && (resumedFor !== manifest.chapterId || guessing)))) {
    return (
      <div className="reader-root">
        {heldPage ?? (
          <Center h="100dvh">
            <div className="reader-page-skeleton" aria-hidden />
          </Center>
        )}
        {opening && banner}
      </div>
    )
  }

  if (!manifest || (isError && resumedFor !== manifest.chapterId)) {
    // Only a 404 means the file is the problem; anything else (network, 401, 500) is worth retrying.
    const unreadable = !isError || (error instanceof ApiError && error.status === 404)
    return (
      <div className="reader-root">
        <Center h="100dvh" className="reader-message">
          {isOfflineUnavailable(error) ? (
            <EmptyState
              art="offline"
              headingOrder={1}
              title={t`Not available offline`}
              description={t`This chapter isn't saved on this device.`}
              actionLabel={t`Try again`}
              onAction={() => void refetch()}
              actionLoading={isFetching}
              secondaryActionLabel={t`Back to library`}
              secondaryActionTo="/library"
            />
          ) : unreadable ? (
            <UnreadableChapter error={error} />
          ) : (
            <EmptyState
              art="missing"
              headingOrder={1}
              title={t`Could not load this chapter`}
              actionLabel={t`Try again`}
              onAction={() => void refetch()}
              actionLoading={isFetching}
              secondaryActionLabel={t`Back to library`}
              secondaryActionTo="/library"
            />
          )}
        </Center>
      </div>
    )
  }

  const closeNotes = () => {
    setNotesOpen(false)
    setNotesThread(null)
  }
  const notesBody = {
    chapterId: manifest.chapterId,
    seriesId: manifest.seriesId,
    page: atEnd ? null : page,
    pinPage: atEnd ? null : page,
    pageCount: manifest.pageCount,
    initialThreadId: notesThread?.chapterId === manifest.chapterId ? notesThread.rootId : null,
    onGoToPage: (target: number) => {
      setAtEnd(false)
      seekToPage(target)
      if (phoneSheet) setNotesOpen(false)
    },
  }

  // The manifest's read count is a snapshot from when the chapter opened, so finishing this one on
  // screen is added here, on the same condition the server uses. Incognito writes nothing.
  const readingCounted =
    !incognito && !manifest.completed && (finished || (recordedTo >= manifest.pageCount - 1 && !holdCompletion))

  return (
    <div
      ref={rootRef}
      className="reader-root"
      data-ground={ground.light ? 'light' : undefined}
      data-auto-ground={prefs.background === BACKGROUNDS.auto || undefined}
      data-cursor-idle={cursorIdle || undefined}
      style={{ background: ground.background }}
    >
      {tapZonesShown && <TapZoneOverlay prefs={prefs} vertical={mode === 'vertical'} />}
      <ReaderToolbar
        manifest={manifest}
        page={shownFrom}
        pageLabel={pageNumber}
        onSeek={seekToPage}
        onPrevChapter={() => void goToChapter(manifest.previousChapterId, false)}
        onNextChapter={toolbarNextChapter}
        prefs={view}
        onPrefs={edit}
        autoLayout={autoVertical}
        selection={selection}
        onSelection={setSelection}
        source={source}
        autoProfileId={autoProfileId}
        profiles={profiles}
        fullscreen={fullscreen}
        onToggleFullscreen={toggleFullscreen}
        zoom={zoom}
        zoomMax={ZOOM_MAX}
        onZoomIn={zoomIn}
        onZoomOut={zoomOut}
        onZoomReset={zoomReset}
        incognito={incognito}
        onIncognito={setIncognito}
        readingCounted={readingCounted}
        bookmarked={bookmarked}
        bookmarkedPages={bookmarkedPages}
        bookmarkDisabled={bookmarkDisabled}
        onToggleBookmark={() => toggleBookmark.mutate(page)}
        noteCount={manifest.noteCount ?? 0}
        notesOpen={notesOpen}
        onToggleNotes={() => {
          setNotesThread(null)
          setNotesOpen((open) => !open)
        }}
        stripOpen={stripOpen}
        onToggleStrip={() => setStripOpen((open) => !open)}
        visible={chrome}
        onHold={setToolbarHeld}
        onTapZonesShown={setTapZonesShown}
        onReveal={() => setChrome(true)}
        onShortcuts={() => setShortcutsOpen(true)}
        serverEnhancing={server !== null}
        enhancedPages={enhancedPages}
        upscalingPages={upscalingPages}
        enhancePhase={enhancePhase}
        thumbs={thumbs}
        shownTo={shownTo}
        pageWindow={{ first, count: shownCount }}
        pairShift={mode === 'double' && !atEnd ? { on: pairRun?.shifted ?? false, onToggle: pairRun ? shiftPairs : null } : null}
        hiddenCredits={hiddenCount > 0 || lastCut > 0 ? { count: hiddenCount, cut: lastCut > 0, onShow: showCredits } : null}
        autoScroll={{
          on: autoScroll,
          level: autoScrollLevel,
          onToggle: toggleAutoScroll,
          onLevel: setAutoScrollLevel,
        }}
      />

      {!atEnd && (
        <div
          ref={setSurface}
          tabIndex={-1}
          className="reader-surface"
          // Continuous mode scrolls one way only, unless the reader has zoomed in or set 1:1 past
          // 100%, the cases where panning across a page is what was asked for.
          data-scroll={
            mode === 'vertical' && zoom === 1 && !(fit === 'original' && prefs.scale > 100)
              ? 'vertical'
              : undefined
          }
          onPointerDown={(event) => {
            pointerKind.current = event.pointerType
          }}
          onClick={onSurfaceClick}
        >
          {mode === 'vertical' ? (
            <ContinuousView
              urls={shownUrls}
              first={first}
              page={page}
              onPageChange={onStripPage}
              seekVersion={seekVersion}
              seekOffset={seekAt.offset}
              seekSmooth={seekAt.smooth}
              onPastEnd={continuousPastEnd}
              hasNext={manifest.nextChapterId != null}
              nextLabel={manifest.nextChapterLabel ? serverChapterLabel(manifest.nextChapterLabel) : manifest.nextChapterLabel}
              fit={fit}
              scale={prefs.scale}
              maxWidth={prefs.maxWidth}
              pageWidth={seriesWidth}
              onPageWidth={onStripWidth}
              tone={tone}
              gap={prefs.pageGap}
              label={serverChapterLabel(manifest.label)}
              enhance={enhance}
              enhanceMethod={enhanceMethod}
              enhanceFallback={prefs.enhanceFallback}
              server={server}
              onStretched={onStretched}
              onEnhanceRange={onEnhanceRange}
              tracker={stripTracker}
              adaptiveScroll={prefs.adaptiveScroll}
              onRailSeek={clearStripStep}
              lastCut={lastCut}
              zoom={zoom}
              sizes={manifest.pageSizes}
            />
          ) : (
            <PagedView
              urls={urls}
              spread={spreads[spreadIndex] ?? [0]}
              fit={fit}
              direction={prefs.direction}
              zoom={zoom}
              zoomFocus={zoomFocus}
              zoomAnimate={zoomAnimate}
              scale={pagedScale}
              tone={tone}
              label={serverChapterLabel(manifest.label)}
              onMeasure={(index, image) => {
                measure(index, image)
                ground.note(index, image)
              }}
              cropBorders={prefs.cropBorders}
              splitWide={mode === 'paged' ? prefs.splitWide : 'off'}
              half={half}
              enhance={enhance}
              enhanceMethod={enhanceMethod}
              enhanceFallback={prefs.enhanceFallback}
              server={server}
              preload={preloadPages}
              onStretched={onStretched}
              sizes={manifest.pageSizes}
              covered={held !== null}
              onDrawn={releasePicture}
            />
          )}
        </div>
      )}
      {mode !== 'vertical' && heldPage}

      {endMounted && endChapter === manifest.chapterId && (
        <ChapterEnd
          key={`end-${manifest.chapterId}`}
          manifest={manifest}
          readingCounted={readingCounted}
          rtl={prefs.direction === 'rtl'}
          leaving={!atEnd}
          onNext={openFromEnd}
          early={endEarly}
          onStay={() => setAtEnd(false)}
          onOpenNotes={() => setNotesOpen(true)}
          ratingPrompt={
            checkpoint?.checkpoint && (
              <RatingCheckpointPrompt
                checkpoint={checkpoint.checkpoint}
                soFar={checkpoint.provisionalRating}
                onRate={(value) =>
                  setSoFar.mutate(
                    { seriesId: manifest.seriesId, rating: value },
                    {
                      onSuccess: () => {
                        const rating = formatRating(value)
                        notifications.show({ color: 'var(--ok)', message: now`Rated ${rating}/10 so far` })
                      },
                    },
                  )
                }
                onDismiss={() => dismissCheckpoint.mutate(manifest.seriesId)}
              />
            )
          }
        />
      )}
      <ServerEnhanceStatus
        phase={enhancePhase}
        method={enhanceMethod}
        style={prefs.enhanceProgress}
        chrome={chrome}
        rtl={prefs.direction === 'rtl'}
      />
      <RecapSkip
        key={`recap-${manifest.chapterId}`}
        phase={!chrome && (recapPhase === 'offer' || recapPhase === 'skipped') ? recapPhase : null}
        onSkip={() => {
          skipRecap(true)
          setRecap({ chapterId, phase: 'done' })
        }}
      />

      {stripOpen && (
        <div
          className="reader-strip-wrap"
          data-visible={chrome}
          onMouseEnter={() => setStripHeld(true)}
          onMouseLeave={() => setStripHeld(false)}
          onFocus={(event) => {
            if (!(event.target as HTMLElement).matches(':focus-visible')) return
            setChrome(true)
            setStripHeld(true)
          }}
          onBlur={(event) => {
            if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setStripHeld(false)
          }}
        >
          <PageStrip
            urls={thumbs}
            first={first}
            last={last}
            page={page}
            bookmarks={bookmarkedPages}
            notedPages={notedPageSet}
            onSelect={seekToPage}
            rtl={prefs.direction === 'rtl'}
          />
        </div>
      )}

      {/* Not gated on `atEnd`: it self-unmounts after a couple of seconds, and toggling a gate
          would remount it (replaying the flash) every time the end-of-chapter prompt is dismissed. */}
      {banner}

      <ShortcutSheet opened={shortcutsOpen} rtl={prefs.direction === 'rtl'} onClose={() => setShortcutsOpen(false)} />

      {!phoneSheet && prefs.notesBeside && !atEnd && (
        <NotesMargin
          key={`notes-margin-${manifest.chapterId}`}
          surface={surface}
          vertical={mode === 'vertical'}
          shownPages={spreads[spreadIndex] ?? [page]}
          page={page}
          chapterId={manifest.chapterId}
          seriesId={manifest.seriesId}
          pageCount={manifest.pageCount}
          finished={manifest.completed || finished}
          zoomed={zoom !== 1}
          layoutKey={`${mode}:${fit}:${prefs.scale}:${seriesWidth}:${chapterWidth}:${spreadIndex}:${half}:${shownFrom}-${shownTo}:${zoom}`}
          lift={!chrome ? 'none' : stripOpen ? 'strip' : 'bar'}
          onGoToPage={seekToPage}
        />
      )}

      {notesLoaded && (
        <LazyBoundary
          onError={() => {
            setNotesLoaded(false)
            closeNotes()
          }}
        >
          <Suspense fallback={null}>
            {phoneSheet ? (
              <LazyNotesPanel
                key={`notes-${manifest.chapterId}`}
                opened={notesOpen}
                onClose={closeNotes}
                chapterLabel={serverChapterLabel(manifest.label)}
                inReader
                zIndex={OVERLAY_Z}
                {...notesBody}
              />
            ) : (
              <LazyNotesDropdown
                key={`notes-${manifest.chapterId}`}
                opened={notesOpen}
                onClose={closeNotes}
                title={t`Notes, ${serverChapterLabel(manifest.label)}`}
                zIndex={OVERLAY_Z}
                headerExtra={
                  <Switch
                    size="xs"
                    label={t`Beside the page`}
                    checked={prefs.notesBeside}
                    onChange={(event) => edit({ notesBeside: event.currentTarget.checked })}
                  />
                }
                {...notesBody}
              />
            )}
          </Suspense>
        </LazyBoundary>
      )}

      {mode === 'vertical' && prefs.progressRail && !atEnd && (
        <ProgressRail
          tracker={stripTracker}
          count={shownCount}
          first={first}
          active={chrome}
          strip={chrome && stripOpen}
          onHold={setRailHeld}
        />
      )}

      {prefs.showPageNumber && !chrome && !atEnd && (
        <div className="reader-page-badge">
          {pageNumber} / {shownCount}
        </div>
      )}

      {!atEnd && <PageStatus pageNumber={pageNumber} pageCount={shownCount} />}
      {mode === 'vertical' && !atEnd && isAdaptiveDebugEnabled() && (
        <Suspense fallback={null}>
          <LazyAdaptiveDebugHud />
        </Suspense>
      )}
    </div>
  )
}
