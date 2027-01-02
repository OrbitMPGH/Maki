import '../../styles/reader'
import { Center, VisuallyHidden } from '@mantine/core'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useParams, useSearchParams } from 'react-router-dom'
import { t as now } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { invalidateKeys } from '../../api/apiHelpers'
import { ApiError, isOfflineUnavailable } from '../../api/client'
import { useDismissRatingCheckpoint, useRatingCheckpoint, useSetProvisionalRating } from '../../api/hooks'
import { useChapterNotes } from '../../api/notes'
import { useRatingFormat } from '../../api/ratings'
import {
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
import { useSeriesOutlook } from '../../api/releases'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'
import { EmptyState } from '../../components/ui/EmptyState'
import { serverChapterLabel } from '../../format'
import { useAuth } from '../../auth/AuthProvider'
import { useConnectivity } from '../../lib/connectivity'
import { useDocumentTitle } from '../../lib/documentTitle'
import { DUR, pacedMs } from '../../lib/motion'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { retryableLazy } from '../../lib/retryableLazy'
import { noteReading } from '../../lib/shownProgress'
import { bindSitting } from '../../lib/sitting'
import { notifications } from '../../lib/toast'
import { useStableActions } from '../../lib/useStableActions'
import { isAdaptiveDebugEnabled } from './adaptiveDebug'
import type { AutoScrollControls, BarBookmark, BarEnhance, BarNotes, BarPlace, BarSettings, BarTools, BarZoom } from './barParts'
import ChapterBanner from './ChapterBanner'
import ChapterEnd from './ChapterEnd'
import { CREDITS_MIN_PAGES, clampToWindow, creditWindow, tailCut, type PageWindow } from './creditWindow'
import { effectiveEnhanceMethod } from './enhanceMethods'
import { cropRegion, peekWebtoonGuess, probeWebtoon, webtoonFromSizes } from './pageShape'
import PageStrip from './PageStrip'
import { saveSeriesPageWidth, seriesPageWidth, sizedByPixels } from './pageWidth'
import { usePairStarts } from './pairShift'
import { BACKGROUNDS, enhanceFor, toneFilter, useReaderPrefs, type ReaderPrefs } from './prefs'
import ProgressRail from './ProgressRail'
import ReaderNotes from './ReaderNotes'
import ReaderStage from './ReaderStage'
import ReaderToolbar from './ReaderToolbar'
import RecapSkip from './RecapSkip'
import ServerEnhanceStatus, { useEnhancePhase } from './ServerEnhanceStatus'
import ShortcutSheet from './ShortcutSheet'
import { liveStripOffset, STRIP_BOTTOM_EPSILON, useSettledOffset, useStripOffset } from './stripPosition'
import TapZoneOverlay from './TapZoneOverlay'
import type { StripPart } from './stripParts'
import { UnreadableChapter } from './UnreadableChapter'
import { useAutoScroll, useAutoScrollLevel } from './useAutoScroll'
import { useChapterChange } from './useChapterChange'
import { useChapterVisit } from './useChapterVisit'
import { edgeOf, useReaderGround } from './useEdgeBackground'
import { useHoldSeriesPage } from './useHoldSeriesPage'
import { useIdleCursor } from './useIdleCursor'
import { useJoinedStrip, useMissedHeading, useStripCrossing, type AskedEnding, type JoinedStarts, type StripCore } from './useJoinedStrip'
import { useLinger } from './useLinger'
import { useNextStop } from './useNextStop'
import { useNotesEscape } from './useNotesEscape'
import { usePagedGestures } from './usePagedGestures'
import { usePageUrls, usePreload, useWarmChapter } from './usePageUrls'
import { useReaderBack } from './useReaderBack'
import { useReaderKeys } from './useReaderKeys'
import { useReaderProgress } from './useReaderProgress'
import { useReaderSitting } from './useReaderSitting'
import { useReaderTaps } from './useReaderTaps'
import { useReadingClock } from './useReadingClock'
import { PLAIN_SEEK, useResume } from './useResume'
import { serverModelFor, useServerEnhance, type AutoPages } from './useServerEnhance'
import { groupSpreads, pairRuns, shiftedStart, spreadIndexOf, turnsFrom, usePageAspects } from './useSpreads'
import { useStripSteps } from './useStripSteps'
import { useStripZoom } from './useStripZoom'
import { useWakeLock } from './useWakeLock'

export { setCreditsWaitMsForTest } from './useResume'

const LazyAdaptiveDebugHud = retryableLazy(() => import('./AdaptiveDebugHud'))

const ZOOM_STEP = 0.25
const ZOOM_MAX = 4
// How many pages from the end of a chapter the next chapter's first pages start loading.
const WARM_NEXT_WITHIN = 3
/** How long "Recap skipped" stays up after an automatic skip. */
const RECAP_SKIPPED_MS = 2400
const CHROME_HIDE_MS = 4000
// Pages measured before a chapter's width is saved as the series' own.
const WIDTH_SAMPLES = 3
const NO_PAGES: ReadonlySet<number> = new Set()
const NO_AUTO_PAGES: AutoPages = { wanted: NO_PAGES, plain: NO_PAGES }
const NO_STRIP_RANGE: { pages: number[]; beyond: number; joined: number[] } = { pages: [], beyond: 0, joined: [] }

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
  const { t } = useLingui()
  // Before anything here asks what comes next, or a reload in a sitting would first answer without it.
  bindSitting(useAuth().me?.id ?? null)
  const queryClient = useQueryClient()
  const {
    data: manifest,
    error,
    isLoading,
    isError,
    isFetching,
    isPaused,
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
  const chapterVisit = useChapterVisit(chapterId, setPage, setHalf)
  const {
    resumedFor,
    startedFor,
    recap,
    setRecap,
    creditsVisit,
    creditsWaited,
    creditsShown,
    stripTracker,
    resumedAt,
    peekFor,
    atEnd,
    setAtEnd,
    endChapter,
    endEarly,
    finishedFor,
    askedPageRef,
  } = chapterVisit
  const rootRef = useRef<HTMLDivElement>(null)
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
  // --dur-base, its way out.
  const stripMounted = useLinger(stripOpen, pacedMs(DUR.base))
  const [zoom, setZoom] = useState(1)
  const zoomFocus = useRef<{ x: number; y: number } | null>(null)
  const zoomAnimate = useRef(false)
  const [incognito, setIncognito] = useState(false)
  const [shortcutsOpen, setShortcutsOpen] = useState(false)
  const [chaptersOpen, setChaptersOpen] = useState(false)
  const [tapZonesShown, setTapZonesShown] = useState(false)
  const [notesOpen, setNotesOpen] = useState(false)
  /** A note holds text that isn't saved yet. */
  const [noteDraft, setNoteDraft] = useState(false)
  const notesFor = useRef<ReaderManifest>(undefined)
  const [notesLoaded, setNotesLoaded] = useState(false)
  if (notesOpen && !notesLoaded) setNotesLoaded(true)
  const endMounted = useLinger(atEnd, pacedMs(DUR.fast))
  const [surface, setSurface] = useState<HTMLDivElement | null>(null)
  const [autoScroll, setAutoScroll] = useState(false)
  const [autoScrollLevel, setAutoScrollLevel] = useAutoScrollLevel()
  // The thread an inbox link points at, tied to its chapter so paging on cannot carry it along.
  const [notesThread, setNotesThread] = useState<{ chapterId: number; rootId: number } | null>(null)
  const closeNotes = useCallback(() => {
    setNotesOpen(false)
    setNotesThread(null)
  }, [])
  const hideBars = useCallback(() => setChrome(false), [])
  const showBars = useCallback(() => setChrome(true), [])
  // The list hangs from the title, so the bars come up with it.
  const showChapters = useCallback((open: boolean) => {
    setChaptersOpen(open)
    if (open) setChrome(true)
  }, [])
  const phoneSheet = usePhoneWidth()
  const [searchParams, setSearchParams] = useSearchParams()
  const notesParam = searchParams.get('notes')
  const pageParam = searchParams.get('page')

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
  // A chapter scrolled into is drawn already, in the layout of the one above it.
  const adopted = visit?.adopted === true
  const webtoon = useWebtoonGuess(urls, autoWanted && !adopted, manifest?.resumePage ?? 0, manifest?.pageSizes)
  const autoVertical = autoWanted && (adopted || webtoon === true)
  // Gone back into, the heading on the screen is the one of the chapter after it.
  const missedHeading = useMissedHeading(chapterId, adopted && peekFor !== chapterId, rootRef)
  const mode = autoVertical ? 'vertical' : prefs.mode
  // The page headers are still being read, so the layout is not known.
  const guessing = autoWanted && !adopted && webtoon === undefined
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
  const ground = useReaderGround(prefs.background, urls, shownFrom, shownTo, mode === 'vertical', chapterId)
  const cursorIdle = useIdleCursor(chromeHeld || shortcutsOpen || notesOpen)
  // The strip can stand at its last page before that is there, by a jump or in a chapter of one page. Which page
  // is the last one can change: credit pages found late are left out.
  const [endShown, setEndShown] = useState<{ chapterId: number; last: number } | null>(null)
  const onEndShown = useCallback(
    (id: number, page: number) => setEndShown((was) => (was?.chapterId === id && was.last === page ? was : { chapterId: id, last: page })),
    [],
  )
  const endWasShown = endShown?.chapterId === chapterId && endShown.last === last
  // Reached in another layout, it stays reached when Continuous takes over there. Until the chapter has opened, the
  // layout is only the default one, and nothing has been shown.
  const opened = resumedFor === manifest?.chapterId && !guessing
  if (opened && mode !== 'vertical' && pageCount > 0 && !heldBack && shownTo >= last && !endWasShown) onEndShown(chapterId, last)
  const endUnseen = mode === 'vertical' && !endWasShown
  // A one-page chapter has no page before it, so the hold has to be sent as `completed: false`.
  const holdCompletion = (heldBack || endUnseen) && recordedTo >= pageCount - 1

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
  const bookmarkPage = () => toggleBookmark.mutate(page)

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
  // The live answer once the strip has asked for it, to join the chapter that is really next.
  const [asked, setAsked] = useState<AskedEnding | null>(null)
  const ahead = useNextStop(manifest, asked?.chapterId === chapterId ? asked.ending : undefined)
  const aheadId = ahead?.chapterId ?? null
  const enhance = enhanceFor(prefs, manifest?.tier)

  // Where this chapter was joined on further down than its first page shown. A jump above that brings the rest back.
  const [joinedStarts, setJoinedStarts] = useState<JoinedStarts>(() => new Map())
  const joinedStart = adopted && creditsShown !== chapterId ? joinedStarts.get(chapterId) : undefined
  const stripStart = joinedStart && page >= joinedStart.page ? joinedStart : null
  useEffect(() => {
    if (joinedStart && !stripStart) setJoinedStarts((all) => new Map([...all].filter(([id]) => id !== chapterId)))
  }, [joinedStart, stripStart, chapterId])
  const stripFirst = stripStart?.page ?? first
  const stripUrls = useMemo(() => (stripFirst === first ? shownUrls : urls.slice(stripFirst, last + 1)), [stripFirst, first, shownUrls, urls, last])
  const stripCore = useMemo<StripCore>(
    () => ({
      chapterId,
      label: manifest ? serverChapterLabel(manifest.label) : '',
      urls: stripUrls,
      first: stripFirst,
      sizes: manifest?.pageSizes ?? null,
      firstCut: stripStart?.cut ?? 0,
      lastCut,
      enhance,
    }),
    [chapterId, manifest, stripUrls, stripFirst, stripStart?.cut, lastCut, enhance],
  )
  const joined = useJoinedStrip({
    chapterId,
    manifest: current,
    core: stripCore,
    edges: { head: visit?.head ?? false, tail: visit?.tail ?? null, cut: visit?.cut },
    visit: chapterVisit,
    vertical: mode === 'vertical',
    detects: autoVertical,
    prefs,
    incognito,
    offline,
    near: page >= last + 1 - WARM_NEXT_WITHIN,
    atLast: page >= last,
    ahead,
    asked,
    setAsked,
    starts: joinedStarts,
    setStarts: setJoinedStarts,
    setPage,
  })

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
    (_pages: number[], beyond: number, server: number[], joined: number[] = []) =>
      setMeasuredRange({ chapterId, pages: server, beyond, joined }),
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
  const nextChapterId = current && ahead?.sameSeries ? aheadId : null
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
    () => {
      const pages = stripRange.joined.length > 0 ? stripRange.joined : Array.from({ length: beyondEnd }, (_, index) => index)
      return nextChapterId != null && (pages.length > 0 || wholeNext) ? { chapterId: nextChapterId, pages } : null
    },
    [nextChapterId, beyondEnd, wholeNext, stripRange.joined],
  )
  // On `auto` the server is asked only for pages a view has measured as wanted.
  const [measuredPages, setMeasuredPages] = useState({ chapterId, pages: NO_AUTO_PAGES })
  const onStretched = useCallback(
    (wanted: ReadonlySet<number>, plain: ReadonlySet<number>) => setMeasuredPages({ chapterId, pages: { wanted, plain } }),
    [chapterId],
  )
  const autoPages = measuredPages.chapterId === chapterId ? measuredPages.pages : NO_AUTO_PAGES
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
  // The other chapter in the strip, which keeps or gets its own upscales while it is on the screen.
  const besideId = joined.beside?.chapterId ?? null
  const besideManifest = joined.beside?.manifest
  const besideMethod = effectiveEnhanceMethod(prefs, besideManifest?.enhanceServer?.default)
  const besideModel =
    besideId !== null && besideManifest
      ? serverModelFor(joined.beside!.enhance, besideMethod, besideManifest.enhanceServer, offline || manifestServedOffline(besideId))
      : null
  const besideVersion = besideManifest?.pageVersion
  const besidePages = joined.lower ? stripRange.joined : NO_STRIP_RANGE.joined
  const enhanceBeside = useMemo(
    () =>
      besideId !== null && besideVersion !== undefined
        ? { chapterId: besideId, pageVersion: besideVersion, model: besideModel, pages: besidePages }
        : null,
    [besideId, besideVersion, besideModel, besidePages],
  )
  const { server, beside: besideServer } = useServerEnhance(
    chapterId,
    serverModel,
    enhanceWindow,
    current?.pageVersion,
    enhance === 'auto' ? autoPages : null,
    enhanceNext,
    enhanceWhole,
    enhanceBeside,
  )
  const above = useMemo<StripPart | null>(
    () => joined.upper && { ...joined.upper, server: besideServer, divider: joined.between },
    [joined.upper, joined.between, besideServer],
  )
  const below = useMemo<StripPart | null>(
    () => joined.lower && { ...joined.lower, server: besideServer, divider: null },
    [joined.lower, besideServer],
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
  // Nor while the layout is still being found out, when nothing but a loading screen has been seen. Once open, it
  // stays on: looking for the layout again is not leaving the chapter.
  const [openedFor, setOpenedFor] = useState<number | null>(null)
  if (opened && openedFor !== chapterId) setOpenedFor(chapterId)
  const tracking = resumedFor === manifest?.chapterId && openedFor === manifest?.chapterId && !incognito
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
  useSeriesOutlook(manifest?.seriesId ?? 0, nearEnd && manifest != null && manifest.nextChapterId === null)
  useWarmChapter(
    aheadId,
    resumedFor === manifest?.chapterId && nearEnd && prefs.preload > 0 && !joined.runsOn,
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
    mode === 'vertical' && resumedFor === manifest?.chapterId && nearEnd && ahead?.sameSeries ? aheadId : null
  useEffect(() => {
    if (recapAhead != null) void queryClient.prefetchQuery(readerRecapQuery(recapAhead))
  }, [recapAhead, queryClient])
  // The next chapter's credit pages are asked for once this one's are known, so it opens without
  // waiting: on a cold server the search takes longer than reading a short chapter.
  const creditsAhead =
    prefs.hideCredits && !offline && resumedFor === manifest?.chapterId && !creditsPending
      ? aheadId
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
    if (stripStart?.recap) {
      setRecap({ chapterId, phase: stripStart.recap === 'shown' ? 'done' : 'skipped' })
    } else if (page > recapEnd.page || (page === recapEnd.page && page !== first)) {
      setRecap({ chapterId, phase: 'done' })
    } else if (prefs.autoSkipRecap && page === first && !adopted) {
      skipRecap(false)
      setRecap({ chapterId, phase: 'skipped' })
    } else {
      setRecap({ chapterId, phase: 'offer' })
    }
  }, [recapEnd, recapPhase, page, first, prefs.autoSkipRecap, chapterId, skipRecap, setRecap, stripStart?.recap, adopted])
  // Scrolling past the recap by hand retires the offer. Its end can sit partway down a tall slice.
  const recapSettled = useSettledOffset(stripTracker, mode === 'vertical' && recapPhase === 'offer', chapterId)
  const pastRecap =
    recapEnd != null &&
    (page > recapEnd.page ||
      (page === recapEnd.page && recapSettled?.page === page && recapSettled.offset >= recapEnd.offset - 0.01))
  useEffect(() => {
    if (recapPhase === 'offer' && pastRecap) setRecap({ chapterId, phase: 'done' })
  }, [recapPhase, pastRecap, chapterId, setRecap])
  // The break above a chapter scrolled into says it already, unless it was gone too soon to be read.
  const recapToldAbove = adopted && recapPhase === 'skipped' && !(missedHeading && stripStart?.recap === 'skipped')
  useEffect(() => {
    if (recapPhase !== 'skipped') return
    const timer = setTimeout(() => setRecap({ chapterId, phase: 'done' }), RECAP_SKIPPED_MS)
    return () => clearTimeout(timer)
  }, [recapPhase, chapterId, setRecap])
  // Lives here rather than inside the progress hook so a chapter change can hand its banked
  // seconds to the same flush that writes the position out.
  // On a phone the notes and the chapter list cover the page, so nothing is being read while one is up.
  const pageCovered = (notesOpen || chaptersOpen) && phoneSheet
  const clock = useReadingClock(tracking, pageCovered, autoScrolling)
  const stripOffset = useStripOffset(stripTracker, mode === 'vertical' && tracking && !finished, chapterId, recordedTo, resumedAt)
  const { handOver: handOverProgress, rebase: rebaseProgress, holding: holdingProgress } = useReaderProgress(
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
    manifest?.marks,
  )

  const { holdPlace, showCredits } = useResume({
    chapterId,
    manifest,
    isFetching,
    isError,
    mode,
    pageCount,
    page,
    half,
    shownTo,
    visit: chapterVisit,
    window: pageWindow,
    windowRef,
    credits: { found: creditsFound, wanted: creditsWanted, pending: creditsPending, held: creditsHeld, shown: credits, visit },
    surface,
    seekToPage,
    setZoom,
    zoomAnimate,
    rebaseProgress,
  })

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
  }, [pageParam, chapterId, setSearchParams, askedPageRef])

  useNotesEscape(notesOpen && !shortcutsOpen && !chaptersOpen, closeNotes)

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

  const stop = useNextStop(manifest, atEnd ? ending : undefined)
  const {
    goTo,
    saveLeaving,
    adopt,
    reachEnd,
    openFromEnd,
    toolbarNextChapter,
    continuousPastEnd,
    settling,
    held,
    opening,
    releasePicture,
  } = useChapterChange({
    chapterId,
    manifest,
    pageCount,
    visit: chapterVisit,
    rootRef,
    tracking,
    finished,
    recordedTo,
    holdCompletion,
    clock,
    stripOffset,
    handOverProgress,
    holdingProgress,
    invalidateProgress,
    ahead,
    stop,
    autoAdvance: prefs.autoNextChapter,
    hideCredits: prefs.hideCredits,
    holdPlace,
    hideBars,
  })

  // A key or auto-scroll at the end of a strip that goes on waits for what is below.
  const { runsOn } = joined
  const pastStripEnd = useCallback(
    () => (runsOn && surface && surface.scrollHeight - surface.clientHeight > STRIP_BOTTOM_EPSILON ? false : continuousPastEnd()),
    [runsOn, surface, continuousPastEnd],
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

  const next = useCallback(() => {
    // On the end screen the forward key is the "second press" it asks for.
    if (atEnd) {
      if (settling()) return
      openFromEnd(stop?.chapterId ?? null)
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
    // Auto-advance means what it says: the page turn off the last page lands in the next chapter.
    // With it off, or with chapters missing in between, an interstitial instead: the chapter ends
    // where you asked it to, and the jump is a deliberate second press.
    if (ahead) continuousPastEnd()
    else reachEnd()
  }, [
    atEnd,
    stop,
    openFromEnd,
    spreads,
    spreadIndex,
    ahead,
    continuousPastEnd,
    seekToPage,
    reachEnd,
    settling,
    splitting,
    half,
    wide,
    page,
  ])

  const backPastStart = useCallback(() => {
    if (manifest?.previousChapterId != null && !settling()) void goTo(manifest.previousChapterId, { toEnd: true })
  }, [manifest, goTo, settling])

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
    } else backPastStart()
  }, [spreads, spreadIndex, backPastStart, atEnd, setAtEnd, seekToPage, splitting, half, wide])

  const { stepStrip, clearStripStep } = useStripSteps({
    surface,
    manifest,
    stripTracker,
    first: stripFirst,
    seekVersion,
    prefs,
    fit,
    enhance,
    zoom,
    chrome,
    autoScroll,
    atEnd,
    continuousPastEnd: pastStripEnd,
    backPastStart,
  })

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
    autoScrolling && opening === null,
    autoScrollLevel,
    // Nobody asked to go on, so it waits for a last page still on its way.
    () => void (stripTracker.end?.() !== 'loading' && pastStripEnd()),
    () => stripTracker.pendingEnd?.() ?? null,
  )

  useReaderKeys({
    surface,
    manifest,
    chapterOpen,
    mode,
    prefs,
    pageCount,
    shownFrom,
    shownTo,
    chrome,
    setChrome,
    stripOpen,
    setStripOpen,
    shortcutsOpen,
    setShortcutsOpen,
    chaptersOpen,
    showChapters,
    atEnd,
    setAtEnd,
    endEarly,
    leave: back.go,
    next,
    previous,
    stepStrip,
    seekToPage,
    autoScrollLevel,
    setAutoScrollLevel,
    toggleAutoScroll,
    toggleFullscreen,
    bookmarkedPages,
    bookmarkDisabled,
    toggleBookmark: bookmarkPage,
    update,
    edit,
    shiftPairs,
    toggleAlwaysEnhance,
    zoomIn,
    zoomOut,
    zoomReset,
  })

  const turns = useMemo(
    () => turnsFrom(spreads, spreadIndex, splitting ? { half, wide } : null),
    [spreads, spreadIndex, splitting, half, wide],
  )
  const swipe = usePagedGestures(surface, {
    enabled: mode !== 'vertical' && !atEnd,
    zoom,
    zoomMax: ZOOM_MAX,
    rtl: prefs.direction === 'rtl',
    canTurnBack: spreadIndex > 0 || (splitting && half === 1) || manifest?.previousChapterId != null,
    canTurnForward: true,
    turns,
    leaving: opening !== null,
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
  const { onPointerDown, onSurfaceClick } = useReaderTaps({
    surface,
    mode,
    prefs,
    zoom,
    setZoom,
    zoomFocus,
    zoomAnimate,
    setChrome,
    next,
    previous,
    stepStrip,
    onOutside: notesOpen && !phoneSheet ? closeNotes : null,
  })

  // Only on the end screen: the server arms a checkpoint from the completing write, so there is
  // nothing to ask while the chapter is still open. Incognito reading writes nothing to arm one.
  const { data: checkpoint } = useRatingCheckpoint(manifest?.seriesId, chapterId, atEnd && !incognito)
  const setSoFar = useSetProvisionalRating()
  const { format: formatRating } = useRatingFormat()
  const dismissCheckpoint = useDismissRatingCheckpoint()

  // The manifest's read count is a snapshot from when the chapter opened, so finishing this one on
  // screen is added here, on the same condition the server uses. Incognito writes nothing.
  const readingCounted =
    !incognito &&
    manifest !== undefined &&
    !manifest.completed &&
    (finished || (recordedTo >= manifest.pageCount - 1 && !holdCompletion))

  const enterChapter = useStripCrossing({
    joined,
    chapterId,
    manifest,
    visit: chapterVisit,
    tracking,
    readingCounted,
    holdingProgress,
    saveLeaving,
    adopt,
  })

  const sitting = useReaderSitting({
    manifest,
    chapterId,
    besideId,
    chapterOpen,
    page: shownTo,
    atLastPage: pageCount > 0 && recordedTo >= pageCount - 1 && !holdCompletion,
    finished,
    peeked: peekFor === chapterId,
    atEnd,
    paused: pageCovered,
    autoScrolling,
    incognito,
    ahead,
  })

  // What the bars are told. Each group is the same object until something in it changes, so the bars
  // are drawn only then.
  const act = useStableActions({
    prevChapter: () => void goTo(manifest?.previousChapterId ?? null),
    nextChapter: toolbarNextChapter,
    openChapter: (target: number, label: string, back: boolean) => {
      setChaptersOpen(false)
      if (target !== chapterId) void goTo(target, { label, back })
    },
    shiftPairs,
    bookmark: bookmarkPage,
    notes: () => {
      setNotesThread(null)
      setNotesOpen((open) => !open)
    },
    prefs: edit,
    selection: setSelection,
    showCredits,
  })
  const canShift = pairRun !== null
  const shiftOn = pairRun?.shifted ?? false
  const pairShift = useMemo(
    () => (mode === 'double' && !atEnd ? { on: shiftOn, onToggle: canShift ? act.shiftPairs : null } : null),
    [mode, atEnd, shiftOn, canShift, act],
  )
  const hasPrevious = manifest?.previousChapterId != null
  const hasNext = ahead !== null
  const previousNumber = manifest?.previousChapterNumber ?? null
  const nextNumber = ahead?.sameSeries ? ahead.number : null
  const barPlace = useMemo<BarPlace>(
    () => ({
      page: shownFrom,
      pageLabel: pageNumber,
      shownTo,
      window: { first, count: shownCount },
      thumbs,
      bookmarkedPages,
      enhancedPages,
      upscalingPages,
      readingCounted,
      pairShift,
      hasPrevious,
      hasNext,
      previousNumber,
      nextNumber,
      onSeek: seekToPage,
      onPrevChapter: act.prevChapter,
      onNextChapter: act.nextChapter,
    }),
    [shownFrom, pageNumber, shownTo, first, shownCount, thumbs, bookmarkedPages, enhancedPages, upscalingPages, readingCounted, pairShift, hasPrevious, hasNext, previousNumber, nextNumber, seekToPage, act],
  )
  const barZoom = useMemo<BarZoom>(
    () => ({ level: zoom, max: ZOOM_MAX, onIn: zoomIn, onOut: zoomOut, onReset: zoomReset }),
    [zoom, zoomIn, zoomOut, zoomReset],
  )
  const barBookmark = useMemo<BarBookmark>(
    () => ({ on: bookmarked, disabled: bookmarkDisabled, offline: bookmarkOffline, onToggle: act.bookmark }),
    [bookmarked, bookmarkDisabled, bookmarkOffline, act],
  )
  const noteCount = manifest?.noteCount ?? 0
  const barNotes = useMemo<BarNotes>(() => ({ count: noteCount, open: notesOpen, onToggle: act.notes }), [noteCount, notesOpen, act])
  const serverEnhancing = server !== null
  const barEnhance = useMemo<BarEnhance>(() => ({ server: serverEnhancing, phase: enhancePhase }), [serverEnhancing, enhancePhase])
  const barAutoScroll = useMemo<AutoScrollControls>(
    () => ({ on: autoScroll, level: autoScrollLevel, onToggle: toggleAutoScroll, onLevel: setAutoScrollLevel }),
    [autoScroll, autoScrollLevel, toggleAutoScroll, setAutoScrollLevel],
  )
  const barSettings = useMemo<BarSettings>(
    () => ({
      onPrefs: act.prefs,
      autoLayout: autoVertical,
      selection,
      onSelection: act.selection,
      source,
      autoProfileId,
      profiles,
      incognito,
      onIncognito: setIncognito,
      hiddenCredits: hiddenCount > 0 || lastCut > 0 ? { count: hiddenCount, cut: lastCut > 0, onShow: act.showCredits } : null,
      onTapZonesShown: setTapZonesShown,
    }),
    [act, autoVertical, selection, source, autoProfileId, profiles, incognito, hiddenCount, lastCut],
  )
  const barTools = useMemo<BarTools>(
    () => ({
      chaptersOpen,
      onChapters: showChapters,
      onOpenChapter: act.openChapter,
      stripOpen,
      onToggleStrip: () => setStripOpen((open) => !open),
      fullscreen,
      onToggleFullscreen: toggleFullscreen,
      onShortcuts: () => setShortcutsOpen(true),
    }),
    [chaptersOpen, showChapters, act, stripOpen, fullscreen, toggleFullscreen],
  )

  // A cached manifest is shown only once the fresh one has landed and the resume is applied;
  // before that its prefs and position are a snapshot of the previous visit.
  // Also held while webtoon detection reads the first page headers (`guessing`), so a strip never opens paged.
  // A failure has something of its own to show, and a chapter without pages has none to wait for.
  useEffect(() => {
    // The end screen of a chapter whose only page never got drawn takes the place of that page.
    const ended = atEnd && endChapter === chapterId
    const undrawn = urls.length === 0
    if (isError || ended || (chapterOpen && !guessing && undrawn)) releasePicture()
  }, [isError, atEnd, endChapter, chapterId, chapterOpen, guessing, urls.length, releasePicture])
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
    // Scrolled into, the heading in the strip says it, unless it went by too fast.
    (!adopted || missedHeading) &&
    (prefs.chapterBanner || held !== null) && (
      <ChapterBanner
        key={`banner-${manifest.chapterId}`}
        quiet={!prefs.chapterBanner}
        seriesTitle={manifest.seriesTitle}
        label={serverChapterLabel(manifest.label)}
        pageCount={shownCount}
        coverUrl={manifest.seriesCoverUrl}
      />
    )
  )
  // Also drawn while another chapter opens when a note is being written, so its text stays.
  const notes = (manifest: ReaderManifest, away: boolean) => (
    <ReaderNotes
      key="notes"
      manifest={manifest}
      away={away}
      onDraft={setNoteDraft}
      margin={
        !phoneSheet && prefs.notesBeside
          ? {
              surface,
              vertical: mode === 'vertical',
              shownPages: spreads[spreadIndex] ?? [page],
              page,
              finished: manifest.completed || finished,
              zoomed: zoom !== 1,
              layoutKey: `${mode}:${fit}:${prefs.scale}:${seriesWidth}:${chapterWidth}:${spreadIndex}:${half}:${shownFrom}-${shownTo}:${zoom}`,
              lift: !chrome ? 'none' : stripOpen ? 'strip' : 'bar',
              onGoToPage: seekToPage,
            }
          : null
      }
      loaded={notesLoaded}
      onLoadFailed={() => {
        setNotesLoaded(false)
        closeNotes()
      }}
      opened={notesOpen}
      onClose={closeNotes}
      phoneSheet={phoneSheet}
      page={atEnd ? null : page}
      threadId={notesThread?.chapterId === manifest.chapterId ? notesThread.rootId : null}
      onGoToPage={(target) => {
        setAtEnd(false)
        seekToPage(target)
        if (phoneSheet) setNotesOpen(false)
      }}
      beside={prefs.notesBeside}
      onBeside={(notesBeside) => edit({ notesBeside })}
    />
  )
  if (manifest) notesFor.current = manifest
  const draftNotes = noteDraft && notesFor.current ? notes(notesFor.current, true) : null
  if (!isError && (isLoading || (manifest && (resumedFor !== manifest.chapterId || guessing)))) {
    return (
      <div className="reader-root">
        <ReaderStage key="stage" waiting held={held} />
        {opening && banner}
        {draftNotes}
      </div>
    )
  }

  if (!manifest || (isError && resumedFor !== manifest.chapterId)) {
    // Only a 404 means the file is the problem; anything else (network, 401, 500) is worth retrying.
    const unreadable = !isError || (error instanceof ApiError && error.status === 404)
    return (
      <div className="reader-root">
        <Center h="100dvh" className="reader-message">
          {isPaused || isOfflineUnavailable(error) ? (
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
        {draftNotes}
      </div>
    )
  }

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
        prefs={view}
        place={barPlace}
        zoom={barZoom}
        bookmark={barBookmark}
        notes={barNotes}
        enhance={barEnhance}
        autoScroll={barAutoScroll}
        settings={barSettings}
        tools={barTools}
        status={sitting.status}
        footStatus={sitting.footStatus}
        visible={chrome}
        onHold={setToolbarHeld}
        onReveal={showBars}
      />

      <ReaderStage
        key="stage"
        held={held}
        rtl={prefs.direction === 'rtl'}
        surface={
          atEnd
            ? null
            : {
                ref: setSurface,
                // Continuous mode scrolls one way only, unless the reader has zoomed in or set 1:1 past
                // 100%, the cases where panning across a page is what was asked for.
                scroll: mode === 'vertical' && zoom === 1 && !(fit === 'original' && prefs.scale > 100) ? 'vertical' : undefined,
                onPointerDown,
                onClick: onSurfaceClick,
              }
        }
        strip={
          mode === 'vertical'
            ? {
                chapterId,
                urls: stripUrls,
                first: stripFirst,
                firstCut: stripStart?.cut ?? 0,
                skipped: stripFirst - first,
                above,
                below,
                divider: joined.divider,
                onEnter: enterChapter,
                onEndShown,
                onSeekOutside: seekToPage,
                onDropAbove: joined.letGo,
                makeRoom: joined.makeRoom,
                onNoRoom: joined.noRoom,
                page,
                onPageChange: onStripPage,
                seekVersion,
                seekOffset: seekAt.offset,
                seekSmooth: seekAt.smooth,
                onPastEnd: continuousPastEnd,
                hasNext: sitting.stripNext.hasNext,
                nextLabel: sitting.stripNext.label,
                fit,
                scale: prefs.scale,
                maxWidth: prefs.maxWidth,
                pageWidth: seriesWidth,
                onPageWidth: onStripWidth,
                tone,
                gap: prefs.pageGap,
                label: stripCore.label,
                enhance,
                enhanceMethod,
                enhanceFallback: prefs.enhanceFallback,
                server,
                onStretched,
                onEnhanceRange,
                tracker: stripTracker,
                adaptiveScroll: prefs.adaptiveScroll,
                onRailSeek: clearStripStep,
                lastCut,
                zoom,
                sizes: manifest.pageSizes,
              }
            : null
        }
        paged={
          mode === 'vertical'
            ? null
            : {
                urls,
                spread: spreads[spreadIndex] ?? [0],
                fit,
                direction: prefs.direction,
                zoom,
                zoomFocus,
                zoomAnimate,
                scale: pagedScale,
                tone,
                label: serverChapterLabel(manifest.label),
                onMeasure: (index, image) => {
                  measure(index, image)
                  ground.note(index, image)
                },
                cropBorders: prefs.cropBorders,
                splitWide: mode === 'paged' ? prefs.splitWide : 'off',
                half,
                enhance,
                enhanceMethod,
                enhanceFallback: prefs.enhanceFallback,
                server,
                preload: preloadPages,
                onStretched,
                sizes: manifest.pageSizes,
                swipe,
                turns,
                covered: held !== null,
                onDrawn: releasePicture,
              }
        }
      />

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
        phase={!chrome && !recapToldAbove && (recapPhase === 'offer' || recapPhase === 'skipped') ? recapPhase : null}
        onSkip={() => {
          skipRecap(true)
          setRecap({ chapterId, phase: 'done' })
        }}
      />

      {stripMounted && (
        <div
          className="reader-strip-wrap"
          data-visible={chrome && stripOpen}
          inert={!stripOpen || undefined}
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

      {notes(manifest, false)}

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
