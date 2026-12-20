import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { trackedFetch } from '../../api/client'
import { serverEnhancedUrl, serverEnhancedUrlNow } from '../../api/reader'
import { useReduceMotion } from '../../lib/a11yPrefs'
import { isSoftPage, knownSoft } from '../../lib/enhance/softness'
import { useCompareHeld } from './compareHold'
import {
  EnhanceScope, enhanceKey, isEnhanceError, markEnhanceBroken, measureTarget, regionBitmap, shownScale, type EnhanceTarget,
  type PageEnhance,
} from './enhanceRuntime'
import type { Region } from './pageShape'
import type { ServerEnhance } from './useServerEnhance'

const SETTLE_MS = 300
const FADE_MAX_MS = 400
const PLAIN_MS = 250
export interface EnhancedPageProps {
  image: HTMLImageElement; src: string; region: Region; rotate: 0 | 90 | -90; alt: string; tone?: string; enhance: PageEnhance;
  page: number; server?: ServerEnhance | null; priority: number; box: HTMLElement | null; overlay?: boolean; standby?: boolean;
  onShowing: (showing: boolean) => void;
}
const sameTarget = (a: EnhanceTarget | null, b: EnhanceTarget) => a !== null && a.width === b.width && a.height === b.height && a.stretched === b.stretched

