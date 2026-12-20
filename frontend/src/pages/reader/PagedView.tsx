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
import { EnhanceScope, enhanceKey, regionBitmap, shownScale, type PageEnhance, type StretchedReport } from './enhanceRuntime'
import { pageImageUrl, useViewEnhance } from './viewShared'
import { useWarmServerPages, type ServerEnhance } from './useServerEnhance'
import type { EnhanceFallback, EnhanceMethod, ReaderDirection, ReaderEnhance, ReaderFit, ReaderSplitWide } from './prefs'
import type { Spread } from './useSpreads'

const FIT_CLASS: Record<ReaderFit, string> = { width: 'reader-fit-width', height: 'reader-fit-height', screen: 'reader-fit-screen', original: 'reader-fit-original' }
type PageState = 'loading' | 'ready' | 'failed'
export interface PageShaping { crop: boolean; part: PagePart; rotate: 0 | 90 | -90 }
const PLAIN: PageShaping = { crop: false, part: 'whole', rotate: 0 }
const STANDBY: React.CSSProperties = { position: 'fixed', inset: 0, visibility: 'hidden', pointerEvents: 'none' }
const HOLD_MS = 500

function RegionPage({ src, url, alt, className, style, tone, fit, image, region, rotate, enhance, page, server, standby, reveal }:  {
  src: string; url: string; alt: string; className: string; style: React.CSSProperties | undefined; tone: string | undefined;
  fit: ReaderFit; image: HTMLImageElement; region: Region; rotate: 0 | 90 | -90; enhance: PageEnhance | null; page: number;
  server: ServerEnhance | null; standby: boolean; reveal: boolean;
}) {
  const [box, setBox] = useState<HTMLDivElement | null>(null)
  const [covered, setCovered] = useState(false)
  const width = Math.max(1, Math.round(image.naturalWidth * region.w))
  const height = Math.max(1, Math.round(image.naturalHeight * region.h))
  const turned = rotate !== 0
  const frame: React.CSSProperties = turned
    ? { left: '50%', top: '50%', width: `${(100 * width) / height}%`, height: `${(100 * height) / width}%`, transform: `translate(-50%, -50%) rotate(${rotate}deg)` }
    : { inset: 0 }
  const ratio = turned ? height / width : width / height
  return (
    <div
      ref={setBox} className="reader-region" data-fit={fit} data-reveal={reveal || undefined}
      style={{ ...(standby ? STANDBY : undefined), '--reader-page-ratio': ratio } as React.CSSProperties}
    >
      <canvas className={className} width={turned ? height : width} height={turned ? width : height} style={style} aria-hidden />
      <div className="reader-region-frame" style={frame}>
        <img
          src={url} alt={alt} className="reader-region-image" data-no-cover-fallback
          style={{
            left: `${(-region.x / region.w) * 100}%`, top: `${(-region.y / region.h) * 100}%`, width: `${100 / region.w}%`,
            height: `${100 / region.h}%`, filter: tone, visibility: enhance && covered ? 'hidden' : undefined,
          }}
          decoding="sync" draggable={false}
        />
        {enhance && (
          <EnhancedPage
            image={image} src={src} region={region} rotate={rotate} alt={alt} tone={tone} enhance={enhance} page={page} server={server}
            priority={0} box={box} standby={standby} onShowing={setCovered}
          />
        )}
      </div>
    </div>
  )
}

