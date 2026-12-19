import { ThemeIcon } from '@mantine/core'
import {
  IconArmchair, IconBook, IconCalendar, IconCheck, IconClock, IconCompass, IconConfetti,
  IconDownload, IconFlag, IconFlame, IconGhost, IconHelpHexagon, IconLibrary, IconMoon,
  IconMoonStars, IconMountain, IconPlant, IconSunrise, IconWorld, type Icon,
} from '../../lib/icons'

const ICONS: Record<string, Icon> = {
  book: IconBook, clock: IconClock, flag: IconFlag, compass: IconCompass, calendar: IconCalendar,
  flame: IconFlame, sparkle: IconPlant, moon: IconMoon, sofa: IconArmchair, mountain: IconMountain,
  check: IconCheck, globe: IconWorld, owl: IconMoonStars, sunrise: IconSunrise, ghost: IconGhost,
  confetti: IconConfetti, library: IconLibrary, download: IconDownload,
}

const TIER_COLORS = [
  'var(--tier-1)', 'var(--tier-2)', 'var(--tier-3)',
  'var(--tier-4)', 'var(--tier-5)', 'var(--tier-6)',
]

export function tierColor(tier: number): string {
  return TIER_COLORS[Math.min(Math.max(tier, 1), TIER_COLORS.length) - 1]
}

export function AchievementBadge({ icon, tier, earned = true, size = 'sm' }: {
  icon: string; tier: number; earned?: boolean; size?: 'sm' | 'md'
}) {
  const Glyph = ICONS[icon] ?? IconHelpHexagon
  return (
    <ThemeIcon size={size} radius="xl" variant={earned ? 'light' : 'default'} color={earned ? tierColor(tier) : 'var(--neutral)'}>
      <Glyph size={16} />
    </ThemeIcon>
  )
}
