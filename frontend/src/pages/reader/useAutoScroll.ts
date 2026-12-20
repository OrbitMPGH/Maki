import { useCallback, useEffect, useRef, useState } from 'react'
import { markProgrammaticScroll } from './useReadingClock'

export const AUTO_SCROLL_MIN = 1
export const AUTO_SCROLL_MAX = 10
const DEFAULT_LEVEL = 5
const LEVEL_KEY = 'maki-reader-autoscroll-speed'
const SLOWEST = 1 / 30
const STEP = Math.pow(10, 1 / (AUTO_SCROLL_MAX - AUTO_SCROLL_MIN))
const screensPerSecond = (level: number) => SLOWEST * Math.pow(STEP, level - AUTO_SCROLL_MIN)
const EXTERNAL_HOLD_MS = 900
const DRIFT_PX = 3
const END_DWELL_SHARE = 0.8
const clampLevel = (level: number) => Math.min(AUTO_SCROLL_MAX, Math.max(AUTO_SCROLL_MIN, Math.round(level)))

function storedLevel(): number {
  try { const stored = Number(localStorage.getItem(LEVEL_KEY)); return Number.isFinite(stored) && stored > 0 ? clampLevel(stored) : DEFAULT_LEVEL } catch { return DEFAULT_LEVEL }
}

export function useAutoScrollLevel(): [number, (level: number) => void] {
  const [level, setLevel] = useState(storedLevel)
  const set = useCallback((next: number) => {
    const value = clampLevel(next)
    setLevel(value)
    try { localStorage.setItem(LEVEL_KEY, String(value)) } catch {
    }
  }, [])
  return [level, set]
}

export function useAutoScroll(scroller: HTMLElement | null, running: boolean, level: number, onEnd: () => void) {
  const onEndRef = useRef(onEnd)
  onEndRef.current = onEnd
  const levelRef = useRef(level)
  levelRef.current = level
  useEffect(() => {
    if (!scroller || !running) return
    let frame = 0
    let last = performance.now()
    let pos = scroller.scrollTop
    let heldUntil = 0
    let touching = false
    let endSince = 0
    const tick = (now: number) => {
      frame = requestAnimationFrame(tick)
      const dt = Math.min(0.1, (now - last) / 1000)
      last = now
      if (Math.abs(scroller.scrollTop - pos) > DRIFT_PX) { pos = scroller.scrollTop; heldUntil = now + EXTERNAL_HOLD_MS }
      if (touching || now < heldUntil || document.hidden) { endSince = 0; return }
      const speed = screensPerSecond(levelRef.current)
      const max = scroller.scrollHeight - scroller.clientHeight
      if (pos >= max - 1) {
        if (endSince === 0) endSince = now
        if (now - endSince >= (END_DWELL_SHARE / speed) * 1000) { endSince = now; onEndRef.current() }
        return
      }
      endSince = 0
      pos = Math.min(max, pos + scroller.clientHeight * speed * dt)
      markProgrammaticScroll()
      scroller.scrollTop = pos
    }
    const onTouchStart = () => { touching = true }
    const onTouchEnd = (event: TouchEvent) => {
      if (event.touches.length > 0) return
      touching = false
      heldUntil = performance.now() + EXTERNAL_HOLD_MS
    }
    frame = requestAnimationFrame(tick)
    scroller.addEventListener('touchstart', onTouchStart, { passive: true })
    scroller.addEventListener('touchend', onTouchEnd, { passive: true })
    scroller.addEventListener('touchcancel', onTouchEnd, { passive: true })
    return () => {
      cancelAnimationFrame(frame)
      scroller.removeEventListener('touchstart', onTouchStart)
      scroller.removeEventListener('touchend', onTouchEnd)
      scroller.removeEventListener('touchcancel', onTouchEnd)
    }
  }, [scroller, running])
}
