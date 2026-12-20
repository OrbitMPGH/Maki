import { Badge, Group, Progress, SimpleGrid, Stack, Text } from '@mantine/core'
import { IconBook, IconBooks, IconLock } from '../../lib/icons'
import { AchievementBadge, tierColor } from './AchievementBadge'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { Trans, useLingui } from '@lingui/react/macro'
import type { Achievement } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { formatNumber, formatReadingTime } from '../../format'
import { Tooltip } from '../../components/ui/Tooltip'

const TIER_SOFT_COLORS = ['var(--tier-1-soft)', 'var(--tier-2-soft)', 'var(--tier-3-soft)', 'var(--tier-4-soft)', 'var(--tier-5-soft)', 'var(--tier-6-soft)']

function tierTextColor(tier: number): string { return `color-mix(in srgb, ${tierColor(tier)} 65%, var(--ink-hi))` }

function tierSoftColor(tier: number): string { return TIER_SOFT_COLORS[Math.min(Math.max(tier, 1), TIER_SOFT_COLORS.length) - 1] }

export function formatAchievementValue(achievement: Achievement, value: number): string {
  if (achievement.key === 'marathoner') { return formatReadingTime(value) }
  return formatNumber(value)
}
const formatValue = formatAchievementValue

export function achievementFloor(achievement: Achievement): number { return achievement.tier > 0 ? achievement.tiers[achievement.tier - 1] : 0 }

export function achievementFraction(achievement: Achievement): number {
  if (achievement.nextThreshold === null) return 1
  const floor = achievementFloor(achievement)
  const span = achievement.nextThreshold - floor
  return span <= 0 ? 1 : Math.min(1, Math.max(0, (achievement.value - floor) / span))
}

export function sortAchievements(achievements: Achievement[]): Achievement[] {
  const rank = (a: Achievement) => {
    if (a.nextThreshold === null) return 2
    return achievementFraction(a) > 0 ? 0 : 1
  }
  return [...achievements].sort((a, b) => { const diff = rank(a) - rank(b); return diff !== 0 ? diff : achievementFraction(b) - achievementFraction(a) })
}

export function closestToNextTier(achievements: Achievement[]): Achievement | null {
  let best: Achievement | null = null
  let bestFraction = -1
  for (const a of achievements) {
    if (a.nextThreshold === null) continue
    const fraction = achievementFraction(a)
    if (fraction > bestFraction) { bestFraction = fraction; best = a }
  }
  return best
}

function AchievementCard({ achievement }: { achievement: Achievement }) {
  const { t } = useLingui()
  const earned = achievement.tier > 0
  const next = achievement.nextThreshold
  const progress = achievementFraction(achievement)
  const nextValue = next === null ? '' : formatValue(achievement, next)
  return (
    <Panel p="md" style={{ borderColor: earned ? tierColor(achievement.tier) : undefined }}>
      <Stack gap={6}>
        <Group justify="space-between" wrap="nowrap" gap="xs">
          <Group gap={8} wrap="nowrap" style={{ minWidth: 0 }}>
            <AchievementBadge icon={achievement.icon} tier={achievement.tier} earned={earned} />
            <Text fw={600} size="sm" lineClamp={1}> {achievement.name} </Text>
          </Group>
          {earned ? (
            achievement.graded && achievement.tierName ? (
              <Badge
                size="sm" variant="light" color={tierColor(achievement.tier)}
                style={{ flexShrink: 0, backgroundColor: tierSoftColor(achievement.tier), color: tierTextColor(achievement.tier) }}
              >
                {achievement.tierName}
              </Badge>
            ) : (<Badge size="sm" variant="light" color="var(--ok)" style={{ flexShrink: 0 }}><Trans>Earned</Trans></Badge>)
          ) : (<IconLock size={16} opacity={0.5} />)}
        </Group>
        <Text size="xs" c="var(--ink-3)" lineClamp={2}> {achievement.description} </Text>
        {achievement.graded && (
          <>
            <Progress value={progress * 100} color={earned ? tierColor(achievement.tier) : 'var(--neutral)'} aria-label={achievement.name} />
            <Group justify="space-between" gap="xs">
              <Text size="xs" c="var(--ink-3)"> {formatValue(achievement, achievement.value)} </Text>
              {next !== null && (<Tooltip label={t`Next tier at ${nextValue}`}><Text size="xs" c="var(--ink-3)"> / {nextValue} </Text></Tooltip>)}
            </Group>
          </>
        )}
      </Stack>
    </Panel>
  )
}

export function AchievementGrid({ achievements }: { achievements: Achievement[] }) {
  const reader = sortAchievements(achievements.filter((a) => a.track === 'Reader'))
  const library = sortAchievements(achievements.filter((a) => a.track === 'Library'))
  const { singleUser } = useAuth()
  return (
    <Stack gap="lg">
      <Stack gap="xs">
        <PanelTitle icon={IconBook}><Trans>Reading</Trans></PanelTitle>
        <SimpleGrid cols={{ base: 1, sm: 2, lg: 4 }} spacing="sm">{reader.map((a) => (<AchievementCard key={a.key} achievement={a} />))}</SimpleGrid>
      </Stack>
      {library.length > 0 && (
        <Stack gap="xs">
          <PanelTitle icon={IconBooks}><Trans>The library</Trans></PanelTitle>
          <Text size="sm" c="var(--ink-3)">
            {singleUser ? (<Trans>Earned by the library itself, not by your reading.</Trans>) : (<Trans>Earned by the library itself, so everyone on this instance shares them.</Trans>)}
          </Text>
          <SimpleGrid cols={{ base: 1, sm: 2, lg: 4 }} spacing="sm">{library.map((a) => (<AchievementCard key={a.key} achievement={a} />))}</SimpleGrid>
        </Stack>
      )}
    </Stack>
  )
}
