import { Muted } from '@/components/ui/Text'
import '@/styles/reader.css'
import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Button, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { enhanceBudget } from '@/lib/enhance/budget'
import type { EnhanceFallback, EnhanceMethod, ReaderEnhance, ReaderFit } from './prefs'
import EnhancedPage from './EnhancedPage'
import NextChapterHint from './NextChapterHint'
import { useLinger } from './useLinger'
import { scrollBehavior } from '@/lib/scrollBehavior'
import type { PageEnhance, StretchedReport } from './enhanceRuntime'
import { pageImageUrl, useViewEnhance } from './viewShared'
import { FULL_REGION } from './pageShape'
import { heldPageUrl } from './pageBlobs'
import type { ServerEnhance } from './useServerEnhance'
import { anchorStripAt, measureStrip, resolveStripAnchor, seekStrip } from './stripMeasure'
import type { StripTracker } from './stripPosition'
import { useStripGutters } from './useStripGutters'
import { cutHeight } from './creditWindow'
import { median } from './pageWidth'
import { adaptiveDebug, isAdaptiveDebugEnabled } from './adaptiveDebug'

const FIT_CLASS: Record<ReaderFit, string> = { width: 'reader-fit-width', height: 'reader-fit-height', screen: 'reader-fit-width', original: 'reader-fit-original' }
const PAST_END_WHEEL = 1000
const PAST_END_TOUCH_SHARE = 0.25
const PAST_END_TOUCH_MIN = 140
const WHEEL_AFTER_TOUCH_MS = 600
const TOUCH_STALE_MS = 3000
interface PageShape { width: number; aspect: number }
type PageSize = readonly [number, number]

function shapeOfSizes(sizes: readonly (PageSize | null)[] | null | undefined, first: number, count: number): PageShape | null {
  if (!sizes) return null
  const widths: number[] = []
  const aspects: number[] = []
  for (let index = first; index < first + count; index++) {
    const size = sizes[index]
    if (!size || size[0] <= 0 || size[1] <= 0) continue
    widths.push(size[0])
    aspects.push(size[1] / size[0])
  }
  return widths.length > 0 ? { width: median(widths), aspect: median(aspects) } : null
}
const ENHANCE_MAX_PAGES = 32
const ENHANCE_AHEAD_SHARE = 0.75
const NO_RANGE: number[] = []

