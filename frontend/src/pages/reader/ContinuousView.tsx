import '../../styles/reader'
import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import { Button, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { getConnectivity, onConnectivityChange } from '../../lib/connectivity'
import { enhanceBudget } from '../../lib/enhance/budget'
import type { EnhanceFallback, EnhanceMethod, ReaderEnhance, ReaderFit } from './prefs'
import EnhancedPage from './EnhancedPage'
import NextChapterHint from './NextChapterHint'
import { useLinger } from './useLinger'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { useCompareKey } from './compareHold'
import { EnhanceScope, presetFor, useEnhanceEngine, type PageEnhance, type StretchedReport } from './enhanceRuntime'
import { FULL_REGION } from './pageShape'
import { heldPageUrl } from './pageBlobs'
import type { ServerEnhance } from './useServerEnhance'
import { anchorStripAt, measureStrip, resolveStripAnchor, seekStrip, shownBox, stripAnchorTop } from './stripMeasure'
import {
  clampToChapter, currentStripPage, endOfPart, flattenStrip, sameStrip, type FlatPart, type FlatStrip, type StripEnd, type StripPart,
} from './stripParts'
import type { StripAnchor, StripTracker } from './stripPosition'
import { STRIP_SHIFT } from './useAutoScroll'
import { isProgrammaticScroll, markProgrammaticScroll } from './useReadingClock'
import { useStripGutters } from './useStripGutters'
import { cutHeight } from './creditWindow'
import { median } from './pageWidth'
import { adaptiveDebug, isAdaptiveDebugEnabled } from './adaptiveDebug'

const FIT_CLASS: Record<ReaderFit, string> = {
  width: 'reader-fit-width',
  height: 'reader-fit-height',
  screen: 'reader-fit-width',
  original: 'reader-fit-original',
}

// Pixels of wheel delta needed at the bottom to trigger the next chapter. Sized for a couple of
// scroll-wheel notches, not a long hold.
const PAST_END_WHEEL = 1000
// A finger drag moves by real screen pixels and only counts once the strip is already at the
// bottom, so a wheel-sized distance took two or three full swipes on a phone. One deliberate pull
// of about a quarter of the screen does it instead, with a floor for short landscape screens.
const PAST_END_TOUCH_SHARE = 0.25
const PAST_END_TOUCH_MIN = 140
// Wheel events this soon after a finger lifts belong to the same gesture, for a browser that
// reports a touch scroll both ways.
const WHEEL_AFTER_TOUCH_MS = 600
/** A touch that has gone this long without an event is taken as lost, so the wheel works again. */
const TOUCH_STALE_MS = 3000

/** A loaded page's natural size, which unloaded pages borrow as their placeholder shape. */
interface PageShape {
  width: number
  /** Height over width. */
  aspect: number
}

type PageSize = readonly [number, number]

/** The median shape of the pages shown, from the manifest's sizes; null when it sent none. */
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
/** Share of the engine's budget spent on the pages ahead; the rest keeps the pages just read. */
const ENHANCE_AHEAD_SHARE = 0.75
const NO_RANGE: number[] = []
const NO_SRCS: string[] = []

/**
 * The pages to enhance: the current one, the pages ahead in order, then the pages behind. Sized in
 * displayed device pixels against the engine's budget rather than in pages, so a chapter of a few
 * very tall slices runs a page or two ahead and one of many short slices runs far down the strip.
 * The pages either side of the current one, and any page behind still on screen, are always in. `beyond` is how many pages past the last
 * one the ahead share still covers, counted at the size of the pages ahead. `server` is the range
 * without the pages behind that have left the screen: the server's one worker would otherwise spend
 * a tall slice's seconds on a page already read while the next one waits.
 */
function enhanceRange(
  elements: (HTMLImageElement | null)[],
  page: number,
  count: number,
): { range: number[]; beyond: number; server: number[] } {
  if (count === 0) return { range: NO_RANGE, beyond: 0, server: NO_RANGE }
  const dpr = window.devicePixelRatio || 1
  const pixels = (index: number) => {
    const rect = elements[index]?.getBoundingClientRect()
    return rect ? rect.width * rect.height * dpr * dpr : 0
  }
  const budget = enhanceBudget()
  // The page just behind and every page behind still on screen keep their place: on a chapter of
  // short slices the pages ahead would otherwise take all of them, and the page scrolling off the
  // top would drop back to plain while it is still being read.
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

// How close to the true bottom counts as "at the bottom": scrollHeight/clientHeight are
// fractional in some browsers, so an exact `=== ` check misses by sub-pixel amounts.
const BOTTOM_EPSILON = 2

/** Keys that scroll the strip natively when it has focus. */
const SCROLL_KEYS = new Set(['ArrowUp', 'ArrowDown', 'PageUp', 'PageDown', 'Home', 'End', ' '])
// Scroll banked towards the next chapter is dropped after this long without more of it, so a
// half-filled meter left behind does not turn the next wheel notch into a chapter jump.
const PAST_END_IDLE_MS = 1200
// The card stays hidden until the meter is this full: the tail of a fling that lands on the bottom,
// or a finger settling there, is not a request for the next chapter. Once up, it stays up until
// the meter is empty.
const HINT_SHOW_AT = 0.15
// How long the card stays after the meter empties, fade included (theme.css, `[data-leaving]`).
// Scrolling back down within it picks the same card up again instead of flashing a new one in.
const HINT_LINGER_MS = 600
// A full meter holds until the next chapter's pages arrive. If they never do (a failed load), it
// lets go after this long so the strip is not stuck.
const LEAVING_GIVE_UP_MS = 8000
// After a jump, wheel input only counts again once it pauses this long, so the rest of the fling
// that filled the meter does not start filling it again.
const WHEEL_GESTURE_GAP_MS = 250
const WHEEL_LINE_PX = 40

// Long continuous chapters release decoded bitmap memory for pages far offscreen while keeping the
// exact `<img>` DOM node and its measured aspect ratio in place so scroll geometry never jumps.
const WINDOW_MIN_PAGES = 40
const WINDOW_RADIUS = 24
const WINDOW_STEP = 8
/** The chapter above is let go once the reader is this many screens into the next. */
const DROP_SCREENS = 3
/** Nothing has moved the strip for this long: only then can its scroll position be written without a finger or momentum noticing. */
const REST_MS = 250
/** A press that has gone this long without a move is taken as lost, as a scrollbar's release is never reported. */
const PRESS_STALE_MS = 3000
const EMPTY_IMG = 'data:image/svg+xml,<svg xmlns="http://www.w3.org/2000/svg"/>'

/** A page that could not be loaded keeps its placeholder, and so the strip its length, until it is tried again. */
const hasFailed = (element: HTMLImageElement | null | undefined) => element?.dataset.failed === 'true'

/** Whether the page itself was drawn: not a placeholder, nor one that could not be loaded. */
const wasDrawn = (element: HTMLImageElement | null | undefined) => element?.dataset.loaded === 'true'

/** A page comes in over its outline. Under the picture of the last chapter it is up in full when that goes. */
function fadeIn(element: HTMLImageElement) {
  if (element.closest('.reader-surface')?.parentElement?.querySelector(':scope > .reader-held')) return
  element.animate?.([{ opacity: 0.01 }, { opacity: 1 }], { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS })
}

/**
 * Whether a page may still change height. A remounted page the browser has cached is `complete` at once,
 * but keeps its placeholder height until its load event sets `data-loaded`.
 */
function unsettled(element: HTMLImageElement | null | undefined): boolean {
  return !hasFailed(element) && (!element?.complete || !wasDrawn(element))
}

interface StripPageProps {
  /** The page's place among its chapter's pages in the strip. */
  index: number
  /** The page's index in the chapter, which names its server upscale. */
  chapterPage: number
  src: string
  label: string
  fit: ReaderFit
  scale: number
  /** Set once a page has loaded: 1:1 then takes its scale from the strip's common width, not `zoom`. */
  shaped: boolean
  tone: string | undefined
  eager: boolean
  /** True when a far-offscreen page in a long strip can release its decoded bitmap once measured. */
  parkable: boolean
  /** Set only for pages in the eager window while Enhance is on. */
  enhance: PageEnhance | null
  /** Set with `enhance` while a server method is in use. */
  server: ServerEnhance | null
  /** Distance from the current page in reading order; pages after it come first. */
  priority: number
  register: (src: string, element: HTMLImageElement | null) => void
  onSettled: (src: string, element: HTMLImageElement) => void
  /** Reuse blobs preloaded by `useWarmChapter` when opening at the start of a chapter. */
  useHeld: boolean
  /** The share of this page, from its bottom, left out: set on the strip's last page only, else 0. */
  cut: number
  /** The share left out from its top: set on a joined chapter's first page only, else 0. */
  topCut: number
  /** The strip's zoom, for the height a cut leaves; 1 on a page that is not cut. */
  zoom: number
  /** The page's [width, height] from the manifest, which holds its box before the image arrives. */
  size: PageSize | null
}

/**
 * One page of the strip. Memoised with stable callbacks so a page change, which re-renders the
 * view on every scroll step, only touches the few pages whose eager window moved.
 */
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
  topCut,
  zoom,
  size,
}: StripPageProps) {
  const { t } = useLingui()
  const image = useRef<HTMLImageElement | null>(null)
  const [failed, setFailed] = useState(false)
  const [loaded, setLoaded] = useState<HTMLImageElement | null>(null)
  const [measured, setMeasured] = useState<{ w: number; h: number } | null>(null)
  const [covered, setCovered] = useState(false)
  const [attempt, setAttempt] = useState(0)
  // Pick up pages preloaded by `useWarmChapter` when opening at the start of a chapter so
  // Continuous mode reuses held blobs instead of fetching them a second time. Mid-chapter switches
  // from Paged mode skip held blobs so pages below don't resolve out of order before earlier pages.
  const [held, setHeld] = useState(() => (useHeld ? heldPageUrl(src) : undefined))
  const pageNumber = chapterPage + 1
  const url = attempt === 0 ? (held ?? src) : `${src}${src.includes('?') ? '&' : '?'}retry=${attempt}`
  const parked = parkable && shaped && measured !== null && !failed && !enhance && cut <= 0 && topCut <= 0
  // Clear `loaded` while parked so unparking keeps the measured `aspectRatio` until the real
  // page image finishes reloading, preventing any frame where the empty SVG placeholder collapses.
  // Also drop any held blob URL when parking so a later unpark never points at a revoked blob.
  useEffect(() => {
    if (parked) {
      setLoaded(null)
      setHeld(undefined)
    }
  }, [parked])

  const setRef = useCallback(
    (element: HTMLImageElement | null) => {
      image.current = element
      register(src, element)
    },
    [src, register],
  )

  const retry = useCallback(() => {
    image.current?.removeAttribute('data-failed')
    setLoaded(null)
    setFailed(false)
    setAttempt((n) => n + 1)
  }, [])
  useEffect(() => {
    if (!failed) return
    return onConnectivityChange(() => {
      if (getConnectivity() === 'online') retry()
    })
  }, [failed, retry])

  // A cut page's box is shorter than its image, so the strip, its end and the next-chapter meter end
  // at the cut. The image keeps its full size and URL, so positions stay shares of the real page.
  const [cutTo, setCutTo] = useState<number | null>(null)
  const [above, setAbove] = useState(0)
  useLayoutEffect(() => {
    const element = image.current
    if (!element || failed || (cut <= 0 && topCut <= 0)) {
      setCutTo(null)
      setAbove(0)
      return
    }
    const measure = () => {
      const full = element.getBoundingClientRect().height / zoom
      setCutTo(full > 0 ? cutHeight(full, cut + topCut) : null)
      setAbove(Math.round(full * topCut))
    }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(element)
    return () => observer.disconnect()
  }, [cut, topCut, zoom, failed])

  const alt = t`${label} - page ${pageNumber}`
  // Every page renders this same box, so a page that becomes or stops being the last one is never
  // remounted. It lays nothing out (display: contents) unless the page is cut or could not be loaded.
  return (
    <div className="reader-strip-page" data-cut={cutTo != null ? true : undefined} data-failed={failed || undefined} style={cutTo != null ? { height: cutTo } : undefined}>
      <img
        ref={setRef}
        data-page={index}
        // `data-page` counts from the first page shown; this one is the chapter's own index.
        data-chapter-page={chapterPage}
        data-no-cover-fallback
        src={parked || failed ? EMPTY_IMG : url}
        alt={alt}
        // Stays painted under the enhanced page: Firefox snaps a canvas's edges on its own, worst
        // while scrolling, and a seam that opens between two pages then shows this page, not the background.
        aria-hidden={(enhance && covered) || failed ? true : undefined}
        className={`reader-page ${FIT_CLASS[fit]}`}
        style={{
          ...(fit === 'original' && scale !== 100 && !shaped ? { zoom: scale / 100 } : undefined),
          ...(tone ? { filter: tone } : undefined),
          ...(above > 0 ? { marginTop: -above } : undefined),
          ...((parked || !loaded) && (measured ?? size)
            ? { aspectRatio: measured ? `${measured.w} / ${measured.h}` : `${size![0]} / ${size![1]}` }
            : undefined),
        }}
        // A window around the current page rather than the whole prefix: resuming at page 300
        // of a webtoon strip would otherwise fetch and decode 300 pages at once. Only the
        // pages close enough to shift the target's offset need forcing. Unloaded pages hold a
        // min-height placeholder (theme.css), which is what gives lazy loading real positions.
        loading={eager ? 'eager' : 'lazy'}
        decoding="async"
        draggable={false}
        onLoad={(event) => {
          if (parked || failed) return
          const el = event.currentTarget
          if (el.naturalWidth > 0 && el.naturalHeight > 0) {
            setMeasured((prev) =>
              prev && prev.w === el.naturalWidth && prev.h === el.naturalHeight
                ? prev
                : { w: el.naturalWidth, h: el.naturalHeight },
            )
          }
          setLoaded(el)
          if (!wasDrawn(el)) fadeIn(el)
          el.dataset.loaded = 'true'
          onSettled(src, el)
        }}
        onError={(event) => {
          if (parked || failed) return
          // If an LRU-evicted held blob URL failed, fall back to the real page URL before failing.
          if (attempt === 0 && held) {
            setHeld(undefined)
            return
          }
          setFailed(true)
          event.currentTarget.dataset.failed = 'true'
          // It may have been drawn before it was let go far off the screen.
          delete event.currentTarget.dataset.loaded
          onSettled(src, event.currentTarget)
        }}
      />
      {enhance && loaded && !failed && (
        <EnhancedPage
          image={loaded}
          src={src}
          region={FULL_REGION}
          rotate={0}
          alt={alt}
          tone={tone}
          enhance={enhance}
          page={chapterPage}
          server={server}
          priority={priority}
          box={loaded}
          overlay
          onShowing={setCovered}
        />
      )}
      {failed && (
        <div className="reader-strip-failed">
          <Stack align="center" gap="xs" py="xl">
            <Text c="var(--ink-3)" size="sm">
              <Trans>This page failed to load.</Trans>
            </Text>
            <Button variant="light" size="xs" onClick={retry}>
              <Trans>Try again</Trans>
            </Button>
          </Stack>
        </div>
      )}
    </div>
  )
})

