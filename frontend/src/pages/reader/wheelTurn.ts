import { useEffect } from 'react'

const WHEEL_GAP_MS = 220
const WHEEL_TURN_PX = 40
const WHEEL_TAIL_PX = 3
const WHEEL_RESTART_PX = 12

export const ZOOM_SNAP = 1.05
export const WHEEL_ZOOM_STEP = 25
export const WHEEL_ZOOM_COMMIT_MS = 200

export const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value))
export const settleZoom = (zoom: number) => (zoom < ZOOM_SNAP ? 1 : Math.round(zoom * 100) / 100)
export const wheelZoomScale = (zoom: number, dy: number, max: number) =>
  clamp(zoom * Math.exp(-clamp(dy, -WHEEL_ZOOM_STEP, WHEEL_ZOOM_STEP) / 100), 1, max)

export function localPoint(el: HTMLElement, x: number, y: number) {
  const box = el.getBoundingClientRect()
  return { x: x - box.left, y: y - box.top }
}

export function cancelElementAnimations(el: HTMLElement | null | undefined) {
  for (const anim of el?.getAnimations?.() ?? []) anim.cancel()
}

export type EventSpec = readonly [EventTarget, string, EventListener, (AddEventListenerOptions | boolean)?]

export function listen(specs: readonly EventSpec[]) {
  for (const [target, type, fn, opts] of specs) target.addEventListener(type, fn, opts)
  return () => {
    for (const [target, type, fn, opts] of specs) {
      target.removeEventListener(type, fn, typeof opts === 'boolean' ? opts : opts?.capture)
    }
  }
}

export function useZoomedAttr(surface: HTMLElement | null, enabled: boolean, zoom: number) {
  useEffect(() => {
    if (!surface || !enabled) return
    if (zoom > 1) surface.dataset.zoomed = 'true'
    else delete surface.dataset.zoomed
    return () => {
      delete surface.dataset.zoomed
    }
  }, [surface, enabled, zoom])
}

export interface WheelInput {
  dx: number
  dy: number
  time: number
  canScroll: (axis: 'x' | 'y', delta: number) => boolean
}

export type WheelOutcome = { kind: 'scroll' } | { kind: 'swallow' } | { kind: 'turn'; axis: 'x' | 'y'; delta: number }

interface Gesture {
  axis: 'x' | 'y'
  last: number
  push: number
  scrolled: boolean
  turned: boolean
  floor: number
}

/** At most one page turn per wheel gesture; inertia after a turn is swallowed until the stream decays or pauses. */
export class WheelTurn {
  private gesture: Gesture | null = null

  reset() {
    this.gesture = null
  }

  feed({ dx, dy, time, canScroll }: WheelInput): WheelOutcome {
    const size = Math.max(Math.abs(dx), Math.abs(dy))
    let g = this.gesture
    const restarted = g?.turned && g.floor <= WHEEL_TAIL_PX && size >= WHEEL_RESTART_PX
    if (!g || time - g.last > WHEEL_GAP_MS || restarted) {
      g = { axis: Math.abs(dy) >= Math.abs(dx) ? 'y' : 'x', last: time, push: 0, scrolled: false, turned: false, floor: size }
      this.gesture = g
    }
    g.last = time
    g.floor = Math.min(g.floor, size)
    if (g.turned) return { kind: 'swallow' }
    const delta = g.axis === 'y' ? dy : dx
    if (delta === 0) return { kind: 'scroll' }
    if (canScroll(g.axis, delta)) {
      g.scrolled = true
      g.push = 0
      return { kind: 'scroll' }
    }
    if (g.scrolled) return { kind: 'scroll' }
    g.push = Math.sign(g.push) === Math.sign(delta) ? g.push + delta : delta
    if (Math.abs(g.push) < WHEEL_TURN_PX) return { kind: 'swallow' }
    g.turned = true
    g.floor = size
    return { kind: 'turn', axis: g.axis, delta: g.push }
  }
}

export function wheelPixels(event: WheelEvent, pageHeight: number): { dx: number; dy: number } {
  const unit = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? pageHeight : 1
  return { dx: event.deltaX * unit, dy: event.deltaY * unit }
}
