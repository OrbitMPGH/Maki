import { useState } from 'react'
import { Skeleton, SimpleGrid, Stack } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { useActivityStats, type ActivityTotals } from '../../../api/hooks'
import { useStatsInsights, useStatsStanding } from '../../../api/stats'
import { listState } from '../../../components/ui/ListState'
import { FigureStrip, type Figure } from '../../../components/ui/FigureStrip'
import { Panel } from '../../../components/ui/Panel'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { formatCalendarDate, formatNumber, formatTimeSpent } from '../../../format'
import { IconTrophy } from '../../../lib/icons'
import { ChartSkeleton } from '../ChartSkeleton'
import { RewindShelf } from '../RewindShelf'
import { ReadTrackingEmpty } from '../ReadTrackingEmpty'
import { StatsFailed } from '../StatsFailed'
import { daysSoFar, delta } from '../StatsRange'
import { deltaHasBase } from '../sampleSize'
import { MidwayPanel } from '../reading/MidwayPanel'
import { ReadingFeed } from '../reading/ReadingFeed'
import { ReadingInsight } from '../reading/ReadingInsight'
import { TimelinePanel } from '../reading/TimelinePanel'
import { WhatYouRead } from '../reading/WhatYouRead'
import { timelineBars, timelineIsEmpty, type TimelineMetric } from '../reading/timeline'
import type { StatsSectionProps } from './types'

/**
 * Close to the loaded section's height down to "What you read", the part on the first screen: a
 * short placeholder pushed every section below it 600px down as the data arrived.
 */
function ReadingSkeleton() {
  const { t } = useLingui()
  return (
    <>
      <div className="stats-insight" aria-hidden>
        <Skeleton h="0.8em" w="75%" my="0.2em" />
        <Skeleton h="0.8em" w="40%" my="0.2em" />
      </div>
      <Stack gap="lg" aria-hidden>
        <FigureStrip
          loading
          className="stats-figures"
          figures={[t`Chapters`, t`Time read`, t`Pages`, t`Days active`, t`Started`, t`Finished`].map(
            // Any share holds the room the loaded strip needs for its bar.
            (label) => ({ label, value: 0, share: { value: 0, total: 0 } }),
          )}
        />
        <div className="stats-grid-main">
          {[0, 1].map((i) => (
            <Panel p="md" key={i}>
              <Skeleton h={18} w={120} mb="md" />
              <ChartSkeleton h={290} />
            </Panel>
          ))}
        </div>
        <div>
          <SectionHeader icon={IconTrophy} title={t`What you read`} />
          <SimpleGrid cols={{ base: 1, lg: 3 }} spacing="lg">
            {[0, 1, 2].map((i) => (
              <Panel p="md" key={i}>
                <Skeleton h={300} />
              </Panel>
            ))}
          </SimpleGrid>
        </div>
      </Stack>
    </>
  )
}

export default function ReadingSection({ userId, range, previous, windowLabel, onMonth }: StatsSectionProps) {
  const { t } = useLingui()
  const [metric, setMetric] = useState<TimelineMetric>('chapters')
  const [feedAsked, setFeedAsked] = useState(0)

  const activityQuery = useActivityStats(range.from, range.to, userId)
  const { data: activity } = activityQuery
  const { data: prevActivity } = useActivityStats(
    previous?.from ?? range.from,
    previous?.to ?? range.to,
    userId,
    previous !== null,
  )
  const { data: insights } = useStatsInsights(range.from, range.to, userId, !!activity?.readTrackingAvailable)
  const standingQuery = useStatsStanding(userId, !!activity?.readTrackingAvailable)
  const { data: standing } = standingQuery

  const activityPhase = listState(activityQuery)
  if (activityPhase === 'error' || activityPhase === 'offline') {
    return <StatsFailed title={t`Couldn't load your reading`} query={activityQuery} />
  }

  if (!activity) {
    return <ReadingSkeleton />
  }

  if (!activity.readTrackingAvailable) {
    return (
      <ReadTrackingEmpty />
    )
  }

  const comparing = previous !== null && prevActivity !== undefined
  let deltaLabel: string | undefined
  if (previous) {
    const fromLabel = formatCalendarDate(previous.from)
    const toLabel = formatCalendarDate(previous.to)
    deltaLabel = t`vs ${fromLabel} to ${toLabel}`
  }
  const compare = (metric: keyof ActivityTotals) =>
    comparing && deltaHasBase(metric, prevActivity!.totals[metric])
      ? (delta(activity.totals[metric], prevActivity!.totals[metric]) ?? undefined)
      : undefined

  const windowDays = daysSoFar(range)
  const primeStartHour =
    insights && insights.rhythm.totalSeconds > 0 ? insights.rhythm.primeStartHour : null

  const figures: Figure[] = [
    {
      zero: activity.totals.chaptersRead === 0,
      label: t`Chapters`,
      value: formatNumber(activity.totals.chaptersRead),
      delta: compare('chaptersRead'),
    },
    {
      zero: activity.totals.readingSeconds === 0,
      label: t`Time read`,
      value: formatTimeSpent(activity.totals.readingSeconds),
      delta: compare('readingSeconds'),
    },
    {
      zero: activity.totals.pagesRead === 0,
      label: t`Pages`,
      value: formatNumber(activity.totals.pagesRead),
      delta: compare('pagesRead'),
    },
    {
      zero: activity.totals.daysActive === 0,
      label: t`Days active`,
      value: `${formatNumber(activity.totals.daysActive)}/${formatNumber(windowDays)}`,
      delta: compare('daysActive'),
      share: { value: activity.totals.daysActive, total: windowDays },
    },
    {
      zero: activity.totals.seriesStarted === 0,
      label: t`Started`,
      value: formatNumber(activity.totals.seriesStarted),
      delta: compare('seriesStarted'),
    },
    {
      zero: activity.totals.seriesFinished === 0,
      label: t`Finished`,
      value: formatNumber(activity.totals.seriesFinished),
      delta: compare('seriesFinished'),
      action: t`Show list`,
      onPress: () => setFeedAsked((n) => n + 1),
    },
  ]

  const bars = timelineBars(range, activity.timeline)
  const midwayPhase = listState(standingQuery)

  return (
    <>
      <ReadingInsight
        totals={activity.totals}
        prevTotals={comparing ? prevActivity!.totals : undefined}
        primeStartHour={primeStartHour}
      />
      <Stack gap="lg">
        <FigureStrip figures={figures} deltaLabel={deltaLabel} className="stats-figures" />

        {/* Empty, the chart is one line, so it takes the full width and Mid-way goes under it instead
            of leaving a 350px box (or a hole) beside the list. */}
        <div className="stats-grid-main" data-empty={timelineIsEmpty(bars, metric) || undefined}>
          <TimelinePanel
            bars={bars}
            metric={metric}
            onMetric={setMetric}
            totals={activity.totals}
            windowLabel={windowLabel}
            range={range}
            userId={userId}
            onMonth={onMonth}
          />
          <MidwayPanel
            items={standing?.midway}
            failed={
              midwayPhase === 'error' || midwayPhase === 'offline' ? (
                <StatsFailed inCard title={t`Couldn't load series read mid-way`} query={standingQuery} />
              ) : undefined
            }
          />
        </div>

        <WhatYouRead activity={activity} />

        <ReadingFeed activity={activity} asked={feedAsked} />

        <RewindShelf userId={userId} />
      </Stack>
    </>
  )
}
