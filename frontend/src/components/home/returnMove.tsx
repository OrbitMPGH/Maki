import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { peekReturn, useReturn } from '../../lib/shownProgress'

/** What lands later than this after the reader was left just stands there. */
const LATE_MS = 8000

/**
 * Coming back to Home from a chapter of `seriesId`: calls `move` once with the value this part showed
 * before, as soon as it draws another one. Until then the old one stands. Any other change, and one of
 * a card that another series took over, just happens.
 */
export function useReturnMove<T>(seriesId: number | undefined, now: T, move: (from: T) => void): void {
  const back = useReturn(seriesId, true)
  const last = useRef({ seriesId, now })
  // Home stays in memory behind the reader and its effects don't run there, so this holds what was last seen.
  useLayoutEffect(() => {
    const before = last.current
    last.current = { seriesId, now }
    if (before.seriesId !== seriesId || Object.is(before.now, now) || reduceMotion()) return
    if (back ?? peekReturn(seriesId, true)) move(before.now)
  })
  useEffect(() => {
    if (!back) return
    const timer = setTimeout(back.done, LATE_MS)
    return () => clearTimeout(timer)
  }, [back])
}

/** Fills a `ProgressBar` from where it stood. Both ends in percent. */
export function fillFrom(bar: Element | null | undefined, from: number, to: number, delay = 0): void {
  bar?.querySelector('.progress-bar-fill')?.animate(
    { width: [`${from}%`, `${to}%`] },
    { duration: pacedMs(DUR.slow), delay: pacedMs(delay), easing: EASE_MOVE_CSS, fill: 'backwards' },
  )
}

/** Words that fade into their successor on the way back from the reader. */
export function ReturnText({ seriesId, text }: { seriesId: number | undefined; text: string }) {
  const [was, setWas] = useState<string | null>(null)
  useReturnMove(seriesId, text, setWas)
  useEffect(() => {
    if (was === null) return
    const timer = setTimeout(() => setWas(null), pacedMs(DUR.medium))
    return () => clearTimeout(timer)
  }, [was])
  if (was === null) return text
  return (
    <span className="return-text">
      <span className="mv-fade-out" aria-hidden>
        {was}
      </span>
      <span className="mv-fade">{text}</span>
    </span>
  )
}
