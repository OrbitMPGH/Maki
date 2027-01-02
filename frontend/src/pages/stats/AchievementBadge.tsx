import type { CSSProperties } from 'react'
import {
  IconArmchair,
  IconBook,
  IconCalendar,
  IconCheck,
  IconClock,
  IconCompass,
  IconConfetti,
  IconDownload,
  IconFlag,
  IconFlame,
  IconGhost,
  IconHelpHexagon,
  IconLibrary,
  IconMoon,
  IconMoonStars,
  IconMountain,
  IconPlant,
  IconSunrise,
  IconWorld,
  type Icon,
} from '../../lib/icons'

/** Server icon keys (`AchievementCatalog.cs`) mapped to the closest Phosphor glyph. No literal owl icon
 * exists, so night-owl borrows the starry moon instead. */
const ICONS: Record<string, Icon> = {
  book: IconBook,
  clock: IconClock,
  flag: IconFlag,
  compass: IconCompass,
  calendar: IconCalendar,
  flame: IconFlame,
  sparkle: IconPlant,
  moon: IconMoon,
  sofa: IconArmchair,
  mountain: IconMountain,
  check: IconCheck,
  globe: IconWorld,
  owl: IconMoonStars,
  sunrise: IconSunrise,
  ghost: IconGhost,
  confetti: IconConfetti,
  library: IconLibrary,
  download: IconDownload,
}

/** The icon of a badge, by the key the server names it with. */
export function BadgeGlyph({ icon, size }: { icon: string; size: number }) {
  const Glyph = ICONS[icon] ?? IconHelpHexagon
  return <Glyph size={size} aria-hidden />
}

const FILLINGS = 6

/** The filling of a tier and the ink on it. Tier 0, a badge without tiers, has the first one. */
export function fillingStyle(tier: number): CSSProperties {
  const n = Math.min(Math.max(tier, 1), FILLINGS)
  return { '--filling': `var(--filling-${n})`, '--on-filling': n === FILLINGS ? 'var(--filling-6-on)' : 'var(--filling-on)' } as CSSProperties
}

const SIZES = { sm: { box: 22, glyph: 14 }, md: { box: 28, glyph: 18 } }

/**
 * A badge where there is no room for its slice (`BadgeSlice`): only the filling, with its icon. Stats, the
 * bell and the reader's toast share it.
 */
export function AchievementBadge({
  icon,
  tier,
  earned = true,
  size = 'sm',
}: {
  icon: string
  tier: number
  earned?: boolean
  size?: 'sm' | 'md'
}) {
  const { box, glyph } = SIZES[size]
  return (
    <span className="badge-filling" data-plain={!earned || undefined} style={{ ...fillingStyle(tier), width: box, height: box }}>
      <BadgeGlyph icon={icon} size={glyph} />
    </span>
  )
}
