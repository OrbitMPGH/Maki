import { useEffect, useLayoutEffect, useRef } from 'react'
import {
  clamp,
  listen,
  localPoint,
  settleZoom,
  useZoomedAttr,
  WHEEL_ZOOM_COMMIT_MS,
  wheelPixels,
  wheelZoomScale,
} from './wheelTurn'

const CLICK_AFTER_PINCH_MS = 400

export interface StripZoomOptions {
  enabled: boolean
  zoom: number
  zoomMax: number
  onZoom: (zoom: number) => void
}

interface Point {
  x: number
  y: number
}

interface LiveZoom {
  strip: HTMLElement
  zoom: number
  shift: Point
  anchor: Point | null
  at: Point
}

/**
 * Pinch and Ctrl+wheel zoom for ContinuousView. Translates the strip during the gesture instead
 * of mutating scroll position (which Safari fights off-thread) and commits zoom + scroll together.
 */
export function useStripZoom(surface: HTMLElement | null, options: StripZoomOptions) {
  const latest = useRef(options)
  latest.current = options
  const pending = useRef<{ zoom: number; left: number; top: number } | null>(null)
  const position = useRef({ left: 0, top: 0 })
  const { enabled, zoom } = options

  useEffect(() => {
    if (!surface || !enabled) return
    const scroller = surface
    scroller.dataset.pinch = 'true'

    let live: LiveZoom | null = null
    let pinch: { d0: number; from: number } | null = null
    let touchLive = false
    let wheelTimer = 0
    let pinchEndedAt = -Infinity

    const record = () => {
      position.current = { left: scroller.scrollLeft, top: scroller.scrollTop }
    }
    record()

    const startLive = (): LiveZoom | null => {
      const strip = scroller.querySelector<HTMLElement>(':scope > .reader-continuous')
      if (!strip) return null
      strip.style.willChange = 'transform'
      return { strip, zoom: latest.current.zoom, shift: { x: 0, y: 0 }, anchor: null, at: { x: 0, y: 0 } }
    }
    const target = (z: LiveZoom) => ({ left: scroller.scrollLeft - z.shift.x, top: scroller.scrollTop - z.shift.y })
    const anchorAt = (z: LiveZoom, at: Point) => {
      const { left, top } = target(z)
      return { x: (left + at.x - z.strip.offsetLeft) / z.zoom, y: (top + at.y - z.strip.offsetTop) / z.zoom }
    }
    const drawLive = (z: LiveZoom, next: number, anchor: Point, at: Point) => {
      const { strip } = z
      z.zoom = next
      z.at = at
      const w = Math.max(strip.offsetWidth, strip.scrollWidth)
      const h = Math.max(strip.offsetHeight, strip.scrollHeight)
      const left = clamp(strip.offsetLeft + anchor.x * next - at.x, 0, Math.max(0, strip.offsetLeft + w * next - scroller.clientWidth))
      const top = clamp(strip.offsetTop + anchor.y * next - at.y, 0, Math.max(0, strip.offsetTop + h * next - scroller.clientHeight))
      z.shift = { x: scroller.scrollLeft - left, y: scroller.scrollTop - top }
      strip.style.transformOrigin = 'left top'
      strip.style.transform = `translate(${z.shift.x}px, ${z.shift.y}px) scale(${next})`
    }
    const commitLive = () => {
      window.clearTimeout(wheelTimer)
      const z = live
      live = null
      touchLive = false
      if (!z) return
      z.strip.style.willChange = ''
      const settled = settleZoom(z.zoom)
      drawLive(z, settled, anchorAt(z, z.at), z.at)
      const end = { zoom: settled, ...target(z) }
      if (settled !== latest.current.zoom) {
        pending.current = end
        latest.current.onZoom(settled)
        return
      }
      z.strip.style.transform = settled === 1 ? '' : `scale(${settled})`
      scroller.scrollLeft = end.left
      scroller.scrollTop = end.top
      record()
    }

    const metrics = (touches: TouchList) => {
      const [a, b] = [touches[0], touches[1]]
      return {
        d: Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY),
        mid: localPoint(scroller, (a.clientX + b.clientX) / 2, (a.clientY + b.clientY) / 2),
      }
    }

    const onTouchStart = (event: TouchEvent) => {
      if (event.touches.length < 2 || pinch) return
      if (live && !touchLive) commitLive()
      if (!(live = live ?? startLive())) return
      touchLive = true
      const { d, mid } = metrics(event.touches)
      pinch = { d0: Math.max(1, d), from: live.zoom }
      live.anchor = anchorAt(live, mid)
      live.at = mid
    }
    const onTouchMove = (event: TouchEvent) => {
      if (!pinch || !live?.anchor || event.touches.length < 2) return
      if (event.cancelable) event.preventDefault()
      const { d, mid } = metrics(event.touches)
      drawLive(live, clamp((pinch.from * d) / pinch.d0, 1, latest.current.zoomMax), live.anchor, mid)
    }
    const onTouchEnd = (event: TouchEvent) => {
      if (!touchLive) return
      if (pinch && event.touches.length < 2) {
        pinch = null
        pinchEndedAt = performance.now()
      }
      if (event.touches.length === 0 || event.type === 'touchcancel') commitLive()
    }
    const onScroll = () => {
      record()
      if (live && pinch && live.anchor) drawLive(live, live.zoom, live.anchor, live.at)
    }
    const onClick = (event: MouseEvent) => {
      if (performance.now() - pinchEndedAt > CLICK_AFTER_PINCH_MS) return
      pinchEndedAt = -Infinity
      event.stopPropagation()
      event.preventDefault()
    }
    const onWheel = (event: WheelEvent) => {
      if (!event.ctrlKey) {
        if (live && !touchLive) event.preventDefault()
        return
      }
      event.preventDefault()
      if (touchLive || !(live = live ?? startLive())) return
      const at = localPoint(scroller, event.clientX, event.clientY)
      const { dy } = wheelPixels(event, scroller.clientHeight)
      drawLive(live, wheelZoomScale(live.zoom, dy, latest.current.zoomMax), anchorAt(live, at), at)
      window.clearTimeout(wheelTimer)
      wheelTimer = window.setTimeout(commitLive, WHEEL_ZOOM_COMMIT_MS)
    }
    const onGesture = (event: Event) => event.preventDefault()

    const unlisten = listen([
      [scroller, 'scroll', onScroll as EventListener, { passive: true }],
      [scroller, 'touchstart', onTouchStart as EventListener, { passive: true }],
      [scroller, 'touchmove', onTouchMove as EventListener, { passive: false }],
      [scroller, 'touchend', onTouchEnd as EventListener, { passive: true }],
      [scroller, 'touchcancel', onTouchEnd as EventListener, { passive: true }],
      [scroller, 'click', onClick as EventListener, true],
      [scroller, 'wheel', onWheel as EventListener, { passive: false }],
      [scroller, 'gesturestart', onGesture],
    ])
    return () => {
      window.clearTimeout(wheelTimer)
      if (live) live.strip.style.willChange = ''
      delete scroller.dataset.pinch
      unlisten()
    }
  }, [surface, enabled])

  useZoomedAttr(surface, enabled, zoom)

  const lastZoom = useRef(zoom)
  useLayoutEffect(() => {
    const previous = lastZoom.current
    lastZoom.current = zoom
    const ended = pending.current
    pending.current = null
    if (!surface || !enabled || previous === zoom) return
    if (ended && ended.zoom === zoom) {
      surface.scrollLeft = ended.left
      surface.scrollTop = ended.top
    } else {
      const ratio = zoom / previous
      const x = surface.clientWidth / 2
      const y = surface.clientHeight / 2
      surface.scrollLeft = zoom === 1 ? 0 : (position.current.left + x) * ratio - x
      surface.scrollTop = (position.current.top + y) * ratio - y
    }
    position.current = { left: surface.scrollLeft, top: surface.scrollTop }
  }, [zoom, surface, enabled])
}
