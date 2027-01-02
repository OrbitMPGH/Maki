import '../../styles/series-ending.css'
import { useLayoutEffect, useRef, type ReactNode } from 'react'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { ProgressBar } from '../ui/ProgressBar'
import { progressLength } from '../ui/progressLength'

/** How long the new part of the bar stays lit, from the start of the movement. */
const LIT = 0.9

/**
 * The Read bar. With `from` it fills from there to `value`, and the part that is new stays lit for a
 * moment. It must have been drawn at `from` before, since it is the bar's own width that moves.
 */
export function ReadBar({
  value,
  max,
  from = null,
  size,
  className,
}: {
  value: number
  max: number
  from?: number | null
  size?: number
  className?: string
}) {
  const lit = useRef<HTMLSpanElement>(null)
  const start = from === null ? 0 : progressLength(from, max)
  const share = from === null ? 0 : progressLength(value, max) - start
  const shown = share > 0
  useLayoutEffect(() => {
    const el = lit.current
    if (!shown || !el) return
    const grow = el.animate([{ width: 0 }, { width: `${share}%` }], { duration: pacedMs(DUR.slow), easing: EASE_MOVE_CSS })
    const fade = el.animate([{}, { opacity: 0 }], {
      delay: pacedMs(LIT),
      duration: pacedMs(DUR.medium),
      easing: EASE_MOVE_CSS,
      fill: 'forwards',
    })
    return () => {
      grow.cancel()
      fade.cancel()
    }
  }, [shown, share])
  return (
    <span className={className ? `read-bar ${className}` : 'read-bar'}>
      <ProgressBar kind="read" value={value} max={max} size={size} />
      {shown && (
        <span className="read-bar-lit" ref={lit} style={{ insetInlineStart: `${start}%`, width: `${share}%` }} aria-hidden />
      )}
    </span>
  )
}

/** A text that changes once: the old one fades where it stands while the new one rises in its place. */
export function SwapText({ old, late, children }: { old: ReactNode | null; late?: boolean; children: ReactNode }) {
  if (old === null || old === children) return children
  return (
    <span className="swap-text" data-late={late || undefined}>
      <span className="mv-fade-out" aria-hidden>
        {old}
      </span>
      <span className="mv-rise">{children}</span>
    </span>
  )
}
