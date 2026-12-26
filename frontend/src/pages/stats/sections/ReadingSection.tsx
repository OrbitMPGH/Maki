import { useEffect, useRef, useState } from 'react'
import { Skeleton, SegmentedControl, SimpleGrid, Stack, Group } from '@mantine/core'
import ReadingTimelineChart from '../ReadingTimelineChart'
import {
  IconBook2,
  IconBookmark,
  IconCalendarStats,
  IconClock,
  IconHistory,
  IconHourglassLow,
  IconTrophy,
} from '../../../lib/icons'
import { Trans, Plural, Select, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useActivityStats, type ActivityTotals } from '../../../api/hooks'
import { useStatsInsights, useStatsStanding } from '../../../api/stats'
import { goToOnPage } from '../../../lib/pageScroll'
import { EmptyState } from '../../../components/ui/EmptyState'
import { SkeletonRows, listState } from '../../../components/ui/ListState'
import { StatsFailed } from '../StatsFailed'
import { FigureStrip, type Figure } from '../../../components/ui/FigureStrip'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { SectionHeader } from '../../../components/ui/SectionHeader'
import {
  formatCalendarDate,
  formatHour,
  formatNumber,
  formatPercent,
  formatTimeSpent,
  formatStatsBucket,
} from '../../../format'
import { ActivityFeed } from '../ActivityFeed'
import { ReadTrackingEmpty } from '../ReadTrackingEmpty'
import { ChartSkeleton } from '../ChartSkeleton'
import { MidwayList } from '../MidwayList'
import { RankList } from '../RankList'
import { daysInRange, daysSoFar, delta, type DateRange } from '../StatsRange'
import { deltaHasBase } from '../sampleSize'
import { StatsInsight } from '../StatsSection'
import type { StatsSectionProps } from './types'