/**
 * The webtoon strip: every page stacked, scrolled continuously. The current page is whichever
 * one owns the middle of the viewport, tracked with an IntersectionObserver rather than a scroll
 * handler so long chapters don't run layout maths on every frame.
 */
export default memo(function ContinuousView({
  chapterId = 0,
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
  firstCut = 0,
  skipped = 0,
  above = null,
  below = null,
  divider = null,
  onEnter,
  onEndShown,
  onSeekOutside,
  onDropAbove,
  makeRoom = false,
  onNoRoom,
}: {
  /** The present chapter. The strip can hold the one before or after it as well (`above`, `below`). */
  chapterId?: number
  /** The pages shown: the chapter's from `first` on, past any credit pages left out. */
  urls: string[]
  /** The chapter index of `urls[0]`. Every page index this view takes or reports is the chapter's. */
  first?: number
  page: number
  onPageChange: (page: number) => void
  /** Bumped by the parent on every *explicit* navigation (resume, toolbar scrub, page-strip
   *  click, Home/End); this is what triggers a scroll. Plain `page` changes driven by this
   *  view's own scroll tracking must NOT scroll, or the view would fight the user's scroll. */
  seekVersion: number
  /** How far down the target page (0 to 1) the seek lands, for a skip that ends mid-page. */
  seekOffset?: number
  /** Animate the seek instead of jumping, for a skip the reader asked for. */
  seekSmooth?: boolean
  /** Fired once the bottom-of-strip meter fills, the strip's analogue of turning past the last page
   *  in paged mode. Returning true means the next chapter is on its way: the meter then stays full
   *  and takes no more input until `urls` change. */
  onPastEnd: () => boolean | void
  /** Picks which bottom-of-strip prompt shows: the fillable "scroll for next chapter" meter, or,
   *  on the last chapter, an inert "no more chapters" one that never advances anywhere. */
  hasNext: boolean
  /** The next chapter's label, which the meter names as its target. */
  nextLabel?: string | null
  /** What the fillable meter says; the Discover preview has no next chapter to scroll into. */
  pastEndLabel?: React.ReactNode
  fit: ReaderFit
  /** Percent scale on top of the '1:1' fit; ignored for the other fits. */
  scale: number
  /** The widest Fit width and Fit screen draw a page, in CSS px; 0 is no limit. */
  maxWidth?: number
  /** The series' page width in source pixels, which 1:1 and Fit height draw against instead of this chapter's. */
  pageWidth?: number | null
  /** Receives this chapter's median page width and how many pages it was taken from, as pages load. */
  onPageWidth?: (width: number, samples: number) => void
  /** CSS filter for the page images (dim and colour), from `toneFilter`. */
  tone?: string
  gap: number
  label: string
  enhance?: ReaderEnhance
  enhanceMethod?: EnhanceMethod
  /** What a server method shows until its page is ready there. */
  enhanceFallback?: EnhanceFallback
  /** Set while a server method is in use and the server tier can serve it. */
  server?: ServerEnhance | null
  /** The pages `auto` enhances: shown at 1.2x their size or more as measured on screen, or soft. */
  onStretched?: StretchedReport
  /**
   * The pages being enhanced, current first, then ahead, then behind. `beyond` is how many of the
   * next chapter's pages the window would reach past the last one. `server` is what the server is
   * asked for: the same pages minus those behind that are off screen. `joined` is the part of it in the
   * chapter below.
   */
  onEnhanceRange?: (pages: number[], beyond: number, server: number[], joined?: number[]) => void
  /** Receives where the strip is scrolled to, and lends it a way to scroll there. */
  tracker?: StripTracker
  adaptiveScroll?: boolean
  onRailSeek?: () => void
  /** The share of the last page, from its bottom, that is left out: a credit banner fused into it. */
  lastCut?: number
  /** The reader's pinch zoom, drawn as a scale from the strip's top-left corner (useStripZoom). */
  zoom?: number
  /** Each chapter page's [width, height] from the manifest, null where unknown; absent on an older manifest. */
  sizes?: readonly (PageSize | null)[] | null
  /** The share of `urls[0]`, from its top, that is left out: the end of a recap or a banner fused into it. */
  firstCut?: number
  /** Pages the chapter shows ahead of `urls[0]` that the strip leaves out, which the progress still counts. */
  skipped?: number
  above?: StripPart | null
  below?: StripPart | null
  /** What stands below the present chapter's last page. With one, the strip runs on and never asks for a pull. */
  divider?: ReactNode
  /** The middle of the screen has come to a page of the other chapter. */
  onEnter?: (chapterId: number, page: number, offset: number) => void
  /** The end of the present chapter has been drawn, wherever the reader is, and its last page then. May be told again. */
  onEndShown?: (chapterId: number, last: number) => void
  /** A jump on the rail to a page of the present chapter that the strip leaves out. */
  onSeekOutside?: (page: number) => void
  /** Lets the chapter above go. Called inside `flushSync`, with the strip at rest. */
  onDropAbove?: () => void
  /** Another chapter waits for the room of the one above, so it goes as soon as it is off the screen. */
  makeRoom?: boolean
  /** The strip is at its end with the chapter above still on the screen, so there will be no room. */
  onNoRoom?: () => void
}) {
  const present = useMemo<StripPart>(
    () => ({ chapterId, label, urls, first, sizes, firstCut, lastCut, enhance, server, divider }),
    [chapterId, label, urls, first, sizes, firstCut, lastCut, enhance, server, divider],
  )
  const parts = useMemo(() => [above, present, below].filter((part) => part !== null), [above, present, below])
  // The same list until its pages change: another chapter becoming the present one is no change to it.
  const flatRef = useRef<FlatStrip | null>(null)
  const flat = useMemo(() => {
    const next = flattenStrip(parts)
    return flatRef.current && sameStrip(flatRef.current, next) ? flatRef.current : next
  }, [parts])
  flatRef.current = flat
  const { srcs } = flat
  const own = flat.parts[above ? 1 : 0]
  const ownRef = useRef(own)
  ownRef.current = own
  const filled = srcs.length > 0
  // Inside, pages count from the strip's first one.
  const page = own.start + Math.max(0, Math.min(own.count - 1, chapterPage - first))
  const chapterRef = useRef(chapterId)
  chapterRef.current = chapterId
  const onPageChangeRef = useRef(onChapterPageChange)
  onPageChangeRef.current = onChapterPageChange
  const onEnterRef = useRef(onEnter)
  onEnterRef.current = onEnter
  const onEndShownRef = useRef(onEndShown)
  onEndShownRef.current = onEndShown
  const container = useRef<HTMLDivElement>(null)
  const elements = useRef(new Map<string, HTMLImageElement>())
  const pages = useRef<(HTMLImageElement | null)[]>([])
  /** The line below each chapter's last page. */
  const ends = useRef<HTMLElement[]>([])
  useLayoutEffect(() => {
    pages.current = flat.srcs.map((src) => elements.current.get(src) ?? null)
    ends.current = [...(container.current?.querySelectorAll<HTMLElement>('.reader-strip-end') ?? [])]
  }, [flat])
  const runsOn = below !== null || (divider !== null && divider !== undefined)
  const runsOnRef = useRef(runsOn)
  runsOnRef.current = runsOn
  /** A scroll position for a jump inside the present chapter, held to it while the strip holds more. */
  const inChapter = useCallback((top: number) => {
    const scroller = container.current?.parentElement
    const { start, count } = ownRef.current
    const at = flatRef.current?.parts.indexOf(ownRef.current) ?? -1
    const element = pages.current[start]
    const end = ends.current[at]
    if (!scroller || !element || !end || count === 0 || (at === 0 && !runsOnRef.current)) return Math.max(0, top)
    const origin = scroller.getBoundingClientRect().top + scroller.clientTop - scroller.scrollTop
    const from = at === 0 ? 0 : shownBox(element).top - origin
    const to = runsOnRef.current ? end.getBoundingClientRect().bottom - origin : scroller.scrollHeight
    return clampToChapter(top, from, to, scroller.clientHeight)
  }, [])
  // Mirrors `pastEndProgress` state (0 to 1) without the render lag, so consecutive wheel/touch
  // events in the same frame accumulate correctly instead of each reading a stale 0.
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
  // A finger is pulling the meter, which fills by distance and moves on only on release.
  const [pulling, setPulling] = useState(false)
  // The meter filled and the next chapter is loading.
  const leaving = useRef(false)
  const [opening, setOpening] = useState(false)
  // Wheel input is ignored until it pauses, set on every jump. Both outlive the listener effect,
  // which runs again for the next chapter while the fling is still going.
  const wheelHeld = useRef(false)
  const lastWheelAt = useRef(0)
  const onPastEndRef = useRef(onPastEnd)
  onPastEndRef.current = onPastEnd
  const hasNextRef = useRef(hasNext)
  hasNextRef.current = hasNext
  // Read fresh inside the seek effect below without making `page` itself a dependency: the band
  // tracker updates `page` continuously while scrolling, and re-running the seek effect on every
  // one of those would re-scroll to wherever the user just scrolled from.
  const pageRef = useRef(page)
  pageRef.current = page
  useStripGutters(adaptiveScroll, tracker, container, pages, pageRef, srcs)

  // Only the enhance range around the current page is enhanced; a page leaving it drops its canvas
  // and its cached result.
  const enhanceOn = parts.some((part) => part.enhance !== 'off')
  const preset = presetFor(enhanceMethod, enhanceFallback)
  const engineState = useEnhanceEngine(enhanceOn && preset !== null)
  const engine = engineState.status === 'ready' ? engineState.engine : null
  useCompareKey(enhanceOn)
  const stretchedRef = useRef(onStretched)
  stretchedRef.current = onStretched
  // One scope per chapter: what a page measured as is kept by its number. Only the present one reports.
  const [scopes] = useState(() => new Map<number, EnhanceScope>())
  const scopeOf = useCallback(
    (id: number) => {
      let scope = scopes.get(id)
      if (!scope) {
        scope = new EnhanceScope(undefined, (wanted, plain) => {
          if (chapterRef.current === id) stretchedRef.current?.(wanted, plain)
        })
        scopes.set(id, scope)
      }
      return scope
    },
    [scopes],
  )
  useEffect(() => {
    for (const [id, scope] of scopes) {
      if (flat.parts.some((part) => part.chapterId === id)) {
        scope.attach(engine)
        continue
      }
      scope.forgetPages()
      scope.release()
      scopes.delete(id)
    }
  }, [scopes, engine, flat])
  useEffect(
    () => () => {
      for (const scope of scopes.values()) scope.release()
    },
    [scopes, engine],
  )
  useEffect(
    () => () => {
      for (const scope of scopes.values()) scope.forgetPages()
    },
    [scopes],
  )
  const reported = useRef(chapterId)
  useEffect(() => {
    if (reported.current === chapterId) return
    reported.current = chapterId
    scopes.get(chapterId)?.report()
  }, [scopes, chapterId])
  const layout = `${fit}|${scale}|${zoom}|${pageWidth}`
  // The same object for a chapter until something in it changes, whichever chapter is the present one.
  const enhances = useRef(new Map<number, PageEnhance>())
  const enhanceOf = (part: StripPart): PageEnhance | null => {
    if (part.enhance === 'off' || !(engine || part.server)) return null
    const known = enhances.current.get(part.chapterId)
    if (known && known.mode === part.enhance && known.preset === preset && known.engine === engine && known.layout === layout) return known
    const next: PageEnhance = { mode: part.enhance, preset, engine, scope: scopeOf(part.chapterId), layout }
    enhances.current.set(part.chapterId, next)
    return next
  }
  // By URL, so the pages in it stay the same ones when the chapter above goes.
  const [range, setRange] = useState<string[]>(NO_SRCS)
  const [beyond, setBeyond] = useState(0)
  const [serverRange, setServerRange] = useState<string[]>(NO_SRCS)
  const inRange = useMemo(() => new Set(range), [range])
  useEffect(() => {
    for (const scope of scopes.values()) scope.retain(inRange)
  }, [scopes, inRange])
  const rangeRef = useRef(onEnhanceRange)
  rangeRef.current = onEnhanceRange
  const nextId = below?.chapterId ?? null
  useEffect(() => {
    const of = (list: string[], id: number | null) =>
      list.flatMap((src) => {
        const at = flat.index.get(src)
        const owner = at === undefined ? null : flat.owners[at]
        return owner && owner.chapterId === id ? [owner.page] : []
      })
    const own = [of(range, chapterId), beyond, of(serverRange, chapterId)] as const
    if (nextId === null) rangeRef.current?.(...own)
    else rangeRef.current?.(...own, of(serverRange, nextId))
  }, [flat, range, beyond, serverRange, chapterId, nextId])

  // Unloaded pages take the median shape of the pages loaded so far, so the strip is close to its
  // real length long before most pages arrive: the scrollbar says where you are and dragging it
  // does not chase a strip that grows under it. Chapters nearly always use one page size, so after
  // the first page the estimate is usually exact. Until then the CSS placeholder holds the room.
  // Fit height and 1:1 also draw every page at the median width, so a chapter whose slices come in
  // several widths still reads as one column; a chapter of one page size looks as it did.
  const samples = useRef(new Map<number, { widths: number[]; aspects: number[]; seen: Set<string> }>())
  const [measuredShapes, setShapes] = useState<ReadonlyMap<number, PageShape>>(() => new Map())
  // With the manifest's sizes every page's box is exact before anything loads, so loads never move it.
  const shapes = useMemo(
    () => parts.map((part) => shapeOfSizes(part.sizes, part.first, part.urls.length) ?? measuredShapes.get(part.chapterId) ?? null),
    [parts, measuredShapes],
  )
  const shape = shapes[parts.indexOf(present)]
  const pageWidthRef = useRef(onPageWidth)
  pageWidthRef.current = onPageWidth
  // 1:1 and Fit height draw at the series' page width, so a chapter at another resolution matches the rest.
  const widthOf = (of: PageShape | null) => (of ? (pageWidth ?? of.width) : 0)
  const drawnWidth = widthOf(shape)

  // Measured again whenever a page or the layout moves the strip; pages not loaded yet are counted
  // at their placeholder size, which borrows the loaded pages' shape.
  useEffect(() => {
    if (!enhanceOn) {
      setRange(NO_SRCS)
      setBeyond(0)
      setServerRange(NO_SRCS)
      return
    }
    const update = () => {
      const next = enhanceRange(pages.current, page, srcs.length)
      const same = (previous: string[], pages: number[]) =>
        previous.length === pages.length && previous.every((src, at) => src === srcs[pages[at]]) ? previous : pages.map((index) => srcs[index])
      setRange((previous) => same(previous, next.range))
      setServerRange((previous) => same(previous, next.server))
      setBeyond(next.beyond)
    }
    update()
    window.addEventListener('resize', update)
    return () => window.removeEventListener('resize', update)
  }, [enhanceOn, srcs, page, shape, fit, scale, gap, zoom, pageWidth])

  useEffect(() => {
    leaving.current = false
    setOpening(false)
    setPulling(false)
    setMeter(0)
    // Other pages under the same chapter are measured anew; fewer or more of the same ones are not.
    const known = samples.current.get(chapterRef.current)
    if (known && known.seen.size > 0 && !urls.some((src) => known.seen.has(src))) {
      samples.current.delete(chapterRef.current)
      setShapes((previous) => new Map([...previous].filter(([id]) => id !== chapterRef.current)))
    }
  }, [urls, setMeter])
  useEffect(() => {
    const known = samples.current.get(chapterId)
    if (known && known.widths.length > 0) pageWidthRef.current?.(median(known.widths), known.widths.length)
  }, [chapterId])

  useEffect(() => {
    if (!opening) return
    const timer = setTimeout(() => {
      leaving.current = false
      setOpening(false)
      setMeter(0)
    }, LEAVING_GIVE_UP_MS)
    return () => clearTimeout(timer)
  }, [opening, setMeter])

  // Pages before the seek target whose load can still shift the target's offset. Re-scroll keeps
  // firing while this is non-empty; cleared once every preceding page has reported loaded (or the
  // seek target changes). Without this, a resume straight after a hard refresh (no browser image
  // cache, nothing pre-loaded from the same-session scroll-through) lands on the target element's
  // pre-layout offset, then the page silently drifts as still-lazy images above it finish loading.
  const settling = useRef<Set<string>>(new Set())
  // The page the last seek asked for. Held separately from `pageRef`, which the band tracker
  // rewrites as the strip reflows: re-scrolling to *that* would chase the drift instead of
  // correcting it, landing on (and then saving) whatever page the shift happened to expose.
  const seekTarget = useRef('')
  const seekShare = useRef(0)
  const seekAnimated = useRef(false)
  const seekShareRef = useRef(seekOffset)
  seekShareRef.current = seekOffset
  const seekSmoothRef = useRef(seekSmooth)
  seekSmoothRef.current = seekSmooth

  // What the last scroll left at the top of the screen. A new fit, width or gap, a turned phone and full
  // screen all resize the pages above it, and the browser keeps the pixel offset, not the place.
  const held = useRef<{ anchor: StripAnchor; top: number } | null>(null)
  const heldSize = useRef('')
  /** The anchor at a scroll position, and where its page is now: by URL, as the chapter above can go. */
  const anchorAt = useCallback((scroller: HTMLElement, y: number): StripAnchor | null => {
    const anchor = anchorStripAt(scroller, pages.current, pageRef.current, pages.current.length, y)
    return anchor && { ...anchor, src: flatRef.current?.srcs[anchor.page] }
  }, [])
  const placed = useCallback((anchor: StripAnchor): StripAnchor | null => {
    const page = anchor.src === undefined ? undefined : flatRef.current?.index.get(anchor.src)
    return page === undefined ? null : { ...anchor, page }
  }, [])
  const holdHere = useCallback((scroller: HTMLElement) => {
    const { scrollTop } = scroller
    const anchor = anchorAt(scroller, scrollTop)
    held.current = anchor ? { anchor, top: scrollTop } : null
  }, [anchorAt])

  const scrollToSeek = useCallback((smooth: boolean) => {
    const element = elements.current.get(seekTarget.current)
    if (!element) return
    const scroller = container.current?.parentElement
    if (isAdaptiveDebugEnabled()) {
      adaptiveDebug.recordEvent('scrollToSeek', {
        targetPage: flatRef.current?.index.get(seekTarget.current) ?? -1,
        share: seekShare.current,
        smooth,
        settlingCount: settling.current.size,
        scrollTopBefore: scroller ? Math.round(scroller.scrollTop * 10) / 10 : null,
      })
    }
    const alone = flatRef.current?.parts.length === 1 && !runsOnRef.current && !element.parentElement?.dataset.cut
    if (!scroller || (seekShare.current <= 0 && alone)) {
      element.scrollIntoView(smooth ? { block: 'start', behavior: scrollBehavior() } : { block: 'start' })
      if (!smooth && scroller) holdHere(scroller)
      return
    }
    const box = element.getBoundingClientRect()
    const line = Math.max(box.top + box.height * seekShare.current, shownBox(element).top)
    const top = inChapter(line - scroller.getBoundingClientRect().top + scroller.scrollTop)
    scroller.scrollTo(smooth ? { top, behavior: scrollBehavior() } : { top })
    // The scroll event comes a frame later, and a resize before it would put back the place before the seek.
    if (!smooth) holdHere(scroller)
  }, [holdHere, inChapter])

  // Scrolls to the target page on every explicit seek, the initial resume included, since that's
  // just the first seek the parent issues once the manifest's saved position lands. Another chapter
  // becoming the present one is no seek, and pages that come or go move nothing once a seek has settled.
  const sought = useRef(0)
  useEffect(() => {
    if (seekVersion === 0 || urls.length === 0) return
    const again = sought.current === seekVersion
    sought.current = seekVersion
    if (again) {
      if (settling.current.size > 0) scrollToSeek(false)
      return
    }
    const target = pageRef.current
    seekTarget.current = flatRef.current?.srcs[target] ?? ''
    seekShare.current = seekShareRef.current
    seekAnimated.current = seekSmoothRef.current
    scrollToSeek(seekAnimated.current)
    // A landing partway down the target also moves with the target's own height.
    const last = seekShare.current > 0 ? target + 1 : target
    settling.current = new Set(
      (flatRef.current?.srcs ?? []).slice(0, last).filter((src) => unsettled(elements.current.get(src))),
    )
  }, [seekVersion, urls, scrollToSeek])

  // Pages not loaded yet borrow the loaded pages' shape, so a new shape moves every placeholder
  // above the target at once. Scroll anchoring covers that where the browser has it; Safari does not.
  useEffect(() => {
    if (settling.current.size > 0) scrollToSeek(seekAnimated.current)
  }, [shape, scrollToSeek])

  const endOf = useCallback(
    (part: FlatPart) =>
      endOfPart(part, (index) => wasDrawn(pages.current[index]), (index) => hasFailed(pages.current[index]), getConnectivity() === 'offline'),
    [],
  )
  /** Tells the reader which page is current. With `endOnly`, only once a chapter's end is on the screen. */
  const inBand = useRef(new Set<Element>())
  /** The chapter entered at the strip's bottom, and where its end was then, from the bottom of the screen. */
  const enteredAtEnd = useRef<{ chapterId: number; end: number } | null>(null)
  const report = useCallback((endOnly = false) => {
    const scroller = container.current?.parentElement
    const strip = flatRef.current
    if (!scroller || !strip || strip.srcs.length === 0) return
    const own = ownRef.current
    if (endOf(own) === 'shown') onEndShownRef.current?.(chapterRef.current, strip.owners[own.start + own.count - 1].page)
    const view = scroller.getBoundingClientRect()
    // Until the images around the viewport have settled the strip is collapsed and an end sits in view
    // at the top, so it only counts once nothing that could still move it is waiting for its size. Lazy
    // pages that were skipped over stay unrequested, so only images at or below the viewport top count.
    const endSeen = (at: number, as: StripEnd = 'shown') => {
      const line = ends.current[at]?.getBoundingClientRect()
      if (!line || line.bottom <= view.top || line.top >= view.bottom + BOTTOM_EPSILON) return false
      const { start, count } = strip.parts[at]
      if (endOf(strip.parts[at]) !== as) return false
      return !pages.current
        .slice(0, start + count)
        .some((element) => element && unsettled(element) && element.getBoundingClientRect().bottom >= view.top)
    }
    let top: number | null = null
    // The topmost of the whole set, rather than whichever the observer named last. While images are
    // still loading they have no height yet, so several stack inside the band at once. A page that never
    // showed is not the one being read, however far down the strip it is.
    let lost: number | null = null
    for (const element of inBand.current) {
      const index = pages.current.indexOf(element as HTMLImageElement)
      if (index < 0) continue
      if (wasDrawn(element as HTMLImageElement)) {
        if (top === null || index < top) top = index
      } else if (hasFailed(element as HTMLImageElement) && strip.owners[index].chapterId !== chapterRef.current) {
        if (lost === null || index < lost) lost = index
      }
    }
    // Entered at the bottom, a chapter stays the present one while the one above it still fills the middle, also
    // once the strip has grown below it. Scrolling up is how to get back.
    const endBelow = (id: number) =>
      (ends.current[strip.parts.findIndex((part) => part.chapterId === id)]?.getBoundingClientRect().bottom ?? Infinity) - view.bottom
    const stay = enteredAtEnd.current
    if (stay && endBelow(stay.chapterId) > stay.end + BOTTOM_EPSILON) enteredAtEnd.current = null
    else if (stay?.chapterId === chapterRef.current && (top ?? lost ?? own.start) < own.start) return
    const atBottom =
      strip.parts.length > 1 &&
      scroller.scrollTop > 0 &&
      scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < BOTTOM_EPSILON
    // Another chapter is entered by a page that could not be loaded too, at its start: with none that can, the
    // reader would stand in a chapter that is not the present one, and no way on would work. One too short for
    // the middle of the screen is entered at the strip's bottom.
    const lowest = strip.parts.length - 1
    const stranded =
      atBottom && settling.current.size === 0 && strip.parts[lowest].chapterId !== chapterRef.current && endSeen(lowest, 'lost')
    if (stranded) lost = strip.parts[lowest].start
    const blind = lost !== null && (stranded || top === null)
    if (blind) top = strip.parts.find((part) => part.chapterId === strip.owners[lost!].chapterId)!.start
    const now = currentStripPage(strip.parts, top, chapterRef.current, endSeen, atBottom)
    if (!now || (endOnly && !now.end && !stranded)) return
    const owner = strip.owners[now.index]
    if (owner.chapterId === chapterRef.current) {
      onPageChangeRef.current(owner.page)
      return
    }
    // At the strip's bottom nothing more will scroll, so a last page that comes late has to open its chapter itself.
    if (endOnly && !(atBottom && settling.current.size === 0)) return
    const element = pages.current[now.index]
    const box = element?.getBoundingClientRect()
    const line = element ? Math.max(view.top, shownBox(element).top) : 0
    enteredAtEnd.current = atBottom ? { chapterId: owner.chapterId, end: endBelow(owner.chapterId) } : null
    onEnterRef.current?.(
      owner.chapterId,
      owner.page,
      !blind && box && box.height > view.height ? Math.min(1, Math.max(0, (line - box.top) / box.height)) : 0,
    )
  }, [endOf])

  const onPageSettled = useCallback((src: string, element: HTMLImageElement) => {
    const at = flatRef.current?.index.get(src)
    const owner = at === undefined ? undefined : flatRef.current?.owners[at].chapterId
    let known = owner === undefined ? undefined : samples.current.get(owner)
    if (owner !== undefined && !known) samples.current.set(owner, (known = { widths: [], aspects: [], seen: new Set() }))
    if (owner !== undefined && known && element.naturalWidth > 0 && element.naturalHeight > 0 && !known.seen.has(src)) {
      known.seen.add(src)
      const { widths, aspects } = known
      widths.push(element.naturalWidth)
      aspects.push(element.naturalHeight / element.naturalWidth)
      const next = { width: median(widths), aspect: median(aspects) }
      // Only a real change re-renders: each load of a same-sized page leaves the medians alone.
      setShapes((all) => {
        const prev = all.get(owner)
        if (prev && prev.width === next.width && Math.abs(prev.aspect - next.aspect) < 0.005) return all
        if (isAdaptiveDebugEnabled()) {
          adaptiveDebug.recordEvent('shape-changed', {
            page: at,
            samples: widths.length,
            prev: prev ? { width: prev.width, aspect: Math.round(prev.aspect * 1000) / 1000 } : null,
            next: { width: next.width, aspect: Math.round(next.aspect * 1000) / 1000 },
          })
        }
        return new Map(all).set(owner, next)
      })
      if (owner === chapterRef.current) pageWidthRef.current?.(next.width, widths.length)
    }
    const sought = settling.current.delete(src)
    // Scrolled to before it was there, it becomes the current page now. Not while a jump still looks for its place.
    report(!(inBand.current.has(element) && settling.current.size === 0))
    if (sought) scrollToSeek(seekAnimated.current)
  }, [scrollToSeek, report])

  const registerPage = useCallback((src: string, element: HTMLImageElement | null) => {
    if (element) elements.current.set(src, element)
    else elements.current.delete(src)
  }, [])

  // Pages that have gone from the strip are waited for no longer, and what was measured of them goes too.
  useEffect(() => {
    for (const src of settling.current) if (!flat.index.has(src)) settling.current.delete(src)
    const gone = [...samples.current.keys()].filter((id) => !flat.parts.some((part) => part.chapterId === id))
    if (gone.length === 0) return
    for (const id of gone) {
      samples.current.delete(id)
      enhances.current.delete(id)
    }
    setShapes((previous) => new Map([...previous].filter(([id]) => !gone.includes(id))))
  }, [flat])

  useEffect(() => {
    if (!filled) return
    const band = inBand.current
    band.clear()
    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          if (entry.isIntersecting) band.add(entry.target)
          else band.delete(entry.target)
        }
        if (band.size > 0 || flatRef.current!.parts.length > 1) report()
      },
      // A thin band across the middle of the VIEWPORT. Not the content element: that isn't the
      // scroller (`.reader-surface` is), so a percentage rootMargin against it would carve a band
      // out of the middle of the whole chapter and report page ~10 of 20 while page 1 is on screen.
      { rootMargin: '-45% 0px -45% 0px', threshold: 0 },
    )

    for (const element of pages.current) {
      if (element) observer.observe(element)
    }
    return () => observer.disconnect()
  }, [flat, filled, report])

  // The band tracker above answers "what's in the middle of the screen", which a short last page
  // (e.g. a small end-of-chapter credit image) can fail to ever reach: it never crosses the
  // center band, so the count sticks on the previous, taller page even once the strip is fully
  // scrolled. A 1px line right after each chapter's last page catches that (`currentStripPage`).
  // Tracks whether the bottom one is within 600px of the scroller viewport so wheel and touch
  // listeners mid-chapter never force a synchronous `scrollHeight` layout read.
  const nearEndRef = useRef(false)
  const nearEndObservedRef = useRef(false)
  useEffect(() => {
    const target = ends.current.at(-1)
    if (!filled || !target) return
    const scroller = container.current?.parentElement ?? null
    const observer = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          nearEndObservedRef.current = true
          nearEndRef.current = entry.isIntersecting
        }
        report(true)
      },
      { root: scroller, rootMargin: '0px 0px 600px 0px', threshold: 0 },
    )
    observer.observe(target)
    // The margin above makes the first observer fire while the end is still below the screen, and
    // then not again when it scrolls into view, so an end coming into view has its own.
    const endObserver = new IntersectionObserver(() => report(), { root: scroller, threshold: 0 })
    for (const end of ends.current) endObserver.observe(end)
    return () => {
      observer.disconnect()
      endObserver.disconnect()
      nearEndObservedRef.current = false
      nearEndRef.current = false
    }
  }, [flat, filled, report])
  // The change of chapter takes a draw, and the reader may have scrolled on in the meantime.
  useEffect(() => report(), [report, chapterId])

  const keepPlace = useCallback(() => {
    const scroller = container.current?.parentElement
    if (!scroller) return
    heldSize.current = `${scroller.clientWidth}x${scroller.clientHeight}`
    if (settling.current.size > 0) {
      scrollToSeek(false)
      return
    }
    const anchor = held.current && placed(held.current.anchor)
    if (!held.current || !anchor) return
    const top = stripAnchorTop(scroller, pages.current, anchor)
    if (top === null || Math.abs(top - scroller.scrollTop) <= 1) return
    held.current.top = top
    scroller.scrollTo({ top, behavior: 'instant' })
  }, [placed, scrollToSeek])
  useEffect(() => {
    const scroller = container.current?.parentElement
    if (!scroller || !filled) return
    const hold = () => {
      // A shorter strip pulls the offset back to its new end. That is not the reader scrolling: the resize
      // that did it is about to put the held place back.
      if (held.current && heldSize.current !== `${scroller.clientWidth}x${scroller.clientHeight}`) return
      holdHere(scroller)
    }
    scroller.addEventListener('scroll', hold, { passive: true })
    const resized = new ResizeObserver(keepPlace)
    resized.observe(scroller)
    return () => {
      scroller.removeEventListener('scroll', hold)
      resized.disconnect()
    }
  }, [filled, keepPlace, holdHere])
  useLayoutEffect(keepPlace, [keepPlace, fit, scale, maxWidth, gap, drawnWidth])

  const countedFrom = useRef({ first, skipped })
  countedFrom.current = { first, skipped }
  const seekOutside = useRef(onSeekOutside)
  seekOutside.current = onSeekOutside
  const measureNow = useCallback(() => {
    const scroller = container.current?.parentElement
    const { start, count } = ownRef.current
    if (!tracker || !scroller || count === 0) return
    const { first, skipped } = countedFrom.current
    const place = measureStrip(scroller, pages.current.slice(start, start + count), pageRef.current - start, count, !runsOnRef.current)
    tracker.set(
      place && {
        ...place,
        page: first + place.page,
        progress: skipped > 0 ? (skipped + place.progress * count) / (skipped + count) : place.progress,
      },
    )
  }, [tracker])
  const remeasure = useRef<() => void>(() => {})
  useEffect(() => {
    const scroller = container.current?.parentElement
    if (!tracker || !scroller || !filled) return
    let frame = 0
    const measure = () => {
      frame = 0
      measureNow()
    }
    const schedule = () => {
      if (frame === 0) frame = requestAnimationFrame(measure)
    }
    tracker.seek = (progress) => {
      onRailSeek?.()
      // A drag on the rail is the reader scrolling by hand: the resume landing is history.
      settling.current.clear()
      const { start, count } = ownRef.current
      const { first, skipped } = countedFrom.current
      const at = progress * (skipped + count) - skipped
      if (at < 0) seekOutside.current?.(first + Math.floor(at))
      else seekStrip(scroller, pages.current.slice(start, start + count), count, at / count, inChapter)
    }
    tracker.abandonSeek = () => settling.current.clear()
    tracker.anchorAt = (y) => anchorAt(scroller, y)
    tracker.resolveAnchor = (anchor) => {
      const now = placed(anchor)
      return now && resolveStripAnchor(scroller, pages.current, now)
    }
    tracker.end = () => endOf(ownRef.current)
    tracker.pendingEnd = () => {
      const at = flatRef.current?.parts.findIndex((part) => part.chapterId === chapterRef.current) ?? -1
      const line = ends.current[at]
      return line && endOf(ownRef.current) === 'loading'
        ? scroller.scrollTop + line.getBoundingClientRect().bottom - scroller.getBoundingClientRect().bottom
        : null
    }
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
      tracker.end = null
      tracker.pendingEnd = null
      tracker.set(null)
    }
  }, [tracker, filled, onRailSeek, measureNow, inChapter, anchorAt, placed, endOf])
  // At once for another chapter: a write that asks where the strip is must not be told a place in the last one.
  const measuredFor = useRef(chapterId)
  useLayoutEffect(() => {
    if (measuredFor.current === chapterId) return
    measuredFor.current = chapterId
    measureNow()
  }, [chapterId, measureNow])
  // The band tracker moves the page a moment after the scroll that moved it.
  useEffect(() => remeasure.current(), [page, flat, skipped])

  // The bottom-of-strip "scroll for next chapter" meter. `.reader-surface` clamps scrollTop at
  // the true max (there's no native overscroll to detect), so instead this reads wheel deltas and
  // finger positions directly and only counts them while already at the bottom, the same way
  // Kavita's reader does it.
  useEffect(() => {
    if (!filled) return
    const scroller = container.current?.parentElement
    if (!scroller) return

    // Another chapter, or word of one, stands below, so there is no end to pull past. Two chapters that
    // fit on one screen have nothing to scroll, which leaves the pull.
    const goesOn = () => runsOnRef.current && scroller.scrollHeight - scroller.clientHeight > BOTTOM_EPSILON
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
    // A page at the end still loading will move the bottom when it lands (a credits image is rarely
    // the size the placeholder guessed), so the meter waits for it rather than fill and then reset.
    // Pages skipped above the viewport do not count: scroll anchoring keeps them from moving it.
    const settled = () => {
      const top = scroller.getBoundingClientRect().top
      for (let index = pages.current.length - 1; index >= 0; index--) {
        const element = pages.current[index]
        if (!element) continue
        if (element.getBoundingClientRect().bottom < top) return true
        if (unsettled(element)) return false
      }
      return true
    }
    // The bottom moved away under a partly filled meter (a page grew) while the reader is still
    // heading down: hold the fill until they reach the new bottom instead of starting over.
    const grewUnder = () => progress.current > 0 && fromBottom() < scroller.clientHeight

    let idle: ReturnType<typeof setTimeout> | undefined
    const decay = () => setMeter(0)

    // While the parent is leaving, the meter stays full and every input is ignored. A refusal (the
    // reader is still settling into this chapter) empties it.
    const fire = () => {
      clearTimeout(idle)
      wheelHeld.current = true
      if (onPastEndRef.current() === true) {
        leaving.current = true
        setOpening(true)
        setMeter(1)
      } else {
        decay()
      }
    }

    // `delta` is in pixels, `distance` how many of them this input needs for a full meter.
    const advance = (delta: number, distance: number) => {
      clearTimeout(idle)
      if (goesOn()) {
        if (progress.current !== 0) decay()
        return
      }
      if (delta > 0 && (!atBottom() ? grewUnder() : !settled())) {
        idle = setTimeout(decay, PAST_END_IDLE_MS)
        return
      }
      if (delta <= 0 || !atBottom()) {
        if (progress.current !== 0) decay()
        return
      }
      setMeter(Math.min(1, progress.current + delta / distance))
      // On the last chapter the card only says the strip has run out, so a full meter goes nowhere.
      if (hasNextRef.current && progress.current >= 1) {
        fire()
        return
      }
      idle = setTimeout(decay, PAST_END_IDLE_MS)
    }

    // Once the reader has scrolled by hand, the pending seek is history: a later image load must
    // not yank them back to where the resume landed. Besides wheel and touch, that is a press on the
    // strip (a tap band, the scrollbar) and a key that scrolls it natively. Key steps and auto-scroll
    // end it through `tracker.abandonSeek`.
    const abandonSeek = () => settling.current.clear()
    const onPointerDown = () => abandonSeek()
    const onKeyDown = (event: KeyboardEvent) => {
      if (SCROLL_KEYS.has(event.key)) abandonSeek()
    }

    // Touch is pull and release. Safari on iPad delivers a scrolling finger's moves late and in
    // bursts, so a meter that summed them crawled, then filled on the burst at release and changed
    // chapter unasked. Here the meter follows how far the finger is from where the strip hit the
    // bottom, so a late event still shows the true pull, and only letting go with it full moves on.
    let touching = false
    let touchEndedAt = -Infinity
    let touchSeenAt = 0
    // A second finger turns the gesture into a pinch, which must never fill the meter.
    let multiTouch = false
    let pullFrom: number | null = null
    let isPulling = false
    const touchDistance = () => Math.max(PAST_END_TOUCH_MIN, scroller.clientHeight * PAST_END_TOUCH_SHARE)

    const onWheel = (event: WheelEvent) => {
      // Ctrl+wheel and trackpad pinches zoom the strip (useStripZoom).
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
      // deltaY is read before deltaMode: Firefox then reports pixels rather than lines.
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
      pullFrom = y != null && !multiTouch && !goesOn() && atBottom() && settled() ? y : null
      if (multiTouch && progress.current !== 0) decay()
      if (pullFrom !== null && !isPulling) {
        isPulling = true
        setPulling(true)
      }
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
      if (goesOn() || !atBottom() || !settled()) {
        pullFrom = null
        if (progress.current !== 0 && (goesOn() || !(atBottom() || grewUnder()))) decay()
        return
      }
      // Picks up a fill held while the strip grew from where it was.
      if (pullFrom === null) {
        pullFrom = y + progress.current * touchDistance()
        if (!isPulling) {
          isPulling = true
          setPulling(true)
        }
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
      if (isPulling) {
        isPulling = false
        setPulling(false)
      }
      if (full) fire()
      else if (progress.current !== 0) decay()
    }
    // A finger lifted while another is still down is not the end of the gesture.
    const onTouchEnd = (event: TouchEvent) => {
      if (event.touches.length === 0) endTouch(true)
    }
    const onTouchCancel = () => endTouch(false)
    // The end of a touch never arrives when the page loses focus mid-gesture.
    const onLostFocus = () => {
      if (touching) endTouch(false)
    }
    const onVisibility = () => {
      if (document.hidden) onLostFocus()
    }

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
  }, [filled, setMeter])

  // The chapter above goes while nothing moves the strip: Safari undoes a scroll position written under
  // a finger or into momentum. Its height comes off the scroll position in the same frame, so the page
  // on the screen does not move.
  const dropRef = useRef(onDropAbove)
  dropRef.current = onDropAbove
  const noRoomRef = useRef(onNoRoom)
  noRoomRef.current = onNoRoom
  const zoomRef = useRef(zoom)
  zoomRef.current = zoom
  const hasAbove = above !== null
  useEffect(() => {
    const strip = container.current
    const scroller = strip?.parentElement
    if (!hasAbove || !strip || !scroller) return
    let movedAt = performance.now()
    let pressedAt = -Infinity
    let touching = false
    let timer: ReturnType<typeof setTimeout> | undefined
    const top = () => {
      const element = pages.current[ownRef.current.start]
      return element ? shownBox(element).top : null
    }

    const drop = () => {
      const from = top()
      if (from === null) return
      const above = from - strip.getBoundingClientRect().top
      // Whole device pixels are all a browser scrolls by; what is left stays as room above the strip.
      const ratio = window.devicePixelRatio || 1
      const shift = (Math.floor(above * ratio + 0.001) - 1) / ratio
      const at = scroller.scrollTop
      // The browser's own scroll anchoring would make the same correction a second time.
      scroller.style.overflowAnchor = 'none'
      flushSync(() => dropRef.current?.())
      if (flatRef.current?.parts[0].chapterId === chapterRef.current) {
        const room = (px: number) => (strip.style.paddingTop = `${Math.max(0, px) / zoomRef.current}px`)
        room(above - shift)
        markProgrammaticScroll()
        scroller.scrollTop = at - shift
        // The browser rounds the position it is given to its own grid, which the room makes up for.
        room(above - shift - ((top() ?? from) - from))
        scroller.dispatchEvent(new CustomEvent(STRIP_SHIFT, { detail: shift }))
        holdHere(scroller)
      }
      requestAnimationFrame(() => requestAnimationFrame(() => scroller.style.removeProperty('overflow-anchor')))
    }

    const check = () => {
      timer = undefined
      const from = top()
      if (from === null) return
      const into = scroller.getBoundingClientRect().top - from
      const wanted = into >= scroller.clientHeight * DROP_SCREENS || (makeRoom && into >= 0)
      if (!wanted && !makeRoom) return
      const now = performance.now()
      if (touching || settling.current.size > 0 || now - movedAt < REST_MS || now - pressedAt < PRESS_STALE_MS) {
        timer = setTimeout(check, REST_MS)
        return
      }
      if (wanted) drop()
      else if (scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < BOTTOM_EPSILON) noRoomRef.current?.()
    }
    const schedule = () => {
      timer ??= setTimeout(check, REST_MS)
    }
    const onScroll = (event: Event) => {
      if (!isProgrammaticScroll(event)) movedAt = performance.now()
      schedule()
    }
    const onWheel = (event: WheelEvent) => {
      // At the strip's end a wheel moves nothing, and the reader who keeps turning it waits for what comes below.
      if (event.deltaY <= 0 || scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight >= BOTTOM_EPSILON) movedAt = performance.now()
    }
    const onTouch = (event: TouchEvent) => {
      touching = event.touches.length > 0
      movedAt = performance.now()
    }
    const onPress = (event: PointerEvent) => {
      if (event.type === 'pointerdown' || event.buttons > 0) pressedAt = performance.now()
    }
    const onRelease = () => {
      pressedAt = -Infinity
    }
    // The end of a touch or a press never arrives when the page loses focus in the middle of it.
    const onLostFocus = () => {
      onRelease()
      touching = false
    }
    schedule()
    scroller.addEventListener('scroll', onScroll, { passive: true })
    scroller.addEventListener('wheel', onWheel, { passive: true })
    scroller.addEventListener('touchstart', onTouch, { passive: true })
    scroller.addEventListener('touchend', onTouch, { passive: true })
    scroller.addEventListener('touchcancel', onTouch, { passive: true })
    window.addEventListener('pointerdown', onPress, { passive: true })
    window.addEventListener('pointermove', onPress, { passive: true })
    window.addEventListener('pointerup', onRelease, { passive: true })
    window.addEventListener('pointercancel', onRelease, { passive: true })
    window.addEventListener('blur', onLostFocus)
    return () => {
      clearTimeout(timer)
      scroller.removeEventListener('scroll', onScroll)
      scroller.removeEventListener('wheel', onWheel)
      scroller.removeEventListener('touchstart', onTouch)
      scroller.removeEventListener('touchend', onTouch)
      scroller.removeEventListener('touchcancel', onTouch)
      window.removeEventListener('pointerdown', onPress)
      window.removeEventListener('pointermove', onPress)
      window.removeEventListener('pointerup', onRelease)
      window.removeEventListener('pointercancel', onRelease)
      window.removeEventListener('blur', onLostFocus)
    }
  }, [hasAbove, makeRoom, chapterId, holdHere])

  const startState = useRef<{ urls: string[]; atStart: boolean } | null>(null)
  if (startState.current?.urls !== urls) {
    startState.current = { urls, atStart: page === own.start }
  }
  const openedAtStart = startState.current.atStart
  // Quantize the parking window center so scrolling across single page boundaries does not
  // thrash park/unpark and image re-decode on adjacent pages. Counted inside the chapter, so it stays
  // put when the one above goes.
  const windowCenter = own.start + Math.floor((page - own.start) / WINDOW_STEP) * WINDOW_STEP

  return (
    <>
      <div
        className="reader-continuous"
        ref={container}
        // Only a deliberate zoom past 100% is allowed to make a page wider than the strip; see
        // the width clamp in theme.css.
        data-zoomed={fit === 'original' && scale > 100}
        data-shaped={shape ? true : undefined}
        style={{
          gap: `${gap}px`,
          ...(zoom !== 1 && { transform: `scale(${zoom})`, transformOrigin: 'left top' }),
          ...(maxWidth > 0 && { '--reader-page-max': `${maxWidth}px` }),
        } as React.CSSProperties}
      >
        {parts.map((part, at) => {
          const { start, count } = flat.parts[at]
          const partShape = shapes[at]
          const partEnhance = enhanceOf(part)
          const width = widthOf(partShape)
          return (
            <div
              key={part.chapterId}
              className="reader-strip-part"
              data-chapter={part.chapterId}
              data-shaped={partShape ? true : undefined}
              style={(partShape
                ? {
                    '--page-aspect': String(partShape.aspect),
                    '--page-width': `${fit === 'original' ? (width * scale) / 100 : width}px`,
                  }
                : undefined) as React.CSSProperties | undefined}
            >
              {part.urls.map((src, place) => {
                const index = start + place
                const ranged = inRange.has(src)
                const cut = place === count - 1 ? part.lastCut : 0
                const topCut = place === 0 ? part.firstCut : 0
                return (
                  <StripPage
                    key={src}
                    index={place}
                    chapterPage={part.first + place}
                    src={src}
                    label={part.label}
                    fit={fit}
                    scale={scale}
                    shaped={partShape !== null}
                    tone={tone}
                    eager={index < 3 || Math.abs(index - page) <= 2 || ranged}
                    parkable={srcs.length > WINDOW_MIN_PAGES && place !== count - 1 && Math.abs(index - windowCenter) > WINDOW_RADIUS}
                    enhance={ranged ? partEnhance : null}
                    server={partEnhance && ranged ? part.server : null}
                    priority={partEnhance && ranged ? (index >= page ? (index - page) * 2 : (page - index) * 2 + 1) : 0}
                    register={registerPage}
                    onSettled={onPageSettled}
                    useHeld={part === present && openedAtStart}
                    cut={cut}
                    topCut={topCut}
                    zoom={cut > 0 || topCut > 0 ? zoom : 1}
                    size={part.sizes?.[part.first + place] ?? null}
                  />
                )
              })}
              <div className="reader-strip-end" />
              {part.divider}
            </div>
          )
        })}
      </div>
      {hintMounted && (
        <NextChapterHint
          progress={pastEndProgress}
          pulling={pulling}
          opening={opening}
          leaving={!hintOn}
          atEnd={!hasNext}
          nextLabel={nextLabel}
          fallbackLabel={pastEndLabel}
        />
      )}
    </>
  )
})
