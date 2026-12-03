import { useCallback, useEffect, useMemo, useRef } from 'react'

/** How often the accumulator wakes up. Also the largest slice any single accrual may add. */
const TICK_MS = 5000

/**
 * No pointer, key, wheel or scroll event for this long and the clock stops, even with the tab
 * visible and focused. Generous on purpose: the visibility and focus gates already catch walking
 * away from the browser, and this only has to catch walking away from a focused window, so the
 * cost of a slow reader on a dense page being cut off is worse than five idle minutes counted.
 */
export const IDLE_MS = 300_000

/**
 * Capture phase: the reader stops some of these from bubbling (tap zones, the page strip), and a
 * page turn is exactly the signal that says somebody is still there. `keydown` matters most,
 * since plenty of people read a whole volume on the arrow keys without touching the mouse.
 */
export const ACTIVITY_EVENTS = ['pointerdown', 'pointermove', 'keydown', 'wheel', 'scroll', 'touchstart']

let lastProgrammaticScroll = 0

/** Auto-scroll calls this just before moving the strip, so the scroll event it causes is not read as someone being there. */
export function markProgrammaticScroll() {
  lastProgrammaticScroll = performance.now()
}

/** True for a scroll event that the auto-scroller itself caused; every other event counts as activity. */
export function isProgrammaticScroll(event: Event) {
  return event.type === 'scroll' && performance.now() - lastProgrammaticScroll < 120
}

export interface ReadingClock {
  /** Whole seconds accumulated since the last take, consumed. Sub-second remainder is kept. */
  take: () => number
  /** Whole seconds waiting to be reported, without consuming them. */
  pending: () => number
}

/**
 * Measures how long the reader is actually being read, in the only place that can know: the
 * client. The server sees a page request and cannot tell reading from a tab left open overnight,
 * so time is counted here — visible, focused and not idle — and reported to the server as deltas.
 *
 * `enabled` follows the same gate as the position writer, so an incognito sitting is not timed
 * either. Whatever is banked when it flips off stays banked and is simply never sent.
 *
 * `paused` stops the count without ending the sitting, for a sheet that covers the page (typing a
 * note counts as activity, but nobody is looking at a page).
 *
 * `autoScrolling` counts as activity for as long as it is true: hands-free reading sends no input.
 */
export function useReadingClock(enabled: boolean, paused = false, autoScrolling = false): ReadingClock {
  const millis = useRef(0)
  const lastActivity = useRef(Date.now())
  const lastAccrual = useRef(Date.now())
  const running = useRef(false)
  const active = useRef(false)
  const pausedRef = useRef(paused)
  const autoRef = useRef(autoScrolling)

  /**
   * Credits the stretch since the last accrual, if it was spent reading. Both the timer and the
   * readers below call this, which is what makes a chapter change exact: leaving is nearly always
   * mid-interval, and crediting only on the tick dropped a couple of seconds every time — for a
   * keyboard reader, on every single chapter.
   */
  const accrue = useCallback(() => {
    const now = Date.now()
    const elapsed = now - lastAccrual.current
    lastAccrual.current = now

    // A stretch that arrives late (a throttled background timer, a sleeping laptop) is worth at
    // most one interval: the gap is time the machine was not showing anybody a page.
    if (
      running.current &&
      active.current &&
      !pausedRef.current &&
      (autoRef.current || now - lastActivity.current < IDLE_MS)
    ) {
      millis.current += Math.min(elapsed, TICK_MS)
    }
  }, [])

  // Credit what came before the change under the old state, then start a clean interval.
  useEffect(() => {
    if (pausedRef.current === paused) return
    accrue()
    pausedRef.current = paused
    lastAccrual.current = Date.now()
  }, [paused, accrue])

  // The idle stretch starts when auto-scroll stops, not at the last input before it started.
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
    for (const name of events) {
      window.addEventListener(name, poke, { capture: true, passive: true })
    }

    poke()
    lastAccrual.current = Date.now()
    running.current = true
    active.current = document.visibilityState === 'visible' && document.hasFocus()

    const syncAttention = () => {
      const nextActive = document.visibilityState === 'visible' && document.hasFocus()
      if (active.current === nextActive) return

      if (active.current) {
        // Bank the foreground part of the current interval before pausing. `accrue` deliberately
        // trusts this transition state because blur/visibility events fire after the browser has
        // already changed hasFocus()/visibilityState.
        accrue()
        active.current = false
      } else {
        // Start a fresh interval on return so time spent in another tab, window or a minimized
        // browser can never be included, even when both transitions happen between timer ticks.
        lastAccrual.current = Date.now()
        active.current = true
      }
    }

    document.addEventListener('visibilitychange', syncAttention)
    window.addEventListener('blur', syncAttention)
    window.addEventListener('focus', syncAttention)
    const timer = setInterval(accrue, TICK_MS)

    return () => {
      // Credit the part-interval before going quiet. Tracking flips off on every chapter change,
      // and this cleanup runs before the progress hook's flush, so what it credits still goes out
      // on that write rather than being stranded.
      accrue()
      running.current = false
      active.current = false
      clearInterval(timer)
      document.removeEventListener('visibilitychange', syncAttention)
      window.removeEventListener('blur', syncAttention)
      window.removeEventListener('focus', syncAttention)
      for (const name of events) {
        window.removeEventListener(name, poke, { capture: true })
      }
    }
  }, [enabled, accrue])

  return useMemo(
    () => ({
      take: () => {
        accrue()
        const seconds = Math.floor(millis.current / 1000)
        millis.current -= seconds * 1000
        return seconds
      },
      pending: () => {
        accrue()
        return Math.floor(millis.current / 1000)
      },
    }),
    [accrue],
  )
}
