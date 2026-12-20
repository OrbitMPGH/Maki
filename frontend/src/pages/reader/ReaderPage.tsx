import '../../styles/reader.css'
import { Center, Switch, VisuallyHidden } from '@mantine/core'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyBoundary } from '../../components/LazyOverlay'
import { useNavigate, useParams, useSearchParams } from 'react-router-dom'
import { api, ApiError, isOfflineUnavailable } from '../../api/client'
import { Trans, useLingui } from '@lingui/react/macro'
import { EmptyState } from '../../components/ui/EmptyState'
import { useDocumentTitle } from '../../lib/documentTitle'
import { getConnectivity, useConnectivity } from '../../lib/connectivity'
import { settleQueuedProgress } from '../../pwa/progressQueue'
import {
  flushProgress, manifestServedOffline, prefetchReaderCredits, readerCreditsQuery, readerRecapQuery, useBookmarks, useReaderEnding,
  useReaderManifest, useToggleBookmark, type ReaderManifest,
} from '../../api/reader'
import { notesEscapeCloses } from '../../components/notes/notesEscape'
import { usePhoneSheet } from '../../components/notes/phone'

const LazyNotesPanel = retryableLazy(() => import('../../components/notes/NotesPanel'))
const LazyNotesDropdown = retryableLazy(() => import('../../components/notes/NotesDropdown').then((m) => ({ default: m.NotesDropdown })))
const LazyAdaptiveDebugHud = retryableLazy(() => import('./AdaptiveDebugHud'))
import ChapterBanner from './ChapterBanner'
import ChapterEnd from './ChapterEnd'
import NotesMargin from './NotesMargin'
import { RatingCheckpointPrompt } from '../../components/series/RatingCheckpointPrompt'
import { useDismissRatingCheckpoint, useRatingCheckpoint, useSetProvisionalRating } from '../../api/hooks'
import { useRatingFormat } from '../../api/ratings'
import { useChapterNotes } from '../../api/notes'
import { useSeriesOutlook } from '../../api/releases'
import { notifications, okToast } from '../../lib/toast'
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
import { peekWebtoonGuess, probeWebtoon, webtoonFromSizes } from './pageShape'
import { BACKGROUNDS, enhanceFor, toneFilter, useReaderPrefs, type ReaderPrefs } from './prefs'
import { effectiveEnhanceMethod } from './enhanceMethods'
import { usePageUrls, usePreload, useWarmChapter } from './usePageUrls'
import { useReaderProgress, worthResending } from './useReaderProgress'
import { adjacentBookmark } from './bookmarkSteps'
import { useReaderBack } from './useReaderBack'
import { useReaderGround } from './useEdgeBackground'
import { useIdleCursor } from './useIdleCursor'
import { useReadingClock } from './useReadingClock'
import { useWakeLock } from './useWakeLock'
import { spreadIndexOf, usePageAspects, useSpreads } from './useSpreads'
import { saveSeriesPageWidth, seriesPageWidth, sizedByPixels } from './pageWidth'
import { serverChapterLabel } from '../../format'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { useAutoScroll, useAutoScrollLevel } from './useAutoScroll'
import { useLinger } from './useLinger'
import ProgressRail from './ProgressRail'
import {
  createStripTracker, liveStripOffset, resumeOffsetOf, useSettledOffset, useStripOffset, type StripAnchor, type StripResume,
} from './stripPosition'
import { usePagedGestures } from './usePagedGestures'
import { useStripZoom } from './useStripZoom'
import { CREDITS_MIN_PAGES, clampToCut, clampToWindow, creditWindow, tailCut, type PageWindow } from './creditWindow'
import { isInsideOverlay, overlayOpen } from './overlayKeys'
import { stripTapActionAt, tapActionAt } from './tapZones'
import TapZoneOverlay from './TapZoneOverlay'
import { adaptiveDebug, anchorAtY, isAdaptiveDebugEnabled, type TurnTrigger } from './adaptiveDebug'

const ZOOM_STEP = 0.25
const ZOOM_MAX = 4
const DOUBLE_TAP_ZOOM = 2
const DOUBLE_TAP_MS = 250
const DOUBLE_TAP_SLOP = 40
const WARM_NEXT_WITHIN = 3
const RECAP_SKIPPED_MS = 2400
const CREDITS_WAIT_MS = 1200
let creditsWaitMs = CREDITS_WAIT_MS

export function setCreditsWaitMsForTest(ms: number | null) { creditsWaitMs = ms ?? CREDITS_WAIT_MS }
const PLAIN_SEEK = { offset: 0, smooth: false }
const CHROME_HIDE_MS = 4000
const WIDTH_SAMPLES = 3
const NO_PAGES: ReadonlySet<number> = new Set()
const NO_AUTO_PAGES: AutoPages = { wanted: NO_PAGES, plain: NO_PAGES }
const CHAPTER_SETTLE_MS = 800
const FLUSH_WAIT_MS = 2000
const FLUSH_RETRY_MS = 3000
const STRIP_STEP_SHARE = 0.85
const STRIP_STEP_CHAIN_MS = 900
const STRIP_STEP_DEBOUNCE_MS = 90
const STRIP_BOTTOM_EPSILON = 2
const MAX_STRIP_HISTORY = 64

function useWebtoonGuess(urls: string[], active: boolean, from: number, sizes: ReaderManifest['pageSizes']): boolean | undefined {
  const cached = active && urls.length > 0 ? (webtoonFromSizes(sizes, from) ?? peekWebtoonGuess(urls, from)) : undefined
  const [guess, setGuess] = useState<{ urls: string[]; webtoon: boolean } | null>(null)
  useEffect(() => {
    if (!active || urls.length === 0 || cached !== undefined) return
    const controller = new AbortController()
    void probeWebtoon(urls, from, controller.signal).then((webtoon) => { if (!controller.signal.aborted) setGuess({ urls, webtoon }) })
    return () => controller.abort()
  }, [urls, active, from, cached])
  if (!active) return false
  if (cached !== undefined) return cached
  return guess?.urls === urls ? guess.webtoon : undefined
}

function PageStatus({ pageNumber, pageCount }: { pageNumber: string; pageCount: number }) {
  return (
    <VisuallyHidden role="status" aria-live="polite">
      <Trans>
        Page {pageNumber} of {pageCount}
      </Trans>
    </VisuallyHidden>
  )
}

