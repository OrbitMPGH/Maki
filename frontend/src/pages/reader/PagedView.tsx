import '../../styles/reader.css'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type MutableRefObject } from 'react'
import { Button, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'
import { cropRegion, FULL_REGION, isFull, partOf, type PagePart, type Region } from './pageShape'
import EnhancedPage from './EnhancedPage'
import { heldPageUrl, holdPage } from './pageBlobs'
import { isSoftPage } from '../../lib/enhance/softness'
import { useCompareKey } from './compareHold'
import {
  EnhanceScope,
  enhanceKey,
  presetFor,
  regionBitmap,
  shownScale,
  useEnhanceEngine,
  type PageEnhance,
  type StretchedReport,
} from './enhanceRuntime'
import { useWarmServerPages, type ServerEnhance } from './useServerEnhance'
import type {
  EnhanceFallback,
  EnhanceMethod,
  ReaderDirection,
  ReaderEnhance,
  ReaderFit,
  ReaderSplitWide,
} from './prefs'
import type { Spread } from './useSpreads'

const FIT_CLASS: Record<ReaderFit, string> = {
  width: 'reader-fit-width',
  height: 'reader-fit-height',
  screen: 'reader-fit-screen',
  original: 'reader-fit-original',
}

type PageState = 'loading' | 'ready' | 'failed'

/** How a page is shown beyond its fit: trimmed, one half of a spread, or turned a quarter. */
export interface PageShaping {
  crop: boolean
  part: PagePart
  rotate: 0 | 90 | -90
}

const PLAIN: PageShaping = { crop: false, part: 'whole', rotate: 0 }

// The incoming spread loads here while the current one stays up. Fixed, so it adds nothing to the
// scroller's overflow.
const STANDBY: React.CSSProperties = { position: 'fixed', inset: 0, visibility: 'hidden', pointerEvents: 'none' }

// Past this the turn shows the incoming page's loading state rather than holding the old page.
const HOLD_MS = 500

/**
 * A region of a page drawn at the size the fit would give that region alone. The blank canvas
 * carries the region's pixel size and takes the fit classes, so it sizes exactly like an `<img>`
 * of the cropped page would (1:1 included); the real image sits inside, scaled and offset so only
 * the region shows. A canvas rather than a sized image: it has its size the moment it mounts, so a
 * page turn never flashes an empty box, and with no context drawn it holds no pixel buffer.
 * An enhanced page takes this path even when it is whole, and draws the engine's output over the frame.
 */
function RegionPage({
  src,
  url,
  alt,
  className,
  style,
  tone,
  fit,
  image,
  region,
  rotate,
  enhance,
  page,
  server,
  standby,
  reveal,
}: {
  src: string
  url: string
  alt: string
  className: string
  style: React.CSSProperties | undefined
  tone: string | undefined
  fit: ReaderFit
  image: HTMLImageElement
  region: Region
  rotate: 0 | 90 | -90
  enhance: PageEnhance | null
  page: number
  server: ServerEnhance | null
  standby: boolean
  reveal: boolean
}) {
  const [box, setBox] = useState<HTMLDivElement | null>(null)
  const [covered, setCovered] = useState(false)
  const width = Math.max(1, Math.round(image.naturalWidth * region.w))
  const height = Math.max(1, Math.round(image.naturalHeight * region.h))
  const turned = rotate !== 0
  const frame: React.CSSProperties = turned
    ? {
        left: '50%',
        top: '50%',
        width: `${(100 * width) / height}%`,
        height: `${(100 * height) / width}%`,
        transform: `translate(-50%, -50%) rotate(${rotate}deg)`,
      }
    : { inset: 0 }
  const ratio = turned ? height / width : width / height
  return (
    <div
      ref={setBox}
      className="reader-region"
      data-fit={fit}
      data-reveal={reveal || undefined}
      style={{ ...(standby ? STANDBY : undefined), '--reader-page-ratio': ratio } as React.CSSProperties}
    >
      <canvas
        className={className}
        width={turned ? height : width}
        height={turned ? width : height}
        style={style}
        aria-hidden
      />
      <div className="reader-region-frame" style={frame}>
        <img
          src={url}
          alt={alt}
          className="reader-region-image"
          data-no-cover-fallback
          style={{
            left: `${(-region.x / region.w) * 100}%`,
            top: `${(-region.y / region.h) * 100}%`,
            width: `${100 / region.w}%`,
            height: `${100 / region.h}%`,
            filter: tone,
            visibility: enhance && covered ? 'hidden' : undefined,
          }}
          decoding="sync"
          draggable={false}
        />
        {enhance && (
          <EnhancedPage
            image={image}
            src={src}
            region={region}
            rotate={rotate}
            alt={alt}
            tone={tone}
            enhance={enhance}
            page={page}
            server={server}
            priority={0}
            box={box}
            standby={standby}
            onShowing={setCovered}
          />
        )}
      </div>
    </div>
  )
}

/**
 * One page with its own loading and failure state: the page's outline while it loads, and a retry
 * where a failed one would otherwise show the browser's broken-image icon. The image stays mounted
 * (hidden until it is ready) so a retry just re-requests it with a cache-busting suffix.
 * In standby the page loads and decodes out of sight, and `onReady` says when it can be swapped in
 * without a blank frame. It is the same element afterwards, so nothing reloads at the swap.
 */
function PagedPage({
  src,
  alt,
  className,
  style,
  tone,
  fit,
  shaping,
  enhance,
  page,
  server,
  onLoaded,
  standby,
  onReady,
  revealOnReady,
  covered,
  size,
}: {
  src: string
  alt: string
  className: string
  style: React.CSSProperties | undefined
  tone: string | undefined
  fit: ReaderFit
  shaping: PageShaping
  enhance: PageEnhance | null
  page: number
  server: ServerEnhance | null
  onLoaded: (image: HTMLImageElement) => void
  standby: boolean
  onReady: (src: string) => void
  revealOnReady: boolean
  /** The last chapter's page is still over this one, which then swaps in whole like any page turn. */
  covered: boolean
  /** The page's [width, height] from the manifest, which the loading outline takes. */
  size: readonly [number, number] | null
}) {
  const [state, setState] = useState<PageState>('loading')
  const [attempt, setAttempt] = useState(0)
  const [image, setImage] = useState<HTMLImageElement | null>(null)
  // Remember if this page ever showed a loading skeleton (or opened the chapter), so it cross-fades
  // in cleanly rather than hard-popping, while preloaded standby turns stay instantaneous.
  const [shouldReveal, setShouldReveal] = useState(() => revealOnReady && !covered)
  // Chosen once: switching a mounted image to the held copy later would load it a second time.
  const [held] = useState(() => heldPageUrl(src))
  const url = attempt === 0 ? (held ?? src) : `${src}${src.includes('?') ? '&' : '?'}retry=${attempt}`

  const loaded = useRef(onLoaded)
  loaded.current = onLoaded
  const reportReady = useRef(onReady)
  reportReady.current = onReady
  const markReady = useCallback(
    (element: HTMLImageElement) => {
      setState('ready')
      setImage(element)
      loaded.current(element)
      void element
        .decode()
        .catch(() => {})
        .then(() => reportReady.current(src))
    },
    [src],
  )
  // A page already in the browser cache is complete before React attaches its load listener.
  const setRef = useCallback(
    (element: HTMLImageElement | null) => {
      if (element?.complete && element.naturalWidth > 0) markReady(element)
    },
    [markReady],
  )

  const loading = state === 'loading' && !standby
  // Wait one frame before showing or lingering the skeleton so a cached image resolved in `setRef`
  // during commit never flashes or lingers a placeholder.
  const [skeletonArmed, setSkeletonArmed] = useState(false)
  const coveredRef = useRef(covered)
  coveredRef.current = covered
  useEffect(() => {
    if (!loading) {
      setSkeletonArmed(false)
      return
    }
    const frame = requestAnimationFrame(() => {
      setSkeletonArmed(true)
      if (!coveredRef.current) setShouldReveal(true)
    })
    return () => cancelAnimationFrame(frame)
  }, [loading])
  const showSkeleton = loading && skeletonArmed
  // A wide page split or turned is shown in another shape than its own, so its outline stays typical.
  const outline = size && !(size[0] > size[1] && (shaping.part !== 'whole' || shaping.rotate !== 0)) ? size : null

  const ready = state === 'ready' && image !== null
  const natural = ready ? { width: image.naturalWidth, height: image.naturalHeight } : null
  const wide = natural !== null && natural.width > natural.height
  const crop = useMemo(() => (ready && shaping.crop ? cropRegion(image) : null), [ready, image, shaping.crop])
  const region = partOf(crop, wide ? shaping.part : 'whole')
  const rotate = wide ? shaping.rotate : 0
  const shaped = natural !== null && (enhance !== null || rotate !== 0 || !isFull(region))

  const visible = state === 'ready' && !shaped
  const reveal = !standby && shouldReveal && state === 'ready'
  return (
    <>
      {showSkeleton && !standby && (
        <div
          className="reader-page-skeleton"
          data-sized={outline ? true : undefined}
          style={outline ? ({ '--reader-page-ratio': outline[0] / outline[1] } as React.CSSProperties) : undefined}
          aria-hidden
        />
      )}
      {state === 'failed' && !standby && (
        <Stack align="center" gap="xs" onClick={(event) => event.stopPropagation()}>
          <Text c="var(--ink-3)" size="sm">
            <Trans>This page failed to load.</Trans>
          </Text>
          <Button
            variant="light"
            size="xs"
            onClick={() => {
              setState('loading')
              setImage(null)
              setAttempt((n) => n + 1)
            }}
          >
            <Trans>Try again</Trans>
          </Button>
        </Stack>
      )}
      <img
        ref={setRef}
        src={url}
        data-no-cover-fallback
        data-reveal={reveal || undefined}
        alt={alt}
        className={className}
        style={
          {
            ...style,
            filter: tone,
            '--reader-page-ratio': natural ? natural.width / natural.height : undefined,
            ...(!visible ? { display: 'none' } : standby ? STANDBY : undefined),
          } as React.CSSProperties
        }
        decoding="sync"
        draggable={false}
        onLoad={(event) => markReady(event.currentTarget)}
        onError={() => {
          setState('failed')
          reportReady.current(src)
        }}
      />
      {shaped && image && (
        <RegionPage
          src={src}
          url={url}
          alt={alt}
          className={className}
          style={style}
          tone={tone}
          fit={fit}
          image={image}
          region={region}
          rotate={rotate}
          enhance={enhance}
          page={page}
          server={server}
          standby={standby}
          reveal={reveal}
        />
      )}
    </>
  )
}

/**
 * One spread at a time: a single page, or two side by side in double mode.
 * Page turns are instant because neighbours are already preloaded.
 */
export default function PagedView({
  urls,
  spread,
  fit,
  direction,
  zoom,
  zoomFocus,
  zoomAnimate,
  scale,
  tone,
  label,
  onMeasure,
  cropBorders = false,
  splitWide = 'off',
  half = 0,
  enhance = 'off',
  enhanceMethod = 'a4k-m',
  enhanceFallback = 'a4k-m',
  server = null,
  preload,
  onStretched,
  sizes = null,
  covered = false,
  onDrawn,
}: {
  urls: string[]
  spread: Spread
  fit: ReaderFit
  direction: ReaderDirection
  zoom: number
  /** Client point a double tap zoomed on; consumed by the next zoom change. */
  zoomFocus?: MutableRefObject<{ x: number; y: number } | null>
  /** True when the next zoom change came from a discrete control (double-tap, button, key) rather than pinch. */
  zoomAnimate?: MutableRefObject<boolean>
  /** Percent scale on top of the '1:1' fit; ignored for the other fits. */
  scale: number
  /** CSS filter for the page images (dim and colour), from `toneFilter`. */
  tone?: string
  label: string
  onMeasure: (index: number, image: HTMLImageElement) => void
  cropBorders?: boolean
  /** What a wide page does when it is shown alone; the parent passes 'off' outside single-page mode. */
  splitWide?: ReaderSplitWide
  /** Which half of a split wide page is up, in reading order. */
  half?: 0 | 1
  enhance?: ReaderEnhance
  enhanceMethod?: EnhanceMethod
  /** What a server method shows until its page is ready there. */
  enhanceFallback?: EnhanceFallback
  /** Set while a server method is in use and the server tier can serve it. */
  server?: ServerEnhance | null
  /** The reader's preload window: the spread on screen and the pages after it, in reading order. */
  preload?: number[]
  /** The pages `auto` enhances: shown at 1.2x their size or more (measured on screen or matched to a measured size), or soft. */
  onStretched?: StretchedReport
  /** Each page's [width, height] from the manifest, null where unknown; absent on an older manifest. */
  sizes?: readonly (readonly [number, number] | null)[] | null
  /** The last chapter's page is held over this view until `onDrawn`. */
  covered?: boolean
  /** Runs before the first frame that can show the spread whole, or its failure. */
  onDrawn?: () => void
}) {
  const { t } = useLingui()
  const root = useRef<HTMLDivElement>(null)

  // A turn keeps the current spread on screen until every page of the next one has loaded and
  // decoded, then swaps them in one frame. Mounting the next page straight away showed a blank
  // frame first even when it was preloaded (WebKit fires load late and decodes at draw time).
  const target = { urls, spread, key: spread.join(','), half }
  const [shown, setShown] = useState(target)
  const [readySrcs, setReadySrcs] = useState<ReadonlySet<string>>(() => new Set())
  const incoming = spread.map((page) => urls[page]).filter(Boolean)
  // A new chapter has nothing of its own to hold, and a new half is the same image.
  const holding = shown.urls === urls && shown.key !== target.key
  const current = shown.urls === urls && shown.key === target.key && shown.half === half
  const [expired, setExpired] = useState<string | null>(null)
  if (!current && (!holding || expired === target.key || incoming.every((src) => readySrcs.has(src)))) {
    setShown(target)
    setReadySrcs((ready) => new Set(incoming.filter((src) => ready.has(src))))
    setExpired(null)
  }
  useEffect(() => {
    if (!holding) return
    const timer = window.setTimeout(() => setExpired(target.key), HOLD_MS)
    return () => window.clearTimeout(timer)
  }, [holding, target.key])
  const onReady = useCallback(
    (src: string) => setReadySrcs((ready) => (ready.has(src) ? ready : new Set(ready).add(src))),
    [],
  )

  const drawn = current && incoming.length > 0 && incoming.every((src) => readySrcs.has(src))
  useLayoutEffect(() => {
    if (drawn) onDrawn?.()
  }, [drawn, onDrawn])

  // The scroller outlives the page, so a page read to its bottom would otherwise hand the next one
  // the same offset. A page wider than the viewport (zoomed, or 1:1) starts at the edge reading
  // begins from: the right in right-to-left. Its width is not known until the image has loaded, so
  // the right edge is held until the reader touches the scroller or the zoom changes.
  const rtl = direction === 'rtl'
  // The half read first is the right one in right-to-left. A quarter turn puts it at the top:
  // anticlockwise lifts the right edge, clockwise the left.
  const shapingFor = (pages: Spread, pageHalf: 0 | 1): PageShaping => {
    const single = pages.length === 1
    return !cropBorders && (!single || splitWide === 'off')
      ? PLAIN
      : {
          crop: cropBorders,
          part: single && splitWide === 'split' ? ((pageHalf === 0) === rtl ? 'right' : 'left') : 'whole',
          rotate: single && splitWide === 'rotate' ? (rtl ? -90 : 90) : 0,
        }
  }
  const shaping = shapingFor(spread, half)
  // In right-to-left reading the lower page number belongs on the right.
  const inReadingOrder = (pages: Spread) => (rtl ? [...pages].reverse() : pages)
  const enhanceOn = enhance !== 'off'
  const preset = presetFor(enhanceMethod, enhanceFallback)
  const engineState = useEnhanceEngine(enhanceOn && preset !== null)
  const engine = engineState.status === 'ready' ? engineState.engine : null
  useCompareKey(enhanceOn)
  // Bumped when a page on screen reports the size it is shown at, which is what the pages ahead are
  // enhanced at.
  const [sized, setSized] = useState(0)
  const stretchedRef = useRef(onStretched)
  stretchedRef.current = onStretched
  const [scope] = useState(
    () =>
      new EnhanceScope(
        () => setSized((n) => n + 1),
        (wanted, plain) => stretchedRef.current?.(wanted, plain),
      ),
  )
  useEffect(() => {
    scope.attach(engine)
    return () => scope.release()
  }, [scope, engine, urls])
  useEffect(() => () => scope.forgetPages(), [scope, urls])
  const layout = `${fit}|${zoom}|${scale}`
  const serverOn = server !== null
  const pageEnhance = useMemo<PageEnhance | null>(
    () =>
      (engine || serverOn) && enhance !== 'off'
        ? { mode: enhance, preset, engine, scope, layout }
        : null,
    [engine, serverOn, enhance, preset, scope, layout],
  )

  // Pages that leave the window around the spread are evicted from the engine's cache. The two
  // before it stay, so turning back is instant.
  const lead = Math.min(...spread)
  useEffect(() => {
    const keep = new Set<string>()
    for (const page of [...spread, ...(preload ?? []), lead - 1, lead - 2]) {
      if (urls[page]) keep.add(urls[page])
    }
    scope.retain(keep)
  }, [scope, urls, spread, preload, lead])

  // The pages ahead are enhanced at the size a page of the same pixel size is shown at now, so a
  // turn finds them in the cache. Pages of another size wait until they are on screen.
  const { crop: shapeCrop, part: shapePart, rotate: shapeRotate } = shaping
  // Read when a page ahead is decoded, so a state change does not restart the preload.
  const serverRef = useRef(server)
  serverRef.current = server
  useEffect(() => {
    if (!pageEnhance || !preload?.length) return
    const { engine: live, scope: owner, preset, mode } = pageEnhance
    const controller = new AbortController()
    const { signal } = controller
    const shown = new Set(spread)
    const images: HTMLImageElement[] = []
    preload
      .filter((page) => !shown.has(page))
      .forEach((page, order) => {
        const src = urls[page]
        if (!src) return
        const image = new Image()
        images.push(image)
        void holdPage(src)
          .then((held) => {
            if (signal.aborted) return
            image.src = held ?? src
            return image.decode()
          })
          .then(async () => {
            if (signal.aborted || !image.complete) return
            if (image.naturalWidth > image.naturalHeight && (shapePart !== 'whole' || shapeRotate !== 0)) return
            const region = (shapeCrop ? cropRegion(image) : null) ?? FULL_REGION
            const target = owner.sizeFor(image.naturalWidth * region.w, image.naturalHeight * region.h)
            if (!target) return
            const size = EnhanceScope.sizeKey(image)
            const own =
              target.stretched ||
              (mode === 'auto' &&
                isSoftPage(image, src, shownScale(target, image.naturalWidth * region.w, image.naturalHeight * region.h)))
            owner.notePage(page, own, target.stretched, size)
            const wanted = own || owner.sizeStretched(size)
            if (!live || !preset || !wanted || serverRef.current?.states.get(page) === 'ready') return
            const key = enhanceKey(src, region)
            if (live.peek(key, preset, target.width, target.height)) return
            owner.note(src, key)
            const bitmap = await regionBitmap(image, region)
            if (signal.aborted) return bitmap.close()
            await live.enhance(bitmap, {
              preset,
              targetWidth: target.width,
              targetHeight: target.height,
              key,
              priority: order + 1,
              signal,
            })
          })
          .catch(() => {})
      })
    return () => {
      controller.abort()
      for (const image of images) image.src = ''
    }
  }, [pageEnhance, preload, spread, urls, shapeCrop, shapePart, shapeRotate, sized])

  const ahead = useMemo(() => (preload ?? []).filter((page) => !spread.includes(page)), [preload, spread])
  useWarmServerPages(pageEnhance ? server : null, ahead)

  const rtlRef = useRef(rtl)
  rtlRef.current = rtl
  const pinRight = useRef(false)
  const toStart = useCallback(() => {
    const scroller = root.current?.parentElement
    if (scroller) scroller.scrollLeft = rtlRef.current ? scroller.scrollWidth : 0
  }, [])
  const leadSrc = shown.urls[shown.spread[0]]
  const [revealedUrls, setRevealedUrls] = useState<string[] | null>(null)
  const initialReveal = revealedUrls !== shown.urls
  useEffect(() => {
    setRevealedUrls(shown.urls)
  }, [shown.urls])

  useLayoutEffect(() => {
    const content = root.current
    const scroller = content?.parentElement
    if (scroller) scroller.scrollTop = 0
    pinRight.current = rtlRef.current
    toStart()
    // If this page swap came from a horizontal swipe commit, glide the incoming page in cleanly.
    const rawDir = scroller?.dataset.swipeDir
    if (scroller && content && rawDir) {
      delete scroller.dataset.swipeDir
      for (const anim of content.getAnimations?.() ?? []) anim.cancel()
      content.style.translate = ''
      content.style.opacity = ''
      const dir = Number(rawDir)
      if (!reduceMotion() && dir && typeof content.animate === 'function') {
        const anim = content.animate(
          [
            { translate: `${-dir * 36}px 0`, opacity: 0.78 },
            { translate: '0px 0', opacity: 1 },
          ],
          { duration: pacedMs(DUR.medium), easing: EASE_CSS },
        )
        const done = () => {
          delete scroller.dataset.swiping
        }
        anim.addEventListener('finish', done, { once: true })
        anim.addEventListener('cancel', done, { once: true })
      } else {
        delete scroller.dataset.swiping
      }
    }
  }, [leadSrc, shown.key, shown.half, toStart])

  useEffect(() => {
    const scroller = root.current?.parentElement
    const content = root.current
    if (!scroller || !content) return
    const release = () => {
      pinRight.current = false
    }
    const observer = new ResizeObserver(() => {
      if (pinRight.current) toStart()
    })
    observer.observe(content)
    const events = ['wheel', 'touchstart', 'pointerdown']
    for (const name of events) scroller.addEventListener(name, release, { passive: true })
    return () => {
      observer.disconnect()
      for (const name of events) scroller.removeEventListener(name, release)
    }
  }, [toStart])

  // Scrolling can only reach the right and bottom of a transformed box, so the zoom grows from the
  // top-left corner and the scroll position is moved to keep the viewport centre where it was.
  const lastZoom = useRef(zoom)
  const zoomAnim = useRef<Animation | null>(null)
  useLayoutEffect(() => {
    const content = root.current
    const scroller = content?.parentElement
    const previous = lastZoom.current
    lastZoom.current = zoom
    const shouldAnimate = zoomAnimate?.current ?? false
    if (zoomAnimate) zoomAnimate.current = false
    if (!scroller || !content || previous === zoom) return
    pinRight.current = false
    if (zoomAnim.current) {
      zoomAnim.current.cancel()
      zoomAnim.current = null
    }
    const prevLeft = scroller.scrollLeft
    const prevTop = scroller.scrollTop
    const focus = zoomFocus?.current ?? null
    if (zoomFocus) zoomFocus.current = null
    const ratio = zoom / previous
    if (focus) {
      const box = scroller.getBoundingClientRect()
      const x = focus.x - box.left
      const y = focus.y - box.top
      scroller.scrollLeft = (prevLeft + x) * ratio - x
      scroller.scrollTop = (prevTop + y) * ratio - y
    } else {
      const centre = scroller.clientWidth / 2
      scroller.scrollLeft = (prevLeft + centre) * ratio - centre
    }
    // FLIP animate discrete zoom changes without mutating style.transform or clamping target scroll.
    if (shouldAnimate && !reduceMotion() && typeof content.animate === 'function') {
      const dx = scroller.scrollLeft - prevLeft
      const dy = scroller.scrollTop - prevTop
      const anim = content.animate(
        [
          { transform: `translate(${dx}px, ${dy}px) scale(${previous})` },
          { transform: `translate(0px, 0px) scale(${zoom})` },
        ],
        { duration: pacedMs(DUR.medium), easing: EASE_CSS },
      )
      zoomAnim.current = anim
      const clear = () => {
        if (zoomAnim.current === anim) zoomAnim.current = null
      }
      anim.addEventListener('finish', clear, { once: true })
      anim.addEventListener('cancel', clear, { once: true })
    }
  }, [zoom, zoomFocus, zoomAnimate])

  return (
    <div
      ref={root}
      className="reader-paged"
      data-double={shown.spread.length > 1}
      style={zoom === 1 ? undefined : { transform: `scale(${zoom})`, transformOrigin: 'left top' }}
    >
      {[...inReadingOrder(shown.spread), ...(holding ? inReadingOrder(spread) : [])].map((page, index) => {
        const standby = index >= shown.spread.length
        const src = urls[page]
        if (!src || (standby && shown.spread.some((other) => urls[other] === src))) return null
        const pageNumber = page + 1
        return (
          <PagedPage
            key={src}
            src={src}
            alt={t`${label} - page ${pageNumber}`}
            className={`reader-page ${FIT_CLASS[fit]}`}
            style={fit === 'original' && scale !== 100 ? { zoom: scale / 100 } : undefined}
            tone={tone}
            fit={fit}
            shaping={standby ? shaping : shapingFor(shown.spread, shown.half)}
            enhance={pageEnhance}
            page={page}
            server={server}
            onLoaded={(image) => onMeasure(page, image)}
            standby={standby}
            onReady={onReady}
            revealOnReady={!standby && initialReveal}
            covered={covered}
            size={sizes?.[page] ?? null}
          />
        )
      })}
    </div>
  )
}
