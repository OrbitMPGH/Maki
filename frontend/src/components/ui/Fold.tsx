import { useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/**
 * Opens to its height and closes from it, so the page below slides instead of jumping. Its space below is its own
 * padding, or `gap`: the margin what follows only has while this stands.
 */
export function Fold({
  moves,
  closing,
  gap,
  className,
  children,
}: {
  /** It comes while the page is being looked at, and not with it. */
  moves: boolean
  closing: boolean
  gap?: string
  className?: string
  children: ReactNode
}) {
  const ref = useRef<HTMLDivElement>(null)
  const [enters] = useState(moves)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el || !(enters || closing) || reduceMotion()) return
    const gone = { height: '0px', paddingBottom: '0px', opacity: '0', ...(gap && { marginBottom: `calc(-1 * ${gap})` }) }
    const open = {
      height: `${el.offsetHeight}px`,
      paddingBottom: getComputedStyle(el).paddingBottom,
      opacity: '1',
      ...(gap && { marginBottom: '0px' }),
    }
    el.style.overflow = 'clip'
    const run = el.animate(closing ? [open, gone] : [gone, open], {
      duration: pacedMs(closing ? DUR.fast : DUR.slide),
      easing: EASE_MOVE_CSS,
      fill: closing ? 'forwards' : 'none',
    })
    run.onfinish = () => {
      if (!closing) el.style.overflow = ''
    }
    return () => {
      run.cancel()
      el.style.overflow = ''
    }
  }, [closing, enters, gap])
  return (
    <div ref={ref} className={className}>
      {children}
    </div>
  )
}