const pad = (n: number) => String(n).padStart(2, '0')
const dayKey = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`

/**
 * Every bucket from the window's start to today (or its end), filled with zeros where nothing
 * happened. The server only returns buckets with events, and a chart of those spaced Oct 13, 19, 23
 * and 24 evenly along its axis. Day buckets mirror ActivityStatsService.TimelineDayBucketMaxDays.
 */
function bucketsFor(range: DateRange, sample: string | undefined): string[] {
  const months = sample ? sample.split('-').length === 2 : daysInRange(range) > 62
  const start = new Date(`${range.from}T00:00:00`)
  const today = new Date()
  const endDate = new Date(`${range.to}T00:00:00`)
  const end = endDate > today ? today : endDate
  const keys: string[] = []
  if (months) {
    for (let d = new Date(start.getFullYear(), start.getMonth(), 1); d <= end; d.setMonth(d.getMonth() + 1)) {
      keys.push(`${d.getFullYear()}-${pad(d.getMonth() + 1)}`)
    }
  } else {
    for (let d = new Date(start); d <= end; d.setDate(d.getDate() + 1)) keys.push(dayKey(d))
  }
  return keys
}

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

/** The opening sentence: how much got read, over how many days, and against last time. */
function ReadingInsight({
  totals,
  prevTotals,
  primeStartHour,
}: {
  totals: ActivityTotals
  prevTotals: ActivityTotals | undefined
  primeStartHour: number | null
}) {
  if (totals.chaptersRead === 0 && totals.readingSeconds === 0) {
    return null
  }
  // Time without a finished chapter: the full sentence came out as "0 chapters across 0 reading
  // days, most of it after 9:00 AM. Down 100% on the period before."
  if (totals.chaptersRead === 0) {
    const time = formatTimeSpent(totals.readingSeconds)
    return (
      <StatsInsight>
        <Trans>
          <em>{time}</em> of reading<span className="stats-insight-dim">, no chapter finished yet.</span>
        </Trans>
      </StatsInsight>
    )
  }

  const chapters = totals.chaptersRead
  const days = totals.daysActive
  const hour = primeStartHour !== null ? formatHour(primeStartHour) : null

  let kind: 'up' | 'down' | 'flat' | 'none' = 'none'
  let pct = ''
  if (prevTotals && deltaHasBase('chaptersRead', prevTotals.chaptersRead)) {
    const d = delta(chapters, prevTotals.chaptersRead)
    if (d === null) {
      kind = 'none'
    } else {
      const whole = Math.round(Math.abs(d) * 100)
      if (whole === 0) {
        kind = 'flat'
      } else {
        kind = d > 0 ? 'up' : 'down'
        pct = formatPercent(whole / 100)
      }
    }
  }

  const trend = (
    <span className="stats-insight-dim">
      <Select
        value={kind}
        _up={`Up ${pct} on the period before.`}
        _down={`Down ${pct} on the period before.`}
        _flat="About the same as the period before."
        _none=""
        other=""
      />
    </span>
  )

  return (
    <StatsInsight>
      {hour !== null ? (
        <Trans>
          <em>
            <Plural value={chapters} one="# chapter" other="# chapters" />
          </em>{' '}
          across <Plural value={days} one="# reading day" other="# reading days" />
          <span className="stats-insight-dim">
            , most of it after <em>{hour}</em>
          </span>
          .{' '}
          {trend}
        </Trans>
      ) : (
        <Trans>
          <em>
            <Plural value={chapters} one="# chapter" other="# chapters" />
          </em>{' '}
          across <Plural value={days} one="# reading day" other="# reading days" />.{' '}
          {trend}
        </Trans>
      )}
    </StatsInsight>
  )
}

export default function ReadingSection({ userId, range, previous, windowLabel }: StatsSectionProps) {
  const { t } = useLingui()
  const [metric, setMetric] = useState<'chapters' | 'time'>('chapters')
  // Finished opens the feed further down on what it counts; each press counts, so a second one does it again.
  const [feedAsked, setFeedAsked] = useState(0)
  const feedRef = useRef<HTMLDivElement>(null)
  useEffect(() => {
    if (feedAsked > 0 && feedRef.current) goToOnPage(feedRef.current)
  }, [feedAsked])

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

  const byBucket = new Map(activity.timeline.map((p) => [p.bucket, p]))
  const buckets = bucketsFor(range, activity.timeline[0]?.bucket)
  // A month bucket is "2026-12", a day bucket "2026-12-25".
  const timelineTitle = buckets[0]?.length === 7 ? t`Month by month` : t`Day by day`
  const timelineData = buckets.map((bucket) => {
    const p = byBucket.get(bucket)
    return {
      bucket: formatStatsBucket(bucket),
      Chapters: p?.chaptersRead ?? 0,
      Hours: p ? Math.round((p.readingSeconds / 3600) * 10) / 10 : 0,
    }
  })
  const timelineEmpty = timelineData.every((p) => (metric === 'time' ? p.Hours === 0 : p.Chapters === 0))

  const midway = standing?.midway ?? []
  const midwayPhase = listState(standingQuery, midway.length)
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
  const hasFeed =
    activity.finished.length + activity.added.length + activity.removed.length + activity.dropped.length > 0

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
        <div className="stats-grid-main" data-empty={timelineEmpty || undefined}>
          <Panel p="md">
            <Group justify="space-between" align="flex-start" className="panel-title-row">
              <PanelTitle icon={IconCalendarStats}>{timelineTitle}</PanelTitle>
              <SegmentedControl
                aria-label={timelineTitle}
                size="xs"
                value={metric}
                onChange={(v) => setMetric(v as 'chapters' | 'time')}
                data={[
                  { value: 'chapters', label: t`Chapters` },
                  { value: 'time', label: t`Time` },
                ]}
              />
            </Group>
            {timelineEmpty ? (
              <EmptyState
                compact
                mood="asleep"
                title={
                  activity.totals.chaptersRead === 0 && activity.totals.readingSeconds === 0
                    ? t`No activity in ${windowLabel}.`
                    : metric === 'time'
                      ? t`No reading time recorded.`
                      : t`No chapters finished in this period.`
                }
              />
            ) : (
              <ReadingTimelineChart
                data={timelineData}
                bucketCount={timelineData.length}
                metric={metric}
                unit={metric === 'time' ? t`h` : undefined}
                label={metric === 'chapters' ? t`Chapters` : t`Hours`}
              />
            )}
          </Panel>

          <Panel p="md">
            <PanelTitle icon={IconBookmark}>{t`Mid-way`}</PanelTitle>
            {midwayPhase === 'pending' ? (
              <SkeletonRows rows={3} height={40} />
            ) : midwayPhase === 'error' || midwayPhase === 'offline' ? (
              <StatsFailed inCard title={t`Couldn't load series read mid-way`} query={standingQuery} />
            ) : (
              <MidwayList items={midway} emptyText={t`Nothing sits half read right now.`} />
            )}
          </Panel>
        </div>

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

        {hasFeed && (
          <div ref={feedRef} className="stats-feed-section">
            <SectionHeader icon={IconHistory} title={t`Activity feed`} />
            <ActivityFeed key={feedAsked} stats={activity} finishedOnly={feedAsked > 0} />
          </div>
        )}
      </Stack>
    </>
  )
}
