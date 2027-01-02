import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import { PAGE_GAP, PageSwipe } from './pageSwipe'
import type { PageTurns } from './useSpreads'
import { WheelTurn, wheelPixels } from './wheelTurn'

// Movement under this is still a tap.
const SLOP_PX = 10
// A swipe turns the page once it has travelled this share of the width (within the bounds), or
// when it is flung faster than FLING_PX_MS over at least FLING_MIN_PX.
const SWIPE_SHARE = 0.12
const SWIPE_MIN_PX = 48
const SWIPE_MAX_PX = 96
const FLING_PX_MS = 0.4
const FLING_MIN_PX = 24
// Steeper than this (vertical over horizontal) is not a page swipe.
const SWIPE_SLOPE = 0.7
const VELOCITY_WINDOW_MS = 100
// Rubber-band ceiling when dragging past the end of the chapter, where no page stands beside this one.
const BOUNDARY_MAX_PX = 44
const BOUNDARY_DECAY_PX = 110
// How long past its own time a settling page is waited for: a hidden tab never ends an animation.
const SETTLE_GRACE_MS = 100
// A pinch that ends this close to fit snaps back to it.
const ZOOM_SNAP = 1.05
const WHEEL_ZOOM_STEP = 25
const WHEEL_ZOOM_COMMIT_MS = 200
const MOMENTUM_MIN_PX_MS = 0.3
const MOMENTUM_STOP_PX_MS = 0.02
const MOMENTUM_DECAY = 0.95

export interface PagedGestureOptions {
  /** Off in Continuous, which keeps the browser's own scrolling. */
  enabled: boolean
  zoom: number
  zoomMax: number
  rtl: boolean
  /** False on the first page of the first chapter so a backward drag shows rubber-band resistance. */
  canTurnBack?: boolean
  /** False when forward navigation cannot advance further. */
  canTurnForward?: boolean
  /** The spreads beside this one, dragged along with it. Null at an end of the chapter. */
  turns?: PageTurns
  /** Another chapter is on its way: a page dragged past the end stays where the finger left it. */
  leaving?: boolean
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
  /** How far the page was already pulled when the drag began, for one caught while it settled. */
  base: number
  left0: number
  top0: number
  samples: Sample[]
}

/** The pages on their way to rest after a drag. */
interface Settle {
  anim: Animation
  timer: number
  to: number
  /** The turn it ends in, null for a page that goes back. */
  forward: boolean | null
}

interface LiveZoom {
  content: HTMLElement
  from: number
  zoom: number
  /** The content point (unscaled) held under the fingers during a pinch. */
  anchor: { x: number; y: number } | null
  at: { x: number; y: number }
}

function velocity(samples: Sample[]): { x: number; y: number } {
  const last = samples[samples.length - 1]
  const first = samples.find((s) => last.t - s.t <= VELOCITY_WINDOW_MS) ?? last
  const dt = last.t - first.t
  return dt > 0 ? { x: (last.x - first.x) / dt, y: (last.y - first.y) / dt } : { x: 0, y: 0 }
}

/** `--ease`'s end with a start at the finger's speed (`slope`, in shares of the way per share of the time). */
function settleEase(slope: number): string {
  const steep = Math.min(8, Math.max(0, slope))
  const x = steep > 4 ? 1 / steep : 0.25
  return `cubic-bezier(${x.toFixed(3)}, ${Math.min(1, x * steep).toFixed(3)}, 0.3, 1)`
}

const rubber = (pull: number) => Math.sign(pull) * BOUNDARY_MAX_PX * (1 - Math.exp(-Math.abs(pull) / BOUNDARY_DECAY_PX))
/** The pull that `rubber` turns into `offset`. */
const pullOf = (offset: number) =>
  -Math.sign(offset) * BOUNDARY_DECAY_PX * Math.log(1 - Math.min(0.99, Math.abs(offset) / BOUNDARY_MAX_PX))