function enhanceRange(elements: (HTMLImageElement | null)[], page: number, count: number): { range: number[]; beyond: number; server: number[] } {
  if (count === 0) return { range: NO_RANGE, beyond: 0, server: NO_RANGE }
  const dpr = window.devicePixelRatio || 1
  const pixels = (index: number) => { const rect = elements[index]?.getBoundingClientRect(); return rect ? rect.width * rect.height * dpr * dpr : 0 }
  const budget = enhanceBudget()
  let kept = page > 0 ? 1 : 0
  for (let index = page - 2; index >= 0; index--) {
    const rect = elements[index]?.getBoundingClientRect()
    if (!rect || rect.bottom <= 0) break
    kept++
  }
  const range = [page]
  let left = budget * ENHANCE_AHEAD_SHARE - pixels(page)
  let index = page + 1
  let spent = 0
  for (; index < count && range.length < ENHANCE_MAX_PAGES - kept; index++) {
    const size = pixels(index)
    if (index > page + 1 && size > left) break
    range.push(index)
    left -= size
    spent += size
  }
  let beyond = 0
  if (index >= count) {
    const typical = range.length > 1 ? spent / (range.length - 1) : pixels(page)
    const fits = typical > 0 ? Math.floor(Math.max(0, left) / typical) : ENHANCE_MAX_PAGES
    beyond = Math.min(ENHANCE_MAX_PAGES, Math.max(page === count - 1 ? 1 : 0, fits))
  }
  const server = [...range]
  left = budget * (1 - ENHANCE_AHEAD_SHARE)
  for (let index = page - 1; index >= 0 && range.length < ENHANCE_MAX_PAGES; index--) {
    const size = pixels(index)
    if (index < page - kept && size > left) break
    range.push(index)
    left -= size
    const rect = elements[index]?.getBoundingClientRect()
    if (rect && rect.bottom > 0 && rect.top < window.innerHeight) server.push(index)
  }
  return { range, beyond, server }
}
const BOTTOM_EPSILON = 2
const SCROLL_KEYS = new Set(['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '])
const PAST_END_IDLE_MS = 1200
const HINT_SHOW_AT = 0.15
const HINT_LINGER_MS = 600
const LEAVING_GIVE_UP_MS = 8000
const WHEEL_GESTURE_GAP_MS = 250
const WHEEL_LINE_PX = 40
const WINDOW_MIN_PAGES = 40
const WINDOW_RADIUS = 24
const WINDOW_STEP = 8
const EMPTY_IMG = 'data:image/svg+xml,<svg xmlns="http://www.w3.org/2000/svg"/>'
interface StripPageProps {
  index: number; chapterPage: number; src: string; label: string; fit: ReaderFit; scale: number; shaped: boolean; tone: string | undefined;
  eager: boolean; parkable: boolean; enhance: PageEnhance | null; server: ServerEnhance | null; priority: number;
  register: (index: number, element: HTMLImageElement | null) => void; onSettled: (index: number, element: HTMLImageElement) => void;
  useHeld: boolean; cut: number; size: PageSize | null;
}
const StripPage = memo(function StripPage({
  index,
  chapterPage,
  src,
  label,
  fit,
  scale,
  shaped,
  tone,
  eager,
  parkable,
  enhance,
  server,
  priority,
  register,
  onSettled,
  useHeld,
  cut,
  size,
}: StripPageProps) {
  const { t } = useLingui()
  const image = useRef<HTMLImageElement | null>(null)
  const [failed, setFailed] = useState(false)
  const [loaded, setLoaded] = useState<HTMLImageElement | null>(null)
  const [measured, setMeasured] = useState<{ w: number; h: number } | null>(null)
  const [covered, setCovered] = useState(false)
  const [attempt, setAttempt] = useState(0)
  const [held, setHeld] = useState(() => (useHeld ? heldPageUrl(src) : undefined))
  const pageNumber = chapterPage + 1
  const url = pageImageUrl(src, held, attempt)
  const parked = parkable && shaped && measured !== null && !failed && !enhance && cut <= 0
  useEffect(() => {
    if (parked) { setLoaded(null); setHeld(undefined) }
  }, [parked])
  const setRef = useCallback(
    (element: HTMLImageElement | null) => { image.current = element; register(index, element) },
    [index, register],
  )
  const retry = () => { image.current?.removeAttribute('data-loaded'); setLoaded(null); setFailed(false); setAttempt((n) => n + 1) }
  const [cutTo, setCutTo] = useState<number | null>(null)
  useLayoutEffect(() => {
    const element = image.current
    if (!element || cut <= 0) { setCutTo(null); return }
    const measure = () => { const full = element.getBoundingClientRect().height; setCutTo(full > 0 ? cutHeight(full, cut) : null) }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(element)
    return () => observer.disconnect()
  }, [cut])
  const alt = t`${label} - page ${pageNumber}`
  return (
    <div className="reader-strip-page" data-cut={cutTo != null ? true : undefined} style={cutTo != null ? { height: cutTo } : undefined}>
      <img
        ref={setRef} data-page={index} data-chapter-page={chapterPage} data-no-cover-fallback src={parked ? EMPTY_IMG : url} alt={alt}
        aria-hidden={enhance && covered ? true : undefined} className={`reader-page ${FIT_CLASS[fit]}`}
        style={{
          ...(fit === 'original' && scale !== 100 && !shaped ? { zoom: scale / 100 } : undefined), ...(tone ? { filter: tone } : undefined),
          ...(failed ? { display: 'none' } : undefined),
          ...((parked || !loaded) && (measured ?? size) ? { aspectRatio: measured ? `${measured.w} / ${measured.h}` : `${size![0]} / ${size![1]}` } : undefined),
        }}
        loading={eager ? 'eager' : 'lazy'} decoding="async" draggable={false}
        onLoad={(event) => {
          if (parked) return
          const el = event.currentTarget
          if (el.naturalWidth > 0 && el.naturalHeight > 0) {
            setMeasured((prev) => prev && prev.w === el.naturalWidth && prev.h === el.naturalHeight ? prev : { w: el.naturalWidth, h: el.naturalHeight })
          }
          setLoaded(el)
          onSettled(index, el)
        }}
        onError={(event) => {
          if (parked) return
          if (attempt === 0 && held) { setHeld(undefined); return }
          setFailed(true)
          onSettled(index, event.currentTarget)
        }}
      />
      {enhance && loaded && !failed && (
        <EnhancedPage
          image={loaded} src={src} region={FULL_REGION} rotate={0} alt={alt} tone={tone} enhance={enhance} page={chapterPage}
          server={server} priority={priority} box={loaded} overlay onShowing={setCovered}
        />
      )}
      {failed && (
        <Stack align="center" gap="xs" py="xl">
          <Muted><Trans>This page failed to load.</Trans></Muted>
          <Button variant="light" size="xs" onClick={retry}><Trans>Try again</Trans></Button>
        </Stack>
      )}
    </div>
  )
})

