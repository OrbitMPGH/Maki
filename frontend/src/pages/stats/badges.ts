import { plural, t } from '@lingui/core/macro'
import type { Achievement } from '../../api/hooks'
import { formatLongMonthYear, formatNumber, formatReadingTime, formatRecentDate } from '../../format'

/** The tier floor the achievement is currently graded from: 0 until the first tier is earned. */
function achievementFloor(achievement: Achievement): number {
  return achievement.tier > 0 ? achievement.tiers[achievement.tier - 1] : 0
}

/** 0..1 through the current tier. 1 for a maxed-out achievement (no next threshold). */
function achievementFraction(achievement: Achievement): number {
  if (achievement.nextThreshold === null) return 1
  const floor = achievementFloor(achievement)
  const span = achievement.nextThreshold - floor
  return span <= 0 ? 1 : Math.min(1, Math.max(0, (achievement.value - floor) / span))
}

/** The ring of its slice, as long as the bar that says the same: read of what the next tier needs. */
export function badgeRing({ value, nextThreshold }: Achievement): number {
  return nextThreshold === null ? 1 : value / Math.max(1, nextThreshold)
}

/** The badges with tiers that are nearest to their next one, nearest first. One nothing was done for is left out. */
export function closestBadges(achievements: Achievement[], count: number): Achievement[] {
  return achievements
    .filter((a) => a.graded && a.nextThreshold !== null && achievementFraction(a) > 0)
    .sort((a, b) => achievementFraction(b) - achievementFraction(a))
    .slice(0, count)
}

/** Newest first. One earned by its number alone, before the server wrote the day down, is the newest there is. */
export function newestFirst(achievements: Achievement[]): Achievement[] {
  const at = (a: Achievement) => (a.unlockedAt ? Date.parse(a.unlockedAt) : Infinity)
  return achievements.filter((a) => a.tier > 0).sort((a, b) => (at(a) === at(b) ? 0 : at(b) - at(a)))
}

/**
 * Whether more than half of these days are the same one. Maki counts what somebody had already read in one
 * go, on the first day it looks, and then that day says nothing about any of them.
 */
export function onOneDay(days: (string | null | undefined)[]): boolean {
  const count = new Map<string, number>()
  let all = 0
  for (const day of days) {
    if (!day) continue
    all++
    const key = new Date(day).toDateString()
    count.set(key, (count.get(key) ?? 0) + 1)
  }
  return all > 1 && Math.max(...count.values()) * 2 > all
}

/** The month alone where a day would be made up. "15 Sep" or "September 2026". */
export function badgeDay(day: string, monthOnly: boolean): string {
  const at = new Date(day)
  return monthOnly ? formatLongMonthYear(at.getFullYear(), at.getMonth() + 1) : formatRecentDate(day)
}

/** What the badge counts, with its unit: "750 chapters", "50h". One this build has no unit for is a bare number. */
export function badgeAmount({ key }: Pick<Achievement, 'key'>, value: number): string {
  switch (key) {
    case 'marathoner':
      return formatReadingTime(value)
    case 'reader':
    case 'archivist':
      return plural(value, { one: '# chapter', other: '# chapters' })
    case 'completionist':
    case 'librarian':
      return plural(value, { one: '# series', other: '# series' })
    case 'explorer':
      return plural(value, { one: '# genre', other: '# genres' })
    case 'regular':
    case 'unbroken':
      return plural(value, { one: '# day', other: '# days' })
    default:
      return formatNumber(value)
  }
}

/** "75 chapters to Platinum". Null at the top, and for a badge without tiers. */
export function toNextTier(achievement: Achievement): string | null {
  if (achievement.nextThreshold === null || !achievement.graded) return null
  const amount = badgeAmount(achievement, achievement.nextThreshold - achievement.value)
  const tier = achievement.tierNames?.[achievement.tier]
  return tier ? t`${amount} to ${tier}` : t`${amount} to go`
}
