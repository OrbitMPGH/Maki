import { useEffect, useLayoutEffect, useRef } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'
import {
  cancelElementAnimations,
  clamp,
  listen,
  localPoint,
  settleZoom,
  useZoomedAttr,
  WHEEL_ZOOM_COMMIT_MS,
  WheelTurn,
  wheelPixels,
  wheelZoomScale,
} from './wheelTurn'

const SLOP_PX = 10
const SWIPE_SHARE = 0.12
const SWIPE_MIN_PX = 48
const SWIPE_MAX_PX = 96
const FLING_PX_MS = 0.4
const FLING_MIN_PX = 24
const SWIPE_SLOPE = 0.7
const VELOCITY_WINDOW_MS = 100
const BOUNDARY_MAX_PX = 44
const BOUNDARY_DECAY_PX = 110
const SWIPE_COMMIT_FALLBACK_MS = 700
const MOMENTUM_MIN_PX_MS = 0.3
const MOMENTUM_STOP_PX_MS = 0.02
const MOMENTUM_DECAY = 0.95

export interface PagedGestureOptions {
  enabled: boolean
  zoom: number
  zoomMax: number
  rtl: boolean
  canTurnBack?: boolean
  canTurnForward?: boolean
  onZoom: (zoom: number) => void
  onTurn: (forward: boolean) => void
}

interface Sample {
  x: number
  y: number
  t: number
}

interface Drag {
  id: number
  type: string
  kind: 'pending' | 'pan' | 'swipe' | 'idle'
  x0: number
  y0: number
  swipeOriginX: number
  offset: number
  content: HTMLElement | null
  left0: number
  top0: number
  samples: Sample[]
}

interface LiveZoom {
  content: HTMLElement
  from: number
  zoom: number
  anchor: { x: number; y: number } | null
  at: { x: number; y: number }
}

function velocity(samples: Sample[]) {
  const last = samples[samples.length - 1]
  const first = samples.find((s) => last.t - s.t <= VELOCITY_WINDOW_MS) ?? last
  const dt = last.t - first.t
  return dt > 0 ? { x: (last.x - first.x) / dt, y: (last.y - first.y) / dt } : { x: 0, y: 0 }
}