export default function ReaderPage() {
  const { chapterId: param } = useParams()
  const chapterId = Number(param)
  const navigate = useNavigate()
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const { data: manifest, error, isLoading, isError, isFetching, refetch } = useReaderManifest(chapterId)
  const back = useReaderBack(manifest?.seriesId)
  useDocumentTitle(manifest ? `${manifest.seriesTitle} - ${serverChapterLabel(manifest.label)}` : null)
  const { prefs, update, keepForSeries, selection, setSelection, source, autoProfileId, profiles } = useReaderPrefs(manifest, !isFetching && !isError)
  const [handPicked, setHandPicked] = useState<{ seriesId: number; mode: boolean; fit: boolean } | null>(null)
  const picked = handPicked != null && handPicked.seriesId === manifest?.seriesId ? handPicked : null
  const [page, setPage] = useState(0)
  const [half, setHalf] = useState<0 | 1>(0)
  const [seekVersion, setSeekVersion] = useState(0)
  const [seekAt, setSeekAt] = useState(PLAIN_SEEK)
  const windowRef = useRef<PageWindow>({ first: 0, last: Number.MAX_SAFE_INTEGER })
  const seekToPage = useCallback((index: number, toHalf: 0 | 1 = 0, at = PLAIN_SEEK) => {
    setPage(clampToWindow(index, windowRef.current))
    setHalf(toHalf)
    setSeekAt(at)
    setSeekVersion((v) => v + 1)
  }, [])
  const [resumedFor, setResumedFor] = useState<number | null>(null)
  const [startedFor, setStartedFor] = useState<number | null>(null)
  const [recap, setRecap] = useState<{ chapterId: number; phase: 'offer' | 'skipped' | 'done' } | null>(null)
  const [queued, setQueued] = useState<{ chapterId: number; resumePage: number; resumeOffset: number; finished: boolean } | null>(null)
  const [creditsVisit, setCreditsVisit] = useState<{ chapterId: number; head: boolean; tail: boolean | null; cut?: boolean } | null>(null)
  const [creditsWaited, setCreditsWaited] = useState<number | null>(null)
  const [creditsShown, setCreditsShown] = useState<number | null>(null)
  const [stripTracker] = useState(createStripTracker)
  const [resumedAt, setResumedAt] = useState<StripResume | null>(null)
  const enterAtEndRef = useRef(false)
  const leavingRef = useRef(false)
  const lastTransitionRef = useRef(0)
  const changingChapterRef = useRef(false)
  const mountedRef = useRef(true)
  useEffect(() => { mountedRef.current = true; return () => { mountedRef.current = false } }, [])
  const [chrome, setChrome] = useState(false)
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
  const [finishedFor, setFinishedFor] = useState<number | null>(null)
  const [shortcutsOpen, setShortcutsOpen] = useState(false)
  const [tapZonesShown, setTapZonesShown] = useState(false)
  const [notesOpen, setNotesOpen] = useState(false)
  const [notesLoaded, setNotesLoaded] = useState(false)
  if (notesOpen && !notesLoaded) setNotesLoaded(true)
  const endMounted = useLinger(atEnd, reduceMotion() ? 0 : pacedMs(DUR.medium))
  const [surface, setSurface] = useState<HTMLDivElement | null>(null)
  const [autoScroll, setAutoScroll] = useState(false)
  const [autoScrollLevel, setAutoScrollLevel] = useAutoScrollLevel()
  const [notesThread, setNotesThread] = useState<{ chapterId: number; rootId: number } | null>(null)
  const phoneSheet = usePhoneSheet()
  const [searchParams, setSearchParams] = useSearchParams()
  const notesParam = searchParams.get('notes')
  const pageParam = searchParams.get('page')
  const askedPageRef = useRef<{ chapterId: number; page: number } | null>(null)
  const [peekFor, setPeekFor] = useState<number | null>(null)
  const pageCount = manifest?.pageCount ?? 0
  const urls = usePageUrls(chapterId, pageCount, manifest?.pageVersion)
  const thumbs = usePageUrls(chapterId, pageCount, manifest?.pageVersion, true, stripOpen || chrome)
  const { wide, measure, pageWidth: pagedWidth, pageWidthSamples: pagedSamples } = usePageAspects(urls)
  const offline = useConnectivity() === 'offline'
  const creditsWanted = prefs.hideCredits && manifest?.chapterId === chapterId && pageCount >= CREDITS_MIN_PAGES && !offline && !manifestServedOffline(chapterId)
  const storedCredits = manifest?.chapterId === chapterId ? manifest.credits : null
  const { data: creditsFound, isError: creditsFailed } = useQuery({
    ...readerCreditsQuery(chapterId, manifest?.pageVersion), enabled: creditsWanted,
    initialData: storedCredits && manifest ? { ...storedCredits, pageVersion: manifest.pageVersion } : undefined,
  })
  const creditsPending = creditsWanted && creditsFound === undefined && !creditsFailed
  const creditsHeld = creditsPending && creditsWaited !== chapterId
  const visit = creditsVisit?.chapterId === chapterId ? creditsVisit : null
  const credits = creditsWanted && creditsShown !== chapterId ? creditsFound : undefined
  const pageWindow = useMemo(() => creditWindow(pageCount, credits, visit?.head ?? false, visit?.tail ?? false), [pageCount, credits, visit?.head, visit?.tail])
  windowRef.current = pageWindow
  const { first, last } = pageWindow
  const shownCount = last - first + 1
  const hiddenCount = pageCount > 0 ? pageCount - shownCount : 0
  const shownUrls = useMemo(() => (first === 0 && last === urls.length - 1 ? urls : urls.slice(first, last + 1)), [urls, first, last])
  const autoWanted = prefs.autoWebtoon && prefs.mode !== 'vertical' && !picked?.mode && pageCount > 0
  const webtoon = useWebtoonGuess(urls, autoWanted, manifest?.resumePage ?? 0, manifest?.pageSizes)
  const autoVertical = autoWanted && webtoon === true
  const mode = autoVertical ? 'vertical' : prefs.mode
  const lastCut = mode === 'vertical' ? tailCut(pageCount, credits, pageWindow, Boolean(visit?.tail && visit.cut !== false)) : 0
  const fit = autoVertical && !picked?.fit && prefs.fit === 'height' ? 'original' : prefs.fit
  const view = useMemo<ReaderPrefs>(() => ({ ...prefs, mode, fit }), [prefs, mode, fit])
  const [stripWidth, setStripWidth] = useState<{ urls: string[]; width: number; samples: number } | null>(null)
  const onStripWidth = useCallback(
    (width: number, samples: number) =>
      setStripWidth((prev) => prev?.urls === shownUrls && prev.width === width && prev.samples >= WIDTH_SAMPLES ? prev : { urls: shownUrls, width, samples }),
    [shownUrls],
  )
  const [, setWidthSaves] = useState(0)
  const seriesWidth = manifest ? seriesPageWidth(manifest.seriesId, manifest.pageWidth) : null
  const strip = stripWidth?.urls === shownUrls ? stripWidth : null
  const chapterWidth = mode === 'vertical' ? (strip?.width ?? null) : pagedWidth
  const chapterSamples = mode === 'vertical' ? (strip?.samples ?? 0) : pagedSamples
  const widthSeries = manifest?.chapterId === chapterId ? manifest.seriesId : null
  const widthApplies = sizedByPixels(mode, fit)
  const widthSettled = chapterSamples >= Math.min(WIDTH_SAMPLES, shownCount)
  useEffect(() => {
    if (widthSeries == null || !widthApplies || seriesWidth != null || chapterWidth == null || !widthSettled) return
    saveSeriesPageWidth(widthSeries, chapterWidth)
    setWidthSaves((n) => n + 1)
  }, [widthSeries, widthApplies, seriesWidth, chapterWidth, widthSettled])
  const pagedScale = fit === 'original' && seriesWidth != null && pagedWidth != null ? (prefs.scale * seriesWidth) / pagedWidth : prefs.scale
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
      if (layout && autoVertical) { keepForSeries({ mode, fit, ...patch, autoWebtoon: false }); return }
      update(patch)
    },
    [manifest, update, keepForSeries, autoVertical, mode, fit],
  )
  const splitting = mode === 'paged' && prefs.splitWide === 'split'
  useEffect(() => { if (!splitting) setHalf(0) }, [splitting])
  const onStripPage = useCallback((index: number) => { setPage(index); setHalf(0) }, [])
  const spreads = useSpreads(pageCount, wide, mode === 'double', first, last)
  const spreadIndex = useMemo(() => spreadIndexOf(spreads, page), [spreads, page])
  const shownTo = useMemo(() => Math.max(page, ...(spreads[spreadIndex] ?? [])), [spreads, spreadIndex, page])
  const pageNumber = shownTo > page ? `${page - first + 1}-${shownTo - first + 1}` : `${page - first + 1}`
  const heldBack = splitting && half === 0 && wide[shownTo] && shownTo >= last
  const recordedTo = heldBack ? Math.max(0, shownTo - 1) : shownTo >= last ? Math.max(shownTo, pageCount - 1) : shownTo
  const ground = useReaderGround(prefs.background, urls, page, shownTo, mode === 'vertical')
  const cursorIdle = useIdleCursor(chromeHeld || shortcutsOpen || notesOpen)
  const holdCompletion = heldBack && recordedTo >= pageCount - 1
  // list-state: bookmarks only mark pages; a failed load leaves the marks off and the reader works on.
  const { data: bookmarks, isLoading: bookmarksLoading } = useBookmarks(chapterId)
  const toggleBookmark = useToggleBookmark(chapterId)
  const bookmarkOffline = offline
  const bookmarkDisabled = bookmarkOffline || bookmarksLoading
  const bookmarkedPages = useMemo(() => new Set((bookmarks ?? []).map((b) => b.pageIndex)), [bookmarks])
  const bookmarked = bookmarkedPages.has(page)
  const preloadPages = useMemo(
    () => mode === 'vertical' || prefs.preload <= 0 ? [] : spreads.slice(spreadIndex, spreadIndex + 1 + prefs.preload).flat(),
    [spreads, spreadIndex, mode, prefs.preload],
  )
  const heldPages = useMemo(
    () => (preloadPages.length === 0 ? [] : [...spreads.slice(Math.max(0, spreadIndex - 2), spreadIndex).flat(), ...preloadPages]),
    [preloadPages, spreads, spreadIndex],
  )
  usePreload(urls, heldPages, measure)
  const current = manifest?.chapterId === chapterId ? manifest : undefined
  const enhance = enhanceFor(prefs, manifest?.tier)
  const enhanceBefore = useRef<{ seriesId: number; level: ReaderPrefs['enhance'] } | null>(null)
  useEffect(() => { if (prefs.enhance !== 'always') enhanceBefore.current = null }, [prefs.enhance])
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
      : level === 'always' ? t`Enhance: Always` : level === 'auto' ? t`Enhance: Auto` : t`Enhance: Off`
    notifications.update({ id: 'reader-enhance', message, autoClose: 1500 })
  }
  const enhanceMethod = effectiveEnhanceMethod(prefs, current?.enhanceServer?.default)
  const serverModel = current ? serverModelFor(enhance, enhanceMethod, current.enhanceServer, offline || manifestServedOffline(chapterId)) : null
  const [stripRange, setStripRange] = useState<{ pages: number[]; beyond: number }>({ pages: [], beyond: 0 })
  const onEnhanceRange = useCallback((_pages: number[], beyond: number, server: number[]) => setStripRange({ pages: server, beyond }), [])
  const enhanceWindow = useMemo(() => {
    if (!serverModel) return []
    if (mode !== 'vertical') return preloadPages.length > 0 ? preloadPages : (spreads[spreadIndex] ?? [])
    return stripRange.pages
  }, [serverModel, mode, preloadPages, spreads, spreadIndex, stripRange])
  const nextChapterId = current?.nextChapterId ?? null
  const beyondEnd =
    !serverModel || nextChapterId == null || resumedFor !== chapterId
      ? 0
      : mode === 'vertical' ? stripRange.beyond : prefs.preload > 0 ? Math.max(0, spreadIndex + 1 + prefs.preload - spreads.length) * (mode === 'double' ? 2 : 1) : 0
  const wholeNext = prefs.enhanceWholeChapter && serverModel !== null && resumedFor === chapterId
  const enhanceNext = useMemo(
    () => nextChapterId != null && (beyondEnd > 0 || wholeNext) ? { chapterId: nextChapterId, pages: Array.from({ length: beyondEnd }, (_, index) => index) } : null,
    [nextChapterId, beyondEnd, wholeNext],
  )
  const [autoPages, setAutoPages] = useState<AutoPages>(NO_AUTO_PAGES)
  const onStretched = useCallback((wanted: ReadonlySet<number>, plain: ReadonlySet<number>) => setAutoPages({ wanted, plain }), [])
  const wholeFrom = mode === 'vertical' ? page : (spreads[spreadIndex]?.[0] ?? page)
  const enhanceWhole = useMemo(
    () => !current || resumedFor !== chapterId ? undefined : prefs.enhanceWholeChapter && serverModel ? { from: wholeFrom, pageCount } : null,
    [current, resumedFor, chapterId, prefs.enhanceWholeChapter, serverModel, wholeFrom, pageCount],
  )
  const server = useServerEnhance(chapterId, serverModel, enhanceWindow, current?.pageVersion, enhance === 'auto' ? autoPages : null, enhanceNext, enhanceWhole)
  const serverStates = server?.states
  const enhancedPages = useMemo(() => serverStates ? new Set([...serverStates].filter(([, state]) => state === 'ready').map(([index]) => index)) : undefined, [serverStates])
  const upscalingPages = useMemo(() => serverStates ? new Set([...serverStates].filter(([, state]) => state === 'working').map(([index]) => index)) : undefined, [serverStates])
  const onScreen = useMemo(() => (atEnd ? [] : mode === 'vertical' ? [page] : (spreads[spreadIndex] ?? [page])), [atEnd, mode, page, spreads, spreadIndex])
  const enhancePhase = useEnhancePhase(server, onScreen)
  const tone = useMemo(() => toneFilter(prefs), [prefs])
  const autoScrolling = autoScroll && mode === 'vertical' && !atEnd && !chrome && !shortcutsOpen && !notesOpen
  useWakeLock(prefs.keepAwake, autoScrolling)
  const invalidateProgress = useCallback(
    (seriesId: number) => {
      void queryClient.invalidateQueries({ queryKey: ['reader-progress', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['reader-continue', seriesId] })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      void queryClient.invalidateQueries({ queryKey: ['home', 'reading'] })
      void queryClient.invalidateQueries({ queryKey: ['progress'] })
      void queryClient.invalidateQueries({ queryKey: ['stats'] })
      void queryClient.invalidateQueries({ queryKey: ['settings', 'ui'], refetchType: 'none' })
    },
    [queryClient],
  )
  const seriesId = manifest?.seriesId
  const onFlushed = useCallback(() => { if (seriesId != null) invalidateProgress(seriesId) }, [seriesId, invalidateProgress])
  const tracking = resumedFor === manifest?.chapterId && !incognito
  const finished = finishedFor != null && finishedFor === manifest?.chapterId
  const nearEnd = atEnd || (pageCount > 0 && (mode === 'vertical' ? page >= last + 1 - WARM_NEXT_WITHIN : spreadIndex >= spreads.length - WARM_NEXT_WITHIN))
  useChapterNotes(manifest?.chapterId ?? 0, nearEnd && (manifest?.noteCount ?? 0) > 0)
  useSeriesOutlook(manifest?.seriesId ?? 0, nearEnd && manifest != null && manifest.nextChapterId == null)
  useWarmChapter(manifest?.nextChapterId ?? null, resumedFor === manifest?.chapterId && nearEnd && prefs.preload > 0, Math.max(2, prefs.preload))
  const recapWanted = mode === 'vertical' && manifest != null && startedFor === manifest.chapterId && manifest.previousChapterId != null
  const { data: recapFound } = useQuery({ ...readerRecapQuery(chapterId), enabled: recapWanted })
  const recapEnd = useMemo(
    () => recapWanted && recapFound?.page != null && recapFound.page < pageCount ? { page: recapFound.page, offset: recapFound.offset ?? 0 } : null,
    [recapWanted, recapFound, pageCount],
  )
  const recapAhead = mode === 'vertical' && resumedFor === manifest?.chapterId && nearEnd ? (manifest?.nextChapterId ?? null) : null
  useEffect(() => { if (recapAhead != null) void queryClient.prefetchQuery(readerRecapQuery(recapAhead)) }, [recapAhead, queryClient])
  const creditsAhead = prefs.hideCredits && !offline && resumedFor === manifest?.chapterId && !creditsPending ? (manifest?.nextChapterId ?? null) : null
  useEffect(() => { if (creditsAhead != null) void prefetchReaderCredits(queryClient, creditsAhead) }, [creditsAhead, queryClient])
  const recapPhase = recap?.chapterId === chapterId ? recap.phase : null
  const skipRecap = useCallback((smooth: boolean) => { if (recapEnd) seekToPage(recapEnd.page, 0, { offset: recapEnd.offset, smooth }) }, [recapEnd, seekToPage])
  useEffect(() => {
    if (!recapEnd || recapPhase !== null) return
    if (page > recapEnd.page || (page === recapEnd.page && page !== first)) { setRecap({ chapterId, phase: 'done' }) } else if (prefs.autoSkipRecap && page === first) {
      skipRecap(false)
      setRecap({ chapterId, phase: 'skipped' })
    } else { setRecap({ chapterId, phase: 'offer' }) }
  }, [recapEnd, recapPhase, page, first, prefs.autoSkipRecap, chapterId, skipRecap])
  const recapSettled = useSettledOffset(stripTracker, mode === 'vertical' && recapPhase === 'offer', chapterId)
  const pastRecap = recapEnd != null && (page > recapEnd.page || (page === recapEnd.page && recapSettled?.page === page && recapSettled.offset >= recapEnd.offset - 0.01))
  useEffect(() => { if (recapPhase === 'offer' && pastRecap) setRecap({ chapterId, phase: 'done' }) }, [recapPhase, pastRecap, chapterId])
  useEffect(() => {
    if (recapPhase !== 'skipped') return
    const timer = setTimeout(() => setRecap({ chapterId, phase: 'done' }), RECAP_SKIPPED_MS)
    return () => clearTimeout(timer)
  }, [recapPhase, chapterId])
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
  useEffect(() => {
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId === manifest.chapterId) return
    let cancelled = false
    const opened = manifest
    void (async () => {
      const { rows, sent } = await settleQueuedProgress(opened.chapterId)
      let base: ReaderManifest = opened
      if (sent) {
        const fresh = await api<ReaderManifest>(`/reader/chapter/${opened.chapterId}`).catch(() => null)
        if (fresh && !cancelled) { base = fresh; queryClient.setQueryData(['reader-manifest', opened.chapterId], fresh) }
      }
      if (cancelled) return
      const waiting = getConnectivity() === 'offline' ? rows : []
      const resumePage = waiting.reduce((furthest, row) => Math.max(furthest, row.pageIndex), base.resumePage)
      setQueued({ chapterId: opened.chapterId, resumePage, resumeOffset: resumeOffsetOf(waiting, resumePage, base), finished: waiting.some((row) => row.completed) })
    })()
    return () => { cancelled = true }
  }, [manifest, isFetching, isError, resumedFor, queued, queryClient])
  useEffect(() => {
    if (!manifest || isFetching || isError || resumedFor === manifest.chapterId) return
    if (queued?.chapterId !== manifest.chapterId) return
    if (creditsHeld) return
    setResumedFor(manifest.chapterId)
    setQueued(null)
    const toEnd = enterAtEndRef.current
    enterAtEndRef.current = false
    const found = creditsWanted ? creditsFound : undefined
    setCreditsVisit({ chapterId: manifest.chapterId, head: found !== undefined, tail: found !== undefined ? true : null, cut: true })
    setCreditsShown(null)
    setCreditsWaited(null)
    const shown = creditWindow(manifest.pageCount, found, true, true)
    const lastPage = Math.max(0, manifest.pageCount - 1)
    const asked = askedPageRef.current?.chapterId === manifest.chapterId ? askedPageRef.current.page : null
    if (asked !== null) askedPageRef.current = null
    setPeekFor(asked !== null || toEnd ? manifest.chapterId : null)
    const stored = asked !== null ? Math.min(asked, lastPage) : queued.resumePage <= lastPage ? Math.max(0, queued.resumePage) : 0
    const saved = clampToWindow(stored, shown)
    const resumed = asked === null && !toEnd && saved === queued.resumePage ? queued.resumeOffset : 0
    const fromStart = !toEnd && saved === shown.first && stored <= shown.first && resumed === 0
    const cut = !toEnd && found && saved === shown.last ? tailCut(manifest.pageCount, found, shown, true) : 0
    const offset = clampToCut(fromStart && found ? found.headOffset : resumed, cut)
    seekToPage(toEnd ? shown.last : saved, 0, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
    setResumedAt({ chapterId: manifest.chapterId, page: saved, offset })
    setStartedFor(fromStart ? manifest.chapterId : null)
    setZoom(1)
    zoomAnimate.current = false
    setAtEnd(false)
    setFinishedFor(queued.finished ? manifest.chapterId : null)
    leavingRef.current = false
    if (changingChapterRef.current) lastTransitionRef.current = Date.now()
    changingChapterRef.current = false
  }, [manifest, isFetching, isError, resumedFor, queued, seekToPage, creditsHeld, creditsWanted, creditsFound])
  useEffect(() => {
    if (!creditsPending || resumedFor === chapterId) return
    const timer = setTimeout(() => setCreditsWaited(chapterId), creditsWaitMs)
    return () => clearTimeout(timer)
  }, [creditsPending, resumedFor, chapterId])
  const holdPlace = useCallback(() => {
    const place = stripTracker.get()
    const offset = mode === 'vertical' && place?.page === page ? place.offset : 0
    seekToPage(page, half, offset > 0 ? { offset, smooth: false } : PLAIN_SEEK)
  }, [stripTracker, mode, page, half, seekToPage])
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
  useEffect(() => { if (resumedFor === chapterId && !atEnd && (page < first || page > last)) seekToPage(page) }, [resumedFor, chapterId, atEnd, page, first, last, seekToPage])
  const showCredits = useCallback(() => {
    setCreditsShown(chapterId)
    windowRef.current = creditWindow(pageCount, undefined, false, false)
    if (page === first && first > 0) seekToPage(0)
    else holdPlace()
  }, [chapterId, page, first, pageCount, seekToPage, holdPlace])
  useEffect(() => {
    if (notesParam === null) return
    const rootId = Number(notesParam)
    if (Number.isInteger(rootId) && rootId > 0) { setNotesThread({ chapterId, rootId }); setNotesOpen(true) }
    setSearchParams(
      (current) => { const next = new URLSearchParams(current); next.delete('notes'); return next },
      { replace: true },
    )
  }, [notesParam, chapterId, setSearchParams])
  useEffect(() => {
    if (pageParam === null) return
    const page = Number(pageParam)
    if (Number.isInteger(page) && page >= 1) askedPageRef.current = { chapterId, page: page - 1 }
    setSearchParams(
      (current) => { const next = new URLSearchParams(current); next.delete('page'); return next },
      { replace: true },
    )
  }, [pageParam, chapterId, setSearchParams])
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
  useEffect(() => { document.body.classList.add('reader-open'); return () => document.body.classList.remove('reader-open') }, [])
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
      if (document.fullscreenElement) void document.exitFullscreen().catch(() => {})
    }
  }, [])
  const toggleFullscreen = useCallback(() => {
    if (!document.fullscreenEnabled) return
    if (document.fullscreenElement) { void document.exitFullscreen().catch(() => {}) } else { void document.documentElement.requestFullscreen().catch(() => {}) }
  }, [])
  const goToChapter = useCallback(
    async (target: number | null, complete: boolean, toEnd = false) => {
      if (target === null || leavingRef.current) return
      leavingRef.current = true
      enterAtEndRef.current = toEnd
      const held = holdingProgress()
      if (manifest && tracking && (finished || !held)) {
        const done = complete || finished
        const seconds = clock.take()
        const { chapterId: leftId, seriesId } = manifest
        const at = done ? pageCount - 1 : recordedTo
        const offset = done ? undefined : liveStripOffset(stripTracker, recordedTo, stripOffset)
        const flushed = (async () => {
          await settleProgress()
          const completed = done || (holdCompletion ? false : undefined)
          await flushProgress(leftId, seriesId, at, completed, seconds, pageCount, offset).catch(async (error: unknown) => {
            if (!worthResending(error)) return
            await new Promise((resolve) => setTimeout(resolve, FLUSH_RETRY_MS))
            await flushProgress(leftId, seriesId, at, completed, undefined, pageCount, offset).catch(() => {})
          })
          invalidateProgress(seriesId)
        })()
        await Promise.race([flushed, new Promise((resolve) => setTimeout(resolve, FLUSH_WAIT_MS))])
      }
      if (!mountedRef.current) return
      queryClient.removeQueries({ queryKey: ['reader-manifest', target] })
      changingChapterRef.current = true
      navigate(`/read/${target}`, { replace: true })
    },
    [manifest, navigate, recordedTo, holdCompletion, pageCount, queryClient, invalidateProgress, tracking, clock, finished, settleProgress, holdingProgress, stripTracker, stripOffset],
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
  const { data: ending } = useReaderEnding(manifest?.seriesId, chapterId, atEnd)
  const endNextId = ending ? ending.nextChapterId : (manifest?.nextChapterId ?? null)
  const reachEnd = useCallback(() => {
    lastTransitionRef.current = Date.now()
    setAtEnd(true)
    if (manifest) setEndChapter(manifest.chapterId)
    if (manifest && tracking && !holdingProgress()) setFinishedFor(manifest.chapterId)
  }, [manifest, tracking, holdingProgress])
  const settling = useCallback(() => Date.now() - lastTransitionRef.current < CHAPTER_SETTLE_MS, [])
  const next = useCallback(() => {
    if (atEnd) {
      if (settling()) return
      if (endNextId != null) void goToChapter(endNextId, true)
      return
    }
    if (splitting && half === 0 && wide[page]) { setHalf(1); return }
    const nextSpread = spreads[spreadIndex + 1]
    if (nextSpread) { seekToPage(nextSpread[0]); return }
    if (manifest?.nextChapterId == null) { reachEnd(); return }
    if (settling()) return
    if (prefs.autoNextChapter) void goToChapter(manifest.nextChapterId, true)
    else reachEnd()
  }, [atEnd, endNextId, spreads, spreadIndex, manifest, prefs.autoNextChapter, goToChapter, seekToPage, reachEnd, settling, splitting, half, wide, page])
  const continuousPastEnd = useCallback(() => {
    if (settling()) return false
    if (manifest?.nextChapterId == null || !prefs.autoNextChapter) { reachEnd(); return false }
    void goToChapter(manifest.nextChapterId, true)
    return true
  }, [manifest, prefs.autoNextChapter, goToChapter, reachEnd, settling])
  const previous = useCallback(() => {
    if (atEnd) { setAtEnd(false); return }
    if (splitting && half === 1) { setHalf(0); return }
    const previousSpread = spreads[spreadIndex - 1]
    if (previousSpread) { seekToPage(previousSpread[0], splitting && wide[previousSpread[0]] ? 1 : 0) } else if (manifest?.previousChapterId != null && !settling()) { void goToChapter(manifest.previousChapterId, false, true) }
  }, [spreads, spreadIndex, manifest, goToChapter, atEnd, seekToPage, settling, splitting, half, wide])
  const stripStep = useRef< {
    from: number; top: number; fromAnchor: StripAnchor | null; topAnchor: StripAnchor | null; at: number; max: number; width: number;
    height: number; direction: 1 | -1; eventTimeStamp?: number;
  } | null>(null)
  type StripHistoryStop = { anchor: StripAnchor | null; y: number; max: number }
  const stripHistory = useRef<{ back: StripHistoryStop[]; forward: StripHistoryStop[] }>({ back: [], forward: [] })
  const clearStripStep = useCallback(() => { stripStep.current = null; stripHistory.current.back.length = 0; stripHistory.current.forward.length = 0 }, [])
  useEffect(() => { clearStripStep() }, [clearStripStep, surface, shownUrls, seekVersion, zoom, fit, prefs.scale, prefs.pageGap, prefs.maxWidth, lastCut, prefs.adaptiveScroll, autoScroll, atEnd])
  useEffect(() => {
    if (!surface) return
    surface.addEventListener('wheel', clearStripStep, { passive: true })
    surface.addEventListener('touchmove', clearStripStep, { passive: true })
    return () => { surface.removeEventListener('wheel', clearStripStep); surface.removeEventListener('touchmove', clearStripStep) }
  }, [surface, clearStripStep])
  const stepStrip = useCallback(
    (direction: 1 | -1, trigger: TurnTrigger = { source: 'other' }) => {
      if (!surface) return
      const { clientHeight: height, clientWidth: width, scrollTop } = surface
      const max = surface.scrollHeight - height
      const now = performance.now()
      const last = stripStep.current
      const resolveStop = (anchor: StripAnchor | null, savedTop: number, savedMax: number): number | null => {
        if (anchor) { const resolved = stripTracker.resolveAnchor?.(anchor) ?? null; return resolved === null ? null : Math.max(0, Math.min(max, resolved)) }
        return savedMax === max ? Math.max(0, Math.min(max, savedTop)) : null
      }
      const sameViewport = Boolean(last && last.height === height && last.width === width)
      const liveLastFrom = sameViewport ? resolveStop(last!.fromAnchor, last!.from, last!.max) : null
      const liveLastTop = sameViewport ? resolveStop(last!.topAnchor, last!.top, last!.max) : null
      const sameLayout = sameViewport && liveLastFrom !== null && liveLastTop !== null
      const arrived = sameLayout && Math.abs(scrollTop - liveLastTop!) <= STRIP_BOTTOM_EPSILON
      const sameEvent = last && last.direction === direction && trigger.timeStamp !== undefined && last.eventTimeStamp !== undefined && trigger.timeStamp === last.eventTimeStamp
      const bounced = last && last.direction === direction && !arrived && now - last.at < STRIP_STEP_DEBOUNCE_MS
      if (sameEvent || bounced) {
        if (isAdaptiveDebugEnabled()) {
          adaptiveDebug.recordEvent('step-debounced', {
            direction, msSinceLast: Math.round((now - last!.at) * 10) / 10, sameEvent: Boolean(sameEvent), bounced: Boolean(bounced),
            trigger, lastEventTimeStamp: last!.eventTimeStamp ?? null,
          })
        }
        return
      }
      const chained = sameLayout && now - last!.at < STRIP_STEP_CHAIN_MS && scrollTop >= Math.min(liveLastFrom!, liveLastTop!) - STRIP_BOTTOM_EPSILON &&
        scrollTop <= Math.max(liveLastFrom!, liveLastTop!) + STRIP_BOTTOM_EPSILON
      const from = chained ? liveLastTop! : scrollTop
      if (direction > 0 && from >= max - STRIP_BOTTOM_EPSILON) { clearStripStep(); continuousPastEnd(); return }
      if (direction < 0 && from <= 0) {
        clearStripStep()
        if (manifest?.previousChapterId != null && !settling()) void goToChapter(manifest.previousChapterId, false, true)
        return
      }
      if (!(arrived || chained)) { stripHistory.current.back.length = 0; stripHistory.current.forward.length = 0 }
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
          if (resolved !== null && (resolved - from) * direction > STRIP_BOTTOM_EPSILON) { historyTarget = resolved } else { popStack.length = 0 }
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
        if (!reversing) { const oppStack = direction > 0 ? stripHistory.current.forward : stripHistory.current.back; oppStack.length = 0 }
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
          prefs: { fit, scale: prefs.scale, pageGap: prefs.pageGap, adaptiveScroll: prefs.adaptiveScroll, enhance, zoom, chrome, scrollBehavior: behavior },
          before: {
            scrollTop: Math.round(scrollTop * 10) / 10, clientHeight: height, clientWidth: width, scrollHeight: surface.scrollHeight, max,
            topAnchor: beforeTopAnchor, bottomAnchor: beforeBottomAnchor,
          },
          step: {
            last: last ? { ...last } : null, sameLayout, arrived, chained, reversing, from: Math.round(from * 10) / 10,
            fallback: Math.round(fallback * 10) / 10, target: Math.round(top * 10) / 10, usedFallback: !reversing && framed === undefined,
            plannedDelta: Math.round((top - from) * 10) / 10, plannedSkipPx: Math.round(plannedSkipPx * 10) / 10,
          },
          gutters,
        })
      }
    },
    [surface, continuousPastEnd, manifest, goToChapter, settling, clearStripStep, prefs.adaptiveScroll, prefs.scale, prefs.pageGap, stripTracker, first, fit, enhance, zoom, chrome],
  )
  const toggleAutoScroll = useCallback(() => { setAutoScroll((on) => !on); setChrome(false) }, [])
  useEffect(() => { if (mode !== 'vertical') setAutoScroll(false) }, [mode])
  useEffect(() => { zoomAnimate.current = false; setZoom(1) }, [mode])
  useEffect(() => { if (autoScrolling) stripTracker.abandonSeek?.() }, [autoScrolling, stripTracker])
  useAutoScroll(surface, autoScrolling, autoScrollLevel, continuousPastEnd)
  const shortcutBindings = useShortcutBindings()
  const keyMap = useMemo(() => buildKeyMap(shortcutBindings, prefs.direction === 'rtl'), [shortcutBindings, prefs.direction])
  const onKey = useRef<(event: KeyboardEvent) => void>(() => {})
  onKey.current = (event: KeyboardEvent) => {
    const isScrollKey = event.key === 'ArrowDown' || event.key === 'ArrowUp' || event.key === ' ' || event.key === 'PageDown' || event.key === 'PageUp'
    if (event.defaultPrevented) {
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-defaultPrevented', {
          key: event.key, code: event.code, repeat: event.repeat, timeStamp: Math.round(event.timeStamp * 10) / 10,
          targetTag: event.target instanceof HTMLElement ? event.target.tagName : null,
        })
      }
      return
    }
    const target = event.target instanceof HTMLElement ? event.target : null
    if (target && ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName)) return
    if (target?.closest('.notes-surface')) return
    const combo = comboFromEvent(event)
    if (!combo) return
    const { key } = parseCombo(combo)
    if ((key === 'Space' || key === 'Enter') && target?.matches(':focus-visible') && target.closest('button, a, [role="button"], [role="slider"], [contenteditable="true"]')) { return }
    const action = actionFor(keyMap, combo)
    if (shortcutsOpen) {
      if (combo === 'Escape' || action === 'reader.shortcuts') { event.preventDefault(); setShortcutsOpen(false) }
      return
    }
    if (!target?.closest('.reader-settings') && (isInsideOverlay(event.target) || overlayOpen())) return
    if (combo === 'Escape') {
      if (!document.fullscreenElement && manifest) back.go()
      return
    }
    if (!action) {
      if (isScrollKey && isAdaptiveDebugEnabled()) {
        adaptiveDebug.recordEvent('keydown-unbound', { key: event.key, code: event.code, combo, repeat: event.repeat, timeStamp: Math.round(event.timeStamp * 10) / 10 })
      }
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
            source: 'key', key: event.key, code: event.code, combo, repeat: event.repeat, timeStamp: Math.round(event.timeStamp * 10) / 10, targetTag: target?.tagName,
          })
        } else if (up) previous()
        else next()
        break
      }
      case 'reader.autoScroll':
      case 'reader.autoScrollSlower':
      case 'reader.autoScrollFaster':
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
        const target = adjacentBookmark(bookmarkedPages, page, shownTo, toward)
        if (target !== null) { event.preventDefault(); setAtEnd(false); seekToPage(target) }
        break
      }
      case 'reader.single':
      case 'reader.double':
      case 'reader.continuous':
        event.preventDefault()
        edit({ mode: action === 'reader.single' ? 'paged' : action === 'reader.double' ? 'double' : 'vertical' })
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
    enabled: mode !== 'vertical' && !atEnd, zoom, zoomMax: ZOOM_MAX, rtl: prefs.direction === 'rtl',
    canTurnBack: spreadIndex > 0 || (splitting && half === 1) || manifest?.previousChapterId != null, canTurnForward: true,
    onZoom: (next) => { zoomAnimate.current = false; setZoom(next) }, onTurn: (forward) => (forward ? next() : previous()),
  })
  useStripZoom(surface, { enabled: mode === 'vertical', zoom, zoomMax: ZOOM_MAX, onZoom: setZoom })
  const tapAction = (clientX: number, clientY: number, bounds: DOMRect) =>
    tapActionAt(prefs.tapLayout, prefs.tapWidth, prefs.tapInvert, prefs.direction === 'rtl', (clientX - bounds.left) / bounds.width, (clientY - bounds.top) / bounds.height)
  const handleTap = (clientX: number, clientY: number, bounds: DOMRect) => {
    if (prefs.tapZones && mode === 'vertical') {
      const yShare = (clientY - bounds.top) / bounds.height
      const action = stripTapActionAt(prefs.tapWidth, prefs.tapInvert, yShare)
      const tapTrigger: TurnTrigger = {
        source: 'tap', pointerType: pointerKind.current, clientX: Math.round(clientX), clientY: Math.round(clientY), yShare: Math.round(yShare * 1000) / 1000,
      }
      if (action === 'previous' && surface && surface.scrollTop > 0) stepStrip(-1, tapTrigger)
      else if (action === 'next') stepStrip(1, tapTrigger)
      else setChrome((visible) => !visible)
      return
    }
    if (!prefs.tapZones || mode === 'vertical' || zoom !== 1) { setChrome((visible) => !visible); return }
    const action = tapAction(clientX, clientY, bounds)
    if (action === 'next') next()
    else if (action === 'previous') previous()
    else setChrome((visible) => !visible)
  }
  const tapRef = useRef(handleTap)
  tapRef.current = handleTap
  const pointerKind = useRef('mouse')
  const pendingTap = useRef< { timer: ReturnType<typeof setTimeout>; x: number; y: number; bounds: DOMRect } | null>(null)
  useEffect(() => () => { if (pendingTap.current) clearTimeout(pendingTap.current.timer) }, [])
  const { data: checkpoint } = useRatingCheckpoint(manifest?.seriesId, chapterId, atEnd && !incognito)
  const setSoFar = useSetProvisionalRating()
  const { format: formatRating } = useRatingFormat()
  const dismissCheckpoint = useDismissRatingCheckpoint()
  const onSurfaceClick = (event: React.MouseEvent<HTMLDivElement>) => {
    if (notesOpen && !phoneSheet) { setNotesOpen(false); setNotesThread(null) }
    const bounds = event.currentTarget.getBoundingClientRect()
    if (pointerKind.current !== 'touch' || mode === 'vertical') { handleTap(event.clientX, event.clientY, bounds); return }
    const { clientX, clientY } = event
    if (zoom === 1 && prefs.tapZones && tapAction(clientX, clientY, bounds) !== 'menu') { handleTap(clientX, clientY, bounds); return }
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
    const timer = setTimeout(() => { pendingTap.current = null; tapRef.current(clientX, clientY, bounds) }, DOUBLE_TAP_MS)
    pendingTap.current = { timer, x: clientX, y: clientY, bounds }
  }
  const guessing = autoWanted && webtoon === undefined
  if (!isError && (isLoading || (manifest && (resumedFor !== manifest.chapterId || guessing)))) {
    return <div className="reader-root"> <Center h="100dvh"> <div className="reader-page-skeleton" aria-hidden /> </Center> </div>
  }
  if (!manifest || (isError && resumedFor !== manifest.chapterId)) {
    const unreadable = !isError || (error instanceof ApiError && error.status === 404)
    return (
      <div className="reader-root">
        <Center h="100dvh" className="reader-message">
          {isOfflineUnavailable(error) ? (
            <EmptyState
              art="offline" headingOrder={1} title={t`Not available offline`} description={t`This chapter isn't saved on this device.`} actionLabel={t`Try again`}
              onAction={() => void refetch()} actionLoading={isFetching} secondaryActionLabel={t`Back to library`} secondaryActionTo="/library"
            />
          ) : unreadable ? (<EmptyState art="missing" code={param} headingOrder={1} title={t`This chapter has no readable file`} actionLabel={t`Back to library`} actionTo="/library" />) : (
            <EmptyState
              art="missing" code={param} headingOrder={1} title={t`Could not load this chapter`} actionLabel={t`Try again`}
              onAction={() => void refetch()} actionLoading={isFetching} secondaryActionLabel={t`Back to library`} secondaryActionTo="/library"
            />
          )}
        </Center>
      </div>
    )
  }
  const closeNotes = () => { setNotesOpen(false); setNotesThread(null) }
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
  const readingCounted = !incognito && !manifest.completed && (finished || (recordedTo >= manifest.pageCount - 1 && !holdCompletion))
  return (
    <div
      className="reader-root" data-ground={ground.light ? 'light' : undefined} data-auto-ground={prefs.background === BACKGROUNDS.auto || undefined}
      data-cursor-idle={cursorIdle || undefined} style={{ background: ground.background }}
    >
      {tapZonesShown && <TapZoneOverlay prefs={prefs} vertical={mode === 'vertical'} />}
      <ReaderToolbar
        manifest={manifest} page={page} pageLabel={pageNumber} onSeek={seekToPage} onPrevChapter={() => void goToChapter(manifest.previousChapterId, false)}
        onNextChapter={() => void goToChapter(manifest.nextChapterId, recordedTo >= manifest.pageCount - 1 && !holdCompletion) } prefs={view} onPrefs={edit}
        autoLayout={autoVertical} selection={selection} onSelection={setSelection} source={source} autoProfileId={autoProfileId} profiles={profiles} fullscreen={fullscreen}
        onToggleFullscreen={toggleFullscreen} zoom={zoom} zoomMax={ZOOM_MAX} onZoomIn={zoomIn} onZoomOut={zoomOut} onZoomReset={zoomReset} incognito={incognito}
        onIncognito={setIncognito} readingCounted={readingCounted} bookmarked={bookmarked} bookmarkedPages={bookmarkedPages} bookmarkDisabled={bookmarkDisabled}
        onToggleBookmark={() => toggleBookmark.mutate(page)} noteCount={manifest.noteCount ?? 0} notesOpen={notesOpen}
        onToggleNotes={() => { setNotesThread(null); setNotesOpen((open) => !open) }} stripOpen={stripOpen} onToggleStrip={() => setStripOpen((open) => !open)} visible={chrome}
        onHold={setToolbarHeld} onTapZonesShown={setTapZonesShown} onReveal={() => setChrome(true)} onShortcuts={() => setShortcutsOpen(true)} serverEnhancing={server !== null}
        enhancedPages={enhancedPages} upscalingPages={upscalingPages} enhancePhase={enhancePhase} thumbs={thumbs} shownTo={shownTo} pageWindow={{ first, count: shownCount }}
        hiddenCredits={hiddenCount > 0 || lastCut > 0 ? { count: hiddenCount, cut: lastCut > 0, onShow: showCredits } : null}
        autoScroll={{ on: autoScroll, level: autoScrollLevel, onToggle: toggleAutoScroll, onLevel: setAutoScrollLevel }}
      />
      {!atEnd && (
        <div
          ref={setSurface} className="reader-surface" data-scroll={ mode === 'vertical' && zoom === 1 && !(fit === 'original' && prefs.scale > 100) ? 'vertical' : undefined }
          onPointerDown={(event) => { pointerKind.current = event.pointerType }} onClick={onSurfaceClick}
        >
          {mode === 'vertical' ? (
            <ContinuousView
              urls={shownUrls} first={first} page={page} onPageChange={onStripPage} seekVersion={seekVersion} seekOffset={seekAt.offset} seekSmooth={seekAt.smooth}
              onPastEnd={continuousPastEnd} hasNext={manifest.nextChapterId != null}
              nextLabel={manifest.nextChapterLabel ? serverChapterLabel(manifest.nextChapterLabel) : manifest.nextChapterLabel} fit={fit} scale={prefs.scale}
              maxWidth={prefs.maxWidth} pageWidth={seriesWidth} onPageWidth={onStripWidth} tone={tone} gap={prefs.pageGap} label={serverChapterLabel(manifest.label)}
              enhance={enhance} enhanceMethod={enhanceMethod} enhanceFallback={prefs.enhanceFallback} server={server} onStretched={onStretched} onEnhanceRange={onEnhanceRange}
              tracker={stripTracker} adaptiveScroll={prefs.adaptiveScroll} onRailSeek={clearStripStep} lastCut={lastCut} zoom={zoom} sizes={manifest.pageSizes}
            />
          ) : (
            <PagedView
              urls={urls} spread={spreads[spreadIndex] ?? [0]} fit={fit} direction={prefs.direction} zoom={zoom} zoomFocus={zoomFocus} zoomAnimate={zoomAnimate} scale={pagedScale}
              tone={tone} label={serverChapterLabel(manifest.label)} onMeasure={(index, image) => { measure(index, image); ground.note(index, image) }}
              cropBorders={prefs.cropBorders} splitWide={mode === 'paged' ? prefs.splitWide : 'off'} half={half} enhance={enhance} enhanceMethod={enhanceMethod}
              enhanceFallback={prefs.enhanceFallback} server={server} preload={preloadPages} onStretched={onStretched} sizes={manifest.pageSizes}
            />
          )}
        </div>
      )}
      {endMounted && endChapter === manifest.chapterId && (
        <ChapterEnd
          key={`end-${manifest.chapterId}`} manifest={manifest} readingCounted={readingCounted} rtl={prefs.direction === 'rtl'} leaving={!atEnd}
          onNext={(nextId) => void goToChapter(nextId, true)} onStay={() => setAtEnd(false)} onOpenNotes={() => setNotesOpen(true)}
          ratingPrompt={
            checkpoint?.checkpoint && (
              <RatingCheckpointPrompt
                checkpoint={checkpoint.checkpoint} soFar={checkpoint.provisionalRating}
                onRate={(value) =>
                  setSoFar.mutate(
                    { seriesId: manifest.seriesId, rating: value },
                    {
                      onSuccess: () => { const rating = formatRating(value); okToast(now`Rated ${rating}/10 so far`) },
                    },
                  )
                }
                onDismiss={() => dismissCheckpoint.mutate(manifest.seriesId)}
              />
            )
          }
        />
      )}
      <ServerEnhanceStatus phase={enhancePhase} method={enhanceMethod} style={prefs.enhanceProgress} chrome={chrome} rtl={prefs.direction === 'rtl'} />
      <RecapSkip
        key={`recap-${manifest.chapterId}`} phase={!chrome && (recapPhase === 'offer' || recapPhase === 'skipped') ? recapPhase : null}
        onSkip={() => { skipRecap(true); setRecap({ chapterId, phase: 'done' }) }}
      />
      {stripOpen && (
        <div
          className="reader-strip-wrap" data-visible={chrome} onMouseEnter={() => setStripHeld(true)} onMouseLeave={() => setStripHeld(false)}
          onFocus={(event) => {
            if (!(event.target as HTMLElement).matches(':focus-visible')) return
            setChrome(true)
            setStripHeld(true)
          }}
          onBlur={(event) => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setStripHeld(false) }}
        >
          <PageStrip urls={thumbs} first={first} last={last} page={page} bookmarks={bookmarkedPages} notedPages={notedPageSet} onSelect={seekToPage} rtl={prefs.direction === 'rtl'} />
        </div>
      )}
      {prefs.chapterBanner && (
        <ChapterBanner
          key={manifest.chapterId} seriesTitle={manifest.seriesTitle} label={serverChapterLabel(manifest.label)} pageCount={shownCount} coverUrl={manifest.seriesCoverUrl}
        />
      )}
      <ShortcutSheet opened={shortcutsOpen} rtl={prefs.direction === 'rtl'} onClose={() => setShortcutsOpen(false)} />
      {!phoneSheet && prefs.notesBeside && !atEnd && (
        <NotesMargin
          key={`notes-margin-${manifest.chapterId}`} surface={surface} vertical={mode === 'vertical'} shownPages={spreads[spreadIndex] ?? [page]} page={page}
          chapterId={manifest.chapterId} seriesId={manifest.seriesId} pageCount={manifest.pageCount} finished={manifest.completed || finished}
          zoomed={zoom !== 1} layoutKey={`${mode}:${fit}:${prefs.scale}:${seriesWidth}:${chapterWidth}:${spreadIndex}:${half}:${page}:${zoom}`}
          lift={!chrome ? 'none' : stripOpen ? 'strip' : 'bar'} onGoToPage={seekToPage}
        />
      )}
      {notesLoaded && (
        <LazyBoundary onError={() => { setNotesLoaded(false); closeNotes() }}>
          <Suspense fallback={null}>
            {phoneSheet ? (
              <LazyNotesPanel
                key={`notes-${manifest.chapterId}`} opened={notesOpen} onClose={closeNotes}
                chapterLabel={serverChapterLabel(manifest.label)} inReader zIndex={OVERLAY_Z} {...notesBody}
              />
            ) : (
              <LazyNotesDropdown
                key={`notes-${manifest.chapterId}`} opened={notesOpen} onClose={closeNotes} title={t`Notes, ${serverChapterLabel(manifest.label)}`} zIndex={OVERLAY_Z}
                headerExtra={ <Switch size="xs" label={t`Beside the page`} checked={prefs.notesBeside} onChange={(event) => edit({ notesBeside: event.currentTarget.checked })} />}
                {...notesBody}
              />
            )}
          </Suspense>
        </LazyBoundary>
      )}
      {mode === 'vertical' && prefs.progressRail && !atEnd && (
        <ProgressRail tracker={stripTracker} count={shownCount} first={first} active={chrome} strip={chrome && stripOpen} onHold={setRailHeld} />
      )}
      {prefs.showPageNumber && !chrome && !atEnd && (<div className="reader-page-badge"> {pageNumber} / {shownCount} </div>)}
      {!atEnd && <PageStatus pageNumber={pageNumber} pageCount={shownCount} />}
      {mode === 'vertical' && !atEnd && isAdaptiveDebugEnabled() && (<Suspense fallback={null}> <LazyAdaptiveDebugHud /> </Suspense>)}
    </div>
  )
}
