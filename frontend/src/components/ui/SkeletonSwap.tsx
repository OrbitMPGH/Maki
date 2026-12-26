import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/**
 * Content taking its skeleton's place: it fades in over the skeleton, and the box goes from the old
 * height to its own instead of jumping. Content that is there on the first render does neither.
 *
 * `on` is anything else that changes the height with one answer, such as the data itself after a
 * Retry; the box then only grows or shrinks.
 */
export function SkeletonSwap({
  loading,
  skeleton,
  on,
  className,
  children,
}: {
  loading: boolean
  skeleton: ReactNode
  on?: unknown
  className?: string
  children: ReactNode
}) {
  const box = useRef<HTMLDivElement>(null)
  // The height last painted, which the layout effect below reads before the observer sees the new one.
  const painted = useRef(0)
  const [wasLoading, setWasLoading] = useState(loading)
  const [swapping, setSwapping] = useState(false)
  if (loading !== wasLoading) {
    setWasLoading(loading)
    setSwapping(!loading)
  }

  useEffect(() => {
    const el = box.current
    if (!el) return
    const observer = new ResizeObserver(() => {
      painted.current = el.offsetHeight
    })
    observer.observe(el)
    return () => observer.disconnect()
  }, [])

  useLayoutEffect(() => {
    const el = box.current
    const from = painted.current
    if (!el || from === 0 || reduceMotion()) return
    const to = el.offsetHeight
    // Taller than a screen, it opens at once and only fades.
    if (to === from || Math.abs(to - from) > window.innerHeight) return
    const rows = to > from ? [`${from / to}fr`, '1fr'] : [`minmax(${from}px, 1fr)`, `minmax(${to}px, 1fr)`]
    const animation = el.animate(
      { gridTemplateRows: rows, overflow: ['clip', 'clip'] },
      { duration: pacedMs(DUR.medium), easing: EASE_MOVE_CSS },
    )
    return () => animation.cancel()
  }, [loading, on])

  useEffect(() => {
    if (!swapping) return
    let current = true
    // The fade itself, not a timer: a long list can take longer to paint than the fade lasts.
    const fades = box.current?.firstElementChild?.getAnimations() ?? []
    void Promise.allSettled(fades.map((fade) => fade.finished)).then(() => {
      if (current) setSwapping(false)
    })
    return () => {
      current = false
    }
  }, [swapping])

  return (
    <div ref={box} className={className ? `skeleton-swap ${className}` : 'skeleton-swap'}>
      <div className={swapping ? 'mv-fade' : undefined}>{loading ? skeleton : children}</div>
      {swapping && (
        <div className="skeleton-swap-old mv-fade-out" aria-hidden inert>
          {skeleton}
        </div>
      )}
    </div>
  )
}
