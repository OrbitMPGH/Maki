import type { CSSProperties } from 'react'
import { progressLength } from './progressLength'

/**
 * What the bar measures, which is all its colour says:
 * - `read`: what you have read, or how things compare on Stats and Your taste (your accent)
 * - `disk`: what is on disk (green, from the first file), or has been finished
 * - `waiting`: wanted and not here yet (amber)
 * - `working`: something running now (blue, with moving stripes)
 * - `share`: a part of something nobody has to act on (neutral)
 */
export type ProgressKind = 'read' | 'disk' | 'waiting' | 'working' | 'share'

/**
 * The app's one progress bar. Its length is `value` over `max`, the number printed with it.
 * Plain spans rather than Mantine's Progress, because the library mounts one per cover.
 */
export function ProgressBar({
  kind,
  value,
  max = 100,
  rest = 0,
  moving = kind === 'working',
  tone,
  size,
  label,
  className,
  style,
}: {
  kind: ProgressKind
  /** Null while nothing is counted yet: the bar sweeps and claims no value. */
  value: number | null
  max?: number
  /**
   * A second stretch after the first, on the same scale: wanted chapters not here yet on a `disk`
   * bar (amber), chapters on disk and unread on a `read` bar (pale).
   */
  rest?: number
  /** Whether a `working` bar's stripes move. Off while the work is queued or paused. */
  moving?: boolean
  /** A state that outranks the kind's colour. */
  tone?: 'danger' | 'warn' | 'anime'
  /** Height in px. The stylesheet's 5px when left out. */
  size?: number
  /**
   * Names the bar for a screen reader. Leave it out when the bar's number is printed beside it: the
   * bar is then decoration and hidden.
   */
  label?: string
  className?: string
  style?: CSSProperties
}) {
  const length = value === null ? 0 : progressLength(value, max)
  const restLength = value === null ? 0 : Math.min(100 - length, progressLength(rest, max))
  return (
    <span
      className={className ? `progress-bar ${className}` : 'progress-bar'}
      data-kind={kind}
      data-tone={tone}
      data-moving={(moving && value !== null) || undefined}
      data-indeterminate={value === null || undefined}
      style={size === undefined ? style : { height: size, ...style }}
      {...(label === undefined
        ? { 'aria-hidden': true }
        : {
            role: 'progressbar',
            'aria-label': label,
            ...(value !== null && {
              'aria-valuemin': 0,
              'aria-valuemax': max,
              'aria-valuenow': Math.round(Math.min(Math.max(value, 0), max)),
            }),
          })}
    >
      <span className="progress-bar-fill" style={{ width: `${length}%` }} />
      {restLength > 0 && <span className="progress-bar-rest" style={{ width: `${restLength}%` }} />}
    </span>
  )
}
