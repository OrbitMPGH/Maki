import { useState } from 'react'
import { Skeleton, Stack } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { useActivityStats, type ActivityTotals } from '../../../api/hooks'
import { useStatsInsights, useStatsStanding } from '../../../api/stats'
import { listState } from '../../../components/ui/ListState'
import { FigureStrip, type Figure } from '../../../components/ui/FigureStrip'
import { Panel } from '../../../components/ui/Panel'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import { formatCalendarDate, formatNumber, formatTimeSpent } from '../../../format'
import { IconBookmark } from '../../../lib/icons'
import { ChartSkeleton } from '../ChartSkeleton'
import { RewindShelf } from '../RewindShelf'
import { ReadTrackingEmpty } from '../ReadTrackingEmpty'
import { StatsFailed } from '../StatsFailed'
import { daysSoFar, delta } from '../StatsRange'
import { deltaHasBase } from '../sampleSize'
import { FinishNext } from '../reading/FinishNext'
import { QuietInsight, QuietMonth } from '../reading/QuietMonth'
import { isQuiet } from '../reading/quietWindow'
import { ReadingFeed } from '../reading/ReadingFeed'
import { ReadingInsight } from '../reading/ReadingInsight'
import { TimelinePanel } from '../reading/TimelinePanel'
import { WhatYouRead } from '../reading/WhatYouRead'
import { timelineBars, timelineIsEmpty, type TimelineMetric } from '../reading/timeline'
import type { StatsSectionProps } from './types'

/**
 * Close to the loaded section's height down to "Finish next", the part on the first screen: a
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
        <Panel p="md">
          <Skeleton h={18} w={120} mb="md" />
          <ChartSkeleton h={290} />
        </Panel>
        <div>
          <SectionHeader icon={IconBookmark} title={t`Finish next`} />
          <Panel p="md">
            <Skeleton h={260} />
          </Panel>
        </div>
      </Stack>
    </>
  )
}

export default function ReadingSection({
  userId,
  range,
  previous,
  preset,
  windowLabel,
  earliestYear,
  onRange,
  onMonth,
}: StatsSectionProps) {
  const { t } = useLingui()
  const [pickedMetric, setMetric] = useState<TimelineMetric | null>(null)
  const [feedAsked, setFeedAsked] = useState(0)
  // Asked about one window and reader: the feed of the next one starts afresh, and nobody is taken to it.
  const asking = `${userId}:${range.from}:${range.to}`
  const [askedOf, setAskedOf] = useState(asking)
  if (askedOf !== asking) {
    setAskedOf(asking)
    setFeedAsked(0)
  }

  const activityQuery = useActivityStats(range.from, range.to, userId)
  const { data: activity } = activityQuery
  const { data: prevActivity } = useActivityStats(
    previous?.from ?? range.from,
    previous?.to ?? range.to,
    userId,
    previous !== null,
  )
  const readTrackingAllowed = activity?.readTrackingAvailable !== false
  const { data: insights, isPending: insightsPending } = useStatsInsights(range.from, range.to, userId, readTrackingAllowed)
  const standingQuery = useStatsStanding(userId, readTrackingAllowed)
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

  // The numbers can still be those of the window before this one.
  const answered = { from: activity.from, to: activity.to }
  const quiet = isQuiet(activity.totals)
  if (
    quiet &&
    standing &&
    standing.lastRead === null &&
    standing.behaviour.chaptersRead === 0 &&
    activity.totals.chaptersRead + activity.totals.pagesRead + activity.totals.readingSeconds === 0
  ) {
    return <ReadTrackingEmpty />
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
      // A quiet window has no list to go to.
      ...(!quiet && { action: t`Show list`, onPress: () => setFeedAsked((n) => n + 1) }),
    },
  ]

  const bars = timelineBars(range, activity.timeline)
  const noChapters = timelineIsEmpty(bars, 'chapters')
  const noTime = timelineIsEmpty(bars, 'time')
  // With one of the two empty the panel has no switch, so what was picked before must not stay.
  const metric = noTime ? 'chapters' : noChapters ? 'time' : (pickedMetric ?? 'chapters')
  const standingPhase = listState(standingQuery)
  const own = userId === undefined
  const standingFailed = (title: string) =>
    standingPhase === 'error' || standingPhase === 'offline' ? (
      <StatsFailed title={title} query={standingQuery} />
    ) : undefined

  return (
    <>
      {quiet ? (
        <QuietInsight totals={activity.totals} preset={preset} range={answered} />
      ) : (
        <ReadingInsight
          totals={activity.totals}
          prevTotals={comparing ? prevActivity!.totals : undefined}
          primeStartHour={primeStartHour}
          hourPending={insightsPending}
        />
      )}
      <Stack gap="lg">
        <FigureStrip figures={figures} deltaLabel={deltaLabel} className="stats-figures" />

        {quiet ? (
          <QuietMonth
            standing={standing}
            failed={standingFailed(t`Couldn't load the series you read last`)}
            own={own}
            preset={preset}
            range={range}
            earliestYear={earliestYear ?? new Date().getFullYear()}
            userId={userId}
            onRange={onRange}
          />
        ) : (
          <>
            {!(noChapters && noTime) && (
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
            )}
            <FinishNext
              standing={standing}
              failed={standingFailed(t`Couldn't load what is left to finish`)}
              own={own}
            />
            <WhatYouRead activity={activity} />
            <ReadingFeed activity={activity} asked={feedAsked} />
          </>
        )}
        <RewindShelf userId={userId} />
      </Stack>
    </>
  )
}