/**
 * Touch, mouse and wheel input for Single and Double, on the reader surface (the paged view's
 * scroller). One place decides what a pointer is doing, so a gesture is only ever one thing:
 * - two fingers pinch the reader's own zoom around their midpoint (the browser's page zoom is off
 *   here, so the toolbar keeps its size); Ctrl+wheel and trackpad pinches do the same;
 * - one finger, or the mouse, pans a page that overflows, up to its own edge;
 * - a drag sideways from that edge takes the page along with the one beside it (`PageSwipe`), and
 *   turns on release past threshold or slides back. At the end of a chapter the page gives a little;
 *   caught again while they settle, the pages go on from where they are;
 * - the wheel scrolls the page and turns it from the edge, at most once per gesture;
 * - anything that moved past a tap swallows the click that follows, so it never also hits a tap zone.
 * While a pinch runs the zoom is drawn straight onto the page; it reaches React state once, at the end.
 * So does a turn: the page dragged into place becomes the page on screen once it is there.
 */
export function usePagedGestures(surface: HTMLElement | null, options: PagedGestureOptions): PageSwipe {
  const [swipe] = useState(() => new PageSwipe())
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
    /** How far the pages are off their place, in screen pixels. */
    let offset = 0
    let settle: Settle | null = null
    let leaveFrame = 0
    const wheel = new WheelTurn()

    const local = (x: number, y: number) => {
      const box = scroller.getBoundingClientRect()
      return { x: x - box.left, y: y - box.top }
    }
    const overflow = () => ({
      x: scroller.scrollWidth - scroller.clientWidth > 1,
      y: scroller.scrollHeight - scroller.clientHeight > 1,
    })
    const stopMomentum = () => {
      if (momentum) cancelAnimationFrame(momentum)
      momentum = 0
    }
    const getContent = () => scroller.querySelector<HTMLElement>(':scope > .reader-paged')
    const canScroll = (axis: 'x' | 'y', delta: number) => {
      const position = axis === 'y' ? scroller.scrollTop : scroller.scrollLeft
      const max =
        axis === 'y' ? scroller.scrollHeight - scroller.clientHeight : scroller.scrollWidth - scroller.clientWidth
      return delta > 0 ? position < max - 1 : position >= 1
    }

    const place = (x: number) => {
      offset = x
      const content = getContent()
      if (content) content.style.translate = x === 0 ? '' : `${x}px 0`
    }
    /** The page stands still and alone. */
    const rest = () => {
      place(0)
      swipe.show(null)
      delete scroller.dataset.swiping
    }
    /** How much nearer than a full screen each spread beside this one stands. Null until it has a size. */
    const nearer: Record<'left' | 'right', number | null> = { left: null, right: null }
    /** How far the pages go for the spread on that side to be in its place. */
    const travel = (side: 'left' | 'right') => scroller.clientWidth + PAGE_GAP - (nearer[side] ?? 0)
    /** Pulled to the right, the page shows what is on its left. */
    const forwardAt = (pull: number) => (latest.current.rtl ? pull > 0 : pull < 0)
    const sideOf = (forward: boolean) => (forward === latest.current.rtl ? 'left' : 'right')
    const hasTurn = (forward: boolean) => latest.current.turns?.[forward ? 'forward' : 'back'] != null
    /** The right edge of the page on screen, which can be wider than the screen, from its left edge. */
    const extent = () => {
      const content = getContent()
      if (!content) return 0
      const box = content.getBoundingClientRect()
      let right = box.right
      for (const page of content.querySelectorAll(':scope > .reader-leaf:not([data-beside]) > *')) {
        if (getComputedStyle(page).position !== 'fixed') right = Math.max(right, page.getBoundingClientRect().right)
      }
      return right - box.left
    }
    /** The empty space on each side of a spread narrower than the screen. Null before it has a size. */
    const spare = (leaf: Element | null | undefined) => {
      const pages = [...(leaf?.children ?? [])].filter((page) => getComputedStyle(page).position !== 'fixed')
      const boxes = pages.map((page) => page.getBoundingClientRect())
      const sized = (page: Element, i: number) =>
        boxes[i].width > 0 && !(page instanceof HTMLImageElement && page.naturalWidth === 0)
      if (pages.length === 0 || !pages.every(sized)) return null
      const width = Math.max(...boxes.map((box) => box.right)) - Math.min(...boxes.map((box) => box.left))
      return Math.max(0, (scroller.clientWidth - width) / 2)
    }
    /**
     * Puts the spread a turn that way brings up beside this one, level with the top of the screen. It
     * waits just outside the screen, so the empty space beside a narrow page does not come in first.
     */
    const stand = (forward: boolean) => {
      if (!hasTurn(forward)) return
      const side = sideOf(forward)
      const { zoom } = latest.current
      if (!swipe.get()?.[side]) {
        nearer[side] = null
        const at = {
          x: (side === 'left' ? -PAGE_GAP : extent() + PAGE_GAP) / zoom,
          top: scroller.scrollTop / zoom,
          height: scroller.clientHeight / zoom,
        }
        flushSync(() => swipe.show({ left: null, right: null, ...swipe.get(), [side]: at }))
      }
      const view = swipe.get()
      const at = view?.[side]
      if (nearer[side] !== null || !view || !at) return
      const content = getContent()
      const its = spare(content?.querySelector(`:scope > .reader-leaf[data-beside='${side}']`))
      const own = spare(content?.querySelector(':scope > .reader-leaf:not([data-beside])'))
      if (its === null || own === null) return
      // The page that goes has to be off the screen by the time the other one stands.
      const by = Math.min(its, own)
      nearer[side] = by
      if (by > 0) swipe.show({ ...view, [side]: { ...at, x: at.x + (side === 'left' ? by : -by) / zoom } })
    }
    const follow = (pull: number) => {
      const forward = forwardAt(pull)
      if (pull === 0) place(0)
      else if (hasTurn(forward)) {
        stand(forward)
        const most = travel(sideOf(forward))
        place(Math.max(-most, Math.min(most, pull)))
      } else place(rubber(pull))
    }

    /**
     * The page dragged in becomes the page. Settled, it is all there is; caught before that, the page
     * it takes over from goes on standing on its other side.
     */
    const land = (forward: boolean) => {
      const side = sideOf(forward)
      const left = side === 'left'
      const { zoom } = latest.current
      const near = swipe.get()?.[side]
      const scrolled = scroller.scrollTop
      // A page caught and pulled back is where its reader had scrolled it to.
      const top = near ? Math.max(0, scrolled - near.top * zoom) : 0
      const off = offset - (left ? travel(side) : -travel(side))
      const other = left ? 'right' : 'left'
      nearer[other] = nearer[side] ?? 0
      const still = Math.abs(off) < 0.5
      const passed = (x: number) => ({
        x: x / zoom,
        top: (top - scrolled) / zoom,
        height: (scroller.clientHeight + scrolled) / zoom,
      })
      swipe.land = () => {
        swipe.land = null
        place(still ? 0 : off)
        scroller.scrollTop = top
        scroller.scrollLeft = left ? extent() - scroller.clientWidth : 0
        return left && still
      }
      flushSync(() => {
        if (still) swipe.show(null)
        else if (left) swipe.show({ left: null, right: passed(travel(other)) })
        else swipe.show({ left: passed(scroller.clientWidth - travel(other)), right: null })
        latest.current.onTurn(forward)
      })
      swipe.land?.()
      if (still) delete scroller.dataset.swiping
      else if (left && extent() > scroller.clientWidth + 0.5) {
        flushSync(() => swipe.show({ left: null, right: passed(extent() + PAGE_GAP) }))
      }
    }

    const unhook = () => {
      const ended = settle
      settle = null
      if (!ended) return null
      window.clearTimeout(ended.timer)
      window.removeEventListener('keydown', finish, true)
      return ended
    }
    /** Ends the way to rest at once, in the turn it was for. */
    function finish() {
      const ended = unhook()
      if (!ended) return
      offset = ended.to
      if (ended.forward === null) rest()
      else land(ended.forward)
      ended.anim.cancel()
    }
    /** Holds the pages where they are on their way to rest. A turn that was on its way has happened. */
    const grab = () => {
      cancelAnimationFrame(leaveFrame)
      const content = getContent()
      const ended = unhook()
      if (!ended || !content) return
      const at = parseFloat(getComputedStyle(content).translate) || 0
      ended.anim.cancel()
      place(at)
      if (ended.forward !== null) land(ended.forward)
    }
    /** Lets the pages go at `speed`: to the turn, or back to where they were. */
    const settleTo = (forward: boolean | null, speed: number) => {
      const content = getContent()
      const to = forward === null ? 0 : sideOf(forward) === 'left' ? travel('left') : -travel('right')
      if (!content || reduceMotion() || Math.abs(to - offset) < 0.5 || typeof content.animate !== 'function') {
        offset = to
        if (forward === null) rest()
        else land(forward)
        return
      }
      const duration = pacedMs(DUR.slide)
      const anim = content.animate([{ translate: `${offset}px 0` }, { translate: `${to}px 0` }], {
        duration,
        easing: settleEase((speed * duration) / (to - offset)),
        fill: 'forwards',
      })
      const mine: Settle = { anim, to, forward, timer: window.setTimeout(() => settle === mine && finish(), duration + SETTLE_GRACE_MS) }
      settle = mine
      anim.addEventListener('finish', () => settle === mine && finish(), { once: true })
      // A key turns from the page this one ends on.
      if (forward !== null) window.addEventListener('keydown', finish, true)
    }
    /** Past the end of the chapter. The page waits where it is for the next one, or slides back if none comes. */
    const leaveChapter = (forward: boolean) => {
      latest.current.onTurn(forward)
      leaveFrame = requestAnimationFrame(() => {
        leaveFrame = requestAnimationFrame(() => {
          if (!latest.current.leaving) settleTo(null, 0)
        })
      })
    }
    const stopSwipe = () => {
      cancelAnimationFrame(leaveFrame)
      unhook()?.anim.cancel()
      if (drag?.kind === 'swipe') drag.kind = 'idle'
      if (offset !== 0 || swipe.get()) rest()
      delete scroller.dataset.swiping
    }
    swipe.stop = stopSwipe

    const startLive = (): LiveZoom | null => {
      const content = getContent()
      if (!content) return null
      grab()
      stopSwipe()
      // Cancel any in-flight discrete zoom animation so continuous pinch is immediately 1:1.
      for (const anim of content.getAnimations?.() ?? []) anim.cancel()
      const from = latest.current.zoom
      return { content, from, zoom: from, anchor: null, at: { x: 0, y: 0 } }
    }
    /** Draws `next` with the content point `anchor` under the surface point `at`. */
    const drawLive = (zoomed: LiveZoom, next: number, anchor: { x: number; y: number }, at: { x: number; y: number }) => {
      zoomed.zoom = next
      zoomed.at = at
      zoomed.content.style.transformOrigin = 'left top'
      zoomed.content.style.transform = next === 1 ? '' : `scale(${next})`
      scroller.scrollLeft = anchor.x * next - at.x
      scroller.scrollTop = anchor.y * next - at.y
    }
    const anchorAt = (zoomed: LiveZoom, at: { x: number; y: number }) => ({
      x: (scroller.scrollLeft + at.x) / zoomed.zoom,
      y: (scroller.scrollTop + at.y) / zoomed.zoom,
    })
    const commitLive = () => {
      window.clearTimeout(wheelZoomTimer)
      const zoomed = live
      live = null
      if (!zoomed) return
      const settled = zoomed.zoom < ZOOM_SNAP ? 1 : Math.round(zoomed.zoom * 100) / 100
      if (settled !== zoomed.zoom) drawLive(zoomed, settled, anchorAt(zoomed, zoomed.at), zoomed.at)
      if (settled === latest.current.zoom) return
      // The paged view corrects the scroll for a zoom change it did not see; this is put back after it.
      pending.current = { zoom: settled, left: scroller.scrollLeft, top: scroller.scrollTop }
      latest.current.onZoom(settled)
    }

    const pinchMetrics = () => {
      const [a, b] = [...pointers.values()]
      return { d: Math.hypot(a.x - b.x, a.y - b.y), mid: local((a.x + b.x) / 2, (a.y + b.y) / 2) }
    }

    const onPointerDown = (event: PointerEvent) => {
      if (event.pointerType === 'mouse' && event.button !== 0) return
      if (event.target instanceof Element && event.target.closest('button, a, input, textarea, select, [role="button"]')) {
        return
      }
      stopMomentum()
      grab()
      swallowClick = false
      pointers.set(event.pointerId, { x: event.clientX, y: event.clientY })
      if (pointers.size === 1) {
        drag = {
          id: event.pointerId,
          type: event.pointerType,
          kind: offset === 0 ? 'pending' : 'swipe',
          x0: event.clientX,
          y0: event.clientY,
          swipeOriginX: event.clientX,
          base: hasTurn(forwardAt(offset)) ? offset : pullOf(offset),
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
        live = live ?? startLive()
        if (!live) return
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
        const next = Math.min(latest.current.zoomMax, Math.max(1, (live.from * d) / pinch.d0))
        drawLive(live, next, live.anchor, mid)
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
        const room = overflow()
        const sideways = Math.abs(dx) > Math.abs(dy)
        if (sideways && !canScroll('x', -dx)) drag.kind = 'swipe'
        else if (drag.type === 'mouse' || latest.current.zoom > 1) drag.kind = room.x || room.y ? 'pan' : 'idle'
        else drag.kind = (sideways ? room.x : room.y) ? 'pan' : 'idle'
        if (drag.type === 'mouse' && drag.kind !== 'idle') {
          try {
            scroller.setPointerCapture(event.pointerId)
          } catch {
            // The pointer is already gone; the drag simply ends with it.
          }
          scroller.dataset.panning = 'true'
        }
        if (drag.kind === 'pan') {
          const content = getContent()
          for (const anim of content?.getAnimations?.() ?? []) anim.cancel()
          drag.x0 = event.clientX
          drag.y0 = event.clientY
          drag.left0 = scroller.scrollLeft
          drag.top0 = scroller.scrollTop
        } else if (drag.kind === 'swipe') {
          drag.swipeOriginX = drag.x0 + Math.sign(dx) * SLOP_PX
          for (const anim of getContent()?.getAnimations?.() ?? []) anim.cancel()
          // A page wider than the screen keeps the scroll it stands at.
          scroller.dataset.swiping = room.x ? 'wide' : 'true'
        }
        return
      }
      if (drag.kind === 'pan') {
        scroller.scrollLeft = drag.left0 - dx
        scroller.scrollTop = drag.top0 - dy
      } else if (drag.kind === 'swipe') {
        if (Math.hypot(dx, dy) >= SLOP_PX) swallowClick = true
        follow(drag.base + event.clientX - drag.swipeOriginX)
      }
    }

    const glide = (speed: { x: number; y: number }) => {
      if (Math.hypot(speed.x, speed.y) < MOMENTUM_MIN_PX_MS) return
      let vx = speed.x
      let vy = speed.y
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
        const allowed = forward ? latest.current.canTurnForward !== false : latest.current.canTurnBack !== false
        const far = Math.abs(dx) >= Math.min(SWIPE_MAX_PX, Math.max(SWIPE_MIN_PX, scroller.clientWidth * SWIPE_SHARE))
        const speed = velocity(ended.samples).x
        const flung = Math.abs(speed) >= FLING_PX_MS && Math.abs(dx) >= FLING_MIN_PX && Math.sign(speed) === Math.sign(dx)
        const committed = event.type === 'pointerup' && (far || flung) && Math.abs(dy) <= Math.abs(dx) * SWIPE_SLOPE
        if (committed && hasTurn(forward)) {
          stand(forward)
          settleTo(forward, speed)
        } else if (committed && allowed) leaveChapter(forward)
        else settleTo(null, speed)
        return
      }
      if (event.type !== 'pointerup') return
      if (ended.kind === 'pan' && ended.type !== 'mouse') {
        glide(velocity(ended.samples))
      }
    }

    const onClick = (event: MouseEvent) => {
      if (!swallowClick) return
      swallowClick = false
      event.stopPropagation()
      event.preventDefault()
    }

    const onWheel = (event: WheelEvent) => {
      const { dx, dy } = wheelPixels(event, scroller.clientHeight)
      if (event.ctrlKey) {
        // A trackpad pinch arrives as Ctrl+wheel.
        event.preventDefault()
        if (pinch) return
        live = live ?? startLive()
        if (!live) return
        const at = local(event.clientX, event.clientY)
        const step = Math.max(-WHEEL_ZOOM_STEP, Math.min(WHEEL_ZOOM_STEP, dy))
        const next = Math.min(latest.current.zoomMax, Math.max(1, live.zoom * Math.exp(-step / 100)))
        drawLive(live, next, anchorAt(live, at), at)
        window.clearTimeout(wheelZoomTimer)
        wheelZoomTimer = window.setTimeout(commitLive, WHEEL_ZOOM_COMMIT_MS)
        return
      }
      if (live) {
        event.preventDefault()
        return
      }
      stopMomentum()
      finish()
      const outcome = wheel.feed({ dx, dy, time: event.timeStamp, canScroll })
      if (outcome.kind === 'scroll') return
      event.preventDefault()
      if (outcome.kind !== 'turn') return
      const forward = outcome.axis === 'y' || !latest.current.rtl ? outcome.delta > 0 : outcome.delta < 0
      latest.current.onTurn(forward)
    }

    // Safari's own pinch zoom ignores touch-action on some versions.
    const onGesture = (event: Event) => event.preventDefault()
    // A drag the browser could not scroll still ends in a fling, and Chrome drops the next tap's click
    // to stop that fling. Taking the moves keeps it from starting one.
    const onTouchMove = (event: TouchEvent) => {
      if (event.cancelable) event.preventDefault()
    }

    scroller.addEventListener('pointerdown', onPointerDown)
    scroller.addEventListener('pointermove', onPointerMove)
    scroller.addEventListener('pointerup', onPointerEnd)
    scroller.addEventListener('pointercancel', onPointerEnd)
    scroller.addEventListener('click', onClick, true)
    scroller.addEventListener('wheel', onWheel, { passive: false })
    scroller.addEventListener('gesturestart', onGesture)
    scroller.addEventListener('touchmove', onTouchMove, { passive: false })
    return () => {
      stopMomentum()
      stopSwipe()
      swipe.stop = () => {}
      window.clearTimeout(wheelZoomTimer)
      delete scroller.dataset.gestures
      delete scroller.dataset.panning
      scroller.removeEventListener('pointerdown', onPointerDown)
      scroller.removeEventListener('pointermove', onPointerMove)
      scroller.removeEventListener('pointerup', onPointerEnd)
      scroller.removeEventListener('pointercancel', onPointerEnd)
      scroller.removeEventListener('click', onClick, true)
      scroller.removeEventListener('wheel', onWheel)
      scroller.removeEventListener('gesturestart', onGesture)
      scroller.removeEventListener('touchmove', onTouchMove)
    }
  }, [surface, enabled, swipe])

  useEffect(() => {
    if (!surface || !enabled) return
    if (zoom > 1) surface.dataset.zoomed = 'true'
    else delete surface.dataset.zoomed
    return () => {
      delete surface.dataset.zoomed
    }
  }, [surface, enabled, zoom])

  // Runs after the paged view's own layout effect for the same zoom change, so the scroll position
  // the pinch ended on wins over its correction.
  useLayoutEffect(() => {
    const ended = pending.current
    if (!ended || ended.zoom !== zoom) return
    pending.current = null
    if (!surface) return
    surface.scrollLeft = ended.left
    surface.scrollTop = ended.top
  }, [zoom, surface])

  return swipe
}
