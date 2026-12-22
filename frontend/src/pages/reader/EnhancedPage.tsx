import { useCallback, useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from 'react'
import { trackedFetch } from '../../api/client'
import { serverEnhancedUrl, serverEnhancedUrlNow } from '../../api/reader'
import { useReduceMotion } from '../../lib/a11yPrefs'
import { isSoftPage, knownSoft } from '../../lib/enhance/softness'
import { useCompareHeld } from './compareHold'
import {
  EnhanceScope,
  enhanceKey,
  isEnhanceError,
  markEnhanceBroken,
  measureTarget,
  regionBitmap,
  shownScale,
  type EnhanceTarget,
  type PageEnhance,
} from './enhanceRuntime'
import type { Region } from './pageShape'
import type { ServerEnhance } from './useServerEnhance'

const SETTLE_MS = 300
/** Ends a fade whose animation never reports its end, as in a hidden tab. Longer than `--dur-medium`. */
const FADE_MAX_MS = 400
/**
 * How long a page shows plain before an upscale arriving on it counts as landing. An upscale that
 * was ready and only had to load or draw after a turn (preload off, a jump past the preload
 * window, a cached result) gets there sooner and swaps in at once.
 */
const PLAIN_MS = 250

export interface EnhancedPageProps {
  /** The decoded original page. It is the engine's source and stays mounted for crop and compare. */
  image: HTMLImageElement
  /** The page URL without a retry suffix; with the region it keys the engine's cache. */
  src: string
  region: Region
  rotate: 0 | 90 | -90
  alt: string
  tone?: string
  enhance: PageEnhance
  /** The page's index in the chapter, which names its server upscale. */
  page: number
  /** Set while a server method is in use; until this page is ready there, the engine's fallback result shows. */
  server?: ServerEnhance | null
  /** 0 for a page on screen, then its distance in reading order. */
  priority: number
  /** The layout box the region is displayed in, measured for the auto gate and the target size. */
  box: HTMLElement | null
  /** Draw positioned over `box` (the continuous strip) instead of filling the parent (RegionPage's frame). */
  overlay?: boolean
  /** The page waits off screen for a turn, in a box that fills the viewport, so it is not measured. */
  standby?: boolean
  /** True while the canvas is showing, so the host can hide its image. */
  onShowing: (showing: boolean) => void
}

const sameTarget = (a: EnhanceTarget | null, b: EnhanceTarget) =>
  a !== null && a.width === b.width && a.height === b.height && a.stretched === b.stretched

/**
 * A page region run through the enhance engine and drawn into a canvas. Until the result is in,
 * while compare is held, or when `auto` finds the page sharp and shown at about its own size, the canvas is
 * hidden and the host's image shows instead. With a server method, the server's upscale replaces
 * the canvas once it is ready and decoded.
 */
export default function EnhancedPage({
  image,
  src,
  region,
  rotate,
  alt,
  tone,
  enhance,
  page,
  server = null,
  priority,
  box,
  overlay = false,
  standby = false,
  onShowing,
}: EnhancedPageProps) {
  const canvas = useRef<HTMLCanvasElement>(null)
  const held = useCompareHeld()
  const [target, setTarget] = useState<EnhanceTarget | null>(null)
  const [drawn, setDrawn] = useState<string | null>(null)
  const { mode, preset, engine, scope, layout } = enhance
  const key = enhanceKey(src, region)
  const identity = `${key}|${preset}`
  const regionId = `${region.x},${region.y},${region.w},${region.h}`
  // Softness is judged at the size the page is shown, so it waits for the first measured target. A
  // page measured ahead answers at once; one that was not is measured after it paints.
  const scale = target ? shownScale(target, image.naturalWidth * region.w, image.naturalHeight * region.h) : null
  const known = mode !== 'auto' ? false : scale === null ? undefined : knownSoft(src, scale)
  const [, setMeasured] = useState<string | null>(null)
  useEffect(() => {
    if (known !== undefined || scale === null) return
    const run = () => {
      isSoftPage(image, src, scale)
      setMeasured(`${src}@${scale}`)
    }
    if (!image.complete) {
      image.addEventListener('load', run, { once: true })
      image.addEventListener('error', run, { once: true })
      return () => {
        image.removeEventListener('load', run)
        image.removeEventListener('error', run)
      }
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
    // Until the page is measured at its new size, its last answer stands.
    const softNow = mode === 'auto' ? knownSoft(src, shownScale(next, width, height)) : false
    if (next.stretched || softNow !== undefined) {
      scope.notePage(page, next.stretched || softNow === true, next.stretched, EnhanceScope.sizeKey(image))
    }
    setTarget((previous) => (sameTarget(previous, next) ? previous : next))
  }

  // Measured before the first paint, so a page turn can swap in a ready upscale without showing
  // the plain page first, then again only once a resize has settled, so turning a phone does not
  // flip pages between enhanced and plain on the way round. A page leaving standby is measured
  // here at once, before the swap paints.
  useLayoutEffect(() => {
    if (!box || standby) return
    measure.current()
    let first = true
    let timer: ReturnType<typeof setTimeout> | undefined
    const observer = new ResizeObserver(() => {
      if (first) {
        first = false
        measure.current()
        return
      }
      clearTimeout(timer)
      timer = setTimeout(() => measure.current(), SETTLE_MS)
    })
    observer.observe(box)
    return () => {
      observer.disconnect()
      clearTimeout(timer)
    }
  }, [box, rotate, regionId, image, standby])

  useEffect(() => {
    if (known !== undefined) measure.current()
  }, [known])

  const lastLayout = useRef(layout)
  useEffect(() => {
    if (lastLayout.current === layout) return
    lastLayout.current = layout
    const timer = setTimeout(() => measure.current(), SETTLE_MS)
    return () => clearTimeout(timer)
  }, [layout])

  const [serverImage, setServerImage] = useState<HTMLImageElement | null>(null)

  // In the strip the canvas sits over the page image, which moves whenever a page above it loads. It
  // is placed in its containing block: the strip, or the box of a last page cut short. The strip's
  // size changes with either, so watching it re-places the canvas when a cut comes or goes.
  useEffect(() => {
    const elements = [canvas.current, serverImage].filter((element) => element !== null)
    const host = box?.closest<HTMLElement>('.reader-continuous') ?? box?.parentElement
    if (!overlay || !box || !host || elements.length === 0) return
    const place = () => {
      const at = box.getBoundingClientRect()
      for (const element of elements) {
        const parent = element.offsetParent instanceof HTMLElement ? element.offsetParent : host
        const origin = parent.getBoundingClientRect()
        // A pinch-zoomed strip is scaled, and the overlay is placed in its unscaled pixels.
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
  const urlNow =
    serverKey && serverChapter !== undefined && serverModel && serverVersion !== undefined
      ? serverEnhancedUrlNow(serverChapter, page, serverModel, serverVersion)
      : null
  const [resolved, setResolved] = useState<{ key: string; url: string } | null>(null)
  useEffect(() => {
    if (urlNow || !serverKey || serverChapter === undefined || !serverModel || serverVersion === undefined) return
    let live = true
    void serverEnhancedUrl(serverChapter, page, serverModel, serverVersion)
      .then((url) => {
        if (live) setResolved({ key: serverKey, url })
      })
      .catch(() => {})
    return () => {
      live = false
    }
  }, [urlNow, serverKey, serverChapter, page, serverModel, serverVersion])
  const serverUrl = urlNow ?? (resolved && resolved.key === serverKey ? resolved.url : null)
  const [decoded, setDecoded] = useState<string | null>(null)
  const [failed, setFailed] = useState<string | null>(null)
  // On `auto` an upscale the server already made shows even on a page measured as plain: it costs
  // nothing more, and a chapter does not flip between enhanced and plain pages near the threshold.
  const serverWanted = (active || (target !== null && serverReady)) && serverUrl !== null && failed !== serverUrl
  // A page asked for again after its upscale was evicted comes back on the same URL.
  useEffect(() => {
    if (!serverReady) setFailed(null)
  }, [serverReady])
  const reportMissing = server?.reportMissing
  // A first error the server answers fine on a fresh fetch was passing; the image gets one more try.
  const retried = useRef<string | null>(null)
  const serverFailed = useCallback(
    (url: string | null) => {
      setFailed(url)
      if (!url || !reportMissing) return
      void trackedFetch(url, { cache: 'no-store', credentials: 'same-origin' })
        .then((response) => {
          void response.body?.cancel()
          if (response.status === 404) reportMissing(page)
          else if (response.ok && retried.current !== url) {
            retried.current = url
            setFailed((current) => (current === url ? null : current))
          }
        })
        .catch(() => {})
    },
    [reportMissing, page],
  )

  const priorityRef = useRef(priority)
  priorityRef.current = priority
  // `key` carries the region's values; the object itself may be rebuilt on every render.
  const regionRef = useRef(region)
  regionRef.current = region

  // A page `auto` no longer wants lets go of its pixels, and is drawn again if it comes back.
  useEffect(() => {
    if (active) return
    const element = canvas.current
    if (element) {
      element.width = 0
      element.height = 0
    }
    setDrawn(null)
  }, [active])

  // With the server's upscale ready, the engine only fills in from its cache while that image loads.
  // It runs the page again if the image fails.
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
    if (hit) {
      draw(hit)
      return
    }
    if (serverFirst) return
    const controller = new AbortController()
    const { signal } = controller
    void regionBitmap(image, regionRef.current)
      .then((bitmap) => {
        if (signal.aborted) {
          bitmap.close()
          return null
        }
        return engine.enhance(bitmap, {
          preset,
          targetWidth: target.width,
          targetHeight: target.height,
          key,
          priority: priorityRef.current,
          signal,
        })
      })
      .then((result) => {
        if (result && !signal.aborted) draw(result)
      })
      .catch((error: unknown) => {
        if (isEnhanceError(error, 'broken') || isEnhanceError(error, 'unsupported')) markEnhanceBroken()
      })
    return () => controller.abort()
  }, [active, target, engine, scope, image, identity, key, preset, src, serverFirst])

  useEffect(() => {
    engine?.setPriority(key, priority)
  }, [engine, key, priority])

  // Drop the canvas's pixels with it, rather than waiting for the element to be collected.
  useEffect(() => {
    const element = canvas.current
    return () => {
      if (!element) return
      element.width = 0
      element.height = 0
    }
  }, [])


  // A server image that leaves the window lets go of its pixels with it.
  useEffect(() => {
    if (!serverImage) return
    return () => serverImage.removeAttribute('src')
  }, [serverImage])

  // A page warmed ahead (useWarmServerPages) is complete the moment its element mounts. Taken then,
  // before paint, it replaces the plain page in the same frame instead of after a load and a decode.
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

  // Once the server's upscale is on screen the fallback's pixels are not needed.
  useEffect(() => {
    if (!serverShowing) return
    const element = canvas.current
    if (element) {
      element.width = 0
      element.height = 0
    }
    setDrawn(null)
  }, [serverShowing])
  const showing = active && drawn === identity && !held && !serverShowing
  const covering = showing || serverShowing

  // An upscale that lands on a plain page already on screen fades in over it. One that is there
  // when the page appears (a turn, a warmed page, a cache hit) and one coming back after compare
  // swap at once, as does everything under reduced motion. The host's image stays painted
  // underneath until the fade ends, so nothing blank shows between them.
  const reduceMotion = useReduceMotion()
  // Continuous mode mounts pages ahead of the viewport without standby; only one in view counts.
  const [inView, setInView] = useState(true)
  useEffect(() => {
    if (!overlay || !box || typeof IntersectionObserver === 'undefined') return
    const observer = new IntersectionObserver(([entry]) => setInView(entry.isIntersecting))
    observer.observe(box)
    return () => observer.disconnect()
  }, [overlay, box])
  // Null until the page has shown plain for PLAIN_MS; then whether the server's upscale was
  // already made by that point, in which case its arrival is a load, not a landing.
  const serverReadyNow = useRef(serverReady)
  serverReadyNow.current = serverReady
  const [plainOnScreen, setPlainOnScreen] = useState<{ serverReady: boolean } | null>(null)
  const [fading, setFading] = useState(false)
  // Decided in the render that first covers the page, so that commit already holds the fade.
  const [wasCovering, setWasCovering] = useState(covering)
  const [wasServer, setWasServer] = useState(serverShowing)
  if (wasCovering !== covering) {
    setWasCovering(covering)
    setFading(
      covering && plainOnScreen !== null && !(serverShowing && plainOnScreen.serverReady) && !reduceMotion,
    )
  } else if (wasServer !== serverShowing && serverShowing) {
    // The server's upscale taking over from the browser's mid-fade does not start a second fade
    // from nothing, which would show the plain page through it again.
    setFading(false)
  }
  if (wasServer !== serverShowing) setWasServer(serverShowing)
  useEffect(() => {
    if (standby || covering || held || !inView) {
      setPlainOnScreen(null)
      return
    }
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
  // Before paint: the canvas hides in this commit, and a passive effect would leave one frame with
  // neither it nor the host's image showing.
  useLayoutEffect(() => {
    reportShowing.current(covered)
  }, [covered])
  useEffect(() => () => reportShowing.current(false), [])

  return (
    <>
      <canvas
        ref={canvas}
        className={overlay ? 'reader-enhanced reader-enhanced-overlay' : 'reader-enhanced'}
        role="img"
        aria-label={alt}
        data-enhanced={showing}
        data-fade={(showing && fading) || undefined}
        onAnimationEnd={endFade}
        style={{ filter: tone, visibility: showing ? undefined : 'hidden' }}
      />
      {serverWanted && (
        <img
          ref={attachServerImage}
          src={serverUrl}
          alt={alt}
          className={
            overlay ? 'reader-enhanced reader-enhanced-overlay reader-enhanced-server' : 'reader-region-image reader-enhanced-server'
          }
          data-enhanced={serverShowing}
          data-fade={(serverShowing && fading) || undefined}
          onAnimationEnd={endFade}
          data-no-cover-fallback
          // Hidden until decoded, so this only matters on the warmed path: no blank frame while it paints.
          decoding="sync"
          draggable={false}
          style={{
            ...(overlay
              ? undefined
              : {
                  left: `${(-region.x / region.w) * 100}%`,
                  top: `${(-region.y / region.h) * 100}%`,
                  width: `${100 / region.w}%`,
                  height: `${100 / region.h}%`,
                }),
            filter: tone,
            visibility: serverShowing ? undefined : 'hidden',
          }}
          onLoad={(event) => {
            const url = serverUrl
            event.currentTarget.decode().then(
              () => setDecoded(url),
              () => setFailed(url),
            )
          }}
          onError={() => serverFailed(serverUrl)}
        />
      )}
    </>
  )
}
