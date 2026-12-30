import type { CSSProperties } from 'react'
import { BadgeGlyph, fillingStyle } from './AchievementBadge'

const GRAINS = 12
const RING = 2 * Math.PI * 56

/**
 * A badge as a slice of maki: the filling is its tier, the ring in the seaweed is the way to the next one.
 * Not earned, it is a plain slice. The name stands beside it, so it says nothing itself. From 32 px up;
 * under that `AchievementBadge` draws the filling alone.
 */
export function BadgeSlice({
  icon,
  tier,
  earned,
  ring,
  size,
}: {
  icon: string
  tier: number
  earned: boolean
  /** 0 to 1. */
  ring: number
  size: number
}) {
  return (
    <span
      className="badge-slice"
      data-plain={!earned || undefined}
      style={{ ...fillingStyle(tier), width: size, height: size } as CSSProperties}
      aria-hidden
    >
      <svg viewBox="0 0 132 132" width={size} height={size}>
        <circle className="badge-nori" cx="66" cy="66" r="64" />
        <circle className="badge-track" cx="66" cy="66" r="56" />
        {ring > 0 && (
          <circle
            className="badge-ring"
            cx="66"
            cy="66"
            r="56"
            strokeDasharray={`${Math.min(1, ring) * RING} ${RING}`}
            transform="rotate(-90 66 66)"
          />
        )}
        <circle className="badge-rice" cx="66" cy="66" r="49" />
        {Array.from({ length: GRAINS }, (_, i) => (
          <ellipse
            key={i}
            className="badge-grain"
            cx="66"
            cy="25"
            rx="5.4"
            ry="3.2"
            transform={`rotate(${(360 / GRAINS) * i} 66 66)`}
          />
        ))}
        <circle className="badge-core" cx="66" cy="66" r="31" />
      </svg>
      <BadgeGlyph icon={icon} size={Math.round(size * 0.27)} />
    </span>
  )
}