/** Unified pinch-zoom, pan, swipe-turn, and edge-wheel gestures for Single and Double layouts. */
export function usePagedGestures(surface: HTMLElement | null, options: PagedGestureOptions) {
  const latest = useRef(options)
  latest.current = options
  const pending = useRef<{ zoom: number; left: number; top: number } | null>(null)
  const { enabled, zoom } = options

  useEffect(() => {
    if (!surface || !enabled) return
    const scroller = surface
    scroller.dataset.gestures = 'paged'

    const pointers = new Map<number, { x: number; y: number }>()
    let drag: Drag | null = null
    let pinch: { d0: number } | null = null
    let live: LiveZoom | null = null
    let swallowClick = false
    let momentum = 0
    let wheelZoomTimer = 0
    let swipeAnim: Animation | null = null
    let swipeCommitTimer = 0
    const wheel = new WheelTurn()

    const stopMomentum = () => {
      if (momentum) cancelAnimationFrame(momentum)
      momentum = 0
    }
    const getContent = () => scroller.querySelector<HTMLElement>(':scope > .reader-paged')
    const clearSwipeVisual = (target?: HTMLElement | null) => {
      window.clearTimeout(swipeCommitTimer)
      swipeCommitTimer = 0
      swipeAnim?.cancel()
      swipeAnim = null
      const el = target ?? getContent()
      if (el) {
        el.style.translate = ''
        el.style.opacity = ''
      }
      delete scroller.dataset.swiping
      delete scroller.dataset.swipeDir
    }
    const snapBack = (el: HTMLElement, fromX: number, fromOpacity: number) => {
      el.style.translate = ''
      el.style.opacity = ''
      if (reduceMotion() || typeof el.animate !== 'function') {
        delete scroller.dataset.swiping
        return
      }
      const anim = el.animate(
        [{ translate: `${fromX}px 0`, opacity: fromOpacity }, { translate: '0px 0', opacity: 1 }],
        { duration: pacedMs(DUR.slide), easing: EASE_CSS },
      )
      swipeAnim = anim
      const finish = () => {
        if (swipeAnim === anim) {
          swipeAnim = null
          delete scroller.dataset.swiping
        }
      }
      anim.addEventListener('finish', finish, { once: true })
      anim.addEventListener('cancel', finish, { once: true })
    }

    const startLive = (): LiveZoom | null => {
      const content = getContent()
      if (!content) return null
      clearSwipeVisual(content)
      cancelElementAnimations(content)
      const from = latest.current.zoom
      return { content, from, zoom: from, anchor: null, at: { x: 0, y: 0 } }
    }
    const drawLive = (z: LiveZoom, next: number, anchor: { x: number; y: number }, at: { x: number; y: number }) => {
      z.zoom = next
      z.at = at
      z.content.style.transformOrigin = 'left top'
      z.content.style.transform = next === 1 ? '' : `scale(${next})`
      scroller.scrollLeft = anchor.x * next - at.x
      scroller.scrollTop = anchor.y * next - at.y
    }
    const anchorAt = (z: LiveZoom, at: { x: number; y: number }) => ({
      x: (scroller.scrollLeft + at.x) / z.zoom,
      y: (scroller.scrollTop + at.y) / z.zoom,
    })
    const commitLive = () => {
      window.clearTimeout(wheelZoomTimer)
      const z = live
      live = null
      if (!z) return
      const settled = settleZoom(z.zoom)
      if (settled !== z.zoom) drawLive(z, settled, anchorAt(z, z.at), z.at)
      if (settled === latest.current.zoom) return
      pending.current = { zoom: settled, left: scroller.scrollLeft, top: scroller.scrollTop }
      latest.current.onZoom(settled)
    }
    const pinchMetrics = () => {
      const [a, b] = [...pointers.values()]
      return { d: Math.hypot(a.x - b.x, a.y - b.y), mid: localPoint(scroller, (a.x + b.x) / 2, (a.y + b.y) / 2) }
    }
    const canTurn = (forward: boolean) =>
      forward ? latest.current.canTurnForward !== false : latest.current.canTurnBack !== false

    const onPointerDown = (event: PointerEvent) => {
      if (event.pointerType === 'mouse' && event.button !== 0) return
      if (event.target instanceof Element && event.target.closest('button, a, input, textarea, select, [role="button"]')) return
      stopMomentum()
      clearSwipeVisual()
      swallowClick = false
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY })
      if (pointers.size === 1) {
        drag = {
          id: event.pointerId,
          type: event.pointerType,
          kind: 'pending',
          x0: event.clientX,
          y0: event.clientY,
          swipeOriginX: event.clientX,
          offset: 0,
          content: null,
          left0: scroller.scrollLeft,
          top0: scroller.scrollTop,
          samples: [{ x: event.clientX, y: event.clientY, t: event.timeStamp }],
        }
        return
      }
      if (pointers.size === 2 && event.pointerType !== 'mouse' && !pinch) {
        drag = null
        delete scroller.dataset.panning
        swallowClick = true
        if (!(live = live ?? startLive())) return
        const { d, mid } = pinchMetrics()
        pinch = { d0: Math.max(1, d) }
        live.anchor = anchorAt(live, mid)
        live.at = mid
      }
    }

    const onPointerMove = (event: PointerEvent) => {
      if (!pointers.has(event.pointerId)) return
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY })
      if (pinch) {
        if (!live?.anchor || pointers.size < 2) return
        const { d, mid } = pinchMetrics()
        drawLive(live, clamp((live.from * d) / pinch.d0, 1, latest.current.zoomMax), live.anchor, mid)
        return
      }
      if (!drag || drag.id !== event.pointerId) return
      drag.samples.push({ x: event.clientX, y: event.clientY, t: event.timeStamp })
      if (drag.samples.length > 12) drag.samples.shift()
      const dx = event.clientX - drag.x0
      const dy = event.clientY - drag.y0
      if (drag.kind === 'pending') {
        if (Math.hypot(dx, dy) < SLOP_PX) return
        swallowClick = true
        const roomX = scroller.scrollWidth - scroller.clientWidth > 1
        const roomY = scroller.scrollHeight - scroller.clientHeight > 1
        drag.kind =
          drag.type === 'mouse'
            ? roomX || roomY ? 'pan' : 'idle'
            : latest.current.zoom > 1
              ? 'pan'
              : Math.abs(dx) > Math.abs(dy)
                ? roomX ? 'pan' : 'swipe'
                : roomY ? 'pan' : 'idle'
        if (drag.kind === 'pan') {
          cancelElementAnimations(getContent())
          drag.x0 = event.clientX
          drag.y0 = event.clientY
          drag.left0 = scroller.scrollLeft
          drag.top0 = scroller.scrollTop
          if (drag.type === 'mouse') {
            try { scroller.setPointerCapture(event.pointerId) } catch {}
            scroller.dataset.panning = 'true'
          }
        } else if (drag.kind === 'swipe') {
          drag.swipeOriginX = drag.x0 + Math.sign(dx) * SLOP_PX
          drag.offset = 0
          drag.content = getContent()
          if (!reduceMotion() && drag.content) {
            cancelElementAnimations(drag.content)
            scroller.dataset.swiping = 'true'
          }
        }
        return
      }
      if (drag.kind === 'pan') {
        scroller.scrollLeft = drag.left0 - dx
        scroller.scrollTop = drag.top0 - dy
      } else if (drag.kind === 'swipe' && drag.content && !reduceMotion()) {
        const rawX = event.clientX - drag.swipeOriginX
        const forward = latest.current.rtl ? rawX > 0 : rawX < 0
        if (canTurn(forward)) {
          const free = Math.max(200, scroller.clientWidth * 0.45)
          const abs = Math.abs(rawX)
          drag.offset = Math.sign(rawX) * (abs <= free ? abs : free + (abs - free) * 0.35)
          drag.content.style.opacity = String(1 - Math.min(1, Math.abs(drag.offset) / free) * 0.18)
        } else {
          drag.offset = Math.sign(rawX) * (BOUNDARY_MAX_PX * (1 - Math.exp(-Math.abs(rawX) / BOUNDARY_DECAY_PX)))
          drag.content.style.opacity = ''
        }
        drag.content.style.translate = `${drag.offset}px 0`
      }
    }

    const glide = (speed: { x: number; y: number }) => {
      if (Math.hypot(speed.x, speed.y) < MOMENTUM_MIN_PX_MS) return
      let { x: vx, y: vy } = speed
      let last = performance.now()
      const step = (now: number) => {
        const dt = Math.min(48, now - last)
        last = now
        scroller.scrollLeft -= vx * dt
        scroller.scrollTop -= vy * dt
        const decay = Math.pow(MOMENTUM_DECAY, dt / 16)
        vx *= decay
        vy *= decay
        momentum = Math.hypot(vx, vy) > MOMENTUM_STOP_PX_MS ? requestAnimationFrame(step) : 0
      }
      momentum = requestAnimationFrame(step)
    }

    const onPointerEnd = (event: PointerEvent) => {
      if (!pointers.delete(event.pointerId)) return
      if (pinch) {
        if (pointers.size < 2) {
          pinch = null
          commitLive()
        }
        return
      }
      const ended = drag
      if (!ended || ended.id !== event.pointerId) return
      drag = null
      delete scroller.dataset.panning
      if (ended.kind === 'swipe') {
        const dx = event.clientX - ended.x0
        const dy = event.clientY - ended.y0
        const forward = latest.current.rtl ? dx > 0 : dx < 0
        const allowed = canTurn(forward)
        const far = Math.abs(dx) >= clamp(scroller.clientWidth * SWIPE_SHARE, SWIPE_MIN_PX, SWIPE_MAX_PX)
        const speed = velocity(ended.samples).x
        const flung = Math.abs(speed) >= FLING_PX_MS && Math.abs(dx) >= FLING_MIN_PX && Math.sign(speed) === Math.sign(dx)
        const committed = event.type === 'pointerup' && (far || flung) && Math.abs(dy) <= Math.abs(dx) * SWIPE_SLOPE
        const content = ended.content
        const fromOpacity = content?.style.opacity ? Number(content.style.opacity) : 1
        const canAnimate = Boolean(content && !reduceMotion() && Math.abs(ended.offset) > 0.5)
        if (committed) latest.current.onTurn(forward)
        if (committed && allowed && canAnimate && content) {
          const dir = forward === latest.current.rtl ? 1 : -1
          scroller.dataset.swipeDir = String(dir)
          const driftTo = ended.offset + dir * 32
          if (typeof content.animate === 'function') {
            swipeAnim = content.animate(
              [{ translate: `${ended.offset}px 0`, opacity: fromOpacity }, { translate: `${driftTo}px 0`, opacity: 0.55 }],
              { duration: pacedMs(DUR.fast), easing: EASE_CSS, fill: 'forwards' },
            )
          }
          window.clearTimeout(swipeCommitTimer)
          swipeCommitTimer = window.setTimeout(() => {
            swipeCommitTimer = 0
            if (!scroller.dataset.swipeDir) return
            delete scroller.dataset.swipeDir
            swipeAnim?.cancel()
            swipeAnim = null
            if (content.isConnected) snapBack(content, driftTo, 0.55)
            else delete scroller.dataset.swiping
          }, SWIPE_COMMIT_FALLBACK_MS)
        } else if (canAnimate && content) {
          snapBack(content, ended.offset, fromOpacity)
        } else {
          clearSwipeVisual(content)
        }
        return
      }
      if (event.type === 'pointerup' && ended.kind === 'pan' && ended.type !== 'mouse') {
        glide(velocity(ended.samples))
      }
    }

    const onClick = (event: MouseEvent) => {
      if (!swallowClick) return
      swallowClick = false
      event.stopPropagation()
      event.preventDefault()
    }
    const canScroll = (axis: 'x' | 'y', delta: number) => {
      const pos = axis === 'y' ? scroller.scrollTop : scroller.scrollLeft
      const max = axis === 'y' ? scroller.scrollHeight - scroller.clientHeight : scroller.scrollWidth - scroller.clientWidth
      return delta > 0 ? pos < max - 1 : pos >= 1
    }
    const onWheel = (event: WheelEvent) => {
      const { dx, dy } = wheelPixels(event, scroller.clientHeight)
      if (event.ctrlKey) {
        event.preventDefault()
        if (pinch || !(live = live ?? startLive())) return
        const at = localPoint(scroller, event.clientX, event.clientY)
        drawLive(live, wheelZoomScale(live.zoom, dy, latest.current.zoomMax), anchorAt(live, at), at)
        window.clearTimeout(wheelZoomTimer)
        wheelZoomTimer = window.setTimeout(commitLive, WHEEL_ZOOM_COMMIT_MS)
        return
      }
      if (live) {
        event.preventDefault()
        return
      }
      stopMomentum()
      const outcome = wheel.feed({ dx, dy, time: event.timeStamp, canScroll })
      if (outcome.kind === 'scroll') return
      event.preventDefault()
      if (outcome.kind === 'turn') {
        latest.current.onTurn(outcome.axis === 'y' || !latest.current.rtl ? outcome.delta > 0 : outcome.delta < 0)
      }
    }
    const onGesture = (event: Event) => event.preventDefault()
    // Prevents Chrome from starting an unscrollable fling that would eat the next tap's click.
    const onTouchMove = (event: TouchEvent) => {
      if (event.cancelable) event.preventDefault()
    }

    const unlisten = listen([
      [scroller, 'pointerdown', onPointerDown as EventListener],
      [scroller, 'pointermove', onPointerMove as EventListener],
      [scroller, 'pointerup', onPointerEnd as EventListener],
      [scroller, 'pointercancel', onPointerEnd as EventListener],
      [scroller, 'click', onClick as EventListener, true],
      [scroller, 'wheel', onWheel as EventListener, { passive: false }],
      [scroller, 'gesturestart', onGesture],
      [scroller, 'touchmove', onTouchMove as EventListener, { passive: false }],
    ])
    return () => {
      stopMomentum()
      clearSwipeVisual()
      window.clearTimeout(wheelZoomTimer)
      delete scroller.dataset.gestures
      delete scroller.dataset.panning
      unlisten()
    }
  }, [surface, enabled])

  useZoomedAttr(surface, enabled, zoom)

  useLayoutEffect(() => {
    const ended = pending.current
    if (!ended || ended.zoom !== zoom) return
    pending.current = null
    if (!surface) return
    surface.scrollLeft = ended.left
    surface.scrollTop = ended.top
  }, [zoom, surface])
}
