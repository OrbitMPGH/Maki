import { useMemo } from 'react'
import {
  Group,
  RingProgress,
  SimpleGrid,
  Skeleton,
  Stack,
  Table,
  Text,
} from '@mantine/core'
import {
  IconCheck,
  IconCircleArrowUp,
  IconInfoCircle,
  IconRanking,
  IconTarget,
  IconTrophy,
} from '../../../lib/icons'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { useAchievements, useProgressSummary, useLeaderboard } from '../../../api/hooks'
import { useAuth } from '../../../auth/AuthProvider'
import type { ReadingGoal } from '../../../api/hooks'
import { EmptyState } from '../../../components/ui/EmptyState'
import { listState } from '../../../components/ui/ListState'
import { StatsFailed } from '../StatsFailed'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { formatNumber } from '../../../format'
import { useLabel } from '../../../i18n-context'
import {
  AchievementGrid,
  closestToNextTier,
  formatAchievementValue,
} from '../AchievementGrid'
import { StatsInsight } from '../StatsSection'
import type { StatsSectionProps } from './types'
import { Callout } from '../../../components/ui/Callout'

import { GOAL_LABELS, metricProgress } from '../../../lib/readingMetrics'
import { ProgressBar } from '../../../components/ui/ProgressBar'
export { GOAL_LABELS, metricProgress }

function GoalRow({ goal }: { goal: ReadingGoal }) {
  const renderLabel = useLabel()
  const done = Math.min(1, goal.progress / Math.max(1, goal.target))
  return (
    <li className="stats-row">
      <RingProgress
        size={30}
        thickness={4}
        roundCaps
        sections={[{ value: done * 100, color: 'var(--brand)' }]}
        label={done >= 1 ? <IconCheck size={13} className="stats-goal-done" aria-hidden /> : undefined}
      />
      <div style={{ minWidth: 0 }}>
        <div className="stats-row-title">{renderLabel(GOAL_LABELS[goal.period])}</div>
        <ProgressBar kind="read" value={goal.progress} max={goal.target} size={4} className="stats-row-meter" />
      </div>
      <div className="stats-row-value tnum">
        {formatNumber(goal.progress)}
        <small>/ {metricProgress(goal.metric, goal.target)}</small>
      </div>
    </li>
  )
}

/**
 * Level, goals, badges and the household leaderboard: the progression system, which has no window
 * of its own. It is the one section on the page that ignores `range`.
 */
