import { useCallback, useEffect, useMemo, useRef } from 'react'

const TICK_MS = 5000
export const IDLE_MS = 300_000
export const ACTIVITY_EVENTS = ['pointerdown', 'pointermove', 'keydown', 'wheel', 'scroll', 'touchstart']
let lastProgrammaticScroll = 0

export function markProgrammaticScroll() { lastProgrammaticScroll = performance.now() }

export function isProgrammaticScroll(event: Event) { return event.type === 'scroll' && performance.now() - lastProgrammaticScroll < 120 }
export interface ReadingClock { take: () => number; pending: () => number }

export function useReadingClock(enabled: boolean, paused = false, autoScrolling = false): ReadingClock {
  const millis = useRef(0)
  const lastActivity = useRef(Date.now())
  const lastAccrual = useRef(Date.now())
  const running = useRef(false)
  const active = useRef(false)
  const pausedRef = useRef(paused)
  const autoRef = useRef(autoScrolling)
  const accrue = useCallback(() => {
    const now = Date.now()
    const elapsed = now - lastAccrual.current
    lastAccrual.current = now
    if (running.current && active.current && !pausedRef.current && (autoRef.current || now - lastActivity.current < IDLE_MS)) { millis.current += Math.min(elapsed, TICK_MS) }
  }, [])
  useEffect(() => {
    if (pausedRef.current === paused) return
    accrue()
    pausedRef.current = paused
    lastAccrual.current = Date.now()
  }, [paused, accrue])
  useEffect(() => {
    if (autoRef.current === autoScrolling) return
    accrue()
    autoRef.current = autoScrolling
    lastActivity.current = Date.now()
  }, [autoScrolling, accrue])
  useEffect(() => {
    if (!enabled) return
    const poke = (event?: Event) => {
      if (event && isProgrammaticScroll(event)) return
      lastActivity.current = Date.now()
    }
    const events = ACTIVITY_EVENTS
    for (const name of events) { window.addEventListener(name, poke, { capture: true, passive: true }) }
    poke()
    lastAccrual.current = Date.now()
    running.current = true
    active.current = document.visibilityState === 'visible' && document.hasFocus()
    const syncAttention = () => {
      const nextActive = document.visibilityState === 'visible' && document.hasFocus()
      if (active.current === nextActive) return
      if (active.current) { accrue(); active.current = false } else { lastAccrual.current = Date.now(); active.current = true }
    }
    document.addEventListener('visibilitychange', syncAttention)
    window.addEventListener('blur', syncAttention)
    window.addEventListener('focus', syncAttention)
    const timer = setInterval(accrue, TICK_MS)
    return () => {
      accrue()
      running.current = false
      active.current = false
      clearInterval(timer)
      document.removeEventListener('visibilitychange', syncAttention)
      window.removeEventListener('blur', syncAttention)
      window.removeEventListener('focus', syncAttention)
      for (const name of events) { window.removeEventListener(name, poke, { capture: true }) }
    }
  }, [enabled, accrue])
  return useMemo(
    () => ({
      take: () => { accrue(); const seconds = Math.floor(millis.current / 1000); millis.current -= seconds * 1000; return seconds },
      pending: () => { accrue(); return Math.floor(millis.current / 1000) },
    }),
    [accrue],
  )
}
