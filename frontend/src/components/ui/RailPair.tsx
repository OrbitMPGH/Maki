import '../../styles/rails.css'
import type { ReactNode } from 'react'
import { SharedRow, useRailPairs, type Held } from './railPairs'

/**
 * Two rails, on one row when the first holds one or two titles, else each on its own. The first takes
 * what its wide cards need and the second the rest; both come in reading order either way. A page of
 * many sections hands its numbers to `LayoutEditSurface` instead, which pairs them the same way.
 */
export function RailPair({
  first,
  second,
  holds,
}: {
  first: ReactNode
  second: ReactNode
  /** What each holds, once both are known; `undefined` until then. A side that is null never shares. */
  holds: [Held | null, Held | null] | undefined
}) {
  const roleOf = useRailPairs(KEYS, holds && { first: holds[0] ?? undefined, second: holds[1] ?? undefined })
  const shared = roleOf('first') === 'first'
  return (
    <div className="rail-pair" data-shared={shared || undefined}>
      <div className="rail-pair-side">
        <SharedRow value={shared}>{first}</SharedRow>
      </div>
      <div className="rail-pair-side">{second}</div>
    </div>
  )
}

const KEYS = ['first', 'second'] as const