function PagedPage({ src, alt, className, style, tone, fit, shaping, enhance, page, server, onLoaded, standby, onReady, revealOnReady, size }:   {
  src: string; alt: string; className: string; style: React.CSSProperties | undefined; tone: string | undefined; fit: ReaderFit;
  shaping: PageShaping; enhance: PageEnhance | null; page: number; server: ServerEnhance | null; onLoaded: (image: HTMLImageElement) => void;
  standby: boolean; onReady: (src: string) => void; revealOnReady: boolean; size: readonly [number, number] | null;
}) {
  const [state, setState] = useState<PageState>('loading')
  const [attempt, setAttempt] = useState(0)
  const [image, setImage] = useState<HTMLImageElement | null>(null)
  const [shouldReveal, setShouldReveal] = useState(() => revealOnReady)
  const [held] = useState(() => heldPageUrl(src))
  const url = pageImageUrl(src, held, attempt)
  const loaded = useRef(onLoaded)
  loaded.current = onLoaded
  const reportReady = useRef(onReady)
  reportReady.current = onReady
  const markReady = useCallback(
    (element: HTMLImageElement) => { setState('ready'); setImage(element); loaded.current(element); void element .decode() .catch(() => {}) .then(() => reportReady.current(src)) },
    [src],
  )
  const setRef = useCallback((element: HTMLImageElement | null) => { if (element?.complete && element.naturalWidth > 0) markReady(element) }, [markReady])
  const loading = state === 'loading' && !standby
  const [skeletonArmed, setSkeletonArmed] = useState(false)
  useEffect(() => {
    if (!loading) { setSkeletonArmed(false); return }
    const frame = requestAnimationFrame(() => { setSkeletonArmed(true); setShouldReveal(true) })
    return () => cancelAnimationFrame(frame)
  }, [loading])
  const showSkeleton = loading && skeletonArmed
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
          className="reader-page-skeleton" data-sized={outline ? true : undefined}
          style={outline ? ({ '--reader-page-ratio': outline[0] / outline[1] } as React.CSSProperties) : undefined} aria-hidden
        />
      )}
      {state === 'failed' && !standby && (
        <Stack align="center" gap="xs" onClick={(event) => event.stopPropagation()}>
          <Text c="var(--ink-3)" size="sm"><Trans>This page failed to load.</Trans></Text>
          <Button variant="light" size="xs" onClick={() => { setState('loading'); setImage(null); setAttempt((n) => n + 1) }}>
            <Trans>Try again</Trans>
          </Button>
        </Stack>
      )}
      <img
        ref={setRef} src={url} data-no-cover-fallback data-reveal={reveal || undefined} alt={alt} className={className}
        style={
          { ...style, filter: tone, '--reader-page-ratio': natural ? natural.width / natural.height : undefined, ...(!visible ? { display: 'none' } : standby ? STANDBY : undefined) } as React.CSSProperties
        }
        decoding="sync" draggable={false} onLoad={(event) => markReady(event.currentTarget)} onError={() => { setState('failed'); reportReady.current(src) }}
      />
      {shaped && image && (
        <RegionPage
          src={src} url={url} alt={alt} className={className} style={style} tone={tone} fit={fit} image={image} region={region}
          rotate={rotate} enhance={enhance} page={page} server={server} standby={standby} reveal={reveal}
        />
      )}
    </>
  )
}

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
}:  {
  urls: string[]; spread: Spread; fit: ReaderFit; direction: ReaderDirection; zoom: number;
  zoomFocus?: MutableRefObject<{ x: number; y: number } | null>; zoomAnimate?: MutableRefObject<boolean>; scale: number; tone?: string;
  label: string; onMeasure: (index: number, image: HTMLImageElement) => void; cropBorders?: boolean; splitWide?: ReaderSplitWide;
  half?: 0 | 1; enhance?: ReaderEnhance; enhanceMethod?: EnhanceMethod; enhanceFallback?: EnhanceFallback; server?: ServerEnhance | null;
  preload?: number[]; onStretched?: StretchedReport; sizes?: readonly (readonly [number, number] | null)[] | null;
}) {
  const { t } = useLingui()
  const root = useRef<HTMLDivElement>(null)
  const target = { urls, spread, key: spread.join(','), half }
  const [shown, setShown] = useState(target)
  const [readySrcs, setReadySrcs] = useState<ReadonlySet<string>>(() => new Set())
  const incoming = spread.map((page) => urls[page]).filter(Boolean)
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
  const onReady = useCallback((src: string) => setReadySrcs((ready) => (ready.has(src) ? ready : new Set(ready).add(src))), [])
  const rtl = direction === 'rtl'
  const shapingFor = (pages: Spread, pageHalf: 0 | 1): PageShaping => {
    const single = pages.length === 1
    return !cropBorders && (!single || splitWide === 'off')
      ? PLAIN
      : {
        crop: cropBorders, part: single && splitWide === 'split' ? ((pageHalf === 0) === rtl ? 'right' : 'left') : 'whole',
        rotate: single && splitWide === 'rotate' ? (rtl ? -90 : 90) : 0,
      }
  }
  const shaping = shapingFor(spread, half)
  const inReadingOrder = (pages: Spread) => (rtl ? [...pages].reverse() : pages)
  const [sized, setSized] = useState(0)
  const layout = `${fit}|${zoom}|${scale}`
  const { scope, pageEnhance } = useViewEnhance(enhance, enhanceMethod, enhanceFallback, server, urls, layout, onStretched, () => setSized((n) => n + 1))
  const lead = Math.min(...spread)
  useEffect(() => {
    const keep = new Set<string>()
    for (const page of [...spread, ...(preload ?? []), lead - 1, lead - 2]) { if (urls[page]) keep.add(urls[page]) }
    scope.retain(keep)
  }, [scope, urls, spread, preload, lead])
  const { crop: shapeCrop, part: shapePart, rotate: shapeRotate } = shaping
  const serverRef = useRef(server)
  serverRef.current = server
  useEffect(() => {
    if (!pageEnhance || !preload?.length) return
    const { engine: live, scope: owner, preset, mode } = pageEnhance
    const controller = new AbortController()
    const { signal } = controller
    const shown = new Set(spread)
    const images: HTMLImageElement[] = []
    preload .filter((page) => !shown.has(page))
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
            const own = target.stretched || (mode === 'auto' && isSoftPage(image, src, shownScale(target, image.naturalWidth * region.w, image.naturalHeight * region.h)))
            owner.notePage(page, own, target.stretched, size)
            const wanted = own || owner.sizeStretched(size)
            if (!live || !preset || !wanted || serverRef.current?.states.get(page) === 'ready') return
            const key = enhanceKey(src, region)
            if (live.peek(key, preset, target.width, target.height)) return
            owner.note(src, key)
            const bitmap = await regionBitmap(image, region)
            if (signal.aborted) return bitmap.close()
            await live.enhance(bitmap, { preset, targetWidth: target.width, targetHeight: target.height, key, priority: order + 1, signal })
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
  useEffect(() => { setRevealedUrls(shown.urls) }, [shown.urls])
  useLayoutEffect(() => {
    const content = root.current
    const scroller = content?.parentElement
    if (scroller) scroller.scrollTop = 0
    pinRight.current = rtlRef.current
    toStart()
    const rawDir = scroller?.dataset.swipeDir
    if (scroller && content && rawDir) {
      delete scroller.dataset.swipeDir
      for (const anim of content.getAnimations?.() ?? []) anim.cancel()
      content.style.translate = ''
      content.style.opacity = ''
      const dir = Number(rawDir)
      if (!reduceMotion() && dir && typeof content.animate === 'function') {
        const anim = content.animate([{ translate: `${-dir * 36}px 0`, opacity: 0.78 }, { translate: '0px 0', opacity: 1 }], { duration: pacedMs(DUR.medium), easing: EASE_CSS })
        const done = () => { delete scroller.dataset.swiping }
        anim.addEventListener('finish', done, { once: true })
        anim.addEventListener('cancel', done, { once: true })
      } else { delete scroller.dataset.swiping }
    }
  }, [leadSrc, shown.key, shown.half, toStart])
  useEffect(() => {
    const scroller = root.current?.parentElement
    const content = root.current
    if (!scroller || !content) return
    const release = () => { pinRight.current = false }
    const observer = new ResizeObserver(() => { if (pinRight.current) toStart() })
    observer.observe(content)
    const events = ['wheel', 'touchstart', 'pointerdown']
    for (const name of events) scroller.addEventListener(name, release, { passive: true })
    return () => {
      observer.disconnect()
      for (const name of events) scroller.removeEventListener(name, release)
    }
  }, [toStart])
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
    if (zoomAnim.current) { zoomAnim.current.cancel(); zoomAnim.current = null }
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
    } else { const centre = scroller.clientWidth / 2; scroller.scrollLeft = (prevLeft + centre) * ratio - centre }
    if (shouldAnimate && !reduceMotion() && typeof content.animate === 'function') {
      const dx = scroller.scrollLeft - prevLeft
      const dy = scroller.scrollTop - prevTop
      const anim = content.animate(
        [{ transform: `translate(${dx}px, ${dy}px) scale(${previous})` }, { transform: `translate(0px, 0px) scale(${zoom})` }],
        { duration: pacedMs(DUR.medium), easing: EASE_CSS },
      )
      zoomAnim.current = anim
      const clear = () => { if (zoomAnim.current === anim) zoomAnim.current = null }
      anim.addEventListener('finish', clear, { once: true })
      anim.addEventListener('cancel', clear, { once: true })
    }
  }, [zoom, zoomFocus, zoomAnimate])
  return (
    <div ref={root} className="reader-paged" data-double={shown.spread.length > 1} style={zoom === 1 ? undefined : { transform: `scale(${zoom})`, transformOrigin: 'left top' }}>
      {[...inReadingOrder(shown.spread), ...(holding ? inReadingOrder(spread) : [])].map((page, index) => {
        const standby = index >= shown.spread.length
        const src = urls[page]
        if (!src || (standby && shown.spread.some((other) => urls[other] === src))) return null
        const pageNumber = page + 1
        return (
          <PagedPage
            key={src} src={src} alt={t`${label} - page ${pageNumber}`} className={`reader-page ${FIT_CLASS[fit]}`}
            style={fit === 'original' && scale !== 100 ? { zoom: scale / 100 } : undefined} tone={tone} fit={fit} shaping={standby ? shaping : shapingFor(shown.spread, shown.half)}
            enhance={pageEnhance} page={page} server={server} onLoaded={(image) => onMeasure(page, image)} standby={standby} onReady={onReady}
            revealOnReady={!standby && initialReveal} size={sizes?.[page] ?? null}
          />
        )
      })}
    </div>
  )
}