export default function EnhancedPage({ image, src, region, rotate, alt, tone, enhance, page, server = null, priority, box, overlay = false, standby = false, onShowing }: EnhancedPageProps) {
  const canvas = useRef<HTMLCanvasElement>(null)
  const held = useCompareHeld()
  const [target, setTarget] = useState<EnhanceTarget | null>(null)
  const [drawn, setDrawn] = useState<string | null>(null)
  const { mode, preset, engine, scope, layout } = enhance
  const key = enhanceKey(src, region)
  const identity = `${key}|${preset}`
  const regionId = `${region.x},${region.y},${region.w},${region.h}`
  const scale = target ? shownScale(target, image.naturalWidth * region.w, image.naturalHeight * region.h) : null
  const known = mode !== 'auto' ? false : scale === null ? undefined : knownSoft(src, scale)
  const [, setMeasured] = useState<string | null>(null)
  useEffect(() => {
    if (known !== undefined || scale === null) return
    const run = () => { isSoftPage(image, src, scale); setMeasured(`${src}@${scale}`) }
    if (!image.complete) {
      image.addEventListener('load', run, { once: true })
      image.addEventListener('error', run, { once: true })
      return () => { image.removeEventListener('load', run); image.removeEventListener('error', run) }
    }
    const timer = setTimeout(run)
    return () => clearTimeout(timer)
  }, [known, image, src, scale])
  const soft = known === true
  const measure = useRef(() => {})
  measure.current = () => {
    if (!box || standby) return
    const next = measureTarget(box, rotate, { width: image.naturalWidth, height: image.naturalHeight }, region)
    if (!next) return
    const width = image.naturalWidth * region.w
    const height = image.naturalHeight * region.h
    scope.noteSize(width, height, next)
    const softNow = mode === 'auto' ? knownSoft(src, shownScale(next, width, height)) : false
    if (next.stretched || softNow !== undefined) { scope.notePage(page, next.stretched || softNow === true, next.stretched, EnhanceScope.sizeKey(image)) }
    setTarget((previous) => (sameTarget(previous, next) ? previous : next))
  }
  useLayoutEffect(() => {
    if (!box || standby) return
    measure.current()
    let first = true
    let timer: ReturnType<typeof setTimeout> | undefined
    const observer = new ResizeObserver(() => {
      if (first) { first = false; measure.current(); return }
      clearTimeout(timer)
      timer = setTimeout(() => measure.current(), SETTLE_MS)
    })
    observer.observe(box)
    return () => { observer.disconnect(); clearTimeout(timer) }
  }, [box, rotate, regionId, image, standby])
  useEffect(() => { if (known !== undefined) measure.current() }, [known])
  const lastLayout = useRef(layout)
  useEffect(() => {
    if (lastLayout.current === layout) return
    lastLayout.current = layout
    const timer = setTimeout(() => measure.current(), SETTLE_MS)
    return () => clearTimeout(timer)
  }, [layout])
  const [serverImage, setServerImage] = useState<HTMLImageElement | null>(null)
  useEffect(() => {
    const elements = [canvas.current, serverImage].filter((element) => element !== null)
    const host = box?.closest<HTMLElement>('.reader-continuous') ?? box?.parentElement
    if (!overlay || !box || !host || elements.length === 0) return
    const place = () => {
      const at = box.getBoundingClientRect()
      for (const element of elements) {
        const parent = element.offsetParent instanceof HTMLElement ? element.offsetParent : host
        const origin = parent.getBoundingClientRect()
        const scale = parent.offsetWidth > 0 ? origin.width / parent.offsetWidth : 1
        element.style.left = `${(at.left - origin.left) / scale - parent.clientLeft}px`
        element.style.top = `${(at.top - origin.top) / scale - parent.clientTop}px`
        element.style.width = `${at.width / scale}px`
        element.style.height = `${at.height / scale}px`
      }
    }
    place()
    const observer = new ResizeObserver(place)
    observer.observe(box)
    observer.observe(host)
    return () => observer.disconnect()
  }, [overlay, box, serverImage])
  const sizeKey = EnhanceScope.sizeKey(image)
  const sizeStretched = useSyncExternalStore(scope.subscribe, () => scope.sizeStretched(sizeKey))
  const active = target !== null && (mode === 'always' || target.stretched || soft || sizeStretched)
  const serverReady = server?.states.get(page) === 'ready'
  const serverChapter = server?.chapterId
  const serverModel = server?.model
  const serverVersion = server?.pageVersion
  const serverKey = serverReady ? `${serverChapter}|${page}|${serverModel}|${serverVersion}` : null
  const urlNow = serverKey && serverChapter !== undefined && serverModel && serverVersion !== undefined ? serverEnhancedUrlNow(serverChapter, page, serverModel, serverVersion) : null
  const [resolved, setResolved] = useState<{ key: string; url: string } | null>(null)
  useEffect(() => {
    if (urlNow || !serverKey || serverChapter === undefined || !serverModel || serverVersion === undefined) return
    let live = true
    void serverEnhancedUrl(serverChapter, page, serverModel, serverVersion) .then((url) => { if (live) setResolved({ key: serverKey, url }) }) .catch(() => {})
    return () => { live = false }
  }, [urlNow, serverKey, serverChapter, page, serverModel, serverVersion])
  const serverUrl = urlNow ?? (resolved && resolved.key === serverKey ? resolved.url : null)
  const [decoded, setDecoded] = useState<string | null>(null)
  const [failed, setFailed] = useState<string | null>(null)
  const serverWanted = (active || (target !== null && serverReady)) && serverUrl !== null && failed !== serverUrl
  useEffect(() => { if (!serverReady) setFailed(null) }, [serverReady])
  const reportMissing = server?.reportMissing
  const retried = useRef<string | null>(null)
  const serverFailed = useCallback(
    (url: string | null) => {
      setFailed(url)
      if (!url || !reportMissing) return
      void trackedFetch(url, { cache: 'no-store', credentials: 'same-origin' })
        .then((response) => {
          void response.body?.cancel()
          if (response.status === 404) reportMissing(page)
          else if (response.ok && retried.current !== url) { retried.current = url; setFailed((current) => (current === url ? null : current)) }
        })
        .catch(() => {})
    },
    [reportMissing, page],
  )
  const priorityRef = useRef(priority)
  priorityRef.current = priority
  const regionRef = useRef(region)
  regionRef.current = region
  useEffect(() => {
    if (active) return
    const element = canvas.current
    if (element) { element.width = 0; element.height = 0 }
    setDrawn(null)
  }, [active])
  const serverFirst = serverReady && (serverUrl === null || failed !== serverUrl)
  useEffect(() => {
    if (!active || !target || !engine || !preset) return
    const draw = (bitmap: ImageBitmap) => {
      const element = canvas.current
      if (!element) return
      element.width = bitmap.width
      element.height = bitmap.height
      element.getContext('2d')?.drawImage(bitmap, 0, 0)
      setDrawn(identity)
    }
    scope.note(src, key)
    const hit = engine.peek(key, preset, target.width, target.height)
    if (hit) { draw(hit); return }
    if (serverFirst) return
    const controller = new AbortController()
    const { signal } = controller
    void regionBitmap(image, regionRef.current)
      .then((bitmap) => {
        if (signal.aborted) { bitmap.close(); return null }
        return engine.enhance(bitmap, { preset, targetWidth: target.width, targetHeight: target.height, key, priority: priorityRef.current, signal })
      })
      .then((result) => { if (result && !signal.aborted) draw(result) })
      .catch((error: unknown) => { if (isEnhanceError(error, 'broken') || isEnhanceError(error, 'unsupported')) markEnhanceBroken() })
    return () => controller.abort()
  }, [active, target, engine, scope, image, identity, key, preset, src, serverFirst])
  useEffect(() => { engine?.setPriority(key, priority) }, [engine, key, priority])
  useEffect(() => {
    const element = canvas.current
    return () => {
      if (!element) return
      element.width = 0
      element.height = 0
    }
  }, [])
  useEffect(() => {
    if (!serverImage) return
    return () => serverImage.removeAttribute('src')
  }, [serverImage])
  const attachServerImage = useCallback(
    (element: HTMLImageElement | null) => {
      setServerImage(element)
      if (element?.complete && element.naturalWidth > 0 && serverUrl) setDecoded(serverUrl)
    },
    [serverUrl],
  )
  const serverDecoded = serverWanted && decoded === serverUrl
  const reportServer = server?.reportShown
  useEffect(() => {
    if (!serverDecoded || !reportServer) return
    reportServer(page, true)
    return () => reportServer(page, false)
  }, [serverDecoded, reportServer, page])
  const serverShowing = serverDecoded && !held
  useEffect(() => {
    if (!serverShowing) return
    const element = canvas.current
    if (element) { element.width = 0; element.height = 0 }
    setDrawn(null)
  }, [serverShowing])
  const showing = active && drawn === identity && !held && !serverShowing
  const covering = showing || serverShowing
  const reduceMotion = useReduceMotion()
  const [inView, setInView] = useState(true)
  useEffect(() => {
    if (!overlay || !box || typeof IntersectionObserver === 'undefined') return
    const observer = new IntersectionObserver(([entry]) => setInView(entry.isIntersecting))
    observer.observe(box)
    return () => observer.disconnect()
  }, [overlay, box])
  const serverReadyNow = useRef(serverReady)
  serverReadyNow.current = serverReady
  const [plainOnScreen, setPlainOnScreen] = useState<{ serverReady: boolean } | null>(null)
  const [fading, setFading] = useState(false)
  const [wasCovering, setWasCovering] = useState(covering)
  const [wasServer, setWasServer] = useState(serverShowing)
  if (wasCovering !== covering) { setWasCovering(covering); setFading(covering && plainOnScreen !== null && !(serverShowing && plainOnScreen.serverReady) && !reduceMotion) } else if (wasServer !== serverShowing && serverShowing) { setFading(false) }
  if (wasServer !== serverShowing) setWasServer(serverShowing)
  useEffect(() => {
    if (standby || covering || held || !inView) { setPlainOnScreen(null); return }
    const timer = setTimeout(() => setPlainOnScreen({ serverReady: serverReadyNow.current }), PLAIN_MS)
    return () => clearTimeout(timer)
  }, [standby, covering, held, inView])
  useEffect(() => {
    if (!fading) return
    const timer = setTimeout(() => setFading(false), FADE_MAX_MS)
    return () => clearTimeout(timer)
  }, [fading])
  const endFade = () => setFading(false)
  const covered = covering && !fading
  const reportShowing = useRef(onShowing)
  reportShowing.current = onShowing
  useLayoutEffect(() => { reportShowing.current(covered) }, [covered])
  useEffect(() => () => reportShowing.current(false), [])
  return (
    <>
      <canvas
        ref={canvas} className={overlay ? 'reader-enhanced reader-enhanced-overlay' : 'reader-enhanced'} role="img" aria-label={alt} data-enhanced={showing}
        data-fade={(showing && fading) || undefined} onAnimationEnd={endFade} style={{ filter: tone, visibility: showing ? undefined : 'hidden' }}
      />
      {serverWanted && (
        <img
          ref={attachServerImage} src={serverUrl} alt={alt}
          className={ overlay ? 'reader-enhanced reader-enhanced-overlay reader-enhanced-server' : 'reader-region-image reader-enhanced-server' } data-enhanced={serverShowing}
          data-fade={(serverShowing && fading) || undefined} onAnimationEnd={endFade} data-no-cover-fallback decoding="sync" draggable={false}
          style={{
            ...(overlay ? undefined : { left: `${(-region.x / region.w) * 100}%`, top: `${(-region.y / region.h) * 100}%`, width: `${100 / region.w}%`, height: `${100 / region.h}%` }),
            filter: tone, visibility: serverShowing ? undefined : 'hidden',
          }}
          onLoad={(event) => { const url = serverUrl; event.currentTarget.decode().then(() => setDecoded(url), () => setFailed(url)) }} onError={() => serverFailed(serverUrl)}
        />
      )}
    </>
  )
}