export default memo(function ContinuousView({
  urls,
  first = 0,
  page: chapterPage,
  onPageChange: onChapterPageChange,
  seekVersion,
  seekOffset = 0,
  seekSmooth = false,
  onPastEnd,
  hasNext,
  nextLabel,
  fit,
  scale,
  maxWidth = 0,
  pageWidth = null,
  onPageWidth,
  tone,
  gap,
  label,
  pastEndLabel,
  enhance = 'off',
  enhanceMethod = 'a4k-m',
  enhanceFallback = 'a4k-m',
  server = null,
  onStretched,
  onEnhanceRange,
  tracker,
  adaptiveScroll = false,
  onRailSeek,
  lastCut = 0,
  zoom = 1,
  sizes = null,
}:  {
  urls: string[]; first?: number; page: number; onPageChange: (page: number) => void; seekVersion: number; seekOffset?: number;
  seekSmooth?: boolean; onPastEnd: () => boolean | void; hasNext: boolean; nextLabel?: string | null; pastEndLabel?: React.ReactNode;
  fit: ReaderFit; scale: number; maxWidth?: number; pageWidth?: number | null; onPageWidth?: (width: number, samples: number) => void;
  tone?: string; gap: number; label: string; enhance?: ReaderEnhance; enhanceMethod?: EnhanceMethod; enhanceFallback?: EnhanceFallback;
  server?: ServerEnhance | null; onStretched?: StretchedReport;
  onEnhanceRange?: (pages: number[], beyond: number, server: number[]) => void; tracker?: StripTracker; adaptiveScroll?: boolean;
  onRailSeek?: () => void; lastCut?: number; zoom?: number; sizes?: readonly (PageSize | null)[] | null;
}) {
  const page = chapterPage - first
  const onPageChange = useCallback((index: number) => onChapterPageChange(first + index), [onChapterPageChange, first])
  const container = useRef<HTMLDivElement>(null)
  const pages = useRef<(HTMLImageElement | null)[]>([])
  const sentinel = useRef<HTMLDivElement>(null)
  const progress = useRef(0)
  const [pastEndProgress, setPastEndProgress] = useState(0)
  const hintShown = useRef(false)
  const [hintOn, setHintOn] = useState(false)
  const setMeter = useCallback((value: number) => {
    progress.current = value
    setPastEndProgress(value)
    hintShown.current = value >= HINT_SHOW_AT || (hintShown.current && value > 0)
    setHintOn(hintShown.current)
  }, [])
  const hintMounted = useLinger(hintOn, HINT_LINGER_MS)
  const [pulling, setPulling] = useState(false)
  const leaving = useRef(false)
  const [opening, setOpening] = useState(false)
  const wheelHeld = useRef(false)
  const lastWheelAt = useRef(0)
  const onPastEndRef = useRef(onPastEnd)
  onPastEndRef.current = onPastEnd
  const hasNextRef = useRef(hasNext)
  hasNextRef.current = hasNext
  const pageRef = useRef(page)
  pageRef.current = page
  useStripGutters(adaptiveScroll, tracker, container, pages, pageRef, urls)
  const layout = `${fit}|${scale}|${zoom}|${pageWidth}`
  const { enhanceOn, scope, pageEnhance } = useViewEnhance(enhance, enhanceMethod, enhanceFallback, server, urls, layout, onStretched)
  const [range, setRange] = useState<number[]>(NO_RANGE)
  const [beyond, setBeyond] = useState(0)
  const [serverRange, setServerRange] = useState<number[]>(NO_RANGE)
  const inRange = useMemo(() => new Set(range), [range])
  const isEager = (index: number) => index < 3 || Math.abs(index - page) <= 2 || inRange.has(index)
  useEffect(() => { scope.retain(new Set(range.map((index) => urls[index]))) }, [scope, urls, range])
  const rangeRef = useRef(onEnhanceRange)
  rangeRef.current = onEnhanceRange
  useEffect(() => {
    const toChapter = (list: number[]) => (first === 0 ? list : list.map((index) => first + index))
    rangeRef.current?.(toChapter(range), beyond, toChapter(serverRange))
  }, [range, beyond, serverRange, first])
  const reportEnd = useRef<() => void>(() => {})
  const samples = useRef<{ widths: number[]; aspects: number[]; seen: Set<number> }>({ widths: [], aspects: [], seen: new Set() })
  const [measuredShape, setShape] = useState<PageShape | null>(null)
  const knownShape = useMemo(() => shapeOfSizes(sizes, first, urls.length), [sizes, first, urls.length])
  const shape = knownShape ?? measuredShape
  const pageWidthRef = useRef(onPageWidth)
  pageWidthRef.current = onPageWidth
  // 1:1 and Fit height draw at the series' page width, so a chapter at another resolution matches the rest.
  const drawnWidth = shape ? (pageWidth ?? shape.width) : 0
  useEffect(() => {
    if (!enhanceOn) { setRange(NO_RANGE); setBeyond(0); setServerRange(NO_RANGE); return }
    const update = () => {
      const next = enhanceRange(pages.current, Math.min(page, urls.length - 1), urls.length)
      const same = (previous: number[], pages: number[]) => previous.length === pages.length && previous.every((index, at) => index === pages[at]) ? previous : pages
      setRange((previous) => same(previous, next.range))
      setServerRange((previous) => same(previous, next.server))
      setBeyond(next.beyond)
    }
    update()
    window.addEventListener('resize', update)
    return () => window.removeEventListener('resize', update)
  }, [enhanceOn, urls, page, shape, fit, scale, gap, zoom, pageWidth])
  useEffect(() => {
    leaving.current = false
    setOpening(false)
    setPulling(false)
    setMeter(0)
    samples.current = { widths: [], aspects: [], seen: new Set() }
    setShape(null)
  }, [urls, setMeter])
  useEffect(() => {
    if (!opening) return
    const timer = setTimeout(() => { leaving.current = false; setOpening(false); setMeter(0) }, LEAVING_GIVE_UP_MS)
    return () => clearTimeout(timer)
  }, [opening, setMeter])
  const settling = useRef<Set<number>>(new Set())
  const seekTarget = useRef(0)
  const seekShare = useRef(0)
  const seekAnimated = useRef(false)
  const seekShareRef = useRef(seekOffset)
  seekShareRef.current = seekOffset
  const seekSmoothRef = useRef(seekSmooth)
  seekSmoothRef.current = seekSmooth
  const scrollToSeek = useCallback((smooth: boolean) => {
    const element = pages.current[seekTarget.current]
    if (!element) return
    const scroller = container.current?.parentElement
    if (isAdaptiveDebugEnabled()) {
      adaptiveDebug.recordEvent('scrollToSeek', {
        targetPage: seekTarget.current, share: seekShare.current, smooth, settlingCount: settling.current.size,
        scrollTopBefore: scroller ? Math.round(scroller.scrollTop * 10) / 10 : null,
      })
    }
    if (seekShare.current <= 0 || !scroller) { element.scrollIntoView(smooth ? { block: 'start', behavior: scrollBehavior() } : { block: 'start' }); return }
    const box = element.getBoundingClientRect()
    const top = box.top - scroller.getBoundingClientRect().top + scroller.scrollTop + box.height * seekShare.current
    scroller.scrollTo(smooth ? { top, behavior: scrollBehavior() } : { top })
  }, [])
  useEffect(() => {
    if (seekVersion === 0 || urls.length === 0) return
    const target = pageRef.current
    seekTarget.current = target
    seekShare.current = seekShareRef.current
    seekAnimated.current = seekSmoothRef.current
    scrollToSeek(seekAnimated.current)
    const last = seekShare.current > 0 ? target + 1 : target
    settling.current = new Set(Array.from({ length: last }, (_, index) => index).filter((index) => !pages.current[index]?.complete))
  }, [seekVersion, urls, scrollToSeek])
  useEffect(() => { if (settling.current.size > 0) scrollToSeek(seekAnimated.current) }, [shape, scrollToSeek])
  const onPageSettled = useCallback((index: number, element: HTMLImageElement) => {
    element.dataset.loaded = 'true'
    if (element.naturalWidth > 0 && element.naturalHeight > 0 && !samples.current.seen.has(index)) {
      samples.current.seen.add(index)
      const { widths, aspects } = samples.current
      widths.push(element.naturalWidth)
      aspects.push(element.naturalHeight / element.naturalWidth)
      const next = { width: median(widths), aspect: median(aspects) }
      setShape((prev) => {
        if (prev && prev.width === next.width && Math.abs(prev.aspect - next.aspect) < 0.005) return prev
        if (isAdaptiveDebugEnabled()) {
          adaptiveDebug.recordEvent('shape-changed', {
            page: index, samples: widths.length, prev: prev ? { width: prev.width, aspect: Math.round(prev.aspect * 1000) / 1000 } : null,
            next: { width: next.width, aspect: Math.round(next.aspect * 1000) / 1000 },
          })
        }
        return next
      })
      pageWidthRef.current?.(next.width, widths.length)
    }
    reportEnd.current()
    if (!settling.current.delete(index)) return
    scrollToSeek(seekAnimated.current)
  }, [scrollToSeek])
  const registerPage = useCallback((index: number, element: HTMLImageElement | null) => { pages.current[index] = element }, [])
  useEffect(() => {
    if (urls.length === 0) return
    const intersecting = new Set<number>()
    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          const index = Number((entry.target as HTMLElement).dataset.page)
          if (!Number.isFinite(index)) continue
          if (entry.isIntersecting) intersecting.add(index)
          else intersecting.delete(index)
        }
        if (intersecting.size > 0) onPageChange(Math.min(...intersecting))
      },
      { rootMargin: '-45% 0px -45% 0px', threshold: 0 },
    )
    for (const element of pages.current) { if (element) observer.observe(element) }
    return () => observer.disconnect()
  }, [urls, onPageChange])
  const nearEndRef = useRef(false)
  const nearEndObservedRef = useRef(false)
  useEffect(() => {
    if (urls.length === 0 || !sentinel.current) return
    const target = sentinel.current
    const scroller = container.current?.parentElement ?? null
    reportEnd.current = () => {
      const host = container.current?.parentElement
      if (!host) return
      const view = host.getBoundingClientRect()
      const end = target.getBoundingClientRect()
      if (end.bottom <= view.top || end.top >= view.bottom) return
      const pending = pages.current .slice(0, urls.length) .some((element) => element && !element.complete && element.getBoundingClientRect().bottom >= view.top)
      if (!pending) onPageChange(urls.length - 1)
    }
    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          if (entry.target === target) { nearEndObservedRef.current = true; nearEndRef.current = entry.isIntersecting }
        }
        reportEnd.current()
      },
      { root: scroller, rootMargin: '0px 0px 600px 0px', threshold: 0 },
    )
    observer.observe(target)
    return () => { observer.disconnect(); nearEndObservedRef.current = false; nearEndRef.current = false; reportEnd.current = () => {} }
  }, [urls, onPageChange])
  const remeasure = useRef<() => void>(() => {})
  useEffect(() => {
    const scroller = container.current?.parentElement
    if (!tracker || !scroller || urls.length === 0) return
    let frame = 0
    const measure = () => {
      frame = 0
      const place = measureStrip(scroller, pages.current, Math.min(pageRef.current, urls.length - 1), urls.length)
      tracker.set(place && first > 0 ? { ...place, page: first + place.page } : place)
    }
    const schedule = () => { if (frame === 0) frame = requestAnimationFrame(measure) }
    tracker.seek = (progress) => { onRailSeek?.(); settling.current.clear(); seekStrip(scroller, pages.current, urls.length, progress) }
    tracker.abandonSeek = () => settling.current.clear()
    tracker.anchorAt = (y) => anchorStripAt(scroller, pages.current, pageRef.current, urls.length, y)
    tracker.resolveAnchor = (anchor) => resolveStripAnchor(scroller, pages.current, anchor)
    remeasure.current = schedule
    schedule()
    scroller.addEventListener('scroll', schedule, { passive: true })
    window.addEventListener('resize', schedule)
    return () => {
      cancelAnimationFrame(frame)
      scroller.removeEventListener('scroll', schedule)
      window.removeEventListener('resize', schedule)
      remeasure.current = () => {}
      tracker.seek = null
      tracker.abandonSeek = null
      tracker.anchorAt = null
      tracker.resolveAnchor = null
      tracker.set(null)
    }
  }, [tracker, urls, first, onRailSeek])
  useEffect(() => remeasure.current(), [page])
  useEffect(() => {
    if (urls.length === 0) return
    const scroller = container.current?.parentElement
    if (!scroller) return
    const fromBottom = () => scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight
    let lastCheckedScrollTop = scroller.scrollTop
    const atBottom = () => {
      const top = scroller.scrollTop
      const jumped = Math.abs(top - lastCheckedScrollTop) >= 350
      lastCheckedScrollTop = top
      if (!nearEndRef.current) {
        if (nearEndObservedRef.current && !jumped) return false
        const remaining = fromBottom()
        if (remaining < 600) nearEndRef.current = true
        return remaining < BOTTOM_EPSILON
      }
      return fromBottom() < BOTTOM_EPSILON
    }
    const settled = () => {
      const top = scroller.getBoundingClientRect().top
      for (let index = urls.length - 1; index >= 0; index--) {
        const element = pages.current[index]
        if (!element) continue
        if (element.getBoundingClientRect().bottom < top) return true
        if (!element.complete) return false
      }
      return true
    }
    const grewUnder = () => progress.current > 0 && fromBottom() < scroller.clientHeight
    let idle: ReturnType<typeof setTimeout> | undefined
    const decay = () => setMeter(0)
    const fire = () => {
      clearTimeout(idle)
      wheelHeld.current = true
      if (onPastEndRef.current() === true) { leaving.current = true; setOpening(true); setMeter(1) } else { decay() }
    }
    const advance = (delta: number, distance: number) => {
      clearTimeout(idle)
      if (delta > 0 && (!atBottom() ? grewUnder() : !settled())) { idle = setTimeout(decay, PAST_END_IDLE_MS); return }
      if (delta <= 0 || !atBottom()) {
        if (progress.current !== 0) decay()
        return
      }
      setMeter(Math.min(1, progress.current + delta / distance))
      if (hasNextRef.current && progress.current >= 1) { fire(); return }
      idle = setTimeout(decay, PAST_END_IDLE_MS)
    }
    const abandonSeek = () => settling.current.clear()
    const onPointerDown = () => abandonSeek()
    const onKeyDown = (event: KeyboardEvent) => { if (SCROLL_KEYS.has(event.key)) abandonSeek() }
    let touching = false
    let touchEndedAt = 0
    let touchSeenAt = 0
    let multiTouch = false
    let pullFrom: number | null = null
    let isPulling = false
    const touchDistance = () => Math.max(PAST_END_TOUCH_MIN, scroller.clientHeight * PAST_END_TOUCH_SHARE)
    const onWheel = (event: WheelEvent) => {
      if (event.ctrlKey) return
      abandonSeek()
      const now = performance.now()
      const sinceLast = now - lastWheelAt.current
      lastWheelAt.current = now
      if (leaving.current) return
      if (wheelHeld.current) {
        if (sinceLast < WHEEL_GESTURE_GAP_MS) return
        wheelHeld.current = false
      }
      if ((touching && now - touchSeenAt < TOUCH_STALE_MS) || now - touchEndedAt < WHEEL_AFTER_TOUCH_MS) return
      const delta = event.deltaY
      const unit = event.deltaMode === 1 ? WHEEL_LINE_PX : event.deltaMode === 2 ? scroller.clientHeight : 1
      advance(delta * unit, PAST_END_WHEEL)
    }
    const onTouchStart = (event: TouchEvent) => {
      abandonSeek()
      touching = true
      touchSeenAt = performance.now()
      if (leaving.current) return
      clearTimeout(idle)
      multiTouch = event.touches.length > 1
      const y = event.touches[0]?.clientY
      pullFrom = y != null && !multiTouch && atBottom() && settled() ? y : null
      if (multiTouch && progress.current !== 0) decay()
      if (pullFrom !== null && !isPulling) { isPulling = true; setPulling(true) }
    }
    const onTouchMove = (event: TouchEvent) => {
      touchSeenAt = performance.now()
      if (leaving.current) return
      if (event.touches.length > 1) multiTouch = true
      if (multiTouch) {
        pullFrom = null
        if (progress.current !== 0) decay()
        return
      }
      const y = event.touches[0]?.clientY
      if (y == null) return
      if (!atBottom() || !settled()) {
        pullFrom = null
        if (progress.current !== 0 && !(atBottom() || grewUnder())) decay()
        return
      }
      if (pullFrom === null) {
        pullFrom = y + progress.current * touchDistance()
        if (!isPulling) { isPulling = true; setPulling(true) }
      }
      const pull = pullFrom - y
      if (pull <= 0) {
        if (progress.current !== 0) decay()
        return
      }
      setMeter(Math.min(1, pull / touchDistance()))
    }
    const endTouch = (release: boolean) => {
      const full = release && !multiTouch && hasNextRef.current && progress.current >= 1
      touching = false
      multiTouch = false
      touchEndedAt = performance.now()
      pullFrom = null
      if (leaving.current) return
      if (isPulling) { isPulling = false; setPulling(false) }
      if (full) fire()
      else if (progress.current !== 0) decay()
    }
    const onTouchEnd = (event: TouchEvent) => { if (event.touches.length === 0) endTouch(true) }
    const onTouchCancel = () => endTouch(false)
    const onLostFocus = () => { if (touching) endTouch(false) }
    const onVisibility = () => { if (document.hidden) onLostFocus() }
    scroller.addEventListener('wheel', onWheel, { passive: true })
    scroller.addEventListener('touchstart', onTouchStart, { passive: true })
    scroller.addEventListener('pointerdown', onPointerDown, { passive: true })
    window.addEventListener('keydown', onKeyDown, { passive: true })
    scroller.addEventListener('touchmove', onTouchMove, { passive: true })
    scroller.addEventListener('touchend', onTouchEnd, { passive: true })
    scroller.addEventListener('touchcancel', onTouchCancel, { passive: true })
    window.addEventListener('blur', onLostFocus)
    document.addEventListener('visibilitychange', onVisibility)
    return () => {
      clearTimeout(idle)
      scroller.removeEventListener('wheel', onWheel)
      scroller.removeEventListener('touchstart', onTouchStart)
      scroller.removeEventListener('pointerdown', onPointerDown)
      window.removeEventListener('keydown', onKeyDown)
      scroller.removeEventListener('touchmove', onTouchMove)
      scroller.removeEventListener('touchend', onTouchEnd)
      scroller.removeEventListener('touchcancel', onTouchCancel)
      window.removeEventListener('blur', onLostFocus)
      document.removeEventListener('visibilitychange', onVisibility)
    }
  }, [urls, setMeter])
  const startState = useRef<{ urls: string[]; atStart: boolean } | null>(null)
  if (startState.current?.urls !== urls) { startState.current = { urls, atStart: page === first } }
  const openedAtStart = startState.current.atStart
  const windowCenter = Math.floor(page / WINDOW_STEP) * WINDOW_STEP
  return (
    <>
      <div
        className="reader-continuous" ref={container} data-zoomed={fit === 'original' && scale > 100} data-shaped={shape ? true : undefined}
        style={{
          gap: `${gap}px`, ...(zoom !== 1 && { transform: `scale(${zoom})`, transformOrigin: 'left top' }),
          ...(shape && { '--page-aspect': String(shape.aspect), '--page-width': `${fit === 'original' ? (drawnWidth * scale) / 100 : drawnWidth}px` }),
          ...(maxWidth > 0 && { '--reader-page-max': `${maxWidth}px` }),
        } as React.CSSProperties}
      >
        {urls.map((src, index) => (
          <StripPage
            key={src} index={index} chapterPage={first + index} src={src} label={label} fit={fit} scale={scale} shaped={shape !== null} tone={tone}
            eager={isEager(index)} parkable={urls.length > WINDOW_MIN_PAGES && index !== urls.length - 1 && Math.abs(index - windowCenter) > WINDOW_RADIUS}
            enhance={pageEnhance && inRange.has(index) ? pageEnhance : null} server={pageEnhance && inRange.has(index) ? server : null}
            priority={pageEnhance && inRange.has(index) ? (index >= page ? (index - page) * 2 : (page - index) * 2 + 1) : 0} register={registerPage}
            onSettled={onPageSettled} useHeld={openedAtStart} cut={index === urls.length - 1 ? lastCut : 0} size={sizes?.[first + index] ?? null}
          />
        ))}
        <div ref={sentinel} style={{ height: 1 }} />
      </div>
      {hintMounted && (
        <NextChapterHint progress={pastEndProgress} pulling={pulling} opening={opening} leaving={!hintOn} atEnd={!hasNext} nextLabel={nextLabel} fallbackLabel={pastEndLabel} />
      )}
    </>
  )
})