export default function ProgressSection({ userId }: StatsSectionProps) {
  const { t, i18n } = useLingui()
  const { data: summary, isLoading, isError, refetch } = useProgressSummary(userId)
  const { data: achievements } = useAchievements(userId, summary?.enabled !== false)
  // Only meaningful for your own view: the endpoint answers about who opted in, not about whoever
  // an admin is currently looking at.
  const { singleUser } = useAuth()
  const mayCompare = !userId && !singleUser
  const leaderboardQuery = useLeaderboard(mayCompare)
  const leaderboard = leaderboardQuery.data ?? []
  const leaderboardPhase = listState(leaderboardQuery)
  const leaderboardFailed = leaderboardPhase === 'error' || leaderboardPhase === 'offline'
  // It takes two: until a second reader opts in there is nobody to compare with.
  const showLeaderboard = mayCompare && (leaderboardFailed || leaderboard.length >= 2)
  const topCols = { base: 1, md: showLeaderboard ? 3 : 2 }

  const insight = useMemo(() => {
    if (!summary || !summary.enabled) return null
    const level = summary.level.level
    const xpToNext = Math.max(0, summary.level.levelSpan - summary.level.intoLevel)
    const closest = achievements ? closestToNextTier(achievements) : null
    const badge = closest?.name ?? ''
    const remaining = closest?.nextThreshold != null ? closest.nextThreshold - closest.value : 0
    // Marathoner grades on seconds: a raw count of seconds "to go" is not a plural quantity the way
    // a badge that grades on chapters or days is, so it gets the formatted duration instead.
    const remainingIsTimed = closest?.key === 'marathoner'
    const remainingDuration = remainingIsTimed && closest ? formatAchievementValue(closest, remaining) : ''

    return (
      <>
        <Trans>
          Level <em>{level}</em>, <Plural value={xpToNext} one="# XP" other="# XP" /> from the next
          one.
        </Trans>
        {closest &&
          (remainingIsTimed ? (
            <>
              {' '}
              <Trans>
                Closest badge: <em>{badge}</em>, {remainingDuration} to go.
              </Trans>
            </>
          ) : (
            <>
              {' '}
              <Trans>
                Closest badge: <em>{badge}</em>,{' '}
                <Plural value={remaining} one="# to go" other="# to go" />.
              </Trans>
            </>
          ))}
      </>
    )
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [summary, achievements, i18n.locale])

  // The row waits for the leaderboard too, so its columns never change under the reader.
  if ((isLoading && !summary) || (mayCompare && leaderboardPhase === 'pending')) {
    return (
      <>
        <StatsInsight>
          <Skeleton h={16} w={320} maw="100%" />
        </StatsInsight>
        <SimpleGrid cols={topCols} spacing="md" aria-hidden>
          <Panel p="md">
            <Group gap="md" wrap="nowrap">
              <Skeleton h={84} w={84} circle />
              <Stack gap={8}>
                <Skeleton h={16} w={90} />
                <Skeleton h={10} w={140} />
              </Stack>
            </Group>
          </Panel>
          <Panel p="md">
            <Skeleton h={12} w={64} mb="sm" />
            <Skeleton h={80} />
          </Panel>
          {showLeaderboard && (
            <Panel p="md">
              <Skeleton h={12} w={90} mb="sm" />
              <Skeleton h={80} />
            </Panel>
          )}
        </SimpleGrid>
        <Panel p="md" aria-hidden>
          <Skeleton h={12} w={72} mb="md" />
          <SimpleGrid cols={{ base: 1, sm: 2, lg: 4 }} spacing="sm">
            {Array.from({ length: 8 }, (_, i) => (
              <Skeleton key={i} h={104} radius="lg" />
            ))}
          </SimpleGrid>
        </Panel>
      </>
    )
  }

  // Kept apart from the switched-off case on purpose. Both leave `summary.enabled` falsy, and
  // reporting a failed request as "you turned this off" sends the reader to a settings toggle that
  // is already in the position they want.
  if (isError || !summary) {
    return (
      <EmptyState
        compact
        title={t`Could not load your progress. The server logs will say why.`}
        actionLabel={t`Try again`}
        onAction={() => void refetch()}
      />
    )
  }

  if (!summary.enabled) {
    return (
      <Callout tone="neutral" role="alert" icon={IconInfoCircle}>
        <Trans>
          Progress tracking is switched off. Turn it on under Settings to see levels, achievements
          and streaks. Nothing is lost while it is off.
        </Trans>
      </Callout>
    )
  }

  const { level } = summary
  const currentLevel = level.level
  const nextLevel = level.level + 1
  const intoLevel = formatNumber(level.intoLevel)
  const levelSpan = formatNumber(level.levelSpan)
  const streak = summary.currentStreak
  const best = summary.longestStreak
  const total = formatNumber(summary.total)

  return (
    <>
      {insight && <StatsInsight>{insight}</StatsInsight>}

      <SimpleGrid cols={topCols} spacing="md">
        <Panel p="md">
          <Group gap="md" wrap="nowrap">
            <RingProgress
              size={84}
              thickness={8}
              roundCaps
              sections={[{ value: level.progress * 100, color: 'var(--brand)' }]}
              label={
                <Text ta="center" fw={700} size="lg" className="figure">
                  {level.level}
                </Text>
              }
            />
            <Stack gap={2}>
              <PanelTitle icon={IconCircleArrowUp}>
                <Trans>Level {currentLevel}</Trans>
              </PanelTitle>
              <Text size="sm" c="var(--ink-3)" className="panel-title-note">
                <Trans>
                  {intoLevel} / {levelSpan} XP to level {nextLevel}
                </Trans>
              </Text>
            </Stack>
          </Group>
          {summary.showStreaks && (
            <Text size="xs" c="var(--ink-3)" mt="sm">
              <Trans>
                Current streak:{' '}
                <b>
                  <Plural value={streak} one="# day" other="# days" />
                </b>
                . Best:{' '}
                <b>
                  <Plural value={best} one="# day" other="# days" />
                </b>
                .
              </Trans>
            </Text>
          )}
        </Panel>

        <Panel p="md">
          <PanelTitle icon={IconTarget}>
            <Trans>Goals</Trans>
          </PanelTitle>
          {summary.goals.length > 0 ? (
            <ul className="stats-rows">
              {summary.goals.map((goal) => (
                <GoalRow key={goal.id} goal={goal} />
              ))}
            </ul>
          ) : (
            <EmptyState
              compact
              mood="asleep"
              title={t`No goals set yet.`}
              actionLabel={userId ? undefined : t`Set a goal`}
              actionTo={userId ? undefined : '/settings?tab=reading&s=progress'}
            />
          )}
        </Panel>

        {showLeaderboard && (
          <Panel p="md">
            <PanelTitle icon={IconRanking}>
              <Trans>Leaderboard</Trans>
            </PanelTitle>
            {leaderboardFailed ? (
              <StatsFailed inCard title={t`Couldn't load the leaderboard`} query={leaderboardQuery} />
            ) : (
              <Table.ScrollContainer minWidth={320}>
                <Table className="panel-table ops-table" highlightOnHover>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>
                      <Trans>Reader</Trans>
                    </Table.Th>
                    <Table.Th ta="right">
                      <Trans>Level</Trans>
                    </Table.Th>
                    <Table.Th ta="right">
                      <Trans>Chapters</Trans>
                    </Table.Th>
                    {summary.showStreaks && (
                      <Table.Th ta="right">
                        <Trans>Streak</Trans>
                      </Table.Th>
                    )}
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {leaderboard.map((row) => (
                    <Table.Tr key={row.userId}>
                      <Table.Td>{row.name ?? t`Another user`}</Table.Td>
                      <Table.Td ta="right" className="tnum">
                        {row.level}
                      </Table.Td>
                      <Table.Td ta="right" className="tnum">
                        {formatNumber(row.chaptersRead)}
                      </Table.Td>
                      {summary.showStreaks && (
                        <Table.Td ta="right" className="tnum">
                          {row.currentStreak}
                        </Table.Td>
                      )}
                    </Table.Tr>
                  ))}
                </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            )}
          </Panel>
        )}
      </SimpleGrid>

      {achievements && achievements.length > 0 && (
        <Panel p="md">
          <Group justify="space-between" align="baseline" className="panel-title-row">
            <PanelTitle icon={IconTrophy}>
              <Trans>Badges</Trans>
            </PanelTitle>
            <Text size="sm" c="var(--ink-3)">
              <Trans>All {total}</Trans>
            </Text>
          </Group>
          <AchievementGrid achievements={achievements} />
        </Panel>
      )}
    </>
  )
}
