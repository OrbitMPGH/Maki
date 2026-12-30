import { SimpleGrid } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { ActivityStats } from '../../../api/hooks'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { formatTimeSpent } from '../../../format'
import { IconBook2, IconClock, IconHourglassLow, IconTrophy } from '../../../lib/icons'
import { RankList } from '../RankList'

/** The series of the window, ranked by chapters and by time, and the ones barely touched. */
export function WhatYouRead({ activity }: { activity: Pick<ActivityStats, 'topRead' | 'topByTime' | 'leastRead'> }) {
  const { t } = useLingui()
  const chapterCount = ({ count }: { count: number }) => plural(count, { one: '# ch.', other: '# ch.' })
  const ranks = [
    {
      key: 'most',
      icon: IconBook2,
      title: t`Most read`,
      items: activity.topRead.map((s) => ({ ...s, value: chapterCount(s) })),
      emptyText: t`No chapters finished in this period.`,
    },
    ...(activity.topByTime.length > 0
      ? [
          {
            key: 'time',
            icon: IconClock,
            title: t`Where the time went`,
            items: activity.topByTime.map((s) => ({ ...s, value: formatTimeSpent(s.seconds) })),
            emptyText: t`No reading time recorded.`,
          },
        ]
      : []),
    {
      key: 'least',
      icon: IconHourglassLow,
      title: t`Barely touched`,
      items: activity.leastRead.map((s) => ({ ...s, value: chapterCount(s) })),
      emptyText: t`Everything you started, you kept reading.`,
    },
  ]
  const filledRanks = ranks.filter((r) => r.items.length > 0)
  const emptyRanks = ranks.filter((r) => r.items.length === 0)

  return (
    <div>
      <SectionHeader icon={IconTrophy} title={t`What you read`} />
      {filledRanks.length > 0 && (
        <SimpleGrid cols={{ base: 1, lg: filledRanks.length }} spacing="lg">
          {filledRanks.map(({ key, ...rank }) => (
            <RankList key={key} {...rank} />
          ))}
        </SimpleGrid>
      )}
      {emptyRanks.length > 0 && (
        // Empty lists sit in a row of their own, on the filled row's columns so one never spans the width.
        <SimpleGrid
          cols={{ base: 1, lg: Math.max(emptyRanks.length, filledRanks.length) }}
          spacing="lg"
          mt={filledRanks.length > 0 ? 'lg' : 0}
        >
          {emptyRanks.map(({ key, ...rank }) => (
            <RankList key={key} {...rank} />
          ))}
        </SimpleGrid>
      )}
    </div>
  )
}
